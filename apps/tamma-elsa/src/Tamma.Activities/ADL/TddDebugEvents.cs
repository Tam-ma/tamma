namespace Tamma.Activities.ADL;

/// <summary>
/// Completeness audit 2026-06-22 (<c>TddWithDebugRetry.md</c> §Missing #3) — central
/// catalogue of the <c>TDD_DEBUG.*</c> DCB event types emitted by the built-out
/// <c>tdd-with-debug-retry</c> workflow via <see cref="EmitTddDebugEventActivity"/>.
/// Type pattern follows the platform's <c>AGGREGATE.ACTION.STATUS</c> convention
/// (<c>CLAUDE.md</c>) and mirrors the sibling event catalogues
/// (<see cref="BranchEvents"/>, <see cref="PrEvents"/>, <see cref="TriageContextEvents"/>).
///
/// <para>The <c>tdd-with-debug-retry</c> workflow runs <c>tdd-cycle</c> in a loop bounded by
/// <c>maxRetries</c>, with a <c>debug-diagnosis</c> of the last failure before each retry. Each
/// loop boundary is an event, so the trail shows why a task stalled.</para>
///
/// <para>Events are emitted via <c>TammaEventEmitter.Emit</c> into the workflow's
/// <c>tamma:events</c> transient list and persisted <i>durably</i> by the engine
/// event drain (<c>EventPersistenceMiddleware</c> + <c>EventDrain</c>) — the same
/// pattern <see cref="EmitBranchEventActivity"/> and <see cref="EmitPrEventActivity"/>
/// use. No activity holds a DB / repository dependency of its own (none is registered
/// in the Elsa engine — a directly-injected <c>IEventRepository</c> would be inert and
/// silently drop every event). The drain resolves the tenant from the workflow's
/// <c>TenantId</c> variable, so a SaaS caller's TDD events carry the tenant tag.</para>
///
/// <list type="bullet">
///   <item><description><c>TDD_DEBUG.CYCLE.STARTED</c> — a <c>tdd-cycle</c> dispatch
///     is about to run (carries the current attempt number).</description></item>
///   <item><description><c>TDD_DEBUG.CYCLE.PASSED</c> — the dispatched cycle reported
///     <c>success=true</c> (the orchestrator finishes success).</description></item>
///   <item><description><c>TDD_DEBUG.CYCLE.FAILED</c> — the dispatched cycle reported
///     <c>success=false</c> (the orchestrator consults the retry guard).</description></item>
///   <item><description><c>TDD_DEBUG.DEBUG.ATTEMPTED</c> — within the retry budget,
///     a diagnosis of the last failure is about to run.</description></item>
///   <item><description><c>TDD_DEBUG.RETRY.STOPPED</c> — the cycle failed in a way another
///     run cannot fix (a person stopped it, no branch, no CI). Loud (error-status).</description></item>
///   <item><description><c>TDD_DEBUG.RETRY.EXHAUSTED</c> — the retry guard fired
///     <c>False</c> (the loop ran out of its <c>maxRetries</c> budget without the
///     cycle converging). Loud (error-status) — this is the explicit exhaustion
///     terminal, NEVER a silent success.</description></item>
///   <item><description><c>TDD_DEBUG.COMPLETED.SUCCESS</c> — the orchestrator finished
///     success (the cycle converged within the retry budget).</description></item>
/// </list>
/// </summary>
public static class TddDebugEvents
{
    public const string CycleStarted = "TDD_DEBUG.CYCLE.STARTED";
    public const string CyclePassed = "TDD_DEBUG.CYCLE.PASSED";
    public const string CycleFailed = "TDD_DEBUG.CYCLE.FAILED";
    public const string DebugAttempted = "TDD_DEBUG.DEBUG.ATTEMPTED";
    public const string RetryStopped = "TDD_DEBUG.RETRY.STOPPED";
    public const string RetryExhausted = "TDD_DEBUG.RETRY.EXHAUSTED";
    public const string CompletedSuccess = "TDD_DEBUG.COMPLETED.SUCCESS";

    /// <summary>
    /// The <c>finishReason</c> of a used-up budget. A stopped loop carries the cycle's own reason
    /// (<see cref="Tamma.Core.Debugging.TddTaskRun.Reason"/>), or <see cref="ReasonNoResult"/> when
    /// the cycle ended without one. Never empty on a failure.
    /// </summary>
    public const string ReasonNotConverged = "tdd-not-converged";
    public const string ReasonNoResult = Tamma.Core.Debugging.TddTaskRun.Reason.NoResult;

    /// <summary>
    /// Parse a tenant id from the loose string form threaded through the workflow
    /// inputs. Returns <c>null</c> for empty / single-user / unparseable values
    /// (TDD events in single-user mode are platform-scope, TenantId null).
    /// Mirrors <see cref="BranchEvents.ParseTenantId"/>.
    /// </summary>
    public static Guid? ParseTenantId(string? tenantId)
        => Guid.TryParse(tenantId, out var g) ? g : null;

    /// <summary>
    /// Status convention: a used-up and a stopped loop are LOUD
    /// (error-status) audit rows; every other transition (cycle started/passed/failed,
    /// debug attempted, completed-success) is a normal (success-status) row.
    /// A FAILED cycle is success-status because it is an expected, recoverable loop
    /// transition (the orchestrator retries it) — only the terminal exhaustion /
    /// stopped rows are error-status. Keeps a degraded/failed terminal from ever
    /// being recorded as a false success.
    /// </summary>
    public static string StatusForEvent(string type) => type switch
    {
        RetryExhausted => "error",
        RetryStopped => "error",
        _ => "success",
    };
}
