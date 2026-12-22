namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — the live source families read during <c>status-answer</c>'s
/// read-only <c>gather</c> step (<c>researcher</c>, level 0), plus non-authoritative
/// secondary artifacts (<see cref="DocOrPrBody"/>) that <c>reconcile</c> compares
/// against live truth to detect stale docs, PR bodies, or labels.
/// </summary>
public enum StatusSourceKind
{
    /// <summary>DCB event store (run, issue, workflow, chat, decision, and project events).</summary>
    EventStore,

    /// <summary>Decision board (Lawh / Tamma decisions, answered decisions, and decider comments).</summary>
    DecisionBoard,

    /// <summary>Workflow and run status (Elsa / Brain cell instances, bookmarks, waits, local runs).</summary>
    WorkflowRun,

    /// <summary>Thread and sub-thread history, including messages sent between threads.</summary>
    ThreadHistory,

    /// <summary>Pull requests, reviews, and CI checks (live forge status).</summary>
    PullRequest,

    /// <summary>Tracker issues / work items (live tracker status).</summary>
    TrackerIssue,

    /// <summary>Approvals and their history (pending tasks and completed approvals).</summary>
    ApprovalHistory,

    /// <summary>
    /// Secondary, non-authoritative text such as PR body descriptions, static docs, or
    /// stale labels. Live sources ALWAYS win over <see cref="DocOrPrBody"/> during reconciliation.
    /// </summary>
    DocOrPrBody,
}

public static class StatusSourceKindExtensions
{
    public static string ToDisplayName(this StatusSourceKind kind) => kind switch
    {
        StatusSourceKind.EventStore => "event store",
        StatusSourceKind.DecisionBoard => "decision board",
        StatusSourceKind.WorkflowRun => "workflow/run status",
        StatusSourceKind.ThreadHistory => "thread history",
        StatusSourceKind.PullRequest => "PRs/reviews/CI",
        StatusSourceKind.TrackerIssue => "tracker issues",
        StatusSourceKind.ApprovalHistory => "approvals",
        StatusSourceKind.DocOrPrBody => "docs/PR body",
        _ => kind.ToString(),
    };

    public static string ToArabicName(this StatusSourceKind kind) => kind switch
    {
        StatusSourceKind.EventStore => "سجل الأحداث",
        StatusSourceKind.DecisionBoard => "لوحة القرارات",
        StatusSourceKind.WorkflowRun => "حالة التشغيل",
        StatusSourceKind.ThreadHistory => "سجل المحادثات",
        StatusSourceKind.PullRequest => "طلبات الدمج والمراجعات",
        StatusSourceKind.TrackerIssue => "المهام في المتتبع",
        StatusSourceKind.ApprovalHistory => "الموافقات",
        StatusSourceKind.DocOrPrBody => "المستندات",
        _ => kind.ToString(),
    };

    public static bool IsAuthoritativeLiveSource(this StatusSourceKind kind) =>
        kind != StatusSourceKind.DocOrPrBody;
}

/// <summary>Primary intent detected during Step 1 (<c>classify</c>).</summary>
public enum StatusQuestionIntent
{
    CompletionCheck,
    WaitingOnPerson,
    DecisionCheck,
    RunStopReason,
    GeneralStatus,
}

/// <summary>
/// Step 1 (<c>classify</c>, <c>orchestrator</c>) output: what the status-shaped question is about
/// and which live sources bear on it.
/// </summary>
/// <param name="SubjectTokens">Other words naming the subject ("split-team"). Empty for a broad question.</param>
/// <param name="Focus">The one section asked for ("waiting", "done", "next"), or null for all.</param>
/// <param name="FailedOnly">A broad question about what failed.</param>
/// <param name="Arabic">The question is in Arabic, so the reply is too.</param>
public sealed record StatusClassification(
    string Question,
    StatusQuestionIntent Intent,
    IReadOnlyList<StatusSourceKind> TargetSources,
    IReadOnlyList<string> SubjectHints,
    string? Repository = null,
    string? IssueId = null,
    int? PullRequestNumber = null,
    string? WorkflowInstanceId = null,
    IReadOnlyList<string>? SubjectTokens = null,
    string? Focus = null,
    bool FailedOnly = false,
    bool Arabic = false);

/// <summary>
/// One source snapshot actually read during Step 2 (<c>gather</c>, <c>researcher</c>, read-only level 0)
/// in a specific <c>status-answer</c> run. <c>ObservedAt</c> is how fresh the state is (a live read is
/// now); <c>ChangedAt</c> is when the thing itself last changed, null when that is not known.
/// </summary>
public sealed record StatusSourceRecord(
    string SourceId,
    StatusSourceKind Kind,
    string Title,
    string Link,
    string SubjectKey,
    string State,
    string Summary,
    DateTimeOffset ObservedAt,
    Guid ReadInRunId,
    long? SequenceNumber = null,
    string? WaitingOn = null,
    string? NextStep = null,
    string? Repository = null,
    int? PullRequestNumber = null,
    string? IssueId = null,
    string? ArtifactKind = null,
    DateTimeOffset? ChangedAt = null)
{
    public bool IsAuthoritativeLiveSource => Kind.IsAuthoritativeLiveSource();
}

