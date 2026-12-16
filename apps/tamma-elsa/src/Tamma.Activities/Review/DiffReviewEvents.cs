namespace Tamma.Activities.Review;

/// <summary>
/// Story 41-17A — the <c>DIFF_REVIEW.*</c> events of the <c>diff-review</c> binding, emitted alongside
/// the lifecycle's own <c>DOCUMENT.*</c> events by the shared
/// <see cref="Documents.EmitDomainLifecycleEventActivity"/> (status from the suffix: <see cref="Failed"/>
/// is an error row, <see cref="Started"/> a started row, <see cref="Verdict"/> a success row).
///
/// <para>A family of its own: <see cref="CodeReviewEvents"/> owns <c>CODE_REVIEW.*</c> for the
/// incumbent pull-request workflow, and one family must not mean two aggregates on one stream.</para>
/// </summary>
public static class DiffReviewEvents
{
    /// <summary>A fresh review began (a re-entry emits nothing).</summary>
    public const string Started = "DIFF_REVIEW.RUN.STARTED";

    /// <summary>
    /// The review was accepted. Data: <c>decision</c>, <c>issueCount</c>, <c>blockingCount</c>,
    /// <c>prNumber</c>, <c>commitSha</c>. A re-entry after acceptance does not emit it again.
    /// </summary>
    public const string Verdict = "DIFF_REVIEW.RUN.VERDICT";

    /// <summary>
    /// Success terminal for a run that emitted <see cref="Started"/> and then found the review already
    /// accepted by another run, so it reused that review instead of writing one. The event names the
    /// reused document. Emits no <see cref="Verdict"/>: the run that accepted the review emitted it.
    /// </summary>
    public const string Reused = "DIFF_REVIEW.RUN.REUSED";

    /// <summary>Error-status terminal: no review was accepted; the detail names why.</summary>
    public const string Failed = "DIFF_REVIEW.RUN.FAILED";
}
