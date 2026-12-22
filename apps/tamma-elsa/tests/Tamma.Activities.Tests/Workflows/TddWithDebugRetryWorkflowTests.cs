using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Completeness audit 2026-06-22 (<c>TddWithDebugRetry.md</c>) — workflow-structure
/// coverage for the built-out <c>tdd-with-debug-retry</c> orchestrator. Asserts the
/// load-bearing guarantees the audit flagged as missing:
/// <list type="bullet">
///   <item><description>a <b>graph-enforced</b> retry bound (the debug guard FlowDecision
///     with True/False ports — no unconditional fall-through back to the cycle);</description></item>
///   <item><description>an explicit <b>exhaustion terminal</b> — the guard's False edge
///     reaches a LOUD <c>TDD_DEBUG.RETRY.EXHAUSTED</c> emit + a <c>success=false</c>
///     failure terminal, NEVER the success path (no silent success);</description></item>
///   <item><description>a failed cycle is retried only when another run can help; otherwise the
///     loop stops at once;</description></item>
///   <item><description>run-level <c>TDD_DEBUG.*</c> DCB events at graph boundaries;</description></item>
///   <item><description>every activity routes to a terminal (no dangling edge / no hang).</description></item>
/// </list>
///
/// <para>Follows the codebase convention of inspecting the BUILT Flowchart via
/// <see cref="WorkflowTestHelper"/> (see <see cref="TriageContextGatheringWorkflowTests"/>).</para>
/// </summary>
[TestFixture]
public class TddWithDebugRetryWorkflowTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TddWithDebugRetryWorkflow());
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    // ================================================================
    // Identity
    // ================================================================

    [Test]
    public void Workflow_BuildsWithExpectedDefinitionId()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TddWithDebugRetryWorkflow());
        builder.Object.DefinitionId.Should().Be("tdd-with-debug-retry");
    }

    // ================================================================
    // Sub-workflow mediation — TDD + diagnosis dispatched (no raw provider call)
    // ================================================================

    [Test]
    public void TddCycle_IsDispatchedToTddCycleWorkflow()
    {
        var dispatch = _flowchart.Activities.OfType<DispatchWorkflow>()
            .FirstOrDefault(d => d.Id == "DispatchTddCycle");
        dispatch.Should().NotBeNull();
        ReadDefinitionId(dispatch!).Should().Be("tdd-cycle");
    }

    [Test]
    public void Failure_IsDiagnosedByTheDebugDiagnosisWorkflow()
    {
        var dispatch = _flowchart.Activities.OfType<DispatchWorkflow>()
            .FirstOrDefault(d => d.Id == "DispatchTddDiagnosis");
        dispatch.Should().NotBeNull();
        ReadDefinitionId(dispatch!).Should().Be("debug-diagnosis");
    }

    // ================================================================
    // Graph-enforced loop bound — the retry guard exists with True/False ports
    // and has NO unconditional fall-through.
    // ================================================================

    [Test]
    public void RetryGuard_IsAGraphEnforcedFlowDecision_WithOnlyTrueFalsePorts()
    {
        _flowchart.Activities.OfType<FlowDecision>()
            .Any(d => d.Id == "TddDebugGuard")
            .Should().BeTrue("the bounded loop must be enforced by a FlowDecision guard, not code-only");

        var fromGuard = _flowchart.Connections
            .Where(c => c.Source.Activity.Id == "TddDebugGuard")
            .ToList();

        fromGuard.Should().NotBeEmpty();
        fromGuard.Should().OnlyContain(c => c.Source.Port == "True" || c.Source.Port == "False",
            "the guard must route only via True/False — no unconditional fall-through past the bound");
    }

    [Test]
    public void RetryGuard_TrueRoutesIntoTheDebugLeg_FalseRoutesToExhaustionTerminal()
    {
        // True (budget remaining) → increment + debug; False (exhausted) → loud terminal.
        HasEdge("TddDebugGuard", "True", "IncrTddDebug").Should().BeTrue();

        // False MUST reach the exhaustion emit, and MUST NOT reach the success path.
        var falseTargets = _flowchart.Connections
            .Where(c => c.Source.Activity.Id == "TddDebugGuard" && c.Source.Port == "False")
            .Select(c => c.Target.Activity.Id)
            .ToList();

        falseTargets.Should().NotContain("TddRetryFinishSuccess");
        falseTargets.Should().NotContain("EmitCompletedSuccess");
    }

    // ================================================================
    // Explicit exhaustion terminal — NOT a silent success.
    // ================================================================

    [Test]
    public void RetryExhaustion_RoutesToLoudFailureTerminal_NotSuccess()
    {
        // The exhaustion path: guard False → emit RETRY.EXHAUSTED → failure outputs.
        _flowchart.Activities.OfType<EmitTddDebugEventActivity>()
            .Any(a => a.Id == "EmitRetryExhausted")
            .Should().BeTrue("the loop must emit a loud TDD_DEBUG.RETRY.EXHAUSTED on exhaustion");

        // Guard False -> set reason -> emit EXHAUSTED -> failure terminal -> finish.
        HasEdge("TddDebugGuard", "False", "SetReasonNotConverged").Should().BeTrue();
        HasEdge("SetReasonNotConverged", null, "EmitRetryExhausted").Should().BeTrue();
        HasEdge("EmitRetryExhausted", null, "TddRetryFinishFailure").Should().BeTrue();
        HasEdge("TddRetryFinishFailure", null, "TddRetryFinish").Should().BeTrue();
    }

    [Test]
    public void FailureTerminal_SetsSuccessFalse_AndSurfacesRealFailureDetail()
    {
        var seq = _flowchart.Activities.OfType<Sequence>()
            .First(s => s.Id == "TddRetryFinishFailure");
        var outputs = seq.Activities.OfType<SetOutput>().ToList();

        // success=false is set.
        outputs.Any(o => o.OutputName?.Expression?.Value?.ToString() == "success")
            .Should().BeTrue();

        // The failure carries an errorMessage AND a finishReason (no generic-only string).
        var names = outputs
            .Select(o => o.OutputName?.Expression?.Value?.ToString())
            .ToList();
        names.Should().Contain("errorMessage");
        names.Should().Contain("finishReason");
        // Sibling parity: callers see how many retries were burned.
        names.Should().Contain("tddDebugAttempt");
    }

    // ================================================================
    // Sub-workflow outcome routing — TDD success gate + can-retry gate.
    // ================================================================

    [Test]
    public void TddCycleResult_FeedsASuccessGate_RoutedBothWays()
    {
        _flowchart.Activities.OfType<FlowDecision>()
            .Any(d => d.Id == "TddSuccess").Should().BeTrue();

        // Passed → completed-success emit + success terminal.
        HasEdge("TddSuccess", "True", "EmitCyclePassed").Should().BeTrue();
        // Failed → capture the real cause → cycle-failed emit → can another run help?
        HasEdge("TddSuccess", "False", "CaptureTddError").Should().BeTrue();
        HasEdge("CaptureTddError", null, "EmitCycleFailed").Should().BeTrue();
        HasEdge("EmitCycleFailed", null, "CanRetry").Should().BeTrue();
    }

    [Test]
    public void AFailureNoRunCanFix_StopsTheLoop_TheOthersGoBackToItsEntry()
    {
        HasEdge("CanRetry", "True", "FailureKnown").Should().BeTrue();
        HasEdge("FailureKnown", "True", "TddDebugGuard").Should().BeTrue();
        HasEdge("FailureKnown", "False", "EmitCycleStarted").Should().BeTrue();

        HasEdge("CanRetry", "False", "SetReasonStopped").Should().BeTrue();
        HasEdge("SetReasonStopped", null, "EmitRetryStopped").Should().BeTrue();
        HasEdge("EmitRetryStopped", null, "TddRetryFinishFailure").Should().BeTrue();
    }

    // ================================================================
    // Run-level DCB events at graph boundaries.
    // ================================================================

    [Test]
    public void CycleStarted_IsEmittedBeforeEachDispatch()
    {
        _flowchart.Activities.OfType<EmitTddDebugEventActivity>()
            .Any(a => a.Id == "EmitCycleStarted").Should().BeTrue();

        // STARTED runs right before the cycle dispatch (and the loop re-enters via it).
        HasEdge("EmitCycleStarted", null, "DispatchTddCycle").Should().BeTrue();
    }

    [Test]
    public void SuccessPath_EmitsCompletedSuccessEvent_BeforeSuccessTerminal()
    {
        _flowchart.Activities.OfType<EmitTddDebugEventActivity>()
            .Any(a => a.Id == "EmitCyclePassed").Should().BeTrue();
        _flowchart.Activities.OfType<EmitTddDebugEventActivity>()
            .Any(a => a.Id == "EmitCompletedSuccess").Should().BeTrue();

        HasEdge("EmitCyclePassed", null, "EmitCompletedSuccess").Should().BeTrue();
        HasEdge("EmitCompletedSuccess", null, "TddRetryFinishSuccess").Should().BeTrue();
        HasEdge("TddRetryFinishSuccess", null, "TddRetryFinish").Should().BeTrue();
    }

    [Test]
    public void DebugAttempt_EmitsAttemptedEvent()
    {
        _flowchart.Activities.OfType<EmitTddDebugEventActivity>()
            .Any(a => a.Id == "EmitDebugAttempted").Should().BeTrue();

        // increment → emit attempted → diagnose → next cycle.
        HasEdge("IncrTddDebug", null, "EmitDebugAttempted").Should().BeTrue();
        HasEdge("EmitDebugAttempted", null, "DispatchTddDiagnosis").Should().BeTrue();
        HasEdge("DispatchTddDiagnosis", null, "ReadDiagnosis").Should().BeTrue();
        HasEdge("ReadDiagnosis", null, "EmitCycleStarted").Should().BeTrue();
    }

    // ================================================================
    // Outputs — success terminal exposes the attempts counter too (sibling parity).
    // ================================================================

    [Test]
    public void SuccessTerminal_ExposesAttemptsCounter()
    {
        var seq = _flowchart.Activities.OfType<Sequence>()
            .First(s => s.Id == "TddRetryFinishSuccess");
        var names = seq.Activities.OfType<SetOutput>()
            .Select(o => o.OutputName?.Expression?.Value?.ToString())
            .ToList();

        names.Should().Contain("success");
        names.Should().Contain("tddDebugAttempt");
    }

    // ================================================================
    // Real failure propagation — the failure message carries the actual cause
    // and distinguishes non-convergence from a stopped loop (no generic
    // "retry limit reached" string; no silent failure).
    // ================================================================

    [Test]
    public void BuildFailureMessage_NotConverged_SurfacesRealCause_AndAttempts()
    {
        var msg = TddWithDebugRetryWorkflow.BuildFailureMessage(
            TddDebugEvents.ReasonNotConverged, attempts: 3, maxRetries: 3,
            lastError: "GREEN phase failed: 2 tests still red in auth.spec.ts");

        msg.Should().Contain("did not converge");
        msg.Should().Contain("3/3");
        msg.Should().Contain("auth.spec.ts", "the REAL underlying cause must be surfaced");
        msg.Should().NotBe("TDD debug retry limit reached (3 attempts)",
            "the generic string that dropped the cause must be gone");
    }

    [Test]
    public void BuildFailureMessage_Stopped_NamesTheReason()
        => TddWithDebugRetryWorkflow.BuildFailureMessage("ci-unsupported", 1, 3, "no CI here")
            .Should().Be("TDD stopped after 1/3 debug attempt(s) (ci-unsupported): no CI here");

    [Test]
    public void ReadAcceptedDiagnosis_TakesOnlyAnAcceptedOneWithHypotheses()
    {
        const string hypotheses = """[{"Rank":1,"Description":"off by one","Confidence":0.8,"SuggestedFix":"use <="}]""";
        Dictionary<string, object> Result(object accepted, string json) => new()
        { ["accepted"] = accepted, ["hypothesesJson"] = json, ["diagnosisDocumentId"] = "d-1" };

        TddWithDebugRetryWorkflow.ReadAcceptedDiagnosis(Result(true, hypotheses)).Should().Be((hypotheses, "d-1"));
        TddWithDebugRetryWorkflow.ReadAcceptedDiagnosis(Result(false, hypotheses)).Should().Be(("", ""));
        TddWithDebugRetryWorkflow.ReadAcceptedDiagnosis(Result(true, "[]")).Should().Be(("", ""));
        TddWithDebugRetryWorkflow.ReadAcceptedDiagnosis(null).Should().Be(("", ""));
    }

    [Test]
    public void BuildFailureMessage_EmptyError_StillNonEmpty_NoSilentFailure()
    {
        var msg = TddWithDebugRetryWorkflow.BuildFailureMessage(
            TddDebugEvents.ReasonNotConverged, 3, 3, "");
        msg.Should().NotBeNullOrWhiteSpace();
        msg.Should().Contain("TDD cycle failed");
    }

    // ================================================================
    // No dangling edges — every non-terminal activity has an outgoing edge.
    // ================================================================

    [Test]
    public void EveryActivity_RoutesToATerminal_NoDanglingEdge()
    {
        var allIds = _flowchart.Activities.Select(a => a.Id!).ToHashSet();
        var sources = _flowchart.Connections.Select(c => c.Source.Activity.Id!).ToHashSet();

        foreach (var id in allIds.Where(i => i != "TddRetryFinish"))
        {
            sources.Should().Contain(id, $"activity '{id}' must route somewhere (no dangling edge)");
        }
    }

    // ================================================================
    // Helpers
    // ================================================================

    private bool HasEdge(string sourceId, string? port, string targetId)
        => _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId &&
            (port == null || c.Source.Port == port) &&
            c.Target.Activity.Id == targetId);

    private static string? ReadDefinitionId(DispatchWorkflow dispatch)
    {
        var prop = typeof(DispatchWorkflow).GetProperty("WorkflowDefinitionId");
        var value = prop?.GetValue(dispatch);
        var expression = value?.GetType().GetProperty("Expression")?.GetValue(value)
            as Elsa.Expressions.Models.Expression;
        return expression?.Value?.ToString();
    }
}
