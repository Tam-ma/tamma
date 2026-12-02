using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Api.Services.CiHealth;
using Tamma.Core.CiHealth;
using Tamma.Core.Logging;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Webhooks.Handlers;

/// <summary>
/// ci-health starter: a finished GitHub <c>workflow_run</c> from a push to the repo's
/// default branch goes to <see cref="CiHealthService"/>. Runs on other branches, pull
/// requests and Tamma's own dispatched agent runs are ignored. Needs a resolved tenant.
/// </summary>
public sealed class CiHealthWebhookHandler : IWebhookHandler
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CiHealthWebhookHandler> _logger;

    public CiHealthWebhookHandler(IServiceScopeFactory scopeFactory, string eventTypePattern, ILogger<CiHealthWebhookHandler> logger)
    {
        _scopeFactory = scopeFactory;
        EventTypePattern = eventTypePattern;
        _logger = logger;
    }

    public PlatformKind Kind => PlatformKind.GitHub;

    public string EventTypePattern { get; }

    public async Task HandleAsync(PlatformWebhookEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.TenantId is not Guid tenantId || tenantId == Guid.Empty) return;
        if (!TryParseDefaultBranchRun(evt, out var run, out var defaultBranch)) return;

        using var scope = _scopeFactory.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IPlatformResolver>();
        var resolution = await resolver.ResolveForMediationAsync(tenantId, ct).ConfigureAwait(false);
        if (resolution is null)
        {
            _logger.LogWarning("ci-health: no platform driver for tenant {TenantId}; run {RunId} on {Repo} skipped",
                tenantId, LogSanitizer.Clean(run.RunId), LogSanitizer.Clean(run.Repository));
            return;
        }

        var service = scope.ServiceProvider.GetRequiredService<CiHealthService>();
        await service.HandleAsync(tenantId, run, defaultBranch, resolution.Driver, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Read a finished push run on the default branch from the payload. False for anything
    /// else (in progress, another branch, a pull request run, a dispatched run).
    /// </summary>
    internal static bool TryParseDefaultBranchRun(PlatformWebhookEvent evt, out CiRunCompleted run, out string defaultBranch)
    {
        run = null!;
        defaultBranch = "";
        var root = evt.ParsedJson;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("workflow_run", out var wr) || wr.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("repository", out var repo) || repo.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var conclusion = Str(wr, "conclusion");
        var headBranch = Str(wr, "head_branch");
        var headSha = Str(wr, "head_sha");
        var eventName = Str(wr, "event");
        defaultBranch = Str(repo, "default_branch") ?? "";
        var fullName = Str(repo, "full_name") ?? evt.RepoFullName;
        var runId = wr.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var id)
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        var attempt = wr.TryGetProperty("run_attempt", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt32(out var a)
            ? a
            : 1;

        if (string.IsNullOrEmpty(conclusion) || string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(headSha)
            || string.IsNullOrEmpty(fullName) || string.IsNullOrEmpty(defaultBranch))
        {
            return false;
        }
        if (!string.Equals(eventName, "push", StringComparison.Ordinal)) return false;
        if (!string.Equals(headBranch, defaultBranch, StringComparison.Ordinal)) return false;

        var workflow = wr.TryGetProperty("workflow_id", out var workflowId)
            && workflowId.ValueKind == JsonValueKind.Number ? workflowId.GetRawText() : Str(wr, "name");
        run = new CiRunCompleted(fullName, runId, attempt, headSha, conclusion, Str(wr, "html_url"), workflow);
        return true;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Runs several handlers for one (platform, event) pair. The dispatcher keeps one handler
/// per pair, so the CI wake-up and ci-health share <c>workflow_run.completed</c> this way.
/// One handler failing does not stop the next; the first failure is rethrown at the end
/// so the dispatcher still records it.
/// </summary>
public sealed class CompositeWebhookHandler : IWebhookHandler
{
    private readonly IReadOnlyList<IWebhookHandler> _handlers;

    public CompositeWebhookHandler(PlatformKind kind, string eventTypePattern, IReadOnlyList<IWebhookHandler> handlers)
    {
        Kind = kind;
        EventTypePattern = eventTypePattern;
        _handlers = handlers;
    }

    public PlatformKind Kind { get; }

    public string EventTypePattern { get; }

    public async Task HandleAsync(PlatformWebhookEvent evt, CancellationToken ct = default)
    {
        Exception? first = null;
        foreach (var handler in _handlers)
        {
            try
            {
                await handler.HandleAsync(evt, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                first ??= ex;
            }
        }
        if (first is not null) throw first;
    }
}
