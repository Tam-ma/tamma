using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tamma.Core.Documents;
using Tamma.Core.StatusAnswer;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — executes the 5-step SaaS <c>status-answer</c> job:
/// <list type="number">
///   <item><c>classify</c> (<c>orchestrator</c>): determine what the question is about and which live sources bear on it.</item>
///   <item><c>gather</c> (<c>researcher</c>, read-only level 0): read each relevant live source in THIS turn.</item>
///   <item><c>reconcile</c> (<c>researcher</c>): live source wins over docs/PR bodies; newest event wins; list stale artifacts.</item>
///   <item><c>answer</c> (<c>orchestrator</c>): compose done / waiting (and on whom) / next with full source links, or "not found in X, Y".</item>
///   <item><b>Computed Done Check (deterministic, NOT model-judged):</b> verify every claim is backed by a source read in <c>gather</c>
///     during this run; any unsourced claim fails and loops back to <c>gather</c> (up to <see cref="MaxGatherAttempts"/>).</item>
///   <item><c>fix-stale</c> (<c>orchestrator</c> bookkeeping): update or flag each stale PR body/doc label.</item>
/// </list>
/// Forbidden: <c>agent.ask.person</c> is never allowed during <c>status-answer</c>.
/// </summary>
public sealed class StatusAnswerService : IStatusAnswerService
{
    public const int MaxGatherAttempts = 3;

    /// <summary>The chat reply when the status-answer job itself fails. It never falls back to an
    /// answer from memory: the person is told plainly that the live sources could not be read.</summary>
    public const string FailedReply =
        "I could not read the live sources to answer this status question right now, so I won't guess. Please ask again in a moment.";

    private readonly IStatusAnswerSourceGatherer _gatherer;
    private readonly IStatusAnswerStaleFixer _staleFixer;
    private readonly IEventRepository _events;
    private readonly IStatusAnswerComposer? _composer;
    private readonly ILogger<StatusAnswerService> _logger;

    public StatusAnswerService(
        IStatusAnswerSourceGatherer gatherer,
        IStatusAnswerStaleFixer staleFixer,
        IEventRepository events,
        ILogger<StatusAnswerService> logger,
        IStatusAnswerComposer? composer = null)
    {
        _gatherer = gatherer ?? throw new ArgumentNullException(nameof(gatherer));
        _staleFixer = staleFixer ?? throw new ArgumentNullException(nameof(staleFixer));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _composer = composer;
    }

    public async Task<StatusAnswerResult> AnswerAsync(
        StatusAnswerRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var runId = UuidV7.NewGuid();

        // Step 1: classify (orchestrator)
        var classification = StatusAnswerFlowSelector.Classify(
            request.Question,
            request.Repository,
            request.IssueId,
            request.WorkflowInstanceId);

        await EmitEventBestEffortAsync(request, runId, StatusAnswerEvents.Started, new Dictionary<string, object?>
        {
            ["runId"] = runId.ToString("D"),
            ["intent"] = classification.Intent.ToString(),
            ["targetSources"] = classification.TargetSources.Select(s => s.ToString()).ToArray(),
            ["repository"] = classification.Repository,
            ["issueId"] = classification.IssueId,
            ["pullRequestNumber"] = classification.PullRequestNumber,
            ["workflowInstanceId"] = classification.WorkflowInstanceId,
        }).ConfigureAwait(false);

        var accumulatedSources = new List<StatusSourceRecord>();
        var checkedKinds = new HashSet<StatusSourceKind>();
        IReadOnlyCollection<StatusSourceKind>? additionalSources = null;

        ReconcileResult reconciliation = new(
            Array.Empty<ReconciledFact>(),
            Array.Empty<StaleArtifact>(),
            Array.Empty<string>(),
            Array.Empty<StatusSourceKind>());
        StatusAnswerDraft draft = new(runId, Array.Empty<StatusClaim>(), string.Empty);
        ClaimCheckResult claimCheck = new(false, Array.Empty<StatusClaimViolation>(), Array.Empty<StatusSourceKind>());

        var attempts = 0;
        for (var attempt = 1; attempt <= MaxGatherAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            attempts = attempt;

            // Step 2: gather (researcher, read-only, level 0)
            var (gathered, checkedThisAttempt) = await _gatherer.GatherAsync(
                runId, request, classification, additionalSources, attempt, ct).ConfigureAwait(false);

            MergeSources(accumulatedSources, gathered);
            foreach (var k in checkedThisAttempt)
                checkedKinds.Add(k);

            await EmitEventBestEffortAsync(request, runId, StatusAnswerEvents.Gathered, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["attempt"] = attempt,
                ["sourcesReadCount"] = accumulatedSources.Count,
                ["checkedSources"] = checkedKinds.Select(k => k.ToString()).ToArray(),
            }).ConfigureAwait(false);

            // Step 3: reconcile (researcher)
            reconciliation = StatusAnswerReconciler.Reconcile(accumulatedSources, checkedKinds.ToList());

            // Step 4: answer (orchestrator)
            draft = _composer is not null
                ? await _composer.ComposeAsync(runId, classification, reconciliation, attempt, ct).ConfigureAwait(false)
                : StatusAnswerFormatter.BuildDraft(runId, classification, reconciliation);

            // Computed Done Check (deterministic, NOT model-judged)
            claimCheck = StatusAnswerClaimChecker.Verify(draft, accumulatedSources, reconciliation);
            if (claimCheck.Passed)
            {
                await EmitEventBestEffortAsync(request, runId, StatusAnswerEvents.ClaimCheckPassed, new Dictionary<string, object?>
                {
                    ["runId"] = runId.ToString("D"),
                    ["attempt"] = attempt,
                    ["claimCount"] = draft.Claims.Count,
                }).ConfigureAwait(false);
                break;
            }

            await EmitEventBestEffortAsync(request, runId, StatusAnswerEvents.ClaimCheckFailed, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["attempt"] = attempt,
                ["violationCount"] = claimCheck.Violations.Count,
                ["violations"] = claimCheck.Violations.Select(v => v.Reason).ToArray(),
                ["suggestedMissingSources"] = claimCheck.SuggestedMissingSources.Select(s => s.ToString()).ToArray(),
            }).ConfigureAwait(false);

