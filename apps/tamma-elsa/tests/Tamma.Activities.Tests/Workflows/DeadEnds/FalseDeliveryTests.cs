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
    public void Review_IsAnAwaitedPanel_WhoseResultGatesTheMergeGate()
    {
        var g = Cycle();
        var panel = g.Activity<DispatchWorkflow>("ReviewPanel");
        panel.WorkflowDefinitionId.Expression!.Value.Should().Be(CodeReviewPanelWorkflow.DefinitionId);
        WaitsForCompletion(panel).Should().BeTrue("the panel's result gates the merge; it must be awaited");
        g.Flowchart.Activities.OfType<WaitForAgentRunActivity>().Select(a => a.Id).Should().NotContain("ReviewPullRequest",
            "the single senior_developer review is replaced by the panel");

        // The merge path is reachable only through the panel's result.
        g.HasEdge("CiOk", "CheckUndraftSupported", "True").Should().BeFalse();
        g.HasEdge("MarkCiSkipped", "CheckUndraftSupported").Should().BeFalse();
        // The review approves → final acceptance → only an accept reaches the un-draft.
        g.Sources("CheckUndraftSupported").Should().Equal("AcceptanceRoute");
        g.HasEdge("ReviewApproved", "FinalAcceptance", "True").Should().BeTrue();
        g.HasEdge("AcceptanceRoute", "CheckUndraftSupported", "Accept").Should().BeTrue();
        g.HasEdge("ReviewPanel", "ReviewPanelOk").Should().BeTrue();
        g.HasEdge("ReviewPanelOk", "PanelRunnerOutdated", "True").Should().BeTrue();
        g.HasEdge("PanelRunnerOutdated", "ReviewApproved", "False").Should().BeTrue();
        g.HasEdge("ReviewPanelOk", "EmitStepFailed", "False").Should().BeTrue("an unreadable or unposted result fails the cycle loud");
        g.Reachable("ReviewPanelOk", "False").Should().NotContain("MergeApprovalGate");

        // request_changes → a person, never a fix round that changes nothing (review-fix
        // does not commit yet) and never the merge gate.
        g.HasEdge("ReviewApproved", "ReportReviewChangesRequested", "False").Should().BeTrue();
        g.HasEdge("ReviewApproved", "NotifyReviewChangesRequested", "False").Should().BeTrue();
        g.Reachable("ReviewApproved", "False").Should().NotContain("MergeApprovalGate")
            .And.NotContain("ReviewPanel", "there is no re-review of an unchanged branch");
        g.Flowchart.Activities.Select(a => a.Id).Should().NotContain("DispatchReviewFix",
            "a fix round that cannot change the branch must not report success");
    }

    private static Dictionary<string, object> PanelResult(string decision, bool posted = true)
        => new() { ["decision"] = decision, ["findingsPosted"] = posted, ["detail"] = "d", ["error"] = "comment refused" };

    [Test]
    public void PanelResult_CountsOnlyWithAKnownDecision_AndTheFindingsPosted()
    {
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("approve")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("request_changes")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("skipped")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("runner_outdated")).Should().BeTrue(
            "an old runner is routed to its own hand-over, not to the error sink");
        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate("runner_outdated").Should().BeFalse();
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("unreadable")).Should().BeFalse("an unreadable panel fails closed");
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("request_changes", posted: false)).Should().BeFalse(
            "a hand-over must not point at comments that were never posted");
        SingleIssueCycleWorkflow.IsReviewPanelResult(PanelResult("approve", posted: false)).Should().BeFalse();
        SingleIssueCycleWorkflow.IsReviewPanelResult(new Dictionary<string, object>()).Should().BeFalse();
        SingleIssueCycleWorkflow.IsReviewPanelResult(null).Should().BeFalse("a missing child result is not an approval");

        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate("approve").Should().BeTrue();
        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate("skipped").Should().BeTrue("a platform that cannot run the panel goes to the human gate");
        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate("request_changes").Should().BeFalse();
        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate("unreadable").Should().BeFalse();
        SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate(null).Should().BeFalse();

        SingleIssueCycleWorkflow.DescribeReviewPanelFailure(PanelResult("unreadable")).Should().Contain("no usable result");
        SingleIssueCycleWorkflow.DescribeReviewPanelFailure(PanelResult("request_changes", posted: false))
            .Should().Contain("could not be posted").And.Contain("comment refused");
        SingleIssueCycleWorkflow.DescribeReviewPanelFailure(null).Should().Contain("no result");
    }

    // ── The security scan can block the merge ───────────────────────

    [Test]
    public void SecurityScan_IsAwaited_RunsBeforeThePanel_AndABlockNeverReachesTheMergeGate()
    {
        var g = Cycle();
        var scan = g.Activity<DispatchWorkflow>("SecurityScan");
        scan.WorkflowDefinitionId.Expression!.Value.Should().Be(SecurityScanWorkflow.DefinitionId);
        WaitsForCompletion(scan).Should().BeTrue();

        g.HasEdge("CiOk", "SecurityScan", "True").Should().BeTrue();
        g.HasEdge("MarkCiSkipped", "SecurityScan").Should().BeTrue();
        g.HasEdge("CiOk", "ReviewPanel", "True").Should().BeFalse("the panel is reached only through the scan");
        g.HasEdge("SecurityScan", "SecurityScanOk").Should().BeTrue();
        g.HasEdge("SecurityScanOk", "EmitStepFailed", "False").Should().BeTrue("an unreported scan result fails the cycle loud");
        g.HasEdge("SecurityScanOk", "ScanRunnerOutdated", "True").Should().BeTrue();
        g.HasEdge("ScanRunnerOutdated", "SecurityScanRoute", "False").Should().BeTrue();

        // Blocked → a person. Nothing after a block can reach the review or the merge.
        g.HasEdge("SecurityScanRoute", "ReportSecurityScanBlocked", "Blocked").Should().BeTrue();
        g.HasEdge("SecurityScanRoute", "NotifySecurityScanBlocked", "Blocked").Should().BeTrue();
        g.Reachable("SecurityScanRoute", "Blocked").Should().NotContain("MergeApprovalGate")
            .And.NotContain("ReviewPanel").And.NotContain("WaitForPRMerged");
        g.Activity<ReportCycleResultActivity>("ReportSecurityScanBlocked").Reason.Expression!.Value.Should().Be("needsHuman");

        // Passed and unavailable both go on to the panel and the HUMAN gate; unavailable says so first.
        g.HasEdge("SecurityScanRoute", "ReviewPanel", "Passed").Should().BeTrue();
        g.HasEdge("SecurityScanRoute", "ReviewPanel", "Unavailable").Should().BeTrue();
        g.HasEdge("SecurityScanRoute", "NotifySecurityScanUnavailable", "Unavailable").Should().BeTrue();
        g.HasEdge("MarkCiSkipped", "ReviewPanel").Should().BeFalse("the panel is reached only through the scan");
        g.Reachable("SecurityScanRoute", "Unavailable").Should().Contain("MergeApprovalGate",
            "the human merge gate decides when the scan could not run");

        // No status can fall through silently: the switch's own default edge fails the cycle loud.
        g.Ports("SecurityScanRoute").Distinct().Should().BeEquivalentTo("Blocked", "Passed", "Unavailable", "Default");
        g.Reachable("SecurityScanRoute", "Default").Should().Contain("EmitStepFailed")
            .And.NotContain("MergeApprovalGate").And.NotContain("ReviewPanel");
        typeof(Elsa.Workflows.Activities.Flowchart.Activities.FlowSwitch)
            .GetCustomAttributes(typeof(Elsa.Workflows.Activities.Flowchart.Attributes.FlowNodeAttribute), true)
            .Cast<Elsa.Workflows.Activities.Flowchart.Attributes.FlowNodeAttribute>()
            .SelectMany(a => a.Outcomes).Should().Contain("Default", "that is the outcome the switch takes when no case matches");
    }

    [Test]
    public void ScanResult_CountsOnlyWithAKnownStatus_AndTheResultPosted()
    {
        static Dictionary<string, object> R(string status, bool reported = true)
            => new() { ["status"] = status, ["reported"] = reported, ["error"] = "comment refused" };

        SingleIssueCycleWorkflow.IsSecurityScanResult(R("passed")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsSecurityScanResult(R("blocked")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsSecurityScanResult(R("unavailable")).Should().BeTrue();
        SingleIssueCycleWorkflow.IsSecurityScanResult(R("blocked", reported: false)).Should().BeFalse();
        SingleIssueCycleWorkflow.IsSecurityScanResult(R("clean")).Should().BeFalse();
        SingleIssueCycleWorkflow.IsSecurityScanResult(new Dictionary<string, object>()).Should().BeFalse();
        SingleIssueCycleWorkflow.IsSecurityScanResult(null).Should().BeFalse("a missing child result is not a pass");

        SingleIssueCycleWorkflow.DescribeSecurityScanFailure(R("blocked", reported: false))
            .Should().Contain("could not be posted").And.Contain("comment refused");
        SingleIssueCycleWorkflow.DescribeSecurityScanFailure(null).Should().Contain("no result");
    }

    [Test]
    public void ScanAndReviewSessions_AreNotMistakenForTaskSessions()
    {
        TaskSessionId.TryParse(Tamma.Core.CodeReview.CodeReviewPanel.SessionId(42, "security"), out _, out _).Should().BeFalse();
        TaskSessionId.TryParse(Tamma.Core.Security.SecurityScanGate.SessionId(42), out _, out _).Should().BeFalse();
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
