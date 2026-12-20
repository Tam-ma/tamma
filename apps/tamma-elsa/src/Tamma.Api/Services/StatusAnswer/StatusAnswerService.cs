using System.Diagnostics;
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
    public const int MaxGatherAttempts = StatusAnswerPolicy.MaxGatherAttempts;

    /// <summary>The chat reply when the status-answer job itself fails. It never falls back to an
    /// answer from memory: the person is told plainly that the live sources could not be read.</summary>
    public const string FailedReply =
        "I could not read the live sources to answer this status question right now, so I won't guess. Please ask again in a moment.";

    private const string FailedReplyArabic =
        "تعذّرت قراءة المصادر المباشرة للإجابة عن هذا السؤال الآن، ولن أخمّن. أعد السؤال بعد قليل من فضلك.";

    /// <summary><see cref="FailedReply"/> in the question's language.</summary>
    public static string FailedReplyFor(string question) =>
        StatusAnswerFlowSelector.Classify(question).Arabic ? FailedReplyArabic : FailedReply;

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

        // Engine time = the whole run minus the steps' own work (source reads, composing, PR edits).
        // Audit events are only kept in memory here and saved by RecordAsync after the reply is sent,
        // so the engine never waits on a write before the person gets the answer.
        var total = Stopwatch.StartNew();
        var stepWork = new Stopwatch();
        var log = new List<StatusAnswerLogEntry>();
        var runId = UuidV7.NewGuid();

        // Step 1: classify (orchestrator)
        var classification = StatusAnswerFlowSelector.Classify(
            request.Question,
            request.Repository,
            request.IssueId,
            request.WorkflowInstanceId);

        Log(log, StatusAnswerEvents.Started, new Dictionary<string, object?>
        {
            ["runId"] = runId.ToString("D"),
            ["intent"] = classification.Intent.ToString(),
            ["targetSources"] = classification.TargetSources.Select(s => s.ToString()).ToArray(),
            ["repository"] = classification.Repository,
            ["issueId"] = classification.IssueId,
            ["pullRequestNumber"] = classification.PullRequestNumber,
            ["workflowInstanceId"] = classification.WorkflowInstanceId,
        });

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
            stepWork.Start();
            var (gathered, checkedThisAttempt) = await _gatherer.GatherAsync(
                runId, request, classification, additionalSources, attempt, ct).ConfigureAwait(false);
            stepWork.Stop();

            MergeSources(accumulatedSources, gathered);
            foreach (var k in checkedThisAttempt)
                checkedKinds.Add(k);

            Log(log, StatusAnswerEvents.Gathered, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["attempt"] = attempt,
                ["sourcesReadCount"] = accumulatedSources.Count,
                ["checkedSources"] = checkedKinds.Select(k => k.ToString()).ToArray(),
            });

            // Step 3: reconcile (researcher)
            reconciliation = StatusAnswerReconciler.Reconcile(accumulatedSources, checkedKinds.ToList());

            // Step 4: answer (orchestrator)
            if (_composer is not null)
            {
                stepWork.Start();
                draft = await _composer.ComposeAsync(runId, classification, reconciliation, attempt, ct).ConfigureAwait(false);
                stepWork.Stop();
            }
            else
            {
                draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciliation);
            }

            // Computed Done Check (deterministic, NOT model-judged)
            claimCheck = StatusAnswerClaimChecker.Verify(draft, accumulatedSources, reconciliation);
            if (claimCheck.Passed)
            {
                Log(log, StatusAnswerEvents.ClaimCheckPassed, new Dictionary<string, object?>
                {
                    ["runId"] = runId.ToString("D"),
                    ["attempt"] = attempt,
                    ["claimCount"] = draft.Claims.Count,
                });
                break;
            }

            Log(log, StatusAnswerEvents.ClaimCheckFailed, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["attempt"] = attempt,
                ["violationCount"] = claimCheck.Violations.Count,
                ["violations"] = claimCheck.Violations.Select(v => v.Reason).ToArray(),
                ["suggestedMissingSources"] = claimCheck.SuggestedMissingSources.Select(s => s.ToString()).ToArray(),
            });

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
        IReadOnlyList<StaleFixRecord> staleFixes = Array.Empty<StaleFixRecord>();
        if (reconciliation.StaleArtifacts.Count > 0)
        {
            stepWork.Start();
            staleFixes = await _staleFixer.FixStaleAsync(
                runId, request, reconciliation.StaleArtifacts, ct).ConfigureAwait(false);
            stepWork.Stop();
        }

        foreach (var artifact in reconciliation.StaleArtifacts)
        {
            Log(log, StatusAnswerEvents.StaleFlagged, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["artifactSourceId"] = artifact.ArtifactSourceId,
                ["artifactKind"] = artifact.ArtifactKind,
                ["artifactLink"] = artifact.ArtifactLink,
                ["staleClaim"] = artifact.StaleClaim,
                ["authoritativeSourceId"] = artifact.AuthoritativeSourceId,
                ["authoritativeLink"] = artifact.AuthoritativeLink,
                ["authoritativeState"] = artifact.AuthoritativeState,
                ["recommendedAction"] = artifact.RecommendedAction,
            });
        }

        foreach (var fix in staleFixes)
        {
            Log(log, StatusAnswerEvents.StaleFixed, new Dictionary<string, object?>
            {
                ["runId"] = runId.ToString("D"),
                ["artifactSourceId"] = fix.Artifact.ArtifactSourceId,
                ["actionTaken"] = fix.ActionTaken,
                ["detail"] = fix.Detail,
                ["referenceLink"] = fix.ReferenceLink,
            });
        }

        if (staleFixes.Count > 0)
        {
            draft = draft with
            {
                RenderedReply = StatusAnswerFormatter.RenderReply(draft, reconciliation.StaleArtifacts, staleFixes),
            };
        }

        total.Stop();
        var timing = new StatusAnswerTiming(
            EngineMs: Math.Round(Math.Max(0, total.Elapsed.TotalMilliseconds - stepWork.Elapsed.TotalMilliseconds), 3),
            StepWorkMs: Math.Round(stepWork.Elapsed.TotalMilliseconds, 3));

        Log(log, StatusAnswerEvents.Completed, new Dictionary<string, object?>
        {
            ["runId"] = runId.ToString("D"),
            ["gatherAttempts"] = attempts,
            ["sourcesReadCount"] = accumulatedSources.Count,
            ["factCount"] = reconciliation.Facts.Count,
            ["staleCount"] = reconciliation.StaleArtifacts.Count,
            ["staleFixedCount"] = staleFixes.Count,
            ["claimCheckPassed"] = claimCheck.Passed,
            ["engineMs"] = timing.EngineMs,
            ["stepWorkMs"] = timing.StepWorkMs,
        });

        return new StatusAnswerResult(
            RunId: runId,
            Classification: classification,
            GatherAttempts: attempts,
            GatheredSources: accumulatedSources,
            Reconciliation: reconciliation,
            Answer: draft,
            ClaimCheck: claimCheck,
            StaleFixes: staleFixes,
            Timing: timing,
            Log: log);
    }

    public async Task RecordAsync(
        StatusAnswerRequest request,
        StatusAnswerResult result,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Log is not { Count: > 0 } log)
            return;

        var tags = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["tenantId"] = request.TenantId.ToString("D"),
            ["correlationId"] = request.ConversationId.ToString("D"),
            ["runId"] = result.RunId.ToString("D"),
            ["userId"] = request.ActingUserId.ToString("D"),
        });

        // Each append opens its own tenant context, so the writes run in parallel.
        await Task.WhenAll(log.Select(entry => AppendBestEffortAsync(request.TenantId, tags, result.RunId, entry)))
            .ConfigureAwait(false);
    }

    private static void Log(List<StatusAnswerLogEntry> log, string type, Dictionary<string, object?> data)
        => log.Add(new StatusAnswerLogEntry(UuidV7.NewGuid(), type, DateTime.UtcNow, data));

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

    private async Task AppendBestEffortAsync(Guid tenantId, string tags, Guid runId, StatusAnswerLogEntry entry)
    {
        try
        {
            await _events.AppendAsync(new DomainEvent
            {
                Id = entry.Id,
                Type = entry.Type,
                TenantId = tenantId,
                Tags = tags,
                Metadata = """{"workflowVersion":"1.0.0","eventSource":"status-answer"}""",
                Data = JsonSerializer.Serialize(entry.Data),
                CreatedAt = entry.At,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "status-answer: best-effort save of {EventType} failed for run {RunId}", entry.Type, runId);
        }
    }
}
