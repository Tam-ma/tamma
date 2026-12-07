namespace Tamma.Activities.BrainCell;

/// <summary>
/// DCB events for a brain cell's wait on a Desktop step. They go to the tenant's event stream
/// only; the run ledger Desktop reads is unchanged. The human waits already write
/// <c>BRAIN.RUN.AWAITING_HUMAN</c> / <c>.RESUMED</c> / <c>.HUMAN_WAIT_EXPIRED</c> through
/// <see cref="DesktopEventLedger"/>; those now also carry <c>waitedMs</c>.
/// </summary>
public static class BrainWaitEvents
{
    /// <summary>A step (or a fan-out's children) was handed to the Desktop client; the cell waits for the receipt.</summary>
    public const string StepWaiting = "BRAIN.STEP.WAITING";

    /// <summary>
    /// The step's receipt (or the fan-in, or the expiry) arrived; carries <c>outcome</c> and
    /// <c>waitedMs</c> (absent when the start is not known). A run cancelled mid-wait has no
    /// receipt: <c>BRAIN.RUN.CANCELLED</c> closes the open wait.
    /// </summary>
    public const string StepReceived = "BRAIN.STEP.RECEIVED";
}
