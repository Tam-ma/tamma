using System.Reflection;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Policy;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Deploy;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-31 — <c>emergency-rollback</c> rolls production back to the last known-good release.
/// It is an execution workflow (like <c>deployment-pipeline</c>), not a document producer: it
/// dispatches the existing <c>(devops, rollback)</c> cell and produces no document.
/// </summary>
[TestFixture]
public class EmergencyRollbackWorkflowStructureTests
{
    private static FlowGraph Graph() => new(new EmergencyRollbackWorkflow());

    [Test]
    public void DefinitionId_AndGateKey()
    {
        EmergencyRollbackWorkflow.DefinitionId.Should().Be("emergency-rollback");
        EmergencyRollbackWorkflow.RollbackActionKey.Should().Be("effect:deploy.rollback");
        Graph().Activity<CheckActionGateActivity>("CheckRollbackGate")
            .ActionKey.Expression!.Value.Should().Be("effect:deploy.rollback");
    }

    [Test]
    public void HasNoFinish_EveryExitIsATypedStatus()
    {
        var g = Graph();
        g.Flowchart.Activities.OfType<Finish>().Should().BeEmpty();
        g.Has("OutputResult").Should().BeTrue();
        g.Targets("OutputResult").Should().BeEmpty("the output is the only end");
    }

    [Test]
    public void DispatchesOnlyTheRollbackCell_ThroughTheMediatedLlmCall()
    {
        var dispatches = Graph().Flowchart.Activities.OfType<DispatchWorkflow>().ToList();
        dispatches.Should().ContainSingle();
        dispatches[0].Id.Should().Be("RollbackProd");
        dispatches[0].WorkflowDefinitionId.Expression!.Value.Should().Be("llm-call");
    }

    [Test]
    public void TheDispatch_NamesDevopsRollback_AndCarriesTheResolvedTarget()
    {
        var input = EmergencyRollbackWorkflow.BuildRollbackDispatchInput(
            tenantId: "t-1", repository: "acme/shop", fromRef: "ccc", targetRef: "bbb", targetTag: "v1.4.0", reason: "checkout broken");

        input["role"].Should().Be(AgentRole.Devops.ToWire());
        input["action"].Should().Be(AgentAction.Rollback.ToWire());
        input["enableTools"].Should().Be(true);
        var vars = (IDictionary<string, object>)input["variables"];
        vars["stage"].Should().Be("production");
        vars["operation"].Should().Be("rollback");
        vars["targetRef"].Should().Be("bbb");
        vars["targetTag"].Should().Be("v1.4.0");
        vars["mergeSha"].Should().Be("ccc", "the prompt's change block names the release being rolled back");
        vars["reason"].Should().Be("checkout broken");
        vars["repository"].Should().Be("acme/shop");
    }

