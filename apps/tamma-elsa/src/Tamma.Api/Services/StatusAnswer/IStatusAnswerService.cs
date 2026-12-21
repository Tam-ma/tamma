using Tamma.Core.StatusAnswer;

namespace Tamma.Api.Services.StatusAnswer;

/// <summary>Request to run the 5-step <c>status-answer</c> job over SaaS chat or API.</summary>
public sealed record StatusAnswerRequest(
    Guid TenantId,
    Guid ActingUserId,
    Guid ConversationId,
    string Question,
    string? Repository = null,
    string? IssueId = null,
    string? WorkflowInstanceId = null);

/// <summary>
/// Story D15-26 Part A — executes the 5-step <c>status-answer</c> job:
/// <c>classify</c> → <c>gather</c> → <c>reconcile</c> → <c>answer</c>
/// → deterministic computed claim check (loops back to <c>gather</c> on unsourced claims)
/// → <c>fix-stale</c>.
/// </summary>
public interface IStatusAnswerService
{
    /// <summary>Runs the job and returns the answer. Writes no audit event: the reply is not held
    /// for event writes. Call <see cref="RecordAsync"/> after the reply is sent.</summary>
    Task<StatusAnswerResult> AnswerAsync(
        StatusAnswerRequest request,
        CancellationToken ct = default);

    /// <summary>Saves the run's audit events (<see cref="StatusAnswerResult.Log"/>) in parallel.
    /// Best effort: a failed write is logged, never thrown.</summary>
    Task RecordAsync(
        StatusAnswerRequest request,
        StatusAnswerResult result,
        CancellationToken ct = default);
}

/// <summary>
/// Step 2 (<c>gather</c>, <c>researcher</c>, read-only level 0): reads live sources
/// for a specific <c>status-answer</c> run.
/// </summary>
public interface IStatusAnswerSourceGatherer
{
    Task<(IReadOnlyList<StatusSourceRecord> Sources, IReadOnlyList<StatusSourceKind> CheckedKinds)> GatherAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        IReadOnlyCollection<StatusSourceKind>? additionalSources,
        int attempt,
        CancellationToken ct = default);

    /// <summary>
    /// Reads one source again for the page a status answer links to (<see cref="StatusSourcePage"/>),
    /// with the per-person checks of <see cref="GatherAsync"/>. Null when it does not exist or the
    /// person may not see it; the two are never told apart.
    /// </summary>
    Task<StatusSourceDetails?> ReadSourceAsync(
        Guid tenantId, Guid actingUserId, string kind, string id, CancellationToken ct = default)
        => Task.FromResult<StatusSourceDetails?>(null);
}

/// <summary>A source as its page shows it: the record, its text, what happened, and links to the real thing.</summary>
public sealed record StatusSourceDetails(
    StatusSourceRecord Record,
    IReadOnlyList<StatusSourceSection> Sections,
    IReadOnlyList<StatusSourceStep> Steps,
    IReadOnlyList<StatusSourceLink> Links);

public sealed record StatusSourceStep(DateTimeOffset At, string Text);

public sealed record StatusSourceLink(string Label, string Url);

/// <summary>The kinds of source that have a page at <c>/sources/{kind}/{id}</c> in the customer dashboard.</summary>
public static class StatusSourcePage
{
    public const string Event = "event";
    public const string Document = "document";
    public const string Run = "run";
    public const string WorkItem = "work-item";
}

/// <summary>
/// Optional Lawh / external decision board reader seam so hosted Lawh decisions and
/// decider comments join Tamma's own decision/approval events during <c>gather</c>.
/// </summary>
public interface IDecisionBoardReader
{
    Task<IReadOnlyList<StatusSourceRecord>> ReadLiveDecisionsAsync(
        Guid runId,
        Guid tenantId,
        Guid actingUserId,
        StatusClassification classification,
        CancellationToken ct = default);
}

/// <summary>
/// Step 4 (<c>answer</c>, <c>orchestrator</c>) composition seam. Defaults to deterministic
/// <see cref="StatusAnswerFormatter.BuildDraft"/>; may be overridden in tests or with an
/// orchestrator composer whose output is still strictly verified by <see cref="StatusAnswerClaimChecker"/>.
/// </summary>
public interface IStatusAnswerComposer
{
    Task<StatusAnswerDraft> ComposeAsync(
        Guid runId,
        StatusClassification classification,
        ReconcileResult reconciliation,
        int attempt,
        CancellationToken ct = default);
}

/// <summary>
/// Step 5 (<c>fix-stale</c>, <c>orchestrator</c> bookkeeping): updates or flags each
/// stale PR body or doc label found in <c>reconcile</c>, or opens a follow-up for it.
/// </summary>
public interface IStatusAnswerStaleFixer
{
    Task<IReadOnlyList<StaleFixRecord>> FixStaleAsync(
        Guid runId,
        StatusAnswerRequest request,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        CancellationToken ct = default);
}
