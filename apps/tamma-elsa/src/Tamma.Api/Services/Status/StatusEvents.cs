namespace Tamma.Api.Services.Status;

/// <summary>
/// D15-26 — DCB event constants for the <c>status-answer</c> job. Both conform to
/// <c>AGGREGATE.ACTION.STATUS</c> (3 segments).
///
/// <para><b>Tags</b> on every event: <c>userId</c>, <c>tenantId</c>, <c>workflowId</c> (the job
/// run id) and <c>correlationId</c> (the chat conversation id). Payloads carry counts, ids and
/// redacted links only: never the question text, a person's email or a credential.</para>
///
/// <para><b>Failure policy:</b> best-effort (warn and continue). The answer is a read of
/// records that already exist; losing its audit row must not withhold the answer from the person
/// who asked. The chat transcript itself stays fail-loud (<c>CHAT.MESSAGE.*</c>).</para>
/// </summary>
public static class StatusEvents
{
    /// <summary>
    /// A status answer was produced. Data: <c>{ claims, staleCount, gatherLoops, computedCheckOk,
    /// sourcesChecked, sourcesUnread }</c>.
    /// </summary>
    public const string AnswerCompleted = "STATUS.ANSWER.COMPLETED";

    /// <summary>
    /// A stale doc / PR body / label was flagged because a live source disagrees with it
    /// (one event per finding). Data: <c>{ entityKey, staleSourceId, staleLink, liveSourceId,
    /// liveLink, liveState, suggestedAction }</c>.
    /// </summary>
    public const string StaleFlagged = "STATUS.STALE.FLAGGED";
}
