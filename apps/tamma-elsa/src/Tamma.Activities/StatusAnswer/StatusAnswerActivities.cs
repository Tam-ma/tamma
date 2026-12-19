using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Core.StatusAnswer;

namespace Tamma.Activities.StatusAnswer;

/// <summary>
/// Story D15-26 Step 1 (<c>classify</c>, <c>orchestrator</c>) — determines what the
/// status-shaped question is about and which live sources bear on it.
/// </summary>
[Activity("Tamma.StatusAnswer", "Classify Status Question", "Determine what a status question is about and which live sources bear on it", Kind = ActivityKind.Task)]
public sealed class ClassifyStatusQuestionActivity : CodeActivity
{
    [Input(Description = "The user's status-shaped question")]
    public Input<string> Question { get; set; } = new(string.Empty);

    [Input(Description = "Optional repository scope (owner/repo)")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Optional issue id / tracker key")]
    public Input<string?> IssueId { get; set; } = new((string?)null);

    [Input(Description = "Optional PR number")]
    public Input<int> PullRequestNumber { get; set; } = new(0);

    [Input(Description = "Optional workflow instance id")]
    public Input<string?> WorkflowInstanceId { get; set; } = new((string?)null);

    [Output(Description = "Serialized StatusClassification JSON")]
    public Output<string> ClassificationJson { get; set; } = default!;

    [JsonConstructor]
    public ClassifyStatusQuestionActivity() { }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var question = Question.GetOrDefault(context) ?? string.Empty;
        var repo = Repository.GetOrDefault(context);
        var issueId = IssueId.GetOrDefault(context);
        var wfId = WorkflowInstanceId.GetOrDefault(context);
        var prNum = PullRequestNumber.GetOrDefault(context);

        var classification = StatusAnswerFlowSelector.Classify(question, repo, issueId, wfId);
        if (prNum > 0 && classification.PullRequestNumber is null)
            classification = classification with { PullRequestNumber = prNum };

        ClassificationJson.Set(context, JsonSerializer.Serialize(classification, StatusAnswerJson.Options));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Story D15-26 Step 2 (<c>gather</c>, <c>researcher</c>, read-only level 0) — reads every
/// relevant live source in THIS run and merges with any earlier retry-loop reads.
/// Never asks the person (<c>agent.ask.person</c> is forbidden).
/// </summary>
[Activity("Tamma.StatusAnswer", "Gather Live Status Sources", "Read live sources in this turn (read-only, level 0)", Kind = ActivityKind.Task)]
public sealed class GatherLiveStatusSourcesActivity : CodeActivity
{
    [Input(Description = "Current status-answer run id (Guid string)")]
    public Input<string> RunId { get; set; } = new(string.Empty);

    [Input(Description = "Verified tenant id")]
    public Input<string> TenantId { get; set; } = new(string.Empty);

    [Input(Description = "Acting user id")]
    public Input<string> ActingUserId { get; set; } = new(string.Empty);

    [Input(Description = "Serialized StatusClassification JSON")]
    public Input<string> ClassificationJson { get; set; } = new("{}");

    [Input(Description = "Previously accumulated sources JSON (for retry loops)")]
    public Input<string> ExistingSourcesJson { get; set; } = new("[]");

    [Input(Description = "Previously checked source kinds JSON")]
    public Input<string> ExistingCheckedKindsJson { get; set; } = new("[]");

    [Input(Description = "Additional suggested missing source kinds from a failed claim check")]
    public Input<string> MissingSourcesJson { get; set; } = new("[]");

    [Input(Description = "1-based gather attempt number")]
    public Input<int> Attempt { get; set; } = new(1);

    [Output(Description = "Accumulated live sources JSON read in this run")]
    public Output<string> GatheredSourcesJson { get; set; } = default!;

    [Output(Description = "Accumulated checked source kinds JSON")]
    public Output<string> CheckedKindsJson { get; set; } = default!;

    [Output(Description = "Updated attempt counter")]
    public Output<int> NextAttempt { get; set; } = default!;

    [JsonConstructor]
    public GatherLiveStatusSourcesActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        StatusAnswerPolicy.EnsureActionAllowed("event_store.read", "gather");

        var runIdRaw = RunId.GetOrDefault(context);
        var runId = Guid.TryParse(runIdRaw, out var parsedRun) && parsedRun != Guid.Empty ? parsedRun : Guid.NewGuid();
        var tenantId = TenantId.GetOrDefault(context) ?? string.Empty;
        var actingUserId = ActingUserId.GetOrDefault(context) ?? string.Empty;
        var attempt = Math.Max(1, Attempt.GetOrDefault(context));

        var classification = Deserialize<StatusClassification>(ClassificationJson.GetOrDefault(context))
            ?? StatusAnswerFlowSelector.Classify(string.Empty);
        var existing = Deserialize<List<StatusSourceRecord>>(ExistingSourcesJson.GetOrDefault(context))
            ?? new List<StatusSourceRecord>();
        var checkedKinds = new HashSet<StatusSourceKind>(
            Deserialize<List<StatusSourceKind>>(ExistingCheckedKindsJson.GetOrDefault(context))
            ?? new List<StatusSourceKind>());
        var missing = Deserialize<List<StatusSourceKind>>(MissingSourcesJson.GetOrDefault(context))
            ?? new List<StatusSourceKind>();

        var port = context.GetService<IStatusAnswerGatherPort>();
        if (port is not null)
        {
            var (incoming, checkedNow) = await port.GatherAsync(
                runId, tenantId, actingUserId, classification, missing, attempt, context.CancellationToken)
                .ConfigureAwait(false);

            var byId = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < existing.Count; i++)
                byId[existing[i].SourceId] = i;

            foreach (var src in incoming)
            {
                if (byId.TryGetValue(src.SourceId, out var idx))
                    existing[idx] = src;
                else
                {
                    byId[src.SourceId] = existing.Count;
                    existing.Add(src);
                }
            }

            foreach (var kind in checkedNow)
                checkedKinds.Add(kind);
        }
        // No gather port: nothing was read, so no source counts as checked. The claim check then
        // refuses any "not found in X" answer instead of naming sources that were never read.

        GatheredSourcesJson.Set(context, JsonSerializer.Serialize(existing, StatusAnswerJson.Options));
        CheckedKindsJson.Set(context, JsonSerializer.Serialize(checkedKinds.ToList(), StatusAnswerJson.Options));
        NextAttempt.Set(context, attempt + 1);
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
    }
}

