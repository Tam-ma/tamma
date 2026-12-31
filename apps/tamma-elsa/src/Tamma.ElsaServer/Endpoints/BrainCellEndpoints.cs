using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Wave 15A — enforces the tamma-brain service signature on every
/// <c>/internal/brain/v1/*</c> POST before the handler sees a byte of it.
///
/// <para>Order (CELL-ARCHITECTURE.md, same as the reference cell): body cap (413) →
/// <c>X-Tamma-Pool</c> / <c>X-Tamma-Cell-Id</c> (403) → timestamp freshness + constant-time
/// HMAC over the exact body bytes (401). The verified body and tenant are handed to the handler
/// through <see cref="HttpContext.Items"/>; the handler then applies rule 3 (body
/// <c>caller</c> vs headers, 400). Nothing here logs the key, the signature or the body.</para>
/// </summary>
public sealed class BrainCellAuthFilter : IEndpointFilter
{
    public const string BodyItem = "Tamma:BrainCell:Body";
    public const string TenantItem = "Tamma:BrainCell:Tenant";

    private readonly BrainCellRequestVerifier _verifier;
    private readonly ILogger<BrainCellAuthFilter> _logger;

    public BrainCellAuthFilter(BrainCellRequestVerifier verifier, ILogger<BrainCellAuthFilter> logger)
    {
        _verifier = verifier;
        _logger = logger;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var request = http.Request;

        var body = await ReadCappedAsync(request, http.GetEndpoint()?.Metadata.GetMetadata<BrainCellBodySize>()?.Most ?? BrainCellWire.MaxBodyBytes, http.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            _logger.LogWarning("Brain cell request refused: payload_too_large");
            return Results.Json(new { error = "payload_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var tenant = Header(request, BrainCellWire.HeaderTenantId);
        var result = _verifier.Verify(
            request.Method,
            request.PathBase.Add(request.Path).Value ?? string.Empty,
            Header(request, BrainCellWire.HeaderPool),
            Header(request, BrainCellWire.HeaderCellId),
            Header(request, BrainCellWire.HeaderTs),
            tenant,
            Header(request, BrainCellWire.HeaderSig),
            body);

        if (!result.Ok)
        {
            _logger.LogWarning("Brain cell request refused: {Reason} ({Status})", result.Reason, result.StatusCode);
            return Results.Json(new { error = result.Reason }, statusCode: result.StatusCode);
        }

        http.Items[BodyItem] = body;
        http.Items[TenantItem] = tenant ?? string.Empty;
        return await next(context).ConfigureAwait(false);
    }

    private static string? Header(HttpRequest request, string name)
        => request.Headers.TryGetValue(name, out var v) && v.Count == 1 ? v[0] : null;

    /// <summary>Reads at most <paramref name="max"/> bytes; null when the body is larger.</summary>
    public static async Task<byte[]?> ReadCappedAsync(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength is long declared && declared > max) return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}

/// <summary>How many bytes a message to this endpoint may have, if not <see cref="BrainCellWire.MaxBodyBytes"/>.</summary>
internal sealed record BrainCellBodySize(int Most);

/// <summary>
/// Wave 15A — the tamma-brain cell surface of <c>Tamma.ElsaServer</c>
/// (<c>/internal/brain/v1/*</c>). Mapped only when <see cref="BrainCellOptions.Enabled"/>, so a
/// server without a cell key answers 404 on these paths and boots exactly as before. Internal
/// network only: the routes are reachable by the gateway's signed hop, never by a browser.
/// </summary>
public static class BrainCellEndpoints
{
    /// <summary>Registers the cell services. Throws when enabled but misconfigured (fail closed).</summary>
    public static BrainCellOptions AddBrainCell(this IServiceCollection services, IConfiguration configuration)
    {
        var options = BrainCellOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BrainCellRequestVerifier>();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<BrainCellAuthFilter>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();
        if (options.Enabled) services.AddBrainFlowStore(BrainFlowStoreOptions.FromConfiguration(configuration));
        else services.AddBrainFlowState(new BrainFlowStoreOptions());
        return options;
    }

    /// <summary>Registers what the cell knows of its flows, without a store to read them from.</summary>
    public static IServiceCollection AddBrainFlowState(this IServiceCollection services, BrainFlowStoreOptions flows)
        => services.AddSingleton(flows).AddSingleton<BrainFlowStoreState>().AddSingleton<BrainPrompts>();

    /// <summary>Registers the flow store reader. WorkflowSeeder drives it.</summary>
    public static IServiceCollection AddBrainFlowStore(this IServiceCollection services, BrainFlowStoreOptions flows)
    {
        services.AddBrainFlowState(flows);
        if (flows.Missing.Count == 0) services.TryAddSingleton<IBrainFlowObjectStore>(_ => new RelayBrainFlowObjectStore(flows));
        services.AddSingleton<BrainFlowStoreReader>();
        return services;
    }

    public static IEndpointRouteBuilder MapBrainCellEndpoints(this IEndpointRouteBuilder app, BrainCellOptions options)
    {
        if (!options.Enabled) return app;

        var group = app.MapGroup(BrainCellWire.PathPrefix).AllowAnonymous();

        // What this cell runs (cell, engine and protocol versions, flow versions, the flow store's last check); no secrets.
        group.MapGet("/manifest", (BrainFlowStoreState flows) => Results.Ok(BrainReleaseManifest.For(options, flows)));

        // Readiness probe for the cell orchestrator; carries no secrets. It is asked again and again, so it counts the open runs in blocks
        // only for whoever says so: every record is looked at for that.
        var count = new BlockOpenCount();
        group.MapGet("/health", async (HttpContext http, BrainFlowStoreState flows, Tamma.ElsaServer.WorkflowSeedReadiness seeding,
            Tamma.ElsaServer.Scheduling.RecurringTaskFailures recurring, CancellationToken ct)
            => Health(options, flows, seeding, recurring, await BlocksIn(options, flows, http.RequestServices.GetService<IBlockTables>(), http.Request.Query["open_runs"] == "1" ? count : null, ct)));

        var signed = group.MapGroup(string.Empty).AddEndpointFilter<BrainCellAuthFilter>();
        signed.MapPost("/workflows/start", Start);
        signed.MapPost("/workflows/next-step", NextStep);
        signed.MapPost("/workflows/respond", Respond);
        signed.MapPost("/workflows/events", Events);
        signed.MapPost("/workflows/active", Active);
        signed.MapPost("/workflows/open", Open);
        signed.MapPost("/workflows/catalog", Catalog);
        signed.MapPost("/workflows/cancel", Cancel);
        signed.MapPost("/workflows/continue", Continue);
        signed.MapPost("/workflows/intervene", Intervene);
        // An app may fill a message of its own up to the limit, and the gateway passes it on with what it adds.
        var withWhatIsAdded = new BrainCellBodySize(BrainCellWire.MaxBodyBytes + BrainCellWire.MaxAddedBytes);
        signed.MapPost("/runs/start", StartRun).WithMetadata(withWhatIsAdded);
        signed.MapPost("/runs/report", ReportRun).WithMetadata(withWhatIsAdded);
        signed.MapPost("/runs/where", WhereRun);
        signed.MapPost("/runs/end", EndRun);
        signed.MapPost("/triggers/fire", FireTrigger);
        signed.MapPost("/triggers/pending", PendingTriggers);
        signed.MapPost("/seats/erase", EraseSeat);
        signed.MapPost("/workflows/evaluate", Evaluate);
        signed.MapPost("/orc/decide", OrcDecide);
        return app;
    }

    /// <summary>
    /// 503 with a <c>reason</c> until the definitions are seeded and the cell has a flow set.
    /// <c>flows.seq</c> is the number of the set it runs. <c>recurring_tasks_failing</c> is there only while such a task fails:
    /// it is retried for as long as that lasts and does not make the cell unready.
    /// </summary>
    public static IResult Health(BrainCellOptions options, BrainFlowStoreState flows, Tamma.ElsaServer.WorkflowSeedReadiness seeding,
        Tamma.ElsaServer.Scheduling.RecurringTaskFailures recurring, IReadOnlyDictionary<string, object?>? blocks = null)
    {
        var reason = seeding.IsReady ? flows.Unavailable : seeding.HasFailed ? (seeding.FailureReason ?? "seeding_failed") : "seeding";
        var body = new Dictionary<string, object?>
        {
            ["ready"] = reason is null,
            ["pool"] = options.Pool.ToWire(),
            ["cell_id"] = options.CellId,
            ["pack_version"] = options.PackVersion,
            ["protocol_version"] = BrainCellWire.ProtocolVersion,
            ["flows"] = BrainReleaseManifest.StoreOf(flows),
        };
        if (blocks is not null) body["blocks"] = blocks;
        if (reason is not null) body["reason"] = reason;
        if (recurring.Now is { Count: > 0 } failing)
            body["recurring_tasks_failing"] = failing.Select(f => new { task = f.Task, failures = f.Failures, since = f.Since }).ToList();
        return Results.Json(body, statusCode: reason is null ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// What stands in the tables for runs in the form <c>blocks.v1</c>: whoever moves or deploys a cell has to count these open runs too, and
    /// asks for it. Without the question there is no <c>open_runs</c>; it is null when nobody can tell. Neither is zero. Zero because there are
    /// no tables is only said after a look made for this question; then <c>may_make_tables</c> also says whether the cell's role may make them.
    /// </summary>
    /// <param name="count">Null: nobody asked for the count.</param>
    internal static async Task<IReadOnlyDictionary<string, object?>?> BlocksIn(BrainCellOptions options, BrainFlowStoreState flows, IBlockTables? tables, BlockOpenCount? count, CancellationToken ct)
    {
        if (tables is null) return null;
        var said = count is null ? null : await count.AskAsync(tables, ct).ConfigureAwait(false);
        var state = said?.Tables ?? tables.State;
        var blocks = new Dictionary<string, object?> { ["piece"] = options.BlocksPiece, ["tables"] = state.ToString().ToLowerInvariant() };
        if (said is not null && state != BlockTablesState.Ready) blocks["may_make_tables"] = said.MayMake;
        if (said is not null) blocks["open_runs"] = said.Open;
        blocks["unclear_flows"] = flows.UnclearBlocks;
        return blocks;
    }

    public static Task<IResult> Start(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellStartRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.StartAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> NextStep(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellNextStepRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.NextStepAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Respond(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellRespondRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.RespondAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Events(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellEventsRequest, RunEventsResponse>(
            http, options, r => r.Caller, r => bridge.EventsAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Active(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellActiveRequest, ActiveRunsResponse>(
            http, options, r => r.Caller, r => bridge.ActiveAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Open(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellOpenRunsRequest, OpenRunsResponse>(
            http, options, r => r.Caller, r => bridge.OpenRunsAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Catalog(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellCatalogRequest, WorkflowCatalogResponse>(
            http, options, r => r.Caller, r => bridge.CatalogAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Cancel(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellCancelRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.CancelAsync(r, ct));

    public static Task<IResult> Continue(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellContinueRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.ContinueAsync(WithHeaderCapabilities(http, r), ct));

    public static Task<IResult> Intervene(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellInterveneRequest, InternalCellDirectiveResponse>(
            http, options, r => r.Caller, r => bridge.InterveneAsync(r, ct));

    public static Task<IResult> StartRun(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => HandleRun<BlockStartRequest>(http, options, r => bridge.StartRunAsync(r, ct), ct);

    public static Task<IResult> ReportRun(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => HandleRun<BlockReportRequest>(http, options, r => bridge.ReportAsync(r, ct), ct);

    public static Task<IResult> WhereRun(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => HandleRun<BlockRunRequest>(http, options, r => bridge.WhereAsync(r, ct), ct);

    public static Task<IResult> EndRun(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => HandleRun<BlockRunRequest>(http, options, r => bridge.EndAsync(r, ct), ct);

    /// <summary>
    /// A plain 500 says that what is kept of a run can't be read. So whatever breaks off here on the way is never one: nobody knows then
    /// whether the message counted, and the app sends it again.
    /// </summary>
    private static async Task<IResult> HandleRun<TRequest>(HttpContext http, BrainCellOptions options, Func<TRequest, Task<BrainCellResult<BlockRunResponse>>> run, CancellationToken ct)
        where TRequest : BlockMessage
    {
        try
        {
            return await Handle(http, options, r => r.Caller, run).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BrainCellEndpoints)).LogError("Brain cell gave no answer to a message about a run in blocks: {Kind}", ex.GetType().Name);
            return Results.Json(new { error = BlockRefusals.Unavailable }, statusCode: BlockRefusals.StatusOf(BlockRefusals.Unavailable));
        }
    }

    public static Task<IResult> FireTrigger(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellFireTriggerRequest, InternalCellTriggerDecision>(
            http, options, r => r.Caller, r => bridge.FireTriggerAsync(r, ct));

    public static Task<IResult> PendingTriggers(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellPendingTriggersRequest, PendingTriggersResponse>(
            http, options, r => r.Caller, r => bridge.PendingTriggersAsync(r, ct));

    public static Task<IResult> EraseSeat(HttpContext http, BrainCellSeatEraser eraser, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellEraseSeatRequest, EraseSeatResponse>(
            http, options, r => r.Caller, r => eraser.EraseAsync(r.Caller, ct));

    public static Task<IResult> Evaluate(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellEvaluateRequest, EvaluateResponse>(
            http, options, r => r.Caller, r => bridge.EvaluateAsync(r, ct));

    public static Task<IResult> OrcDecide(HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct)
        => Handle<InternalCellOrcRequest, OrcDecideResponse>(
            http, options, r => r.Caller, r => bridge.OrcDecideAsync(r, ct));

    /// <summary>Merges comma-separated capabilities from the per-request <c>x-tamma-client-capabilities</c> header when present.</summary>
    internal static List<string>? MergeHeaderCapabilities(HttpContext http, List<string>? existing)
    {
        if (!http.Request.Headers.TryGetValue(BrainCellWire.HeaderClientCapabilities, out var raw) || raw.Count == 0)
            return existing;
        var extra = raw.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s.Length > 0).ToList();
        if (extra.Count == 0) return existing;
        return existing is null ? extra : existing.Concat(extra).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static InternalCellStartRequest WithHeaderCapabilities(HttpContext http, InternalCellStartRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellNextStepRequest WithHeaderCapabilities(HttpContext http, InternalCellNextStepRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellRespondRequest WithHeaderCapabilities(HttpContext http, InternalCellRespondRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellCatalogRequest WithHeaderCapabilities(HttpContext http, InternalCellCatalogRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellContinueRequest WithHeaderCapabilities(HttpContext http, InternalCellContinueRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellActiveRequest WithHeaderCapabilities(HttpContext http, InternalCellActiveRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellOpenRunsRequest WithHeaderCapabilities(HttpContext http, InternalCellOpenRunsRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static InternalCellEventsRequest WithHeaderCapabilities(HttpContext http, InternalCellEventsRequest r)
        => MergeHeaderCapabilities(http, r.Capabilities) is { } caps && !ReferenceEquals(caps, r.Capabilities)
            ? r with { Capabilities = caps }
            : r;

    private static async Task<IResult> Handle<TRequest, TResponse>(
        HttpContext http, BrainCellOptions options, Func<TRequest, InternalCaller> caller,
        Func<TRequest, Task<BrainCellResult<TResponse>>> run)
        where TRequest : class
    {
        if (http.Items[BrainCellAuthFilter.BodyItem] is not byte[] body
            || http.Items[BrainCellAuthFilter.TenantItem] is not string tenant)
            return Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);

        TRequest request;
        try
        {
            request = BrainCellWire.Deserialize<TRequest>(body);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "invalid_body" }, statusCode: StatusCodes.Status400BadRequest);
        }

        var check = BrainCellCallerCheck.Check(caller(request), tenant, options.Pool);
        if (!check.Ok)
            return Results.Json(new { error = check.Reason }, statusCode: check.StatusCode);

        var result = await run(request).ConfigureAwait(false);
        return result.Ok
            ? Results.Text(BrainCellWire.Serialize(result.Value), "application/json", System.Text.Encoding.UTF8, 200)
            : result.RequiredEngine is { } requiredEngine
                ? Results.Json(new
                {
                    error = result.Error,
                    required_engine = requiredEngine,
                    message = $"needs a cell with engine {requiredEngine} or later",
                }, statusCode: result.StatusCode)
                : result.Reason is { } reason
                    ? Results.Json(new { error = result.Error, reason }, statusCode: result.StatusCode)
                    : result.Error is { } code
                        ? Results.Json(new { error = code }, statusCode: result.StatusCode)
                        : Results.Json(new { }, statusCode: result.StatusCode);
    }
}
