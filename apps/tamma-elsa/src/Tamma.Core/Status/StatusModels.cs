namespace Tamma.Core.Status;

/// <summary>
/// Live source families the <c>status-answer</c> job's gather step can read in a turn
/// (read-only, level 0). Declaration order is the sort order of
/// <see cref="StatusClassification.SourcesToRead"/>.
/// </summary>
public enum LiveSourceKind
{
    EventStore,
    DecisionBoard,
    WorkflowRuns,
    ThreadHistory,
    PullRequests,
    TrackerIssues,
    Approvals,
}

public static class LiveSourceKindExtensions
{
    /// <summary>The label used in "not found in X, Y" and "could not read X".</summary>
    public static string Label(this LiveSourceKind kind) => kind switch
    {
        LiveSourceKind.EventStore => "event store",
        LiveSourceKind.DecisionBoard => "decision board",
        LiveSourceKind.WorkflowRuns => "workflow run events",
        LiveSourceKind.ThreadHistory => "thread history",
        LiveSourceKind.PullRequests => "PR and CI events",
        LiveSourceKind.TrackerIssues => "tracker issue events",
        LiveSourceKind.Approvals => "approvals",
        _ => kind.ToString(),
    };
}

/// <summary>Precedence tier used by reconcile: live sources ALWAYS outrank docs / PR bodies.</summary>
public enum SourceTier
{
    /// <summary>Static documentation, PR descriptions or cached labels (lowest authority).</summary>
    DocOrPrBody = 0,

    /// <summary>Live runtime source (event store, decision board, workflow runs, approvals).</summary>
    Live = 1,
}

/// <summary>The part of the answer a claim belongs to.</summary>
public enum ClaimBucket
{
    Done,
    Waiting,
    Next,

    /// <summary>A recorded state this job does not classify (shown as is, never guessed into a bucket).</summary>
    Other,
}

/// <summary>One source record read during gather in one run.</summary>
public sealed record GatheredSource
{
    /// <summary>Stable id of this read record (claims in the answer reference it).</summary>
    public required string SourceId { get; init; }

    /// <summary>The job run that performed this read (the computed check verifies the current run).</summary>
    public required string ReadInRunId { get; init; }

    /// <summary>Logical entity key (<c>run:&lt;id&gt;</c>, <c>task:&lt;id&gt;</c>, <c>decision:&lt;id&gt;</c>…).</summary>
    public required string EntityKey { get; init; }

    public required LiveSourceKind Kind { get; init; }
    public required SourceTier Tier { get; init; }

    /// <summary>Monotonic event sequence or revision for newest-wins tie-breaks.</summary>
    public long Seq { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }

    /// <summary>State reported by this source (<c>decided</c>, <c>pending</c>, <c>running</c>…).</summary>
    public required string State { get; init; }

    public required string Title { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? WaitingOn { get; init; }

    /// <summary>Full link to the record (never a bare id).</summary>
    public required string Link { get; init; }
}

/// <summary>Output of step 1 (<c>classify</c>).</summary>
public sealed record StatusClassification
{
    public required string Question { get; init; }
    public required IReadOnlyList<string> SubjectTokens { get; init; }
    public required IReadOnlyList<LiveSourceKind> SourcesToRead { get; init; }

    /// <summary>
    /// The one part of the answer the question asks for, or every part when <c>null</c>.
    /// Waiting is set only for a broad question (no subject tokens); Done and Next are set with
    /// or without subject tokens.
    /// </summary>
    public ClaimBucket? Focus { get; init; }

    /// <summary>A broad "why did the run fail?": only failed work is shown, not every wait.</summary>
    public bool FailedOnly { get; init; }
}

/// <summary>One state claim in the answer, backed by a <see cref="SourceId"/> read in gather.</summary>
public sealed record StatusClaim
{
    public required ClaimBucket Bucket { get; init; }
    public required string EntityKey { get; init; }
    public required string Statement { get; init; }
    public string? WaitingOn { get; init; }
    public required string SourceId { get; init; }
    public required string SourceLink { get; init; }

    /// <summary>The recorded state behind the claim (<c>failed</c>, <c>waiting</c>…).</summary>
    public string State { get; init; } = string.Empty;
}

/// <summary>A stale doc / PR body / label found when a live source disagrees with it.</summary>
public sealed record StaleSourceFinding(
    string EntityKey,
    string StaleSourceId,
    string StaleLink,
    string StaleClaim,
    string LiveSourceId,
    string LiveLink,
    string LiveState,
    string SuggestedAction);

/// <summary>Reconciled truth produced by step 3 (<c>reconcile</c>).</summary>
public sealed record ReconciledStatus
{
    public required IReadOnlyList<StatusClaim> Claims { get; init; }
    public required IReadOnlyList<StaleSourceFinding> StaleItems { get; init; }
    public required IReadOnlyList<string> SourcesChecked { get; init; }

    /// <summary>Sources the question needed that could not be read this turn.</summary>
    public IReadOnlyList<string> SourcesUnread { get; init; } = Array.Empty<string>();

    /// <summary>Plain notes for the reader: truncated reads, sources read only from recorded events.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    public ClaimBucket? Focus { get; init; }
    public bool FailedOnly { get; init; }
}

/// <summary>Deterministic result of the computed done check (never model-judged).</summary>
public sealed record ComputedClaimCheck(bool Ok, IReadOnlyList<string> UnsourcedClaimIds);
