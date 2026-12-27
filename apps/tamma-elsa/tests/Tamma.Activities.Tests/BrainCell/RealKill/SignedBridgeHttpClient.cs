using System.Net;
using System.Text;
using System.Text.Json;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>Result of one signed HTTP call to <c>/internal/brain/v1/*</c>.</summary>
internal sealed record BridgeHttpResponse<T>(int StatusCode, T? Value, string? ErrorCode, string? Reason = null)
{
    public bool Ok => StatusCode == 200 && Value is not null;
    public string SafeSummary => Reason is { Length: > 0 } ? $"{StatusCode} ({ErrorCode}: {Reason})" : $"{StatusCode} ({ErrorCode})";
}

/// <summary>Bridge call surface shared by <see cref="SignedBridgeHttpClient"/> and the local in-memory flow validator.</summary>
internal interface IBridgeClient
{
    Task<BridgeHttpResponse<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<ActiveRunsResponse>> ActiveAsync(InternalCellActiveRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<RunEventsResponse>> EventsAsync(InternalCellEventsRequest req, CancellationToken ct = default);
    Task<BridgeHttpResponse<InternalCellDirectiveResponse>> CancelAsync(InternalCellCancelRequest req, CancellationToken ct = default);
}

/// <summary>
/// Gateway-compatible signed HTTP client that talks to a real <c>Tamma.ElsaServer</c> cell process
/// exclusively over its signed <c>/internal/brain/v1/*</c> endpoints.
/// </summary>
internal sealed class SignedBridgeHttpClient : IBridgeClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly byte[] _cellKey;
    private readonly CellPool _pool;
    private readonly string _cellId;

    public SignedBridgeHttpClient(string baseUrl, byte[] cellKey, string cellId, CellPool pool = CellPool.Desktop, TimeSpan? timeout = null)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = timeout ?? TimeSpan.FromSeconds(45),
        };
        _cellKey = cellKey;
        _cellId = cellId;
        _pool = pool;
    }

    public SignedBridgeHttpClient(RealCellServerProcess server, TimeSpan? timeout = null)
        : this(server.BaseUrl, server.CellKey, server.CellId, server.Pool, timeout)
    {
    }

    public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellStartRequest, InternalCellDirectiveResponse>("/internal/brain/v1/workflows/start", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellNextStepRequest, InternalCellDirectiveResponse>("/internal/brain/v1/workflows/next-step", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellRespondRequest, InternalCellDirectiveResponse>("/internal/brain/v1/workflows/respond", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellContinueRequest, InternalCellDirectiveResponse>("/internal/brain/v1/workflows/continue", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<ActiveRunsResponse>> ActiveAsync(InternalCellActiveRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellActiveRequest, ActiveRunsResponse>("/internal/brain/v1/workflows/active", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<OpenRunsResponse>> OpenRunsAsync(InternalCellOpenRunsRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellOpenRunsRequest, OpenRunsResponse>("/internal/brain/v1/workflows/open", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<RunEventsResponse>> EventsAsync(InternalCellEventsRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellEventsRequest, RunEventsResponse>("/internal/brain/v1/workflows/events", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> CancelAsync(InternalCellCancelRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellCancelRequest, InternalCellDirectiveResponse>("/internal/brain/v1/workflows/cancel", req.Caller.TenantId, req, ct);

    public Task<BridgeHttpResponse<WorkflowCatalogResponse>> CatalogAsync(InternalCellCatalogRequest req, CancellationToken ct = default)
        => PostAsync<InternalCellCatalogRequest, WorkflowCatalogResponse>("/internal/brain/v1/workflows/catalog", req.Caller.TenantId, req, ct);

    public async Task<HttpStatusCode> HealthStatusAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/internal/brain/v1/health", ct).ConfigureAwait(false);
        return resp.StatusCode;
    }

    public sealed record CellHealthSnapshot(HttpStatusCode StatusCode, bool Ready, long? FlowsSeq, string? FlowsLastFailure, string? Reason);

    public async Task<CellHealthSnapshot> GetHealthAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/internal/brain/v1/health", ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var ready = root.TryGetProperty("ready", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        var reason = root.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String ? reasonEl.GetString() : null;
        long? seq = null;
        string? lastFailure = null;
        if (root.TryGetProperty("flows", out var flowsEl) && flowsEl.ValueKind == JsonValueKind.Object)
        {
            if (flowsEl.TryGetProperty("seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt64(out var parsed))
                seq = parsed;
            if (flowsEl.TryGetProperty("last_failure", out var failEl) && failEl.ValueKind == JsonValueKind.String)
                lastFailure = failEl.GetString();
        }
        return new CellHealthSnapshot(resp.StatusCode, ready, seq, lastFailure, reason);
    }

    public async Task<BrainReleaseManifest> GetManifestAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/internal/brain/v1/manifest", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<BrainReleaseManifest>(bytes)
            ?? throw new InvalidOperationException("Failed to deserialize /internal/brain/v1/manifest.");
    }

    private async Task<BridgeHttpResponse<TResponse>> PostAsync<TRequest, TResponse>(
        string path, string tenantId, TRequest payload, CancellationToken ct)
        where TResponse : class
    {
        var json = BrainCellWire.Serialize(payload);
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        var tsMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sig = BrainCellSignature.Sign(_cellKey, "POST", path, tsMs, _pool, _cellId, tenantId, bodyBytes);

        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(bodyBytes),
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.Add(BrainCellWire.HeaderPool, _pool.ToWire());
        req.Headers.Add(BrainCellWire.HeaderCellId, _cellId);
        req.Headers.Add(BrainCellWire.HeaderTs, tsMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add(BrainCellWire.HeaderTenantId, tenantId);
        req.Headers.Add(BrainCellWire.HeaderSig, sig);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var respBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var status = (int)resp.StatusCode;

        if (status == 200)
        {
            var value = BrainCellWire.Deserialize<TResponse>(respBytes);
            return new BridgeHttpResponse<TResponse>(status, value, null);
        }

        string? errCode = null;
        string? reason = null;
        try
        {
            using var doc = JsonDocument.Parse(respBytes);
            if (doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                errCode = errEl.GetString();
            if (doc.RootElement.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                reason = rEl.GetString();
        }
        catch
        {
            // Non-JSON error body; keep errCode null.
        }
        return new BridgeHttpResponse<TResponse>(status, null, errCode, reason);
    }

    public void Dispose() => _http.Dispose();
}
