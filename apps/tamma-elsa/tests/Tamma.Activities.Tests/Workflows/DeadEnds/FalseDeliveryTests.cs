using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Core.Documents;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// The cycle and the document lifecycle must not report delivery that did not happen:
/// required issue updates are awaited and checked, the PR review gates the merge, deferred
/// tasks are carried to the end, and a failed design delivery stops the lifecycle.
/// </summary>
[TestFixture]
public class FalseDeliveryTests
{
    private static FlowGraph Cycle() => new(new SingleIssueCycleWorkflow());

    private static bool WaitsForCompletion(DispatchWorkflow d) => d.WaitForCompletion?.Expression?.Value switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var r) && r,
        _ => false,
    };

    // ── Closing an issue really closes it ────────────────────────────

    [Test]
    public void UpdateIssueRequest_WithCloseIssue_AsksTheApiToClose()
    {
        UpdateIssueStatusActivity.BuildRequest("done", null, null, 0, null, closeIssue: true, "c1")
            .Status.Should().Be("closed");
        UpdateIssueStatusActivity.BuildRequest("note", null, null, 0, null, closeIssue: false, "c1")
            .Status.Should().BeNull();
    }

    [Test]
    public void UpdateIssueStatusWorkflow_PassesCloseIssueThroughToTheActivity()
    {
        var graph = new FlowGraph(new UpdateIssueStatusWorkflow());
        var update = graph.Activity<UpdateIssueStatusActivity>("UpdateIssue");
        update.CloseIssue.Should().NotBeNull();
        update.CloseIssue.Expression!.Type.Should().Be("Delegate",
            "the closeIssue input sent by the cycle must reach the activity, not a constant false");

        UpdateIssueStatusWorkflow.ReadCloseIssue(true).Should().BeTrue();
        UpdateIssueStatusWorkflow.ReadCloseIssue("true").Should().BeTrue();
        UpdateIssueStatusWorkflow.ReadCloseIssue(System.Text.Json.JsonDocument.Parse("true").RootElement).Should().BeTrue();
        UpdateIssueStatusWorkflow.ReadCloseIssue(null).Should().BeFalse();
        UpdateIssueStatusWorkflow.ReadCloseIssue("yes").Should().BeFalse();
    }

    // ── Question answers: posted and closed before success ───────────

    [Test]
    public void QuestionAnswer_IsAwaited_AndGatesTheSuccessReport()
    {
        var g = Cycle();
        WaitsForCompletion(g.Activity<DispatchWorkflow>("NotifyQuestionAnswered")).Should().BeTrue(
            "the answer is the deliverable; it must be awaited");

        g.HasEdge("AnswerQuestionOk", "ReportQuestionAnswered", "True").Should().BeFalse(
            "success must not be reported in parallel with an unconfirmed post");
        g.HasEdge("NotifyQuestionAnswered", "QuestionAnswerPostedOk").Should().BeTrue();
        g.Reachable("QuestionAnswerPostedOk", "True").Should().Contain("ReportQuestionAnswered");
        g.HasEdge("QuestionAnswerPostedOk", "EmitStepFailed", "False").Should().BeTrue(
            "a failed post or close must fail the cycle loud");
    }

    [Test]
    public void IssueUpdateConfirmation_RequiresAnExplicitSuccess()
    {
        SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(new Dictionary<string, object> { ["success"] = true }).Should().BeTrue();
        SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(new Dictionary<string, object> { ["success"] = false }).Should().BeFalse();
        SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(new Dictionary<string, object>()).Should().BeFalse();
        SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(null).Should().BeFalse();
    }

    // ── Review gates the merge ───────────────────────────────────────

    [Test]
    public void Cycle_NoLongerSendsTheMentorshipCodeReviewAnIncompatiblePayload()
    {
        var g = Cycle();
        g.Flowchart.Activities.OfType<DispatchWorkflow>()
            .Where(d => d.WorkflowDefinitionId?.Expression?.Value?.ToString() == "code-review")
            .Should().BeEmpty("code-review needs storyId/juniorId/repositoryUrl and opens its own PR; " +
                              "the cycle's payload always failed its validation");
    }

    [Test]
    public void Review_IsAnAwaitedAgentRun_WhoseVerdictGatesTheMergeGate()
    {
        var g = Cycle();
        var review = g.Activity<WaitForAgentRunActivity>("ReviewPullRequest");
        review.Task.Expression!.Value.Should().Be("review");

        g.HasEdge("CiOk", "ResolveReviewPrompt", "True").Should().BeTrue();
        g.HasEdge("MarkCiSkipped", "ResolveReviewPrompt").Should().BeTrue();
        g.HasEdge("ResolveReviewPrompt", "ReviewPullRequest", "Resolved").Should().BeTrue();
        g.Reachable("ResolveReviewPrompt", "Failed").Should().Contain("EmitStepFailed").And.NotContain("ReviewPullRequest");

        // The merge path is reachable only through an approve verdict.
        g.HasEdge("CiOk", "CheckUndraftSupported", "True").Should().BeFalse();
        g.HasEdge("MarkCiSkipped", "CheckUndraftSupported").Should().BeFalse();
        g.Sources("CheckUndraftSupported").Should().Equal("ReviewApproved");
        g.HasEdge("ReviewResultOk", "ReviewApproved", "True").Should().BeTrue();
        g.HasEdge("ReviewApproved", "CheckUndraftSupported", "True").Should().BeTrue();
        g.HasEdge("ReviewResultOk", "EmitStepFailed", "False").Should().BeTrue();

        // request_changes → review-fix → re-review (a valid loop), bounded.
        g.HasEdge("ReviewApproved", "ReviewFixRoundsLeft", "False").Should().BeTrue();
        g.HasEdge("ReviewFixOk", "ReviewPullRequest", "True").Should().BeTrue();
        g.Reachable("ReviewFixRoundsLeft", "False").Should().Contain("ReportReviewChangesRequested").And.NotContain("MergeApprovalGate");
        var fc = g.Flowchart;
        var back = fc.Connections.Single(c => c.Source.Activity.Id == "ReviewFixOk" && c.Source.Port == "True");
        new Elsa.Workflows.Activities.Flowchart.Models.FlowGraph(fc.Connections, fc.Start)
            .IsBackwardConnection(back, out var valid).Should().BeTrue();
        valid.Should().BeTrue("Elsa faults at run time on an invalid backward connection");

        SingleIssueCycleWorkflow.IsReviewVerdict(true, "approve").Should().BeTrue();
        SingleIssueCycleWorkflow.IsReviewVerdict(true, "request_changes").Should().BeTrue();
        SingleIssueCycleWorkflow.IsReviewVerdict(true, null).Should().BeFalse("a clean exit is not an approval");
        SingleIssueCycleWorkflow.IsReviewVerdict(false, "approve").Should().BeFalse();

        g.HasEdge("ReviewPullRequest", "ReviewWaitEscalate", WaitForAgentRunActivity.OutcomeTimeout).Should().BeTrue();
        g.HasEdge("ReviewPullRequest", "ReviewWaitEscalate", WaitForAgentRunActivity.OutcomeFailed).Should().BeTrue();
        g.Reachable("ReviewWaitEscalate").Should().NotContain("MergeApprovalGate");
    }

    [Test]
    public void ReviewSession_IsNotMistakenForATaskSession()
    {
        TaskSessionId.TryParse(SingleIssueCycleWorkflow.ReviewSessionId(42), out _, out _).Should().BeFalse();
    }

    // ── Closure after deployment, confirmed ──────────────────────────

    [Test]
    public void CloseIssue_RunsAfterDeployment_IsAwaited_AndGatesSuccess()
    {
        var g = Cycle();
        g.HasEdge("WaitForPRMerged", "CloseIssue", "Merged").Should().BeFalse(
            "the issue must not be closed in parallel with an unfinished deployment");

        var close = g.Activity<DispatchWorkflow>("CloseIssue");
        WaitsForCompletion(close).Should().BeTrue();
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "CloseIssue");
        input.Should().NotBeNull();
        input!["closeIssue"].Should().Be(true);

        g.HasEdge("CloseIssue", "CloseIssueOk").Should().BeTrue();
        g.Reachable("CloseIssueOk", "True").Should().Contain("EmitCycleCompleted");
        g.HasEdge("CloseIssueOk", "EmitStepFailed", "False").Should().BeTrue();
        g.Reachable("CloseIssueOk", "False").Should().NotContain("EmitCycleCompleted");
    }

    // ── Deferred docs are accounted for ──────────────────────────────

    [Test]
    public void DeferredDocsTask_IsRecorded_AndBlocksAPlainSuccess()
    {
        var g = Cycle();
        g.HasEdge("EmitTaskDeferredDocs", "RecordDeferredDocs").Should().BeTrue();
        g.HasEdge("RecordDeferredDocs", "IncrementTask").Should().BeTrue();

        g.HasEdge("DeployOk", "HasDeferredWork", "True").Should().BeTrue();
        g.HasEdge("HasDeferredWork", "CloseIssue", "False").Should().BeTrue();
        var deferred = g.Reachable("HasDeferredWork", "True");
        deferred.Should().Contain("ReportDeliveredWithDeferredWork");
        deferred.Should().NotContain("ReportSuccess");
        deferred.Should().NotContain("CloseIssue");
        g.Activity<ReportCycleResultActivity>("ReportDeliveredWithDeferredWork").Reason.Expression!.Value
            .Should().Be("partial", "\"deferred\" keeps its one meaning: the plan was deferred to new issues");
    }

    [Test]
    public void AppendDeferredTask_KeepsEachIdOnce()
    {
        var once = SingleIssueCycleWorkflow.AppendDeferredTask("", "T-1");
        SingleIssueCycleWorkflow.AppendDeferredTask(once, "T-1").Should().Be("T-1");
        SingleIssueCycleWorkflow.AppendDeferredTask(once, "T-2").Should().Be("T-1, T-2");
    }

    // ── Design delivery result is honoured ───────────────────────────

    [Test]
    public void DocumentLifecycle_BranchesOnTheDeliveryResult()
    {
        var g = new FlowGraph(new DocumentLifecycleWorkflow());
        g.HasEdge("DispatchDelivery", "PublishAcceptanceRequest").Should().BeFalse(
            "publication must not follow an unchecked delivery");
        g.HasEdge("DispatchDelivery", "DeliveryOkGate").Should().BeTrue();
        g.HasEdge("DeliveryOkGate", "PublishAcceptanceRequest", "True").Should().BeTrue();
        g.HasEdge("DeliveryOkGate", "SeedDeliveryFailed", "False").Should().BeTrue();
        g.Reachable("SeedDeliveryFailed").Should().Contain("EmitEscalated").And.NotContain("WaitForDocumentDecision");

        DocumentLifecycleWorkflow.IsDeliveryConfirmed(new Dictionary<string, object> { ["success"] = true }).Should().BeTrue();
        DocumentLifecycleWorkflow.IsDeliveryConfirmed(new Dictionary<string, object> { ["success"] = false }).Should().BeFalse();
        DocumentLifecycleWorkflow.IsDeliveryConfirmed(new Dictionary<string, object>()).Should().BeFalse();
        DocumentLifecycleOutcome.DeliveryFailed.ToWire().Should().Be("delivery-failed");
    }

    [Test]
    public void DesignDelivery_EmitsDeliveredOnlyOnSuccess_AndReportsSuccess()
    {
        var g = new FlowGraph(new DesignDeliveryWorkflow());
        g.HasEdge("DeliverDesignProposal", "EmitProposalDelivered").Should().BeFalse(
            "a failed post must not be audited as delivered");
        g.HasEdge("DeliveredGate", "EmitProposalDelivered", "True").Should().BeTrue();
        g.HasEdge("DeliveredGate", "EmitProposalDeliveryFailed", "False").Should().BeTrue();
        g.HasEdge("EmitProposalDelivered", "DeliveredOutputs").Should().BeTrue();
        g.HasEdge("EmitProposalDeliveryFailed", "DeliveryFailedOutputs").Should().BeTrue();
    }
}
