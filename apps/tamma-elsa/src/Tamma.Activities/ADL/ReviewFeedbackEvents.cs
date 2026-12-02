namespace Tamma.Activities.ADL;

/// <summary>
/// <c>REVIEW_FEEDBACK.*</c> DCB event types for the <c>pr-review-feedback</c> workflow and the
/// review webhook that starts it. Rounds per PR are counted from
/// <see cref="RoundCompleted"/> events, so the cap survives restarts.
/// </summary>
public static class ReviewFeedbackEvents
{
    public const string RunStarted = "REVIEW_FEEDBACK.RUN.STARTED";
    public const string RunSkipped = "REVIEW_FEEDBACK.RUN.SKIPPED";
    public const string RunEscalated = "REVIEW_FEEDBACK.RUN.ESCALATED";
    public const string CollectFailed = "REVIEW_FEEDBACK.COLLECT.FAILED";
    public const string ClassifiedSuccess = "REVIEW_FEEDBACK.CLASSIFIED.SUCCESS";
    public const string FixedSuccess = "REVIEW_FEEDBACK.FIXED.SUCCESS";
    public const string FixedFailed = "REVIEW_FEEDBACK.FIXED.FAILED";
    public const string RepliedSuccess = "REVIEW_FEEDBACK.REPLIED.SUCCESS";
    public const string RepliedFailed = "REVIEW_FEEDBACK.REPLIED.FAILED";
    public const string RoundCompleted = "REVIEW_FEEDBACK.ROUND.COMPLETED";

    /// <summary>Rounds per PR before a person takes over.</summary>
    public const int MaxRounds = 3;

    /// <summary>The label set while a run is working on the PR.</summary>
    public const string FixingLabel = "tamma:fixing-review";

    /// <summary>The label set when a person is needed.</summary>
    public const string NeedsHumanLabel = "tamma:needs-human";

    /// <summary>One run per PR: the workflow instance correlation id.</summary>
    public static string CorrelationId(string? tenantId, string repository, int prNumber)
        => $"review-feedback-{(string.IsNullOrWhiteSpace(tenantId) ? "none" : tenantId)}-{repository}-{prNumber}";

    public static bool IsFailureEvent(string type)
        => type is CollectFailed or FixedFailed or RunEscalated or RepliedFailed;
}
