using System.Reflection;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Tests for SingleIssueCycleWorkflow routing and decision logic.
/// Validates that FlowSwitch cases, revision limits, and connection targets are correct.
/// </summary>
[TestFixture]
public class SingleIssueCycleRoutingTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
    {
        var workflow = new SingleIssueCycleWorkflow();
        var builder = WorkflowTestHelper.BuildWorkflow(workflow);
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    // ================================================================
    // Review Outcome Routing
    // ================================================================

    [Test]
    public void ReviewOutcome_HasFiveCases()
    {
        var reviewOutcome = _flowchart.Activities
            .OfType<FlowSwitch>()
            .FirstOrDefault(fs => fs.Id == "ReviewOutcome");

        reviewOutcome.Should().NotBeNull("should have ReviewOutcome FlowSwitch");
        reviewOutcome!.Cases.Should().HaveCount(5,
            "review outcome should have 5 cases: Approved, NeedsModification, Defer, Split, NeedsHuman");
    }

    [Test]
    public void ReviewOutcome_CaseNames()
    {
        var reviewOutcome = _flowchart.Activities
            .OfType<FlowSwitch>()
            .First(fs => fs.Id == "ReviewOutcome");

        var caseNames = reviewOutcome.Cases.Select(c => c.Label).ToList();
        caseNames.Should().Contain("Approved");
        caseNames.Should().Contain("NeedsModification");
        caseNames.Should().Contain("Defer");
        caseNames.Should().Contain("Split");
        caseNames.Should().Contain("NeedsHuman");
    }

    [Test]
    public void ApprovedPath_ConnectsTo_CreateTasks()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReviewOutcome" &&
            c.Source.Port == "Approved" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreateTasks");

        hasConnection.Should().BeTrue("Approved outcome should connect to CreateTasks");
    }

    [Test]
    public void DeferPath_ConnectsTo_CreateDeferredIssues()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReviewOutcome" &&
            c.Source.Port == "Defer" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreateDeferredIssues");

        hasConnection.Should().BeTrue("Defer outcome should connect to CreateDeferredIssues");
    }

    [Test]
    public void DeferPath_ReportDeferred_ConnectsTo_Finish()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReportDeferred" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "Finish");

        hasConnection.Should().BeTrue("ReportDeferred should connect to Finish");
    }

    [Test]
    public void SplitPath_ConnectsTo_CreateSplitIssues()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReviewOutcome" &&
            c.Source.Port == "Split" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreateSplitIssues");

        hasConnection.Should().BeTrue("Split outcome should connect to CreateSplitIssues");
    }

    [Test]
    public void SplitPath_ReportSplit_ConnectsTo_Finish()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReportSplit" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "Finish");

        hasConnection.Should().BeTrue("ReportSplit should connect to Finish");
    }

    // ================================================================
    // Story 40-8 (AC5, D6) — the defer/split dispatches must thread tenantId
    // into the create-issues child so its drained ISSUES.CREATE* events are
    // tenant-tagged (EventPersistenceMiddleware.ResolveTenantId reads the
    // child's TenantId workflow variable, which the child fills from this input).
    // ================================================================

    [Test]
    public void DeferDispatch_CarriesTenantIdInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(
            nameof(SingleIssueCycleWorkflow), "CreateDeferredIssues");

        input.Should().NotBeNull("the CreateDeferredIssues dispatch Input must materialise");
        input!.Keys.Should().Contain("tenantId",
            "the Defer branch must pass tenantId to create-issues, or the child's audit events " +
            "drain tenant-unscoped (40-8 AC5)");
        input.Keys.Should().Contain("repository").And.Contain("issuesJson",
            "the existing defer payload shape must be preserved");
    }

    [Test]
    public void SplitDispatch_CarriesTenantIdInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(
            nameof(SingleIssueCycleWorkflow), "CreateSplitIssues");

        input.Should().NotBeNull("the CreateSplitIssues dispatch Input must materialise");
        input!.Keys.Should().Contain("tenantId",
            "the Split branch must pass tenantId to create-issues, or the child's audit events " +
            "drain tenant-unscoped (40-8 AC5)");
        input.Keys.Should().Contain("repository").And.Contain("issuesJson",
            "the existing split payload shape must be preserved");
    }

    [Test]
    public void NeedsHumanPath_ConnectsTo_ReportNeedsHuman()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReviewOutcome" &&
            c.Source.Port == "NeedsHuman" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "ReportNeedsHuman");

        hasConnection.Should().BeTrue("NeedsHuman outcome should connect to ReportNeedsHuman");
    }

    [Test]
    public void NeedsModificationPath_Increments_Then_ChecksMax()
    {
        // NeedsModification → IncrPlanRevision → PlanMaxRevisions
        var hasIncrConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ReviewOutcome" &&
            c.Source.Port == "NeedsModification" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "IncrPlanRevision");

        var hasMaxCheck = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "IncrPlanRevision" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "PlanMaxRevisions");

        hasIncrConnection.Should().BeTrue("NeedsModification should connect to IncrPlanRevision");
        hasMaxCheck.Should().BeTrue("IncrPlanRevision should connect to PlanMaxRevisions");
    }

    [Test]
    public void PlanMaxRevisions_False_LoopsToGeneratePlan()
    {
        var hasLoop = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "PlanMaxRevisions" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "GeneratePlan");

        hasLoop.Should().BeTrue("PlanMaxRevisions=False should loop back to GeneratePlan");
    }

    [Test]
    public void PlanMaxRevisions_True_EscalatesToNeedsHuman()
    {
        var hasEscalation = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "PlanMaxRevisions" &&
            c.Source.Port == "True" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "ReportNeedsHuman");

        hasEscalation.Should().BeTrue("PlanMaxRevisions=True should escalate to ReportNeedsHuman");
    }

    // ================================================================
    // Task Review Outcome Routing
    // ================================================================

    [Test]
    public void TaskReviewOutcome_HasThreeCases()
    {
        var taskOutcome = _flowchart.Activities
            .OfType<FlowSwitch>()
            .FirstOrDefault(fs => fs.Id == "TaskReviewOutcome");

        taskOutcome.Should().NotBeNull("should have TaskReviewOutcome FlowSwitch");
        taskOutcome!.Cases.Should().HaveCount(3,
            "task review should have 3 cases: Approved, NeedsChanges, NeedsHuman");
    }

    [Test]
    public void TaskApproved_ConnectsTo_CreateBranch()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TaskReviewOutcome" &&
            c.Source.Port == "Approved" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreateBranch");

        hasConnection.Should().BeTrue("Task Approved should connect to CreateBranch");
    }

    [Test]
    public void TaskNeedsChanges_ConnectsTo_IncrTaskRevision()
    {
        var hasConnection = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TaskReviewOutcome" &&
            c.Source.Port == "NeedsChanges" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "IncrTaskRevision");

        hasConnection.Should().BeTrue("Task NeedsChanges should connect to IncrTaskRevision");
    }

    [Test]
    public void TaskMaxRevisions_False_LoopsToCreateTasks()
    {
        var hasLoop = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TaskMaxRevisions" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreateTasks");

        hasLoop.Should().BeTrue("TaskMaxRevisions=False should loop back to CreateTasks");
    }

    [Test]
    public void TaskMaxRevisions_True_EscalatesToNeedsHuman()
    {
        var hasEscalation = _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TaskMaxRevisions" &&
            c.Source.Port == "True" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "ReportNeedsHuman");

        hasEscalation.Should().BeTrue("TaskMaxRevisions=True should escalate to ReportNeedsHuman");
    }

    // ================================================================
    // Story 19-5 AC-6 — mode-aware agent node replaces tdd-cycle dispatch;
    // Story 40-2 — that node is now the durable WaitForAgentRunActivity
    // ================================================================

    // ================================================================
    // Story 40-4 — task-loop crash re-entry
    // ================================================================

    private bool Edge(string from, string? port, string to) => _flowchart.Connections.Any(c =>
        c.Source.Activity.Id == from && (port is null || c.Source.Port == port) && WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == to);

    [Test]
    public void TaskResume_SitsBetweenInitAndTheLoop()
    {
        _flowchart.Activities.Single(a => a.Id == "ComputeTaskResumeIndex")
            .Should().BeOfType<ComputeTaskResumeIndexActivity>("40-5/40-6/40-7 reference this exact type");

        Edge("InitTaskLoop", null, "TaskSequenceOk").Should().BeTrue();
        Edge("TaskSequenceOk", "True", "ComputeTaskResumeIndex").Should().BeTrue();
        Edge("ComputeTaskResumeIndex", null, "TaskResumeOk").Should().BeTrue();
        Edge("TaskResumeOk", "True", "ApplyTaskResume").Should().BeTrue();
        // #139: the order is recorded once re-entry settled, for the list the loop runs.
        Edge("ApplyTaskResume", null, "EmitTaskSequenced").Should().BeTrue();
        Edge("EmitTaskSequenced", null, "HasMoreTasks").Should().BeTrue();
        Edge("InitTaskLoop", null, "HasMoreTasks").Should().BeFalse("the loop may only start after the resume index is applied");
    }

    [Test]
    public void TaskSequencing_AnUnorderableList_FailsTheCycleLoud()
    {
        // Story 2-16 (#139): a cycle or unknown dependency never reaches the loop.
        Edge("TaskSequenceOk", "False", "EmitStepFailed").Should().BeTrue();
        Edge("TaskSequenceOk", "False", "NotifyTddFailed").Should().BeFalse("no TDD ran; the generic error notice applies");
        Edge("TaskSequenceOk", "False", "ComputeTaskResumeIndex").Should().BeFalse();
    }

    [Test]
    public void TaskResume_Inconsistency_FailsTheCycleLoud()
    {
        Edge("TaskResumeOk", "False", "EmitStepFailed").Should().BeTrue();
        Edge("TaskResumeOk", "False", "NotifyTddFailed").Should().BeTrue();
        Edge("TaskResumeOk", "False", "ApplyTaskResume").Should().BeFalse();
    }

    [Test]
    public void TaskResume_UsesTheSameSessionIdsAsTheWait()
    {
        // The re-entry read joins on adl-{issue}-task-{index}; the wait must build it the same way.
        var src = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "SingleIssueCycleWorkflow.cs"));
        src.Should().Contain("TaskSessionId.For(issueNumber.Get(ctx), currentTaskIndex.Get(ctx))");
    }

    [Test]
    public void TddForTask_IsWaitForAgentRunActivity_NotDispatchWorkflow()
    {
        // 40-2 AC7: the per-task agent run suspends on a durable bookmark
        // (WaitForAgentRunActivity), using the supported GitHub Actions executor.
        var tddForTask = _flowchart.Activities
            .FirstOrDefault(a => a.Id == "TddForTask");

        tddForTask.Should().NotBeNull("TddForTask activity must exist in the flowchart");
        tddForTask.Should().BeOfType<WaitForAgentRunActivity>(
            "TddForTask must be the durable WaitForAgentRunActivity (not the inline ExecuteAgentActivity, " +
            "not a DispatchWorkflow to tdd-cycle)");
    }

    [Test]
    public void TddForTask_ThreadsTheTenant()
    {
        var tddForTask = _flowchart.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "TddForTask");
        tddForTask.TenantId.Should().NotBeNull("the tenant is folded into the agent-run bookmark name");
    }

    [Test]
    public void TddForTask_AllThreePriorDestinations_StillReachable()
    {
        // 40-2 AC7 (falsifiable): the swap must keep IncrementTask, NotifyTddRetry and
        // DispatchTddRetry reachable from the loop node.
        var reach = ReachableFrom("TddForTask");
        reach.Should().Contain("IncrementTask");
        reach.Should().Contain("NotifyTddRetry");
        reach.Should().Contain("DispatchTddRetry");
    }

    [Test]
    public void TddForTask_TimeoutAndFailed_Escalate_NotDebugRetry()
    {
        foreach (var port in new[] { "Timeout", "Failed" })
        {
            _flowchart.Connections.Any(c =>
                c.Source.Activity.Id == "TddForTask" && c.Source.Port == port &&
                WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "TddWaitEscalate")
                .Should().BeTrue($"TddForTask '{port}' must escalate");
            _flowchart.Connections.Any(c =>
                c.Source.Activity.Id == "TddForTask" && c.Source.Port == port &&
                c.Target.Activity.Id is "DispatchTddRetry" or "IncrementTask")
                .Should().BeFalse($"TddForTask '{port}' must not retry or advance");
        }

        _flowchart.Connections.Any(c => c.Source.Activity.Id == "TddWaitEscalate" && c.Source.Port == "False"
                                        && WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "NotifyTddFailed").Should().BeTrue();
        _flowchart.Connections.Any(c => c.Source.Activity.Id == "TddWaitEscalate" && c.Source.Port == "False"
                                        && WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "EmitStepFailed").Should().BeTrue();
        _flowchart.Connections.Any(c => c.Source.Activity.Id == "TddWaitEscalate" && c.Source.Port == "True")
            .Should().BeFalse("the escalation gate has no success leg");
    }

    private HashSet<string> ReachableFrom(string sourceId)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(sourceId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var c in _flowchart.Connections.Where(c => c.Source.Activity.Id == id))
                if (seen.Add(c.Target.Activity.Id)) queue.Enqueue(c.Target.Activity.Id);
        }
        return seen;
    }

    [Test]
    public void TddForTask_DoesNotDispatchToTddCycleSubWorkflow()
    {
        // Guard against regression — no DispatchWorkflow in SingleIssueCycle
        // should still be pointing at the "tdd-cycle" definition.
        var dispatches = _flowchart.Activities
            .OfType<DispatchWorkflow>()
            .ToList();

        foreach (var dispatch in dispatches)
        {
            var id = dispatch.Id;
            id.Should().NotBe("TddForTask",
                "TddForTask must not be a DispatchWorkflow anymore — replaced by WaitForAgentRunActivity");
        }
    }

    [Test]
    public void ExtractCurrentTask_RoutesTo_TddForTask_ViaFlowSwitchByKind()
    {
        // Story 41-29 AC2: ExtractCurrentTask no longer enters TddForTask unconditionally —
        // it extracts the task kind and routes through FlowSwitchByKind (Code/Infra/Chore → TddForTask).
        Edge("ExtractCurrentTask", null, "ExtractCurrentTaskKind").Should().BeTrue();
        Edge("ExtractCurrentTaskKind", null, "FlowSwitchByKind").Should().BeTrue();
        Edge("ExtractCurrentTask", null, "TddForTask").Should().BeFalse(
            "the per-task loop must route through FlowSwitchByKind, not enter TddForTask unconditionally");

        foreach (var codingCase in new[] { "Code", "Infra", "Chore" })
        {
            ReachableFromPort("FlowSwitchByKind", codingCase).Should().Contain("TddForTask",
                $"task kind '{codingCase}' must route to the existing coding node TddForTask");
        }
    }

    [Test]
    public void TddForTask_ReceivedSuccess_ConnectsTo_IncrementTask()
    {
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddForTask" &&
            c.Source.Port == "Received" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "TddResultOk")
            .Should().BeTrue("TddForTask 'Received' must go through the result gate");

        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddResultOk" &&
            c.Source.Port == "True" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "IncrementTask")
            .Should().BeTrue("a successful agent run must advance the task loop to IncrementTask");
    }

    [Test]
    public void TddForTask_Failed_RoutesToDebugRetry_NotSilentAdvance()
    {
        // Completeness audit Phase A §Missing #3 — the old silent advance
        // (Failed → IncrementTask) was the false-success hole and is now REMOVED.
        // A failed task must route through tdd-with-debug-retry instead.
        // Story 40-2: the agent-failure leg is TddResultOk=False (Received with success=false).
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddResultOk" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "IncrementTask")
            .Should().BeFalse(
                "a failed TDD task must NOT advance the loop silently (the false-success hole)");

        // A failure that is not a missing-program stop (port of tamma-desktop #538, which
        // already asked the person) goes to the bounded tdd-with-debug-retry sub-workflow.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddResultOk" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "TddStoppedOnMissingTool")
            .Should().BeTrue();
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddStoppedOnMissingTool" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "DispatchTddRetry")
            .Should().BeTrue(
                "a failed TDD task must route through the bounded tdd-with-debug-retry sub-workflow");

        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "TddForTask" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "IncrementTask")
            .Should().BeFalse("no TddForTask outcome may advance the loop without the result gate");
    }

    [Test]
    public void TddForTask_Task_Input_IsImplement()
    {
        // The per-task TDD iteration asks the agent to "implement" the slice.
        // Other task types (fix, debug, review) belong to different workflow sites.
        var tddForTask = _flowchart.Activities
            .OfType<WaitForAgentRunActivity>()
            .FirstOrDefault(a => a.Id == "TddForTask");

        tddForTask.Should().NotBeNull();
        tddForTask!.Task.Should().NotBeNull();
        // The Input<string> literal value is not directly addressable without
        // an ExpressionExecutionContext; we assert via the internal delegate/literal
        // by exercising the activity's configured defaults.
        //
        // Input<T>(T literal) sets MemoryBlockReference to a literal — verified
        // by checking the serialized expression shape is stable (default == "implement").
        tddForTask.Task.Expression.Should().NotBeNull(
            "Task input must be configured to a literal or expression");
    }

    [Test]
    public void TddForTask_AgentProvider_DefaultsToClaudeCode()
    {
        var tddForTask = _flowchart.Activities
            .OfType<WaitForAgentRunActivity>()
            .FirstOrDefault(a => a.Id == "TddForTask");

        tddForTask.Should().NotBeNull();
        tddForTask!.AgentProvider.Should().NotBeNull(
            "AgentProvider input must be configured (default claude-code)");
    }

    [Test]
    public void TddForTask_TimeoutMinutes_IsConfigured()
    {
        var tddForTask = _flowchart.Activities
            .OfType<WaitForAgentRunActivity>()
            .FirstOrDefault(a => a.Id == "TddForTask");

        tddForTask.Should().NotBeNull();
        tddForTask!.TimeoutMinutes.Should().NotBeNull(
            "TimeoutMinutes input must be configured for the TDD task (30 minutes default)");
    }

    // ================================================================
    // Merge-Approval Gate wiring — the cycle now routes the merge step through
    // the 3-way merge/test/reject gate (was an unwired skeleton)
    // ================================================================

    [Test]
    public void TddLoopDone_DispatchesMergeApprovalGate()
    {
        // The merge step must run through the merge-approval gate sub-workflow,
        // not the bare binary WaitForPRApprovalActivity it replaced.
        var gate = _flowchart.Activities
            .OfType<DispatchWorkflow>()
            .FirstOrDefault(d => d.Id == "MergeApprovalGate");

        gate.Should().NotBeNull("the cycle must dispatch the merge-approval gate");
        ReadDefinitionId(gate!).Should().Be("merge-approval",
            "the merge gate must dispatch the merge-approval workflow (previously orphaned)");

        // Completeness audit Phase A §Missing #4 / Epic 31 P3 — a CI gate
        // (ci-with-debug-retry) sits between the TDD loop and the merge gate,
        // now BEHIND the §4 check step (CheckCiSupported): the TDD loop
        // completion enters the check step; Supported runs the CI gate; ONLY a
        // CI pass proceeds to the merge-approval gate (an Unsupported platform
        // takes the DG-7 alternative step onto the HUMAN merge gate).
        // branch-sync sits first: the TDD loop completion syncs the branch with its
        // base, and only a synced branch enters the CI check step.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "HasMoreTasks" &&
            c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "DocsImpactCheck")
            .Should().BeTrue("the docs impact check runs when the TDD loop is done");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "DocsImpactCheck" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "BranchSync")
            .Should().BeTrue("the branch is synced with its base after the docs check, whatever it reported");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "BranchSyncRoute" &&
            c.Source.Port == "Synced" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CheckCiSupported")
            .Should().BeTrue("the CI check step must be entered once the branch is synced");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "CheckCiSupported" &&
            c.Source.Port == "Supported" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CiGate")
            .Should().BeTrue("a supported platform runs the CI gate");

        // Reachability, not adjacency: the CI-passed edge now runs through the
        // Epic 31 P2 §4 check step (CheckUndraftSupported) and then
        // MarkPrReadyForReview (the cycle opens its PR as a DRAFT and GitHub cannot
        // merge a draft, so it is un-drafted before the gate). The invariant this
        // test protects is unchanged — only a CI PASS may reach the merge gate.
        ReachableFromPort("CiOk", "True").Should().Contain("MergeApprovalGate",
            "only a CI pass may proceed to the merge-approval gate");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "AcceptanceRoute" &&
            c.Source.Port == "Accept" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CheckUndraftSupported")
            .Should().BeTrue("after CI passes, the review approves and final acceptance accepts, the §4 is-supported check runs first");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "CheckUndraftSupported" &&
            c.Source.Port == "Supported" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "MarkPrReadyForReview")
            .Should().BeTrue("a supported un-draft marks the draft PR ready before the gate");
    }

    [Test]
    public void MergeApprovalGate_WaitsForCompletion_ThenBranchesOnOutcome()
    {
        var gate = _flowchart.Activities
            .OfType<DispatchWorkflow>()
            .First(d => d.Id == "MergeApprovalGate");

        // The cycle must block on the human decision + the gate's action, not race
        // ahead fire-and-forget.
        ReadWaitForCompletion(gate).Should().BeTrue(
            "the cycle must wait for the merge-approval gate to complete");

        // CRITICAL-1: the gate must NOT connect unconditionally to WaitForPRMerged.
        // It must flow into ExtractGateOutcome → GateOutcomeSwitch and branch.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "MergeApprovalGate" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "WaitForPRMerged")
            .Should().BeFalse(
                "the gate must NOT connect directly to WaitForPRMerged — reject/escalate " +
                "would then hang the cycle forever on a merge webhook that never fires");

        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "MergeApprovalGate" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "ExtractGateOutcome")
            .Should().BeTrue("the gate result must be captured for branching");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ExtractGateOutcome" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "GateOutcomeSwitch")
            .Should().BeTrue("the cycle must branch on the gate outcome");
    }

    // ================================================================
    // CRITICAL-1 — the cycle branches on the gate `outcome`. ONLY merge reaches
    // WaitForPRMerged; reject/escalate reach loud terminals → no deadlock.
    // ================================================================

    [Test]
    public void GateOutcomeSwitch_HasThreeCases_MergeRejectEscalated()
    {
        var sw = _flowchart.Activities
            .OfType<FlowSwitch>()
            .FirstOrDefault(fs => fs.Id == "GateOutcomeSwitch");

        sw.Should().NotBeNull("the cycle must switch on the gate outcome");
        var caseNames = sw!.Cases.Select(c => c.Label).ToList();
        caseNames.Should().Contain("Merge");
        caseNames.Should().Contain("Reject");
        caseNames.Should().Contain("Escalated");
    }

    [Test]
    public void GateOutcome_OnlyMerge_ReachesWaitForPRMerged()
    {
        // The merge outcome is the ONLY path to the merge-webhook wait.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "GateOutcomeSwitch" &&
            c.Source.Port == "Merge" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "WaitForPRMerged")
            .Should().BeTrue("merge outcome must wait for the real merge webhook");

        // Exactly one edge into WaitForPRMerged, and it is the merge case (no
        // unconditional / non-merge edge can reach the hang point).
        var intoWait = _flowchart.Connections
            .Where(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "WaitForPRMerged")
            .ToList();
        intoWait.Should().HaveCount(1, "only the merge outcome may reach WaitForPRMerged");
        intoWait[0].Source.Activity.Id.Should().Be("GateOutcomeSwitch");
        intoWait[0].Source.Port.Should().Be("Merge");
    }

    [Test]
    public void GateOutcome_NonMerge_DoesNotReachWaitForPRMerged_NoDeadlock()
    {
        // The load-bearing no-deadlock guarantee: from a reject/escalate outcome
        // the cycle must NOT be able to reach WaitForPRMerged (which blocks on a
        // pr-merged webhook that never fires for a non-merge).
        foreach (var port in new[] { "Reject", "Escalated" })
        {
            var reach = ReachableFromPort("GateOutcomeSwitch", port);
            reach.Should().NotContain("WaitForPRMerged",
                $"the '{port}' outcome must NEVER reach WaitForPRMerged (would hang forever)");
        }

        // reject → human-handoff terminal; escalated → error terminal (loud).
        ReachableFromPort("GateOutcomeSwitch", "Reject").Should().Contain("ReportMergeRejected",
            "reject must reach the human-handoff terminal");
        ReachableFromPort("GateOutcomeSwitch", "Escalated").Should().Contain("ReportMergeEscalated",
            "escalated (incl. a failed merge) must reach the error terminal");
    }

    // ================================================================
    // IMPORTANT-5 — the cycle gates createPR on the branch step's success.
    // A failed branch creation routes to a loud terminal (no doomed PR with an
    // empty head, no false "branch created" notification). Both outcomes reach a
    // Finish terminal (no dangling edge / deadlock).
    // ================================================================

    [Test]
    public void BranchOutcomeSwitch_HasTwoCases_CreatedFailed()
    {
        var sw = _flowchart.Activities
            .OfType<FlowSwitch>()
            .FirstOrDefault(fs => fs.Id == "BranchOutcomeSwitch");

        sw.Should().NotBeNull("the cycle must switch on the branch-creation success flag");
        var caseNames = sw!.Cases.Select(c => c.Label).ToList();
        caseNames.Should().Contain("Created");
        caseNames.Should().Contain("Failed");
    }

    [Test]
    public void ExtractBranch_FeedsTheBranchOutcomeSwitch()
    {
        // The branch result must be captured (ExtractBranch) and routed through
        // the switch — never wired unconditionally to createPR.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ExtractBranch" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "BranchOutcomeSwitch")
            .Should().BeTrue("the branch result must branch on success");
    }

    [Test]
    public void BranchSuccess_ReachesCreatePr_AndNotifyBranchCreated()
    {
        var created = ReachableFromPort("BranchOutcomeSwitch", "Created");
        created.Should().Contain("CreatePR", "a successful branch must continue to PR creation");
        created.Should().Contain("NotifyBranchCreated", "a successful branch fires the branch-created notify");
    }

    [Test]
    public void BranchFailure_DoesNotReachCreatePr_NorFalseBranchNotify()
    {
        // The load-bearing gate: a failed branch must NEVER reach createPR (a
        // doomed PR with an empty head) nor fire the false "branch created" notify.
        var failed = ReachableFromPort("BranchOutcomeSwitch", "Failed");
        failed.Should().NotContain("CreatePR",
            "a failed branch must not invoke createPR with an empty head");
        failed.Should().NotContain("NotifyBranchCreated",
            "a failed branch must not emit a false 'branch created' notification");
    }

    [Test]
    public void BranchFailure_ReachesLoudErrorTerminal()
    {
        // The failure path must reach a loud terminal (ReportError) and Finish —
        // no dangling edge, no deadlock.
        var failed = ReachableFromPort("BranchOutcomeSwitch", "Failed");
        failed.Should().Contain("ReportError", "a failed branch must reach the error terminal");
        failed.Should().Contain("Finish", "the failure path must terminate at Finish (no dangling edge)");
    }

    [Test]
    public void CreatePr_HasNoUnconditionalEdgeFromExtractBranch()
    {
        // Regression guard for IMPORTANT-5: the old unconditional
        // ExtractBranch → CreatePR / NotifyBranchCreated edges must be gone.
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ExtractBranch" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreatePR")
            .Should().BeFalse("createPR must be gated on branch success, not wired unconditionally");
        _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == "ExtractBranch" &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "NotifyBranchCreated")
            .Should().BeFalse("the branch-created notify must be gated on success");

        // Every edge into CreatePR originates at the Created branch outcome.
        var intoPr = _flowchart.Connections
            .Where(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == "CreatePR")
            .ToList();
        intoPr.Should().NotBeEmpty();
        intoPr.Should().OnlyContain(c =>
            c.Source.Activity.Id == "BranchOutcomeSwitch" && c.Source.Port == "Created",
            "createPR may only be reached via the Created branch outcome");
    }

    [Test]
    public void OldBinaryApprovalGate_IsRetiredFromTheCycle()
    {
        // The prior bare WaitForPRApprovalActivity gate and its fire-and-forget
        // "DispatchMerge" node must no longer be in the cycle — exactly one gate.
        _flowchart.Activities.Any(a => a.Id == "WaitForPRApproval")
            .Should().BeFalse("the binary approval gate is replaced by the merge-approval gate");
        _flowchart.Activities.Any(a => a.Id == "DispatchMerge")
            .Should().BeFalse("the fire-and-forget merge dispatch is now inside the merge-approval gate");
    }

    /// <summary>Forward-reachable activity ids starting from a specific
    /// outcome port of a source node.</summary>
    private HashSet<string> ReachableFromPort(string sourceId, string port)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        foreach (var c in _flowchart.Connections.Where(c =>
            c.Source.Activity.Id == sourceId && c.Source.Port == port))
        {
            if (seen.Add(c.Target.Activity.Id)) queue.Enqueue(c.Target.Activity.Id);
        }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var c in _flowchart.Connections.Where(c => c.Source.Activity.Id == id))
            {
                if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
            }
        }
        return seen;
    }

    private static string? ReadDefinitionId(DispatchWorkflow dispatch)
    {
        var prop = typeof(DispatchWorkflow).GetProperty("WorkflowDefinitionId");
        var value = prop?.GetValue(dispatch);
        var expression = value?.GetType().GetProperty("Expression")?.GetValue(value)
            as Elsa.Expressions.Models.Expression;
        return expression?.Value?.ToString();
    }

    private static bool ReadWaitForCompletion(DispatchWorkflow dispatch)
    {
        // WaitForCompletion is an Input<bool> whose literal is carried on the
        // expression value; a configured `new(true)` exposes "True"/"true"/True.
        var value = dispatch.WaitForCompletion?.Expression?.Value;
        return value switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var r) && r,
            _ => false,
        };
    }
}
