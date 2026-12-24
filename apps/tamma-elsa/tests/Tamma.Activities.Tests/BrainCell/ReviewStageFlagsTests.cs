using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A stage named <c>review</c> asks for <c>review_approved</c> only in the coded Desktop flows.
/// A store (catalog) flow says what its stage must prove through its kind and proof; its stage
/// names mean nothing to the cell.
/// </summary>
[TestFixture]
public class ReviewStageFlagsTests
{
    private const string StoreFlowId = "answer-reviews";
    private const string Reads = """ "reads_stages": ["draft"] """;

    /// <summary>The receipt the client sends for a forge call that ran (the gateway contract test).</summary>
    private const string ForgeCallDone =
        """{"status":"succeeded","documents":[],"action_outcome":"done","action_key":"forge.pr.review.comment"}""";

    private static string ForgeReviewCall(string id)
        => Call(id, """ "type": "forge_action", "key": "forge.pr.review.comment", "params": {"items": {"from": "draft.issues"}} """, Reads);

    /// <summary>Sends <paramref name="receipt"/> the way the cell does: the flags come from the step and the flow's id.</summary>
    private static CatalogFlowState Receive(CatalogFlowState s, string workflowId, string receipt)
    {
        var flags = W.RequiredFlagsFor(CatalogFlowPolicy.StepJsonFor(s), workflowId);
        return Stored(CatalogFlowPolicy.Advance(s, W.OutcomeForReceipt(receipt, flags), receipt));
    }

    // ── store flows ─────────────────────────────────────────────────────

    [Test]
    public void A_store_call_stage_named_review_finishes_on_a_plain_succeeded_receipt()
    {
        var review = ForgeReviewCall("review");
        Accepted("", S("draft"), review);
        var at = Send(Begin(null, "", S("draft"), review),
            report: """{"issues":[{"id":"1","title":"t"}]}""");
        at.CurrentStageId.Should().Be("review");

        W.RequiredFlagsFor(CatalogFlowPolicy.StepJsonFor(at), StoreFlowId).Should().BeEmpty();
        W.OutcomeForReceipt(ForgeCallDone, W.RequiredFlagsFor(CatalogFlowPolicy.StepJsonFor(at), StoreFlowId))
            .Should().Be(W.OutcomeSucceeded);
        Ended(Receive(at, StoreFlowId, ForgeCallDone), DesktopDirectiveKinds.Complete, null);
    }

    [TestCase("review")]
    [TestCase("vote")]
    public void A_store_review_vote_stage_still_needs_review_approved(string id)
    {
        var vote = S(id, "", CatalogStageKinds.ReviewVote);
        var at = Send(Begin(null, "", S("work"), vote));
        at.CurrentStageId.Should().Be(id);

        const string noVote = """{"status":"succeeded","executed_role":"developer"}""";
        var after = Receive(at, StoreFlowId, noVote);
        after.CurrentStageId.Should().NotBe(null, "the run does not move on without a vote");
        after.IsTerminal.Should().BeTrue("the stage has no retries left");
        after.TerminalKind.Should().NotBe(DesktopDirectiveKinds.Complete);

        const string approved = """{"status":"succeeded","executed_role":"developer","review_approved":true}""";
        Ended(Receive(at, StoreFlowId, approved), DesktopDirectiveKinds.Complete, null);
    }

    // ── the coded Desktop flows keep the rule ───────────────────────────

    private static string CycleReviewStep()
        => DesktopCyclePolicy.StepJsonFor(
            DesktopCyclePolicy.Initial("{\"title\":\"t\",\"labels\":[\"tamma:chore\"]}", isChild: false, protocolVersion: "v2")
                with { Stage = DesktopCyclePolicy.Review })!;

    [TestCase(DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(DesktopCyclePolicy.ChildWorkflowId)]
    public void The_issue_cycle_review_stage_still_needs_review_approved(string root)
    {
        var flags = W.RequiredFlagsFor(CycleReviewStep(), root);
        flags.Should().Equal(W.FlagReviewApproved);
        W.OutcomeForReceipt("""{"status":"succeeded"}""", flags).Should().Be(W.OutcomeFailed);
        W.OutcomeForReceipt("""{"status":"succeeded","review_approved":true}""", flags).Should().Be(W.OutcomeSucceeded);
    }

    [Test]
    public void The_debug_review_stage_still_needs_review_approved()
        => W.RequiredFlagsFor(
                DesktopDebugPolicy.StepJsonFor(DesktopDebugPolicy.Initial() with { Stage = DesktopDebugPolicy.Review }),
                DesktopDebugPolicy.WorkflowId)
            .Should().Equal(W.FlagReviewApproved);

    [Test]
    public void The_coded_roots_are_the_policies_that_have_a_review_stage()
        => W.CodedReviewStageWorkflowIds.Should().BeEquivalentTo(
            DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.ChildWorkflowId, DesktopDebugPolicy.WorkflowId);

    [Test]
    public void The_same_step_under_a_store_flow_id_needs_no_flag()
        => W.RequiredFlagsFor(CycleReviewStep(), StoreFlowId).Should().BeEmpty();
}