            additionalSources = claimCheck.SuggestedMissingSources;
        }

        // Fail-closed guarantee: if an external composer still emitted unsourced claims after
        // MaxGatherAttempts, replace with deterministically verified output so an unsourced
        // claim NEVER escapes to the user.
        if (!claimCheck.Passed)
        {
            draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciliation);
            claimCheck = StatusAnswerClaimChecker.Verify(draft, accumulatedSources, reconciliation);
        }

        // Step 5: fix-stale (orchestrator bookkeeping)
        var staleFixes = await _staleFixer.FixStaleAsync(
            runId, request, reconciliation.StaleArtifacts, ct).ConfigureAwait(false);

        if (staleFixes.Count > 0)
        {
            draft = draft with
            {
                RenderedReply = StatusAnswerFormatter.RenderReply(
                    draft.Claims, reconciliation.StaleArtifacts, staleFixes),
            };
        }

        await EmitEventBestEffortAsync(request, runId, StatusAnswerEvents.Completed, new Dictionary<string, object?>
        {
            ["runId"] = runId.ToString("D"),
            ["gatherAttempts"] = attempts,
            ["sourcesReadCount"] = accumulatedSources.Count,
            ["factCount"] = reconciliation.Facts.Count,
            ["staleCount"] = reconciliation.StaleArtifacts.Count,
            ["staleFixedCount"] = staleFixes.Count,
            ["claimCheckPassed"] = claimCheck.Passed,
        }).ConfigureAwait(false);

        return new StatusAnswerResult(
            RunId: runId,
            Classification: classification,
            GatherAttempts: attempts,
            GatheredSources: accumulatedSources,
            Reconciliation: reconciliation,
            Answer: draft,
            ClaimCheck: claimCheck,
            StaleFixes: staleFixes);
    }

    private static void MergeSources(List<StatusSourceRecord> target, IReadOnlyList<StatusSourceRecord> incoming)
    {
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < target.Count; i++)
            byId[target[i].SourceId] = i;

        foreach (var src in incoming)
        {
            if (byId.TryGetValue(src.SourceId, out var idx))
                target[idx] = src;
            else
            {
                byId[src.SourceId] = target.Count;
                target.Add(src);
            }
        }
    }

    private async Task EmitEventBestEffortAsync(
        StatusAnswerRequest request,
        Guid runId,
        string eventType,
        Dictionary<string, object?> data)
    {
        try
        {
            var tags = new Dictionary<string, object?>
            {
                ["tenantId"] = request.TenantId.ToString("D"),
                ["correlationId"] = request.ConversationId.ToString("D"),
                ["runId"] = runId.ToString("D"),
                ["userId"] = request.ActingUserId.ToString("D"),
            };

            await _events.AppendAsync(new DomainEvent
            {
                Id = UuidV7.NewGuid(),
                Type = eventType,
                TenantId = request.TenantId,
                Tags = JsonSerializer.Serialize(tags),
                Metadata = """{"workflowVersion":"1.0.0","eventSource":"status-answer"}""",
                Data = JsonSerializer.Serialize(data),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "status-answer: best-effort emission of {EventType} failed for run {RunId}", eventType, runId);
        }
    }
}