/// <summary>
/// Story D15-26 Step 3 (<c>reconcile</c>, <c>researcher</c>) — live sources beat docs &amp; PR bodies,
/// newest event wins over older ones, and every stale artifact is listed for <c>fix-stale</c>.
/// </summary>
[Activity("Tamma.StatusAnswer", "Reconcile Status Sources", "Reconcile live sources over docs/PR bodies and flag stale artifacts", Kind = ActivityKind.Task)]
public sealed class ReconcileStatusSourcesActivity : CodeActivity
{
    [Input(Description = "Serialized list of StatusSourceRecord read in gather")]
    public Input<string> GatheredSourcesJson { get; set; } = new("[]");

    [Input(Description = "Serialized list of checked StatusSourceKind values")]
    public Input<string> CheckedKindsJson { get; set; } = new("[]");

    [Output(Description = "Serialized ReconcileResult JSON")]
    public Output<string> ReconcileResultJson { get; set; } = default!;

    [Output(Description = "Serialized list of StaleArtifact JSON")]
    public Output<string> StaleArtifactsJson { get; set; } = default!;

    [JsonConstructor]
    public ReconcileStatusSourcesActivity() { }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var sources = Deserialize<List<StatusSourceRecord>>(GatheredSourcesJson.GetOrDefault(context))
            ?? new List<StatusSourceRecord>();
        var checkedKinds = Deserialize<List<StatusSourceKind>>(CheckedKindsJson.GetOrDefault(context))
            ?? new List<StatusSourceKind>();

        var result = StatusAnswerReconciler.Reconcile(sources, checkedKinds);
        ReconcileResultJson.Set(context, JsonSerializer.Serialize(result, StatusAnswerJson.Options));
        StaleArtifactsJson.Set(context, JsonSerializer.Serialize(result.StaleArtifacts, StatusAnswerJson.Options));
        return ValueTask.CompletedTask;
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
    }
}

/// <summary>
/// Story D15-26 Step 4 (<c>answer</c>, <c>orchestrator</c>) — composes the structured
/// main-chat reply (Done / Waiting + on whom / What comes next + source links; unknown = "not found in X, Y").
/// Never invokes <c>agent.ask.person</c>.
/// </summary>
[Activity("Tamma.StatusAnswer", "Compose Status Answer", "Compose done/waiting/next answer with full source links", Kind = ActivityKind.Task)]
public sealed class ComposeStatusAnswerActivity : CodeActivity
{
    [Input(Description = "Current status-answer run id")]
    public Input<string> RunId { get; set; } = new(string.Empty);

