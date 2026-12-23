using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using System.Reflection;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Debug;
using Tamma.Api.Services.Agents;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Build-out graph tests for the <c>debugging</c> sub-workflow (completeness audit
/// 2026-06-22, Debugging.md). Structural (the flowchart is not runnable in a unit
/// test without the Elsa runtime — the codebase convention is to assert the graph
/// shape via <see cref="WorkflowTestHelper"/>). Covers the P0/P1 build-out items:
/// #1 debugResultJson populated before BOTH terminals, #3 applyFix failure edge,
/// #4 regression-must-fail guard, #8 DCB events, #10 tenantId threading, #11 durable
/// context-collection timeout, #12 graph-enforced loop bound, #16 status output.
/// </summary>
[TestFixture]
public class DebuggingWorkflowTests
{
    private Flowchart _flowchart = null!;
    private Mock<IWorkflowBuilder> _builder = null!;

    [SetUp]
    public void SetUp()
    {
        _builder = WorkflowTestHelper.BuildWorkflow(new DebuggingWorkflow());
        _flowchart = WorkflowTestHelper.GetFlowchart(_builder);
    }

    // A connection, direct or through the WaitAny join FlowJoins puts in front of a target.
    private bool HasConnection(string sourceId, string targetId, string? sourcePort = null) =>
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId &&
            (c.Target.Activity.Id == targetId || WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == targetId) &&
            (sourcePort == null || c.Source.Port == sourcePort));

    private T? Find<T>(string id) where T : class, IActivity =>
        WorkflowTestHelper.GetAllActivities(_flowchart).OfType<T>().FirstOrDefault(a => a.Id == id);

    // ── #1 / #16 — debugResultJson is populated before BOTH terminal output sequences ──

    [Test]
    public void ResolvedTerminal_SerializesDebugResult_BeforeSettingOutputs()
    {
        // serializeResolvedResult must run on the resolved path before setResolvedOutputs.
        Find<SetVariable<string>>("serializeResolvedResult").Should().NotBeNull(
            "the resolved terminal must serialize a real DebugResult into debugResultJson (#1)");
        HasConnection("recordResolution", "serializeResolvedResult").Should().BeTrue();
        // setResolvedStatus -> emitResolved -> setResolvedOutputs (status before outputs).
        HasConnection("serializeResolvedResult", "setResolvedStatus").Should().BeTrue();
        HasConnection("emitResolved", "setResolvedOutputs").Should().BeTrue();
    }

    [Test]
    public void EscalatedTerminal_SerializesDebugResult_BeforeSettingOutputs()
    {
        Find<SetVariable<string>>("serializeEscalatedResult").Should().NotBeNull(
            "the escalation terminal must serialize a real DebugResult into debugResultJson (#1)");
        HasConnection("compileReport", "setEscalatedStatus").Should().BeTrue();
        HasConnection("setEscalatedStatus", "serializeEscalatedResult").Should().BeTrue();
        HasConnection("serializeEscalatedResult", "emitEscalated").Should().BeTrue();
        HasConnection("emitEscalated", "setEscalatedOutputs").Should().BeTrue();
    }

    [Test]
    public void CompileReport_ResultIsCaptured_NotDiscarded()
    {
        // #1: CompileDebugReport.Result must be wired (previously discarded → empty report).
        var compile = Find<CompileDebugReportActivity>("compileReport");
        compile.Should().NotBeNull();
        compile!.Result.Should().NotBeNull(
            "CompileDebugReport.Result must be captured so the escalated DebugResult carries the report text");
    }

    [Test]
    public void BothTerminals_EmitStatusOutput()
    {
        // #16: a real status enum is emitted on BOTH terminals (not only boolean success).
        Find<SetOutput>("outputResolvedStatus").Should().NotBeNull("resolved terminal emits status (#16)");
        Find<SetOutput>("outputEscalatedStatus").Should().NotBeNull("escalated terminal emits status (#16)");
    }

    // ── The fix is a runner run that commits to the branch (no API workspace) ──

    private WaitForAgentRunActivity Run(string id)
        => WorkflowTestHelper.GetAllActivities(_flowchart).OfType<WaitForAgentRunActivity>().Single(a => a.Id == id);

    [Test]
    public void ApplyFix_IsAnAgentRunOnTheBranch_ThatCommits()
    {
        var applyFix = Run("applyFix");
        applyFix.Task.Expression!.Value.Should().Be(DebugFixRun.FixTask, "the fix task commits and pushes to the branch");
        applyFix.Role.Expression!.Value.Should().Be(AgentRole.Developer.ToWire());
        applyFix.Action.Expression!.Value.Should().Be(AgentAction.ImplementFix.ToWire());
        applyFix.CommitSha.Should().NotBeNull("the commit the run pushed is read back");
        applyFix.FilesChangedJson.Should().NotBeNull("the files the run changed are read back");
        applyFix.ReportJson.Should().NotBeNull("the receipt (.tamma/report.json) is read back");

        WorkflowTestHelper.GetAllActivities(_flowchart).OfType<DispatchWorkflow>()
            .Should().NotContain(d => (string?)d.WorkflowDefinitionId.Expression!.Value == "llm-call",
                "no step edits code through llm-call in the API's workspace");
    }

    [Test]
    public void ApplyFix_EveryOutcome_IsReadByTheVerdict()
    {
        foreach (var outcome in new[] { WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed })
            HasConnection("applyFix", "readFix", outcome).Should().BeTrue(outcome);
        HasConnection("readFix", "emitFixAttempted").Should().BeTrue();
        HasConnection("emitFixAttempted", "fixApplied").Should().BeTrue();
    }

    [Test]
    public void OnlyACommittedAcceptedFix_GoesToCi()
    {
        HasConnection("fixApplied", "runTests", "Accepted").Should().BeTrue("an accepted, committed fix runs CI");
        HasConnection("fixApplied", "recordFailedAttempt", "RunFailed").Should().BeTrue(
            "a run that did not finish is a failed attempt and refines the hypothesis");
        HasConnection("fixApplied", "compileReport", "Rejected").Should().BeTrue(
            "no commit, no changed files, no receipt or missing evidence escalates: never resolved");
        HasConnection("fixApplied", "runTests", "RunFailed").Should().BeFalse();
        HasConnection("fixApplied", "runTests", "Rejected").Should().BeFalse();
    }

    [Test]
    public void OnlyCiOnTheFixCommit_Resolves()
    {
        HasConnection("runTests", "verifyFix").Should().BeTrue();
        HasConnection("verifyFix", "testsPass").Should().BeTrue();
        HasConnection("testsPass", "emitTestsPassed", DebugFixRun.Verification.Verified).Should().BeTrue();
        HasConnection("testsPass", "compileReport", DebugFixRun.Verification.ShaMismatch).Should().BeTrue(
            "a pass on another commit is not resolved");
        HasConnection("testsPass", "compileReport", DebugFixRun.Verification.Unsupported).Should().BeTrue();
        HasConnection("testsPass", "emitTestsFailed", DebugFixRun.Verification.TestsFailed).Should().BeTrue();
    }

    [Test]
    public void NoRepositoryOrBranch_EscalatesBeforeAnyWork()
    {
        HasConnection("initIterationContext", "hasRepoBranch").Should().BeTrue();
        HasConnection("hasRepoBranch", "classifyContext", "True").Should().BeTrue();
        HasConnection("hasRepoBranch", "setNoBranchReason", "False").Should().BeTrue();
        HasConnection("setNoBranchReason", "compileReport").Should().BeTrue();
    }

    [Test]
    public void SuspendsOnAgentRuns_AndKeepsTheReEntryGate()
    {
        var decl = typeof(DebuggingWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>()!;
        decl.Mode.Should().Be(ResumeMode.Both);
        decl.SuspendActivities.Should().Equal(typeof(WaitForAgentRunActivity));
    }

    // ── #4 — BugInvestigation: a committed regression test that CI fails on (AC7) ──

    [Test]
    public void BugMode_CommitsARegressionTest_AndRequiresCiToFailOnIt_BeforeFixing()
    {
        var write = Run("writeRegressionTest");
        write.Task.Expression!.Value.Should().Be(DebugFixRun.RegressionTask);
        write.Role.Expression!.Value.Should().Be(AgentRole.Tester.ToWire());
        write.Action.Expression!.Value.Should().Be(AgentAction.WriteRegressionTest.ToWire());
        write.CommitSha.Should().NotBeNull();

        HasConnection("isBugMode", "hasCommittedRepro", "True").Should().BeTrue();
        HasConnection("hasCommittedRepro", "runRegressionTest", "True").Should().BeTrue(
            "a test the caller already committed is run, not written again");
        HasConnection("hasCommittedRepro", "writeRegressionTest", "False").Should().BeTrue();
        HasConnection("writeRegressionTest", "captureRegressionFile", WaitForAgentRunActivity.OutcomeReceived).Should().BeTrue();
        HasConnection("captureRegressionFile", "regressionCommitted").Should().BeTrue();
        HasConnection("regressionCommitted", "runRegressionTest", "True").Should().BeTrue();
        HasConnection("runRegressionTest", "regressionFailsAsExpected").Should().BeTrue();

        // Fails-as-expected -> mark written -> applyFix.
        HasConnection("regressionFailsAsExpected", "markRegressionTestWritten", "True").Should().BeTrue();
        HasConnection("markRegressionTestWritten", "applyFix").Should().BeTrue();
    }

    [Test]
    public void BugMode_ATestThatWasNotCommitted_Escalates_DoesNotFix()
    {
        HasConnection("regressionCommitted", "setRegressionNotCommittedReason", "False").Should().BeTrue();
        HasConnection("writeRegressionTest", "setRegressionNotCommittedReason", WaitForAgentRunActivity.OutcomeFailed).Should().BeTrue();
        HasConnection("writeRegressionTest", "setRegressionNotCommittedReason", WaitForAgentRunActivity.OutcomeTimeout).Should().BeTrue();
        HasConnection("setRegressionNotCommittedReason", "emitRegressionInvalid").Should().BeTrue();
    }

    [Test]
    public void BugMode_RegressionTestPasses_Escalates_DoesNotFix()
    {
        // AC7: a regression test that PASSES (does not reproduce the bug) must abort/escalate,
        // not silently proceed to apply a fix.
        HasConnection("regressionFailsAsExpected", "setRegressionInvalidReason", "False").Should().BeTrue();
        HasConnection("setRegressionInvalidReason", "emitRegressionInvalid").Should().BeTrue();
        HasConnection("emitRegressionInvalid", "compileReport").Should().BeTrue(
            "an invalid (passing) regression test escalates with a compiled report, never applies a fix");
    }

    [Test]
    public void RegressionGate_CountsOnlyAFailureOnTheRegressionCommit()
    {
        var failedThere = new Dictionary<string, object> { ["passed"] = false, ["ciConclusion"] = "failure", ["headSha"] = "r1" };
        DebuggingWorkflow.RegressionReproducedOn(failedThere, "r1").Should().BeTrue();
        DebuggingWorkflow.RegressionReproducedOn(failedThere, "other").Should().BeFalse("CI failed on another commit");
        DebuggingWorkflow.RegressionReproducedOn(
                new Dictionary<string, object> { ["passed"] = false, ["ciConclusion"] = "failed", ["headSha"] = "r1" }, "r1")
            .Should().BeTrue("GitLab says failed");
        DebuggingWorkflow.RegressionReproducedOn(new Dictionary<string, object> { ["passed"] = false, ["ciConclusion"] = "failure" }, "r1")
            .Should().BeFalse("CI did not say which commit it ran on");
        DebuggingWorkflow.RegressionReproducedOn(
                new Dictionary<string, object> { ["passed"] = true, ["ciConclusion"] = "success", ["headSha"] = "r1" }, "r1")
            .Should().BeFalse("the test passed, so it does not reproduce the bug");
        DebuggingWorkflow.RegressionReproducedOn(
                new Dictionary<string, object> { ["passed"] = false, ["ciConclusion"] = "cancelled", ["headSha"] = "r1" }, "r1")
            .Should().BeFalse("a cancelled run may never have run the tests");
    }

    // ── The caller sees the real result ──

    [Test]
    public void EscalatedTerminal_CarriesReasonAndDetail_ResolvedCarriesTheFixCommit()
    {
        Find<SetOutput>("outputEscalatedReason").Should().NotBeNull();
        Find<SetOutput>("outputEscalatedDetail").Should().NotBeNull();
        Find<SetOutput>("outputFixCommitSha").Should().NotBeNull();
        Find<SetOutput>("outputRegressionTest").Should().NotBeNull();
    }

    [Test]
    public void IsResolved_OnlyOnSuccessTrue()
    {
        DebuggingWorkflow.IsResolved(new Dictionary<string, object> { ["success"] = true }).Should().BeTrue();
        DebuggingWorkflow.IsResolved(new Dictionary<string, object> { ["success"] = "True" }).Should().BeTrue();
        DebuggingWorkflow.IsResolved(new Dictionary<string, object> { ["success"] = false }).Should().BeFalse();
        DebuggingWorkflow.IsResolved(new Dictionary<string, object>()).Should().BeFalse();
        DebuggingWorkflow.IsResolved(null).Should().BeFalse();
    }

    [Test]
    public void DescribeEscalation_GivesReasonAndDetail()
    {
        DebuggingWorkflow.DescribeEscalation(new Dictionary<string, object>
        {
            ["success"] = false,
            ["escalationReason"] = DebugFixRun.Reason.NoCommit,
            ["escalationDetail"] = "the fix run committed nothing to the branch",
        }).Should().Be("fix-no-commit: the fix run committed nothing to the branch");
        DebuggingWorkflow.DescribeEscalation(null).Should().Contain("no result");
        DebuggingWorkflow.DescribeEscalation(new Dictionary<string, object> { ["success"] = false }).Should().Contain("without a reason");
    }

    // ── #11 — durable context-collection timeout bounds the Fork/Join ──

    [Test]
    public void ContextCollection_HasDurableTimeoutGuard_RacingTheCollectors()
    {
        Find<ContextCollectionTimeoutActivity>("contextTimeout").Should().NotBeNull(
            "a durable DelayFor-based timeout must bound the context Fork/Join (AC4, #11)");

        // The timeout is a fork branch.
        HasConnection("contextFork", "contextTimeout", "Timeout").Should().BeTrue();
        // On timeout it funnels through the gate (proceed with partial context).
        HasConnection("contextTimeout", "contextGatherGate", "TimedOut").Should().BeTrue();
        // The WaitAll join also funnels through the gate.
        HasConnection("contextJoin", "contextGatherGate").Should().BeTrue();
        // The gate proceeds to serialization on the first arrival.
        HasConnection("contextGatherGate", "joinLog", "True").Should().BeTrue();
    }

    // ── #12 — graph-enforced loop bound ──

    [Test]
    public void LoopBound_IsGraphEnforced_OnIterationIncrement()
    {
        Find<FlowDecision>("iterationsExhausted").Should().NotBeNull(
            "the iteration cap must be an explicit graph FlowDecision, not only internal to SelectHypothesis (#12)");
        HasConnection("incrementIteration", "iterationsExhausted").Should().BeTrue();
        // Exhausted -> escalate; within budget -> a new diagnosis, which knows what was tried.
        HasConnection("iterationsExhausted", "setMaxIterationsReason", "True").Should().BeTrue();
        HasConnection("setMaxIterationsReason", "compileReport").Should().BeTrue();
        HasConnection("iterationsExhausted", "dispatchDiagnosis", "False").Should().BeTrue();
    }

    // ── #8 — DCB events at graph boundaries ──

    [Test]
    public void EmitsDcbEvents_AtAllGraphBoundaries()
    {
        var emitters = WorkflowTestHelper.GetAllActivities(_flowchart)
            .OfType<EmitDebugEventActivity>()
            .ToList();
        emitters.Should().HaveCountGreaterThanOrEqualTo(8,
            "DEBUG.* events must be emitted at session-start, diagnosis, hypothesis-selected, "
            + "fix-attempted, tests-passed/failed, resolved and escalated (#8)");

        new[]
        {
            "emitSessionStarted", "emitDiagnosisSuccess", "emitDiagnosisFailed",
            "emitHypothesisSelected", "emitFixAttempted", "emitTestsPassed",
            "emitTestsFailed", "emitResolved", "emitEscalated",
        }.Should().OnlyContain(id => Find<EmitDebugEventActivity>(id) != null);
    }

    // ── #10 — tenantId is threaded into the agent runs and the testing-pipeline dispatches ──

    [Test]
    public void AgentRuns_ThreadTenantId()
    {
        Run("applyFix").TenantId.Should().NotBeNull("the fix run is dispatched in the tenant's scope (#10)");
        Run("writeRegressionTest").TenantId.Should().NotBeNull();
    }

    [Test]
    public void RunTests_ThreadsTenantId()
    {
        var runTests = Find<DispatchWorkflow>("runTests");
        runTests.Should().NotBeNull();
        runTests!.Input.Should().NotBeNull("runTests must forward a tenantId in its testing-pipeline input (#10)");
    }

    [Test]
    public void DeclaresTenantIdVariable_NamedForMediatedResolution()
    {
        // MediatedLlmText.ResolveTenantId reads the "TenantId" workflow variable.
        _builder.Object.Variables.Should().Contain(v => v.Name == "TenantId",
            "the workflow must declare a TenantId variable so the mediated call-LLM resolves tenant scope (#10)");
    }

    // ── Sanity: definition id is stable ──

    [Test]
    public void DefinitionId_IsDebugging()
    {
        _builder.Object.DefinitionId.Should().Be("debugging");
    }
}
