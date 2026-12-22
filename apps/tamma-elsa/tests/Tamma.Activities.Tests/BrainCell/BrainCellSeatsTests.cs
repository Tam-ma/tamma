using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A review by several roles in one step (<c>seats</c> and <c>pass</c>), engine 10.</summary>
[TestFixture]
public class BrainCellSeatsTests
{
    private const string Three = """ "seats": ["architect", "tester", "devops"] """;

    internal static string Panel(string id = "vote", string seats = Three, string pass = "majority", string more = "")
        => S(id, $"{seats}, \"pass\": \"{pass}\"{(more.Length > 0 ? "," + more : "")}", "review_vote");

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void One_to_six_different_canonical_roles_sit_on_a_panel()
    {
        Accepted("", S("a"), Panel());
        Accepted("", S("a"), Panel(seats: """ "seats": ["tester"] """, pass: "all"));
        Accepted("", S("a"), Panel(seats: """ "seats": ["architect", "tester", "devops", "developer", "product_owner", "scrum_master"] """));
        foreach (var seats in new[]
                 {
                     "[]", """["tester", "tester"]""", """["Some person"]""", "[null]",
                     """["architect", "tester", "devops", "developer", "product_owner", "scrum_master", "sre"]""",
                 })
            Refused("seats lists 1 to 6 different canonical roles", "", S("a"), Panel(seats: $"\"seats\": {seats}"));
    }

    [Test]
    public void Seats_and_pass_come_together_on_a_review()
    {
        Refused("seats and pass are used together", "", S("a", Three, "review_vote"));
        Refused("seats and pass are used together", "", S("a", """ "pass": "all" """, "review_vote"));
        foreach (var pass in new[] { "most", "Majority", "" }) Refused("pass is majority or all", "", Panel(pass: pass));
        foreach (var kind in new[] { "work", "bookkeeping", "gate" })
            Refused("seats is only allowed on a review_vote stage", "", S("a", Three + """, "pass": "all" """, kind));
    }

    [Test]
    public void The_votes_are_the_only_result_of_a_panel()
    {
        Refused("result cannot be used with seats", "", Panel(more: """ "result": ["x"], "routes": {"x": "next"} """));
        Refused("for_each cannot be used with seats", "", S("a"), Panel(more: """ "for_each": {"from_stage": "a"} """));
        Refused("proof_kind cannot be used with seats", "", Panel(more: """ "proof_kind": "review_approved" """));
        Refused("seats cannot be used with sub_flow", "", S("a"), SampleSubFlows.Sub("b", "sample-child", $"{Three}, \"pass\": \"all\", {SampleSubFlows.Plain}"));
    }

