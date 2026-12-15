namespace Tamma.Activities.Documents;

/// <summary>
/// Story 41-13 — the <c>TEST_PLAN.AUTHORING.*</c> events of the <c>test-plan-authoring</c>
/// binding, emitted alongside the lifecycle's own <c>DOCUMENT.*</c> events.
///
/// <para>The story names them <c>TEST_PLAN.STARTED</c> etc. New event names must have three or
/// four parts (<c>EventTypeNamingRatchetTests</c>), so the family is
/// <c>TEST_PLAN.AUTHORING.*</c>. The emitter is the shared
/// <see cref="EmitDomainLifecycleEventActivity"/>, which takes the status from the suffix:
/// <see cref="Failed"/> is an error row and <see cref="Started"/> a started row.</para>
///
/// <list type="bullet">
///   <item><description><c>STARTED</c> — a fresh run began (a re-entry emits nothing).</description></item>
///   <item><description><c>DRAFTED</c> — the lifecycle produced a valid draft; data carries
///     <c>consumedDocumentIds</c>.</description></item>
///   <item><description><c>ACCEPTED</c> — the plan was accepted.</description></item>
///   <item><description><c>FAILED</c> — the lifecycle ended without acceptance (rejected,
///     escalated, decision-expired); the detail names the outcome.</description></item>
/// </list>
/// </summary>
public static class TestPlanEvents
{
    public const string Started = "TEST_PLAN.AUTHORING.STARTED";
    public const string Drafted = "TEST_PLAN.AUTHORING.DRAFTED";
    public const string Accepted = "TEST_PLAN.AUTHORING.ACCEPTED";
    public const string CoverageCheckSkipped = "TEST_PLAN.AUTHORING.COVERAGE_CHECK_SKIPPED";

    // Error-status terminal: a non-accepted exit is never recorded as a success.
    public const string Failed = "TEST_PLAN.AUTHORING.FAILED";
}
