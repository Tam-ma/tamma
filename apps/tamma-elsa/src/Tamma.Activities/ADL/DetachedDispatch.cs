namespace Tamma.Activities.ADL;

/// <summary>
/// Shared rules for the ADL's fire-and-forget children (the issue cycle and the triage run).
/// A detached child is reported in three separate observations, linked by the child's
/// instance id (the attempt) and a stable dispatch key (the work item). The Elsa run
/// correlation is left alone: governance standing grants are scoped by it, so it must stay
/// per attempt.
/// <list type="bullet">
///   <item><description><b>scheduled</b> — the dispatcher accepted it
///     (<c>ADL.*.DISPATCH.COMPLETED</c>, <c>dispatchStatus=scheduled</c>);</description></item>
///   <item><description><b>failed to start</b> — no dispatcher, no published definition, or
///     the dispatch threw (<c>ADL.*.DISPATCH.FAILED</c>, <c>dispatchStatus=failed_to_start</c>);
///     the loop still continues, but the failure is no longer only a log line;</description></item>
///   <item><description><b>completed</b> — written by the child itself when it ends
///     (for the cycle: <c>CYCLE.OUTCOME.RECORDED</c>, whose attempt is the child instance id
///     and whose <c>dispatchKey</c> tag matches).</description></item>
/// </list>
/// </summary>
public static class DetachedDispatch
{
    public const string StatusScheduled = "scheduled";
    public const string StatusFailedToStart = "failed_to_start";

    /// <summary>Stable key for an issue cycle: the same work item always has the same key, across attempts.</summary>
    public static string CycleKey(Guid? tenantId, string? repository, int issueNumber)
        => $"adl-cycle:{tenantId?.ToString("D") ?? "platform"}:{Normalize(repository)}#{issueNumber}";

    /// <summary>Stable key for a triage run started by one ADL tick (parent instance).</summary>
    public static string TriageKey(string? repository, string parentInstanceId)
        => $"adl-triage:{Normalize(repository)}:{parentInstanceId}";

    private static string Normalize(string? repository)
        => string.IsNullOrWhiteSpace(repository) ? "none" : repository.Trim().ToLowerInvariant();
}