/// <summary>
/// A stale doc, PR body, or label found during Step 3 (<c>reconcile</c>) when a live source
/// contradicted it. Handed to Step 5 (<c>fix-stale</c>) for bookkeeping.
/// </summary>
public sealed record StaleArtifact(
    string ArtifactSourceId,
    string ArtifactKind,
    string ArtifactTitle,
    string ArtifactLink,
    string StaleClaim,
    string AuthoritativeSourceId,
    string AuthoritativeLink,
    string AuthoritativeState,
    string RecommendedAction,
    string? Repository = null,
    int? PullRequestNumber = null,
    string? IssueId = null);

/// <summary>Winning reconciled fact for a single subject after Step 3 (<c>reconcile</c>).</summary>
public sealed record ReconciledFact(
    string SubjectKey,
    StatusSourceRecord WinningSource,
    IReadOnlyList<StatusSourceRecord> SupersededSources,
    string Section,
    string? WaitingOn = null,
    string? NextAction = null);

/// <summary>Step 3 (<c>reconcile</c>, <c>researcher</c>) output.</summary>
public sealed record ReconcileResult(
    IReadOnlyList<ReconciledFact> Facts,
    IReadOnlyList<StaleArtifact> StaleArtifacts,
    IReadOnlyList<string> ReadSourceIds,
    IReadOnlyList<StatusSourceKind> CheckedSourceKinds);

/// <summary>One state claim emitted in Step 4 (<c>answer</c>, <c>orchestrator</c>).</summary>
public sealed record StatusClaim(
    string Section,
    string Statement,
    string? SourceId,
    string? SourceLink,
    string? WaitingOn = null,
    bool IsUnknownNotFound = false,
    IReadOnlyList<StatusSourceKind>? CheckedWhenUnknown = null);

/// <summary>Step 4 (<c>answer</c>, <c>orchestrator</c>) draft before/after computed claim verification.</summary>
/// <param name="Notes">Lines after the sections: what was not read, what was left out.</param>
public sealed record StatusAnswerDraft(
    Guid RunId,
    IReadOnlyList<StatusClaim> Claims,
    string RenderedReply,
    IReadOnlyList<string>? Notes = null,
    bool Arabic = false);

/// <summary>One violation reported by the deterministic computed claim-source check.</summary>
public sealed record StatusClaimViolation(
    int ClaimIndex,
    string Statement,
    string Reason,
    StatusSourceKind? SuggestedSource = null);

/// <summary>
/// Output of the deterministic computed done check (NOT model-judged).
/// When <see cref="Passed"/> is <c>false</c>, the workflow MUST loop back to <c>gather</c>.
/// </summary>
public sealed record ClaimCheckResult(
    bool Passed,
    IReadOnlyList<StatusClaimViolation> Violations,
    IReadOnlyList<StatusSourceKind> SuggestedMissingSources);

/// <summary>Step 5 (<c>fix-stale</c>, <c>orchestrator</c> bookkeeping) record for one stale artifact.</summary>
public sealed record StaleFixRecord(
    StaleArtifact Artifact,
    string ActionTaken,
    string Detail,
    string? ReferenceLink = null);

/// <summary>Complete output of one <c>status-answer</c> run.</summary>
public sealed record StatusAnswerResult(
    Guid RunId,
    StatusClassification Classification,
    int GatherAttempts,
    IReadOnlyList<StatusSourceRecord> GatheredSources,
    ReconcileResult Reconciliation,
    StatusAnswerDraft Answer,
    ClaimCheckResult ClaimCheck,
    IReadOnlyList<StaleFixRecord> StaleFixes,
    StatusAnswerTiming? Timing = null,
    IReadOnlyList<StatusAnswerLogEntry>? Log = null);

/// <summary>
/// Where one run's time went. <see cref="StepWorkMs"/> is the work of the steps (reading live sources,
/// composing, editing stale PR bodies). <see cref="EngineMs"/> is everything else the flow spent
/// before the reply was ready; the target is 0 ms. Audit events are not on this path: they are kept
/// in <see cref="StatusAnswerResult.Log"/> and saved after the reply is sent.
/// </summary>
public sealed record StatusAnswerTiming(double EngineMs, double StepWorkMs);

/// <summary>One audit event of a run, kept in memory until the reply is sent, then saved.
/// <paramref name="Id"/> is a UUID v7 taken when the step happened, so saving in parallel keeps the order.</summary>
public sealed record StatusAnswerLogEntry(
    Guid Id,
    string Type,
    DateTime At,
    IReadOnlyDictionary<string, object?> Data);