    [Test]
    public void It_needs_engine_10_and_a_review_without_seats_does_not()
    {
        BrainEngine.ApiVersion.Should().Be(10);
        CatalogFlowPolicy.RequiredEngine(Flow("", Panel())).Should().Be(10);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("a", "", "review_vote"))).Should().Be(1);
        CatalogFlowPolicy.NeedsSeats(CatalogFlowPolicy.ParseSpec(Flow("", Panel()))).Should().BeTrue();
        CatalogFlowPolicy.NeedsSeats(CatalogFlowPolicy.ParseSpec(Flow("", S("a", "", "review_vote")))).Should().BeFalse();
    }

    // ── the step ────────────────────────────────────────────────────────

    [Test]
    public void The_step_stays_one_review_and_carries_the_panel()
    {
        var step = CatalogFlowPolicy.StepFor(Begin(null, "", Panel(), S("b")));
        step.Seats.Should().Equal(BrainRole.Architect, BrainRole.Tester, BrainRole.Devops);
        (step.Pass, step.ReviewVote, step.Role).Should().Be(("majority", true, BrainRole.Developer), "a review never goes to the agent that did the work");
        step.ExactCalls.OfType<ExactCall.ProviderTurn>().Should().ContainSingle();
        BrainCellWire.Serialize(step).Should().Contain("""
            "seats":["architect","tester","devops"],"pass":"majority"
            """.Trim());
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(Begin(null, "", S("a", "", "review_vote"), S("b")))).Should().NotContain("seats").And.NotContain("\"pass\"");
    }

    // ── the votes ───────────────────────────────────────────────────────

    private static CatalogFlowState Vote(CatalogFlowState s, int approved, int rejected, int undecided, string? claim, bool? reviewApproved = null, ReceiptStatus status = ReceiptStatus.Succeeded)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = status, ExecutedRole = BrainRole.Developer, Result = claim, ReviewApproved = reviewApproved,
            Votes = new StepVotes { Approved = approved, Rejected = rejected, Undecided = undecided },
        });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
    }

    private static CatalogFlowState Voting(string pass = "majority", string seats = Three, int retries = 0)
        => Begin(null, "", Panel(seats: seats, pass: pass, more: $"\"max_retries\": {retries}, " + """ "routes": {"pass": "next", "revise": {"goto": "fix"}} """), S("b", """ "routes": {"pass": "complete"} """), S("fix"));

    private const string Four = """ "seats": ["architect", "tester", "devops", "developer"] """;

    [TestCase("majority", Three, 2, 1, 0, true)]
    [TestCase("majority", Three, 2, 0, 0, true, TestName = "a seat that is missing does not stop a majority")]
    [TestCase("majority", Three, 1, 0, 0, false, TestName = "one of three is no majority, whoever is missing")]
    [TestCase("majority", Three, 1, 0, 2, false, TestName = "undecided is not an approval")]
    [TestCase("majority", Four, 2, 2, 0, false, TestName = "a tie is not a majority")]
    [TestCase("majority", Four, 2, 0, 2, false, TestName = "half of the seats is not a majority")]
    [TestCase("majority", Three, 0, 0, 0, false, TestName = "nobody voted")]
    [TestCase("all", Three, 3, 0, 0, true)]
    [TestCase("all", Three, 2, 0, 0, false, TestName = "all means every seat")]
    [TestCase("all", Three, 2, 0, 1, false, TestName = "all, one undecided")]
    public void The_cell_counts_the_votes(string pass, string seats, int approved, int rejected, int undecided, bool passes)
    {
        Vote(Voting(pass, seats), approved, rejected, undecided, passes ? "approved" : "rejected").CurrentStageId.Should().Be(passes ? "b" : "fix");
        Ended(Vote(Voting(pass, seats), approved, rejected, undecided, passes ? "rejected" : "approved"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonVotesInvalid);
        Ended(Vote(Voting(pass, seats), approved, rejected, undecided, passes ? "approved" : "rejected", reviewApproved: !passes), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonVotesInvalid);
    }

    [Test]
    public void A_claim_without_votes_or_votes_without_a_claim_is_a_failed_attempt()
    {
        var retried = Send(Voting(retries: 1), result: "approved");
        (retried.CurrentStageId, retried.Attempts["vote"]).Should().Be(("vote", 1));
        Ended(Send(retried, result: "approved"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonVotesInvalid);
        Ended(Vote(Voting(), 3, 0, 0, claim: null), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonVotesInvalid);
        Ended(Vote(Voting(), 3, 1, 0, claim: "approved"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonVotesInvalid);
        Vote(Voting(), 3, 0, 0, "approved", status: ReceiptStatus.Failed).IsTerminal.Should().BeTrue("a failed step approved nothing");
    }

    [Test]
    public void Without_a_revise_route_a_rejection_fails_the_stage()
        => Ended(Vote(Begin(null, "", Panel(more: """ "max_retries": 0 """), S("b")), 0, 3, 0, "rejected"), DesktopDirectiveKinds.Escalate, "needs_revision");

    [Test]
    public void A_report_goes_along_with_the_votes()
    {
        var s = Begin(null, "", Panel(more: """ "max_retries": 0, "output": {"report": {"findings": {"count": true}}} """), S("b"));
        Ended(Vote(s, 3, 0, 0, "approved"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonOutputInvalid);
    }

    [Test]
    public void A_review_without_seats_still_goes_by_its_flag()
    {
        var s = Begin(null, "", S("a", "", "review_vote"), S("b"));
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, ReviewApproved = true });
        CatalogFlowPolicy.Advance(s, "Succeeded", receipt).CurrentStageId.Should().Be("b");
        receipt.Should().NotContain("votes");
    }

    [Test]
    public void Votes_are_three_closed_counts()
    {
        var json = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, Votes = new StepVotes { Approved = 2, Rejected = 1, Undecided = 0 } });
        json.Should().Contain("""
            "votes":{"approved":2,"rejected":1,"undecided":0}
            """.Trim());
        FluentActions.Invoking(() => BrainCellWire.Deserialize<StepReceipt>("""{"status": "succeeded", "votes": {"approved": 1, "rejected": 0, "undecided": 0, "names": "Some person"}}"""))
            .Should().Throw<JsonException>();
    }

    [Test]
    public void A_dry_run_has_every_seat_approve()
    {
        var flow = SampleSubFlows.File("sample", Flow("", Panel()));
        var outputs = CatalogFlowPolicy.OutputsOf(flow, "vote")!.ToDictionary(o => o.Field, o => o.Passing.ToJsonString());
        outputs["result"].Should().Be("\"approved\"");
        outputs["votes"].Should().Be("""{"approved":3,"rejected":0,"undecided":0}""");
    }
}