    [Test]
    public void ResumeBehavior_SuspendsOnTheRollbackApproval()
    {
        var decl = typeof(EmergencyRollbackWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>();
        decl.Should().NotBeNull();
        decl!.Mode.Should().Be(ResumeMode.BookmarkSuspend);
        decl.SuspendActivities.Should().Equal(typeof(WaitForRollbackApprovalActivity));
    }

    [Test]
    public void AnUnresolvedTarget_StopsBeforeAnyGateOrRollback()
    {
        var g = Graph();
        g.HasEdge("TargetRefValid", "ResolveTarget", "True").Should().BeTrue();
        g.HasEdge("ResolveTarget", "TargetResolved", ResolveLastKnownGoodReleaseActivity.OutcomeDone).Should().BeTrue();
        g.HasEdge("TargetResolved", "SetNoTarget", "False").Should().BeTrue();
        var afterNoTarget = g.Reachable("TargetResolved", "False");
        afterNoTarget.Should().Contain("OutputResult");
        afterNoTarget.Should().NotContain(new[] { "CheckRollbackGate", "WaitRollbackApproval", "EmitRollbackStarted", "RollbackProd" });
    }

    [Test]
    public void AMalformedTarget_StopsBeforeAnyGateOrRollback()
    {
        var g = Graph();
        g.HasEdge("ReadInputs", "TargetRefValid").Should().BeTrue();
        g.HasEdge("TargetRefValid", "ResolveTarget", "True").Should().BeTrue();
        g.HasEdge("TargetRefValid", "SetInvalidTarget", "False").Should().BeTrue();
        var after = g.Reachable("TargetRefValid", "False");
        after.Should().Contain("OutputResult");
        after.Should().NotContain(new[] { "CheckRollbackGate", "WaitRollbackApproval", "EmitRollbackStarted", "RollbackProd" });
    }

    [Test]
    public void EveryTarget_IsCheckedAgainstTheHistory_AndItsRefsCheckedAgain_BeforeTheGate()
    {
        // Review H1/M1: a given target also goes through the lookup (so the release rolled away
        // from is named), and refs read back from the history are checked like caller input.
        var g = Graph();
        g.Has("HasExplicitTarget").Should().BeFalse();
        g.HasEdge("TargetResolved", "ResolvedRefsSafe", "True").Should().BeTrue();
        g.Sources("CheckRollbackGate").Where(x => !x.EndsWith("Join")).Should().Equal("ResolvedRefsSafe");
        g.HasEdge("ResolvedRefsSafe", "CheckRollbackGate", "True").Should().BeTrue();
        var unsafeRefs = g.Reachable("ResolvedRefsSafe", "False");
        unsafeRefs.Should().Contain("OutputResult");
        unsafeRefs.Should().NotContain(new[] { "CheckRollbackGate", "WaitRollbackApproval", "EmitRollbackStarted", "RollbackProd" });
    }

    [Test]
    public void AfterApproval_TheLiveReleaseIsReadAgain_AndAChangeRollsNothingBack()
    {
        // Review M2: the approval can take up to two hours.
        var g = Graph();
        g.Sources("RecheckLiveRelease").Should().Equal("EmitRollbackApproved");
        g.HasEdge("RecheckLiveRelease", "StillLive", CheckLiveReleaseActivity.OutcomeDone).Should().BeTrue();
        g.HasEdge("StillLive", "EmitRollbackStarted", "True").Should().BeTrue();
        var changed = g.Reachable("StillLive", "False");
        changed.Should().Contain("EmitRollbackRejected").And.Contain("OutputResult");
        changed.Should().NotContain(new[] { "EmitRollbackStarted", "RollbackProd" });
    }

    [Test]
    public void TheGate_WiresEveryOutcome_AndADenialRollsNothingBack()
    {
        var g = Graph();
        g.Ports("CheckRollbackGate").Should().BeEquivalentTo(CheckActionGateActivity.Edges);
        g.HasEdge("CheckRollbackGate", "EmitApprovalRequested", CheckActionGateActivity.EdgeAutomated).Should().BeTrue();
        g.HasEdge("CheckRollbackGate", "EmitApprovalRequested", CheckActionGateActivity.EdgeRequiresHuman).Should().BeTrue();
        g.HasEdge("CheckRollbackGate", "SetGateDenied", CheckActionGateActivity.EdgeDenied).Should().BeTrue();
        g.Reachable("CheckRollbackGate", CheckActionGateActivity.EdgeDenied)
            .Should().NotContain("RollbackProd").And.Contain("EmitRollbackRejected").And.Contain("OutputResult");
    }

    [Test]
    public void TheRollbackRuns_OnlyAfterAPersonApproves_WhateverTheGateOrTheInputSays()
    {
        // A production rollback always goes to a person. There is no input that turns the wait
        // off: chat and the orchestrator can start this workflow with any input they like.
        var g = Graph();
        g.Sources("RollbackProd").Should().Equal("EmitRollbackStarted");
        g.Sources("EmitRollbackStarted").Where(x => !x.EndsWith("Join")).Should().Equal("StillLive");
        g.Sources("EmitRollbackApproved").Should().Equal("WaitRollbackApproval");
        g.HasEdge("WaitRollbackApproval", "EmitRollbackApproved", WaitForRollbackApprovalActivity.OutcomeApprove).Should().BeTrue();
        g.Has("NeedsApproval").Should().BeFalse();
        WorkflowTestHelper.BuildWorkflow(new EmergencyRollbackWorkflow()).Object.Variables
            .Select(v => v.Name).Should().NotContain("RequireApproval");
    }

    [Test]
    public void TheApprovalWait_IsAnnounced_AndEveryNonApprovalEndsRejectedWithoutRollingBack()
    {
        var g = Graph();
        g.HasEdge("CheckRollbackGate", "EmitApprovalRequested", CheckActionGateActivity.EdgeAutomated).Should().BeTrue();
        g.HasEdge("EmitApprovalRequested", "WaitRollbackApproval").Should().BeTrue();
        g.Ports("WaitRollbackApproval").Should().BeEquivalentTo(new[]
        {
            WaitForRollbackApprovalActivity.OutcomeApprove,
            WaitForRollbackApprovalActivity.OutcomeReject,
            WaitForRollbackApprovalActivity.OutcomeTimedOut,
        });
        foreach (var port in new[] { WaitForRollbackApprovalActivity.OutcomeReject, WaitForRollbackApprovalActivity.OutcomeTimedOut })
        {
            g.Reachable("WaitRollbackApproval", port).Should()
                .Contain("EmitRollbackRejected", $"{port} must be loud")
                .And.Contain("OutputResult")
                .And.NotContain("RollbackProd");
        }
        g.HasEdge("WaitRollbackApproval", "SetRejected", WaitForRollbackApprovalActivity.OutcomeReject).Should().BeTrue();
        g.HasEdge("WaitRollbackApproval", "SetApprovalTimedOut", WaitForRollbackApprovalActivity.OutcomeTimedOut).Should().BeTrue();
    }

    [Test]
    public void TheRollbackResult_IsParsedFailClosed_AndBothEndsAreLoud()
    {
        var g = Graph();
        g.HasEdge("RollbackProd", "ExtractRollback").Should().BeTrue();
        g.HasEdge("ExtractRollback", "RollbackOk").Should().BeTrue();
        g.HasEdge("RollbackOk", "EmitRollbackSuccess", "True").Should().BeTrue();
        g.HasEdge("RollbackOk", "EmitRollbackFailed", "False").Should().BeTrue();
        g.Reachable("RollbackOk", "True").Should().Contain("SetRolledBack").And.Contain("OutputResult");
        g.Reachable("RollbackOk", "False").Should().Contain("SetRollbackFailed").And.NotContain("SetRolledBack");
        g.Sources("SetRolledBack").Should().Equal("EmitRollbackSuccess");
    }

    [Test]
    public void TheStatusOutput_StartsAsFailed()
    {
        var g = Graph();
        g.Flowchart.Start!.Id.Should().Be("DefaultOutcome");
        EmergencyRollbackWorkflow.DefaultStatus.Should().Be(EmergencyRollback.Status.Failed);
    }

    [Test]
    public void IsNotADocumentProducer()
    {
        // No document, no lifecycle dispatch: the decision record is the DEPLOY.ROLLBACK.* trail.
        Graph().Flowchart.Activities.OfType<DispatchWorkflow>()
            .Select(d => d.WorkflowDefinitionId.Expression!.Value as string)
            .Should().NotContain("document-lifecycle");
    }

    [Test]
    public void TheRollbackCellBinding_IsUnchanged()
    {
        // AC7: the (devops, rollback) cell keeps its one result parser — the pipeline's.
        DeploymentPipelineWorkflow.ParseStageStatus(new Dictionary<string, object> { ["llmResponse"] = "{\"status\":\"success\"}" })
            .Status.Should().Be("success");
        DeploymentPipelineWorkflow.ParseStageStatus(new Dictionary<string, object> { ["llmResponse"] = "{\"status\":\"done\"}" })
            .Status.Should().Be("failed");
    }

    [Test]
    public void ReadEventTypes_MatchTheDeployEventNames()
    {
        RollbackTarget.StageSuccessType.Should().Be(DeployEvents.StageSuccess);
        RollbackTarget.RollbackSuccessType.Should().Be(DeployEvents.RollbackSuccess);
        RollbackTarget.PipelineSuccessType.Should().Be(DeployEvents.PipelineSuccess);
    }
}
