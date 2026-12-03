using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Testing;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Completeness audit 2026-06-22 (<c>Testing.md</c>) — workflow-structure coverage for the
/// built-out <c>testing-pipeline</c>. Asserts the P0/P1 guarantees the audit flagged as
/// missing, by inspecting the BUILT Flowchart via <see cref="WorkflowTestHelper"/>:
/// <list type="bullet">
///   <item><description>the MajorIssues path fixes in a runner run that commits to the PR
///     branch; only an accepted commit re-runs CI, and CI after the fix counts only on that
///     commit (the run itself is covered by <see cref="TestingPipelineExecutionTests"/>);</description></item>
///   <item><description>#2 — the CI wait exposes a <c>Timeout</c> edge that escalates (no
///     permanent hang);</description></item>
///   <item><description>#3 — DCB events at trigger / results / each gate / fix-commit /
///     pass / escalation;</description></item>
///   <item><description>#4 — a trigger-success gate routes a failed trigger to escalation
///     instead of into a dead wait;</description></item>
///   <item><description>#5 — a mandatory escalation terminal that sets
///     <c>escalated=true</c> + <c>passed=false</c> + a structured reason;</description></item>
///   <item><description>every activity routes to a terminal (no dangling edge / no hang).</description></item>
/// </list>
/// </summary>
[TestFixture]
public class TestingWorkflowTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TestingWorkflow());
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    [Test]
    public void Workflow_BuildsWithExpectedDefinitionId()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TestingWorkflow());
        builder.Object.DefinitionId.Should().Be("testing-pipeline");
    }

    // ================================================================
    // Auto-fix: a runner run that commits to the PR branch, judged, then CI on that commit.
    // ================================================================

    [Test]
    public void AutoFix_IsARunnerRunOnTheBranch_NotAnEditInTheApi()
    {
        var applyFix = _flowchart.Activities.OfType<WaitForAgentRunActivity>().Single();
        applyFix.Id.Should().Be("ApplyFix");
        ((string?)applyFix.Task.Expression?.Value).Should().Be("fix");
        ((string?)applyFix.Role.Expression?.Value).Should().Be("developer");
        ((string?)applyFix.Action.Expression?.Value).Should().Be("implement-fix");

        _flowchart.Activities.OfType<DispatchWorkflow>().Should().BeEmpty(
            "nothing is generated or committed in the API's workspace any more");

        HasEdge("MaxAttemptGuard", "True", "HasRepoBranch").Should().BeTrue();
        HasEdge("HasTenant", "True", "ApplyFix").Should().BeTrue();
        HasEdge("HasRepoBranch", "False", "SetReasonNoBranch").Should().BeTrue();
    }

    [Test]
    public void EveryConvergencePoint_IsAFirstBranchJoin()
    {
        // Without a start node FlowGraph sees no forward edges and no join would be inserted.
        _flowchart.Start!.Id.Should().Be("InitTestingInputs");
        var joins = _flowchart.Activities.OfType<FlowJoin>().Select(j => j.Id).ToList();
        joins.Should().Contain(new[] { "EmitGateEscalatedJoin", "SetReasonTriggerFailedJoin", "SetReasonTimeoutJoin", "SetReasonGateFailedJoin", "EmitAutofixRejectedJoin" });
    }

    [Test]
    public void AFixRunNeedsATenant()
    {
        HasEdge("HasRepoBranch", "True", "HasTenant").Should().BeTrue();
        HasEdge("HasTenant", "True", "ApplyFix").Should().BeTrue();
        HasEdge("HasTenant", "False", "SetReasonNoTenant").Should().BeTrue();
        ReachableFrom("SetReasonNoTenant").Should().Contain("EmitAutofixRejected").And.NotContain("ApplyFix");
    }

    [Test]
    public void EveryFixRunOutcome_IsJudged_AndOnlyAnAcceptedCommitReRunsCi()
    {
        foreach (var outcome in new[] { WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed })
            HasEdge("ApplyFix", outcome, "ReadFix").Should().BeTrue($"the {outcome} outcome is judged, not dropped");

        HasEdge("ReadFix", null, "FixAccepted").Should().BeTrue();
        HasEdge("FixAccepted", "True", "EmitAutofixCommitted").Should().BeTrue();
        ReachableFrom("EmitAutofixCommitted").Should().Contain("ReTriggerCI");

        HasEdge("FixAccepted", "False", "EmitAutofixRejected").Should().BeTrue();
        var rejected = ReachableFrom("EmitAutofixRejected");
        rejected.Should().Contain("EmitGateEscalated");
        rejected.Should().NotContain("ReTriggerCI", "an auto-fix with no commit is a failure, never a CI re-run");
        rejected.Should().NotContain("FinishPass").And.NotContain("FinishRetryPass");
    }

    [Test]
    public void CiAfterTheFix_CountsOnlyOnTheFixCommit()
    {
        HasEdge("EmitRetryResultsReceived", null, "RetryRanOnFixCommit").Should().BeTrue();
        HasEdge("RetryRanOnFixCommit", "True", "EvaluateRetryResults").Should().BeTrue();
        HasEdge("RetryRanOnFixCommit", "False", "SetReasonShaMismatch").Should().BeTrue();
        ReachableFrom("SetReasonShaMismatch").Should().Contain("EmitGateEscalated").And.NotContain("FinishRetryPass");
    }

    [Test]
    public void CiTriggeredSuccess_IsEmittedOnlyAfterTheTriggerSucceeded()
    {
        HasEdge("TriggerCI", null, "TriggerSucceeded").Should().BeTrue();
        HasEdge("TriggerSucceeded", "True", "EmitCiTriggered").Should().BeTrue();
        HasEdge("EmitCiTriggered", null, "WaitForCIResults").Should().BeTrue();
        ReachableFrom("SetReasonTriggerFailed").Should().NotContain("EmitCiTriggered");

        HasEdge("ReTriggerCI", null, "ReTriggerSucceeded").Should().BeTrue();
        HasEdge("ReTriggerSucceeded", "True", "EmitReCiTriggered").Should().BeTrue();
        HasEdge("EmitReCiTriggered", null, "WaitForCIResultsRetry").Should().BeTrue();
        _flowchart.Connections.Any(c => c.Source.Activity.Id is "TriggerCI" or "ReTriggerCI"
                                        && c.Target.Activity.Id is "EmitCiTriggered" or "EmitReCiTriggered")
            .Should().BeFalse("the success event never comes before the trigger result is read");
    }

    [Test]
    public void AReportThatFailsOnReportedNumbers_EndsAtGateFailed_NotAtPass()
    {
        HasEdge("GenerateQualityReport", null, "ReportPassed").Should().BeTrue();
        HasEdge("ReportPassed", "True", "EmitGatePassed").Should().BeTrue();
        HasEdge("ReportPassed", "False", "SetReasonGateFailed").Should().BeTrue();
        HasEdge("GenerateQualityReportRetry", null, "RetryReportPassed").Should().BeTrue();
        HasEdge("RetryReportPassed", "False", "SetReasonGateFailed").Should().BeTrue();
        var failed = ReachableFrom("SetReasonGateFailed");
        failed.Should().Contain("EmitGateFailed").And.Contain("FinishGateFailed");
        failed.Should().NotContain("FinishPass").And.NotContain("EmitGatePassed");
    }

    // ================================================================
    // #4 — fail fast on trigger failure (no dead wait with RunId=unknown).
    // ================================================================

    [Test]
    public void TriggerFailure_RoutesToEscalation_NotIntoTheWait()
    {
        _flowchart.Activities.OfType<FlowDecision>()
            .Any(d => d.Id == "TriggerSucceeded")
            .Should().BeTrue("a failed CI trigger must be gated before the wait");

        // True -> emit -> wait; False -> escalate (ci-trigger-failed), never the wait.
        HasEdge("TriggerSucceeded", "True", "EmitCiTriggered").Should().BeTrue();
        var failTargets = ReachableFrom("SetReasonTriggerFailed");
        failTargets.Should().Contain("EmitGateEscalated");

        var falseTargets = _flowchart.Connections
            .Where(c => c.Source.Activity.Id == "TriggerSucceeded" && c.Source.Port == "False")
            .Select(c => c.Target.Activity.Id)
            .ToList();
        falseTargets.Should().NotContain("WaitForCIResults");
    }

    // ================================================================
    // #2 — CI-wait timeout takes a deterministic escalation edge (no permanent hang).
    // ================================================================

    [Test]
    public void CiWait_HasReceivedAndTimeoutOutcomes()
    {
        var fromWait = _flowchart.Connections
            .Where(c => c.Source.Activity.Id == "WaitForCIResults")
            .Select(c => c.Source.Port)
            .ToList();
        fromWait.Should().Contain("Received");
        fromWait.Should().Contain("Timeout", "the dead-CI-wait hang risk is closed by a Timeout edge");
    }

    [Test]
    public void CiTimeout_RoutesToEscalation()
    {
        HasEdge("WaitForCIResults", "Timeout", "SetReasonTimeout").Should().BeTrue();
        ReachableFrom("SetReasonTimeout").Should().Contain("EmitGateEscalated");
        // The timeout edge emits a loud TEST.CI_TIMED_OUT before escalating.
        _flowchart.Activities.OfType<EmitTestingEventActivity>()
            .Any(a => a.Id == "EmitCiTimedOut").Should().BeTrue();
    }

    // ================================================================
    // #3 — DCB audit trail at every boundary.
    // ================================================================

    [Test]
    public void EmitsDcbEvents_AtEveryBoundary()
    {
        var emitIds = _flowchart.Activities.OfType<EmitTestingEventActivity>()
            .Select(a => a.Id!)
            .ToList();

        emitIds.Should().Contain("EmitCiTriggered");        // TEST.CI_TRIGGERED
        emitIds.Should().Contain("EmitResultsReceived");    // TEST.RESULTS_RECEIVED
        emitIds.Should().Contain("EmitGateEvaluated");      // GATE.EVALUATED
        emitIds.Should().Contain("EmitAutofixCommitted");   // GATE.AUTOFIX_COMMITTED
        emitIds.Should().Contain("EmitAutofixRejected");    // GATE.AUTOFIX_REJECTED
        emitIds.Should().Contain("EmitGateFailed");         // GATE.FAILED
        emitIds.Should().Contain("EmitGatePassed");         // GATE.PASSED
        emitIds.Should().Contain("EmitGateEscalated");      // GATE.ESCALATED
        emitIds.Should().Contain("EmitCiTimedOut");         // TEST.CI_TIMED_OUT
        emitIds.Should().Contain("EmitCiTriggerFailed");    // TEST.CI_TRIGGERED.FAILED
    }

    // ================================================================
    // #5 — mandatory escalation terminal (no false success, no infinite wait).
    // ================================================================

    [Test]
    public void RetryExhaustion_EscalatesViaSingleTerminal()
    {
        _flowchart.Activities.OfType<FlowDecision>()
            .Any(d => d.Id == "MaxAttemptGuard").Should().BeTrue();

        // Guard False (budget exhausted) -> reason -> escalation terminal (NOT a pass).
        HasEdge("MaxAttemptGuard", "False", "SetReasonExhausted").Should().BeTrue();
        ReachableFrom("SetReasonExhausted").Should().Contain("EmitGateEscalated");

        var falseTargets = _flowchart.Connections
            .Where(c => c.Source.Activity.Id == "MaxAttemptGuard" && c.Source.Port == "False")
            .Select(c => c.Target.Activity.Id)
            .ToList();
        falseTargets.Should().NotContain("FinishPass");
        falseTargets.Should().NotContain("FinishRetryPass");
    }

    [Test]
    public void CriticalOutcome_Escalates_NeverPasses()
    {
        // Critical -> evaluated emit -> checks -> reason -> escalation (no FinishPass).
        HasEdge("EvaluateResults", "Critical", "EmitGateEvaluatedCritical").Should().BeTrue();
        ReachableFrom("EmitGateEvaluatedCritical").Should().Contain("EmitGateEscalated");
        ReachableFrom("EmitGateEvaluatedCritical").Should().NotContain("FinishPass");
    }

    [Test]
    public void EscalationTerminal_SetsPassedFalse_AndEscalatedTrue_WithReason()
    {
        // The escalation terminal sets passed=false, escalated=true and an escalationReason.
        var outputNames = _flowchart.Activities.OfType<Elsa.Workflows.Management.Activities.SetOutput.SetOutput>()
            .Where(o => o.Id != null && o.Id.StartsWith("SetOutputFail"))
            .Select(o => o.OutputName?.Expression?.Value?.ToString())
            .ToList();

        outputNames.Should().Contain("passed");
        outputNames.Should().Contain("escalated");
        outputNames.Should().Contain("escalationReason");
        outputNames.Should().Contain("qualityReport");
        outputNames.Should().Contain("teachingFeedback");

        // The escalation emit feeds the fail outputs which feed FinishFail.
        HasEdge("EmitGateEscalated", null, "SetOutputFailReport").Should().BeTrue();
        ReachableFrom("EmitGateEscalated").Should().Contain("FinishFail");
    }

    // ================================================================
    // Output contract preserved on every terminal path (additively extended).
    // ================================================================

    [Test]
    public void PassTerminal_EmitsFullOutputContract()
    {
        var passOutputs = _flowchart.Activities.OfType<Elsa.Workflows.Management.Activities.SetOutput.SetOutput>()
            .Where(o => o.Id != null && o.Id.StartsWith("SetOutputPass"))
            .Select(o => o.OutputName?.Expression?.Value?.ToString())
            .ToList();

        passOutputs.Should().Contain("qualityReport");
        passOutputs.Should().Contain("passed");
        passOutputs.Should().Contain("teachingFeedback");

        // Pass path: report -> passed? -> emit PASSED -> outputs -> finish.
        HasEdge("ReportPassed", "True", "EmitGatePassed").Should().BeTrue();
        ReachableFrom("EmitGatePassed").Should().Contain("FinishPass");
    }

    [Test]
    public void RetryPassTerminal_EmitsFullOutputContract()
    {
        var retryOutputs = _flowchart.Activities.OfType<Elsa.Workflows.Management.Activities.SetOutput.SetOutput>()
            .Where(o => o.Id != null && o.Id.StartsWith("SetOutputRetryPass"))
            .Select(o => o.OutputName?.Expression?.Value?.ToString())
            .ToList();

        retryOutputs.Should().Contain("qualityReport");
        retryOutputs.Should().Contain("passed");
        retryOutputs.Should().Contain("teachingFeedback");
        retryOutputs.Should().Contain("fixCommitSha");
    }

    // ================================================================
    // No dangling edges — every non-terminal activity routes somewhere.
    // ================================================================

    [Test]
    public void EveryActivity_RoutesToATerminal_NoDanglingEdge()
    {
        // Epic 31 P3 — + FinishCiUnsupported (the §4.3 typed-unsupported terminal).
        var terminals = new[] { "FinishPass", "FinishFail", "FinishRetryPass", "FinishCiUnsupported", "FinishGateFailed" };
        var allIds = _flowchart.Activities.Select(a => a.Id!).ToHashSet();
        var sources = _flowchart.Connections.Select(c => c.Source.Activity.Id!).ToHashSet();

        foreach (var id in allIds.Where(i => !terminals.Contains(i)))
        {
            sources.Should().Contain(id, $"activity '{id}' must route somewhere (no dangling edge / no hang)");
        }
    }

    // ================================================================
    // Helpers
    // ================================================================

    /// <summary>An edge from source to target, directly or through the WaitAny join in front of it.</summary>
    private bool HasEdge(string sourceId, string? port, string targetId)
        => _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId &&
            (port == null || c.Source.Port == port) &&
            (c.Target.Activity.Id == targetId || c.Target.Activity.Id == targetId + "Join"));

    /// <summary>BFS over the connection graph to collect every activity id reachable from a source.</summary>
    private HashSet<string> ReachableFrom(string startId)
    {
        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(startId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var edge in _flowchart.Connections.Where(c => c.Source.Activity.Id == current))
            {
                var target = edge.Target.Activity.Id!;
                if (visited.Add(target)) queue.Enqueue(target);
            }
        }
        return visited;
    }
}
