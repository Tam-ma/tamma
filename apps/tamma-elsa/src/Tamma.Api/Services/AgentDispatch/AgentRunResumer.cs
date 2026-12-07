using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.PromptStore;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.AgentDispatch;

/// <summary>Story 40-3 — a terminal <c>workflow_run</c>, as the webhook (or an operator) reports it.</summary>
public sealed record AgentRunCompletion(
    long? InstallationId,
    string Repository,
    string? HeadBranch,
    long WorkflowRunId,
    string Status,
    string Conclusion,
    string WorkflowRunUrl,
    string ArtifactsUrl,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    // Story 40-3b — how the completion was observed: the webhook, or the reconciler's poll.
    string WakePath = AgentRunWaitEventTypes.WakePaths.Webhook,
    // The run's workflow file path and triggering event (webhook: workflow_run.path / .event;
    // reconciler: the discovered run's). Required: a missing value never matches.
    string? WorkflowPath = null,
    string? Event = null,
    // The run's display title. Runner 1.2.0+ ends it with "[<session id>]"; a run that
    // names a session resumes only that session's wait.
    string? Title = null);

/// <summary>
/// The session id a Tamma runner run names in its title. The runner's <c>run-name</c> ends
/// with <c>[&lt;tamma_session_id&gt;]</c> (runner 1.2.0+). Reviews and security scans are
/// dispatched on the PR's base branch, so several issues' runs share one ref; the title is
/// what ties a finished run to the one wait it belongs to.
/// </summary>
public static class AgentRunTitle
{
    /// <summary>The session id in the trailing <c>[…]</c> of <paramref name="title"/>, or null.</summary>
    public static string? SessionOf(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var t = title.TrimEnd();
        if (!t.EndsWith(']')) return null;
        var open = t.LastIndexOf('[');
        if (open < 0) return null;
        var session = t[(open + 1)..^1].Trim();
        return session.Length == 0 ? null : session;
    }
}

/// <summary>Story 40-3 — what one resume attempt did.</summary>
public enum AgentRunResumeOutcome
{
    /// <summary>No pending row for this principal + key (not a Tamma run, or already received).</summary>
    NoMatch,
    /// <summary>More than one pending row and no unique latest-before-run pick — skipped, never a wrong resume.</summary>
    Ambiguous,
    /// <summary>The engine resumed the bookmark; the row is received.</summary>
    Resumed,
    /// <summary>The engine had no committed bookmark yet and buffered the completion; the row is received.</summary>
    Buffered,
    /// <summary>The bookmark was already burned (redelivery / timeout) or the row CAS was lost.</summary>
    AlreadyResumed,
    /// <summary>Drift or ambiguity refusal (stored name ≠ recomputed, engine 409). Row stays pending; loud.</summary>
    Refused,
    /// <summary>The engine could not be reached or failed. Row stays pending.</summary>
    EngineError,
}

/// <summary>Story 40-3 — resumes a suspended <c>WaitForAgentRunActivity</c> from a run completion.</summary>
public interface IAgentRunResumer
{
    Task<AgentRunResumeOutcome> ResumeFromWorkflowRunAsync(AgentRunCompletion completion, CancellationToken ct = default);
}

/// <summary>
/// Story 40-3 (AC2, AC7, AC8) — the durable resume path. Any Tamma.Api pod can run it: it
/// reads the <c>agent_run_waits</c> row (shared DB) and resumes the persisted Elsa bookmark
/// through the engine's <c>AgentRunResumeEndpoint</c> — Elsa's bookmark store is the
/// cross-pod backplane, no in-memory registry is consulted.
///
/// <para><b>Principal from the installation, never from ambient state.</b>
/// <c>/api/github/webhooks</c> is tenant-free. SaaS: the installation row's tenant (an
/// unknown installation, or none on the payload, resolves nothing). The row lookup then also matches the installation id (review-finding-5).</para>
///
/// <para><b>Exactly once.</b> The engine claims the bookmark atomically; the row moves
/// <c>pending → received</c> by CAS. A redelivery finds no pending row (no-op).</para>
/// </summary>
public sealed class AgentRunResumer : IAgentRunResumer
{
    internal const string ElsaClientName = Ci.CiCompletionPollerService.ElsaClientName;
    internal const string ResumePath = "/elsa/api/agent-runs/resume";