    [Input(Description = "Serialized StatusClassification JSON")]
    public Input<string> ClassificationJson { get; set; } = new("{}");

    [Input(Description = "Serialized ReconcileResult JSON")]
    public Input<string> ReconcileResultJson { get; set; } = new("{}");

    [Input(Description = "1-based attempt number")]
    public Input<int> Attempt { get; set; } = new(1);

    [Input(Description = "When true, bypass optional composer and emit deterministic verified output")]
    public Input<bool> ForceDeterministic { get; set; } = new(false);

    [Output(Description = "Serialized StatusAnswerDraft JSON")]
    public Output<string> AnswerDraftJson { get; set; } = default!;

    [Output(Description = "Rendered main-chat status reply")]
    public Output<string> RenderedReply { get; set; } = default!;

    [JsonConstructor]
    public ComposeStatusAnswerActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var runIdRaw = RunId.GetOrDefault(context);
        var runId = Guid.TryParse(runIdRaw, out var parsedRun) && parsedRun != Guid.Empty ? parsedRun : Guid.NewGuid();
        var classification = Deserialize<StatusClassification>(ClassificationJson.GetOrDefault(context))
            ?? StatusAnswerFlowSelector.Classify(string.Empty);
        var reconcile = Deserialize<ReconcileResult>(ReconcileResultJson.GetOrDefault(context))
            ?? new ReconcileResult(
                Array.Empty<ReconciledFact>(),
                Array.Empty<StaleArtifact>(),
                Array.Empty<string>(),
                classification.TargetSources);
        var forceDeterministic = ForceDeterministic.GetOrDefault(context);
        var attempt = Math.Max(1, Attempt.GetOrDefault(context));

        var port = forceDeterministic ? null : context.GetService<IStatusAnswerComposePort>();
        var draft = port is not null
            ? await port.ComposeAsync(runId, classification, reconcile, attempt, context.CancellationToken).ConfigureAwait(false)
            : StatusAnswerFormatter.BuildDraft(runId, classification, reconcile);

        AnswerDraftJson.Set(context, JsonSerializer.Serialize(draft, StatusAnswerJson.Options));
        RenderedReply.Set(context, draft.RenderedReply);
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
    }
}

/// <summary>
/// Story D15-26 Computed Done Check (deterministic, NOT model-judged) — verifies every state claim
/// in <see cref="AnswerDraftJson"/> is backed by a source actually read in <c>gather</c> during this run.
/// When <see cref="ClaimsPassed"/> is <c>false</c>, <c>StatusAnswerWorkflow</c> loops back to <c>gather</c>.
/// </summary>
[Activity("Tamma.StatusAnswer", "Verify Status Answer Claims", "Deterministic computed check that every claim cites a source read in gather during this run", Kind = ActivityKind.Task)]
public sealed class VerifyStatusAnswerClaimsActivity : CodeActivity
{
    [Input(Description = "Serialized StatusAnswerDraft JSON")]
    public Input<string> AnswerDraftJson { get; set; } = new("{}");

    [Input(Description = "Serialized list of StatusSourceRecord read in gather")]
    public Input<string> GatheredSourcesJson { get; set; } = new("[]");

    [Input(Description = "Serialized ReconcileResult JSON")]
    public Input<string> ReconcileResultJson { get; set; } = new("{}");

    [Output(Description = "True iff every state claim is backed by a source read in this run")]
    public Output<bool> ClaimsPassed { get; set; } = default!;

    [Output(Description = "Serialized ClaimCheckResult JSON")]
    public Output<string> ClaimCheckJson { get; set; } = default!;

    [Output(Description = "Serialized list of suggested missing StatusSourceKind values for retry gather")]
    public Output<string> SuggestedMissingSourcesJson { get; set; } = default!;

    [JsonConstructor]
    public VerifyStatusAnswerClaimsActivity() { }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var draft = Deserialize<StatusAnswerDraft>(AnswerDraftJson.GetOrDefault(context))
            ?? new StatusAnswerDraft(Guid.Empty, Array.Empty<StatusClaim>(), string.Empty);
        var sources = Deserialize<List<StatusSourceRecord>>(GatheredSourcesJson.GetOrDefault(context))
            ?? new List<StatusSourceRecord>();
        var reconcile = Deserialize<ReconcileResult>(ReconcileResultJson.GetOrDefault(context))
            ?? new ReconcileResult(
                Array.Empty<ReconciledFact>(),
                Array.Empty<StaleArtifact>(),
                Array.Empty<string>(),
                Array.Empty<StatusSourceKind>());

