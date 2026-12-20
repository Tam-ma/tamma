namespace Tamma.Api.Services.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — canonical DCB event-type constants emitted by the SaaS
/// <c>status-answer</c> job. Every constant conforms strictly to the 3–4 segment
/// <c>AGGREGATE[.SUB].ACTION.STATUS</c> ratchet (<c>EventTypeNamingRatchetTests</c>).
/// </summary>
public static class StatusAnswerEvents
{
    public const string Started = "STATUS.ANSWER.STARTED";
    public const string Gathered = "STATUS.ANSWER.GATHERED";
    public const string ClaimCheckFailed = "STATUS.ANSWER.CLAIM_CHECK.FAILED";
    public const string ClaimCheckPassed = "STATUS.ANSWER.CLAIM_CHECK.PASSED";
    public const string StaleFlagged = "STATUS.ANSWER.STALE.FLAGGED";
    public const string StaleFixed = "STATUS.ANSWER.STALE.FIXED";
    public const string Completed = "STATUS.ANSWER.COMPLETED";
}