    // Story 40-6: this side records only AGENT_RUN.RESUME_UNRESOLVED. AGENT_RUN.RECEIVED is
    // recorded once, by the engine's WaitForAgentRunActivity when the wait actually wakes —
    // it knows the task index/id and the collected result; this side does not.
    private const string ResumeUnresolvedEventType = AgentRunWaitEventTypes.ResumeUnresolved;

    private readonly IAgentRunWaitRepository _waits;
    private readonly IInstallationRepository _installations;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IEventRepository _events;
    private readonly ILogger<AgentRunResumer> _logger;

    public AgentRunResumer(
        IAgentRunWaitRepository waits,
        IInstallationRepository installations,
        IHttpClientFactory httpClientFactory,
        IEventRepository events,
        ILogger<AgentRunResumer> logger)
    {
        _waits = waits ?? throw new ArgumentNullException(nameof(waits));
        _installations = installations ?? throw new ArgumentNullException(nameof(installations));

        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AgentRunResumeOutcome> ResumeFromWorkflowRunAsync(
        AgentRunCompletion completion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        if (string.IsNullOrWhiteSpace(completion.HeadBranch) || string.IsNullOrWhiteSpace(completion.Repository))
            return AgentRunResumeOutcome.NoMatch;

        if (completion.InstallationId is not long installationId) return AgentRunResumeOutcome.NoMatch;
        var installation = await _installations.GetByInstallationIdAsync(installationId).ConfigureAwait(false);
        if (installation?.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return AgentRunResumeOutcome.NoMatch;

        var rows = await _waits.ListPendingByTenantAsync(tenantId, installationId,
            completion.Repository, completion.HeadBranch, ct).ConfigureAwait(false);

        if (rows.Count == 0) return AgentRunResumeOutcome.NoMatch;

        // Only the agent's own run may resume the wait: a run of the dispatched workflow file,
        // started by a dispatch, created no earlier than the dispatch. The repo's normal CI
        // (triggered by the agent's push to the same branch) never qualifies.
        var candidates = rows.Where(r => IsAgentRunFor(r, completion)).ToList();

        // A run that names its session resumes only that session's wait. Without this, two
        // reviews dispatched on the same base branch close together could each wake the
        // other's wait. A run with no session in its title (an older runner) keeps the
        // dispatch-time pick below.
        if (AgentRunTitle.SessionOf(completion.Title) is { } namedSession)
            candidates = candidates.Where(r => string.Equals(r.SessionId, namedSession, StringComparison.Ordinal)).ToList();
        if (candidates.Count == 0)
        {
            _logger.LogInformation(
                "workflow_run {RunId} on {Repo}@{Branch} is not the agent run for any of {Count} pending wait(s) — ignored",
                completion.WorkflowRunId, LogSanitizer.Clean(completion.Repository),
                LogSanitizer.Clean(completion.HeadBranch), rows.Count);
            return AgentRunResumeOutcome.NoMatch;
        }

        var row = Pick(candidates, completion.CreatedAt);
        if (row is null)
        {
            _logger.LogError(
                "workflow_run {RunId} on {Repo}@{Branch} matches {Count} pending agent-run waits with no unique pick — skipping",
                completion.WorkflowRunId, LogSanitizer.Clean(completion.Repository),
                LogSanitizer.Clean(completion.HeadBranch), rows.Count);
            return AgentRunResumeOutcome.Ambiguous;
        }

        // Drift + principal guard: the stored name must be the one recomputed from the
        // row's own durable fields, and (SaaS) folded with THIS tenant.
        var recomputed = LifecycleBookmarks.ForAgentRun(
            row.BookmarkTenantId?.ToString(), row.Repository, row.BranchName, row.SessionId);
        var foreignTenant = row.BookmarkTenantId != tenantId;
        if (foreignTenant || !string.Equals(recomputed, row.BookmarkName, StringComparison.Ordinal))
        {
            _logger.LogError(
                "agent-run wait {WaitId} refused: stored bookmark does not match the recomputed {Recomputed} for this principal",
                row.Id, recomputed);
            await EmitAsync(ResumeUnresolvedEventType, tenantId, row, completion, "bookmark_name_drift", ct).ConfigureAwait(false);
            return AgentRunResumeOutcome.Refused;
        }

        HttpStatusCode status;
        var stillWaiting = false;
        try
        {
            var engine = _httpClientFactory.CreateClient(ElsaClientName);
            using var response = await engine.PostAsJsonAsync(ResumePath, new
            {
                tenantId = row.BookmarkTenantId?.ToString(),
                repository = row.Repository,
                branchName = row.BranchName,
                sessionId = row.SessionId,
                bookmarkName = row.BookmarkName,
                workflowInstanceId = row.WorkflowInstanceId,
                workflowRunId = completion.WorkflowRunId,
                status = completion.Status,
                conclusion = completion.Conclusion,
                workflowRunUrl = completion.WorkflowRunUrl,
                artifactsUrl = completion.ArtifactsUrl,
                durationSeconds = Math.Max(0, (int)(completion.UpdatedAt - completion.CreatedAt).TotalSeconds),
                // Lets the engine match a buffered completion to the dispatch it belongs to.
                runCreatedAt = DateTime.SpecifyKind(completion.CreatedAt, DateTimeKind.Utc),
                wakePath = AgentRunCompletionSignal.NormalizeWakePath(completion.WakePath),
            }, Json, ct).ConfigureAwait(false);
            status = response.StatusCode;
            if (status == HttpStatusCode.OK)
                stillWaiting = await ReadsStillWaitingAsync(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "agent-run resume for wait {WaitId} could not reach the engine — row stays pending", row.Id);
            return AgentRunResumeOutcome.EngineError;
        }

        switch (status)
        {
            case HttpStatusCode.OK when stillWaiting:
                // The engine woke the wait, and the wait is armed again under the same name (a
                // late copy of a stopped run was ignored, or the task was dispatched again). The
                // row stays pending for the run the wait now expects.
                _logger.LogInformation(
                    "agent-run wait {WaitId} ({Bookmark}) woke on workflow_run {RunId} and waits again — row stays pending",
                    row.Id, row.BookmarkName, completion.WorkflowRunId);
                return AgentRunResumeOutcome.Resumed;

            case HttpStatusCode.OK:
            case HttpStatusCode.Accepted:
            case HttpStatusCode.NotFound:
            {
                var won = await _waits.TryMarkReceivedByTenantAsync(tenantId, row.Id, completion.WorkflowRunId, ct).ConfigureAwait(false);
                if (status == HttpStatusCode.NotFound || !won)
                {
                    _logger.LogInformation(
                        "agent-run wait {WaitId} was already resumed (engine {Status}) — no-op", row.Id, (int)status);
                    return AgentRunResumeOutcome.AlreadyResumed;
                }
                _logger.LogInformation(
                    "agent-run wait {WaitId} ({Bookmark}) {Action} by workflow_run {RunId} ({Conclusion})",
                    row.Id, row.BookmarkName, status == HttpStatusCode.OK ? "resumed" : "buffered",
                    completion.WorkflowRunId, LogSanitizer.Clean(completion.Conclusion));
                return status == HttpStatusCode.OK ? AgentRunResumeOutcome.Resumed : AgentRunResumeOutcome.Buffered;
            }

            case HttpStatusCode.Conflict:
                _logger.LogError("Engine refused agent-run resume for wait {WaitId} (409) — row stays pending", row.Id);
                await EmitAsync(ResumeUnresolvedEventType, tenantId, row, completion, "engine_conflict", ct).ConfigureAwait(false);
                return AgentRunResumeOutcome.Refused;

            default:
                _logger.LogWarning(
                    "agent-run resume for wait {WaitId} returned {Status} — row stays pending", row.Id, (int)status);
                return AgentRunResumeOutcome.EngineError;
        }
    }

    /// <summary>
    /// True when the engine's 200 body says the instance waits again under the same name.
    /// An unreadable body reads as false (the row is marked, as before).
    /// </summary>
    private static async Task<bool> ReadsStillWaitingAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("waiting", out var w)
                && w.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>The runner file a row dispatched when it predates <see cref="AgentRunWait.WorkflowFile"/>.</summary>
    internal const string DefaultWorkflowFile = AgentDispatchMediationService.DefaultWorkflowFile;

    /// <summary>
    /// Allowance between Tamma.Api's clock (<see cref="AgentRunWait.DispatchedAt"/>, taken just
    /// before the dispatch call) and GitHub's (<c>created_at</c>). Matches the 60s window the
    /// mediated run discovery uses.
    /// </summary>
    internal static readonly TimeSpan DispatchClockSkew = TimeSpan.FromSeconds(60);

    /// <summary>
    /// True when <paramref name="completion"/> can be the run <paramref name="row"/> dispatched:
    /// a <c>workflow_dispatch</c> run of the row's workflow file, created no earlier than the
    /// dispatch (less <see cref="DispatchClockSkew"/>). Applied on every wake path; a missing
    /// path or event is a refusal, never a pass.
    /// </summary>
    internal static bool IsAgentRunFor(AgentRunWait row, AgentRunCompletion completion)
    {
        if (completion.CreatedAt + DispatchClockSkew < row.DispatchedAt) return false;
        if (string.IsNullOrWhiteSpace(completion.WorkflowPath) || string.IsNullOrWhiteSpace(completion.Event))
            return false;
        var expected = string.IsNullOrWhiteSpace(row.WorkflowFile) ? DefaultWorkflowFile : row.WorkflowFile;
        return WorkflowRunFilter.Matches(
            new ListWorkflowRunsRequest(WorkflowFileName: expected, Event: AgentDispatchMediationService.WorkflowDispatchEvent),
            completion.WorkflowPath, completion.Event);
    }

    /// <summary>
    /// D2 — normally one row. Otherwise the latest dispatched at or before the run's
    /// creation (within <see cref="DispatchClockSkew"/>); a tie (or nothing before it) is
    /// genuine ambiguity. Callers pass only rows that passed <see cref="IsAgentRunFor"/>, so
    /// even a single row has already been held to the dispatch-time guard.
    /// </summary>
    internal static AgentRunWait? Pick(IReadOnlyList<AgentRunWait> rows, DateTime runCreatedAt)
    {
        var before = rows.Where(r => r.DispatchedAt <= runCreatedAt + DispatchClockSkew)
            .OrderByDescending(r => r.DispatchedAt).ToList();
        if (before.Count == 0) return null;
        if (before.Count > 1 && before[0].DispatchedAt == before[1].DispatchedAt) return null;
        return before[0];
    }

    private async Task EmitAsync(
        string type, Guid tenantId, AgentRunWait row, AgentRunCompletion completion, string detail, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // Same tags as the engine's AGENT_RUN.* rows (Story 40-6 AC3). The row does not
            // store the task id; the issue number and index come from the session id.
            int? issueNumber = null, taskIndex = null;
            if (TaskSessionId.TryParse(row.SessionId, out var issue, out var index))
            {
                issueNumber = issue;
                taskIndex = index;
            }
            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = type,
                TenantId = tenantId,
                IssueNumber = issueNumber,
                Tags = JsonSerializer.Serialize(new
                {
                    tenantId = tenantId.ToString(),
                    userId = (string?)null,
                    correlationId = row.SessionId,
                    issueNumber = issueNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    repository = row.Repository,
                    branchName = row.BranchName,
                }),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(new
                {
                    issueNumber,
                    sessionId = row.SessionId,
                    taskIndex,
                    taskId = (string?)null,
                    waitId = row.Id,
                    bookmarkName = row.BookmarkName,
                    workflowInstanceId = row.WorkflowInstanceId,
                    workflowRunId = completion.WorkflowRunId,
                    conclusion = completion.Conclusion,
                    detail,
                }),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{EventType} append failed for wait {WaitId}", type, row.Id);
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