        var check = StatusAnswerClaimChecker.Verify(draft, sources, reconcile);
        ClaimsPassed.Set(context, check.Passed);
        ClaimCheckJson.Set(context, JsonSerializer.Serialize(check, StatusAnswerJson.Options));
        SuggestedMissingSourcesJson.Set(context, JsonSerializer.Serialize(check.SuggestedMissingSources, StatusAnswerJson.Options));
        return ValueTask.CompletedTask;
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
    }
}

/// <summary>
/// Story D15-26 Step 5 (<c>fix-stale</c>, <c>orchestrator</c> bookkeeping) — updates or flags
/// each stale PR body or doc label discovered in <c>reconcile</c>, or records a follow-up for it.
/// </summary>
[Activity("Tamma.StatusAnswer", "Fix Stale Status Artifacts", "Update or flag stale PR bodies and doc labels discovered during reconcile", Kind = ActivityKind.Task)]
public sealed class FixStaleStatusArtifactsActivity : CodeActivity
{
    [Input(Description = "Current status-answer run id")]
    public Input<string> RunId { get; set; } = new(string.Empty);

    [Input(Description = "Verified tenant id")]
    public Input<string> TenantId { get; set; } = new(string.Empty);

    [Input(Description = "Acting user id")]
    public Input<string> ActingUserId { get; set; } = new(string.Empty);

    [Input(Description = "Originating chat conversation id")]
    public Input<string> ConversationId { get; set; } = new(string.Empty);

    [Input(Description = "Serialized list of StaleArtifact JSON")]
    public Input<string> StaleArtifactsJson { get; set; } = new("[]");

    [Input(Description = "Step 1 classification (JSON); the API re-reads sources for it before any fix.")]
    public Input<string> ClassificationJson { get; set; } = new("{}");

    [Input(Description = "Serialized StatusAnswerDraft JSON")]
    public Input<string> AnswerDraftJson { get; set; } = new("{}");

    [Output(Description = "Serialized list of StaleFixRecord JSON")]
    public Output<string> StaleFixesJson { get; set; } = default!;

    [Output(Description = "Final rendered reply annotated with fix-stale bookkeeping notes")]
    public Output<string> FinalReply { get; set; } = default!;

    [JsonConstructor]
    public FixStaleStatusArtifactsActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var runIdRaw = RunId.GetOrDefault(context);
        var runId = Guid.TryParse(runIdRaw, out var parsedRun) && parsedRun != Guid.Empty ? parsedRun : Guid.NewGuid();
        var tenantId = TenantId.GetOrDefault(context) ?? string.Empty;
        var actingUserId = ActingUserId.GetOrDefault(context) ?? string.Empty;
        var conversationId = ConversationId.GetOrDefault(context) ?? string.Empty;

        var stale = Deserialize<List<StaleArtifact>>(StaleArtifactsJson.GetOrDefault(context))
            ?? new List<StaleArtifact>();
        var draft = Deserialize<StatusAnswerDraft>(AnswerDraftJson.GetOrDefault(context));

        IReadOnlyList<StaleFixRecord> fixes;
        var port = context.GetService<IStatusAnswerStaleFixPort>();
        if (port is not null && stale.Count > 0)
        {
            var classification = Deserialize<StatusClassification>(ClassificationJson.GetOrDefault(context))
                ?? StatusAnswerFlowSelector.Classify(string.Empty);
            fixes = await port.FixStaleAsync(runId, tenantId, actingUserId, conversationId, classification, stale, context.CancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            fixes = stale.Select(a => new StaleFixRecord(
                Artifact: a,
                ActionTaken: "flagged_followup",
                Detail: $"Flagged stale {a.ArtifactKind} ({a.ArtifactTitle}); live source reports '{a.AuthoritativeState}'.",
                ReferenceLink: a.ArtifactLink)).ToList();
        }

        StaleFixesJson.Set(context, JsonSerializer.Serialize(fixes, StatusAnswerJson.Options));
        if (draft is not null && fixes.Count > 0)
        {
            FinalReply.Set(context, StatusAnswerFormatter.RenderReply(draft.Claims, stale, fixes));
        }
        else
        {
            FinalReply.Set(context, draft?.RenderedReply ?? string.Empty);
        }
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
    }
}
