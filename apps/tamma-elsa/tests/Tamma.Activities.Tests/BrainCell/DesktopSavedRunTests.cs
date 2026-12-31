using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using S = Tamma.ElsaServer.BrainCell.DesktopReviewSettle;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;
using X = Tamma.Activities.Tests.BrainCell.DesktopDebugPolicyTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Runs saved before the marks of this version existed go on with it. Such a run is a rare leftover, so it gets the strict reading and
/// no reconstruction. The states in <c>Fixtures/saved-states</c> were written by the handlers of commit f2467278, each at a question
/// that comes after the decision.
/// </summary>
[TestFixture]
public class DesktopSavedRunTests
{
    private const string Ok = W.OutcomeSucceeded;
    private static readonly string Accepted = new('1', 64), Changed = new('2', 64);

    internal static string Saved(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "BrainCell", "Fixtures", "saved-states", name + ".json"));

    // ── a cause ─────────────────────────────────────────────────────────

    /// <summary>Also a run that nobody sent back: one question more is all it costs.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void The_next_cause_of_a_saved_run_goes_to_the_person_until_they_approve_one(bool sentBack)
    {
        var saved = sentBack ? Saved("debug-cause-revised") : Without(D.Serialize(D.Initial()), "rootCauseRefusedByPerson");
        saved.Should().NotContain("rootCauseRefusedByPerson");
        var s = D.Deserialize(saved) with { Stage = D.Hypothesize, PendingWait = null };
        // Read again before every step, as the engine does.
        s = NextCause(D.Deserialize(D.Serialize(s)));
        s = D.Deserialize(D.Serialize(D.Advance(s, Ok, X.Approved(true))));
        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("the decision is yours").And.NotContain("sent", "it says nothing about the past that may not be so");
        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
            D.ApplyHumanResponse(s, false, S.ChoiceAccept, by: by).Stage.Should().NotBe(D.Fix);

        // Their approval ends it, also after the next reads.
        s = D.Deserialize(D.Serialize(D.ApplyHumanResponse(s, false, S.ChoiceAccept)));
        s.Stage.Should().Be(D.Fix);
        D.Advance(NextCause(s with { Stage = D.Hypothesize }), Ok, X.Approved(true)).Stage.Should().Be(D.Fix);
    }

    private static string Without(string json, string name)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove(name).Should().BeTrue("the mark is always written");
        return node.ToJsonString();
    }

    [Test]
    public void A_new_run_has_the_marks_from_its_start()
    {
        D.Deserialize(D.Serialize(D.Initial())).RootCauseRefusedByPerson.Should().BeFalse();
        C.Deserialize(C.Serialize(C.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2"))).RedTestsKeptByPerson.Should().BeFalse();
    }

    private static DesktopDebugState NextCause(DesktopDebugState s)
    {
        s = D.Advance(s, Ok, X.Hypotheses("h2"));
        s = D.Advance(s, Ok, X.Results(("h2", D.Confirmed)));
        s = D.Advance(s, Ok, X.RootCauseDoc());
        s.Stage.Should().Be(D.RootCauseReview);
        return s;
    }

    // ── a change to the tests ───────────────────────────────────────────

    [TestCase(false)]
    [TestCase(true)]
    public void The_next_change_to_the_tests_of_a_saved_run_goes_to_the_person(bool sentBack)
    {
        var s = C.Deserialize(Saved("coding-tests-revised"));
        if (!sentBack) s = C.Deserialize(Without(C.Serialize(s with { SettleExtraRounds = new Dictionary<string, int>(), Settle = null, Said = Array.Empty<SaidAtWait>() }), "redTestsKeptByPerson"));
        s = C.ApplyHumanResponse(s, false, "retry", null) with { Stage = C.Green };
        s = C.Advance(C.Deserialize(C.Serialize(s)), Ok, Green(Changed));
        s.RedTestsSha256.Should().Be(Accepted);
        AsksThePerson(s);
    }

    /// <summary>The run stood at the review already: its reviewer's yes is not the last word.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void A_saved_change_that_is_in_review_goes_to_the_person_after_it(bool part)
    {
        var s = C.ApplyHumanResponse(C.Deserialize(Saved("coding-tests-revised-in-review")) with { IsChild = part }, false, "retry", null);
        s.Stage.Should().Be(C.RedReview);
        s = C.Deserialize(C.Serialize(s with { PendingWait = null }));
        s = C.Advance(s, Ok, C.ReceiptJsonFor(C.RedReview, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true }));
        s.RedTestsSha256.Should().Be(Accepted);
        if (!part)
        {
            AsksThePerson(s);
            return;
        }
        s.Stage.Should().Be(C.Escalate);
        C.TerminalDirective(s).NeedsPerson.Should().BeTrue();
    }

    [Test]
    public void A_saved_change_its_review_rejects_is_settled_by_the_person()
    {
        var saved = C.ApplyHumanResponse(C.Deserialize(Saved("coding-tests-revised-in-review")), false, "retry", null);
        saved = saved with { Attempts = new Dictionary<string, int> { [C.Green] = C.DefaultMaxGreenAttempts - 1 } };
        var s = C.Advance(saved, W.OutcomeNeedsRevision, C.ReceiptJsonFor(C.RedReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ReviewApproved = false, ReviewIssues = new() { new ReviewIssueRef { Id = "t1", Severity = "minor", Category = "style" } },
        }));
        s = C.Advance(s, Ok, C.ReceiptJsonFor(C.Settle, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Votes = new[] { "orchestrator", "author", "reviewer-1" }
                    .Select(slot => new SettleVoteReceipt { Slot = slot, Account = slot, Model = "m", Vote = "accept", Reason = "r" }).ToList(),
            },
        }));
        s.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
            C.ApplyHumanResponse(s, false, S.ChoiceApprove, null, by).RedTestsSha256.Should().Be(Accepted);
        C.ApplyHumanResponse(s, false, S.ChoiceApprove, null).RedTestsSha256.Should().Be(Changed);
    }

    /// <summary>The person's approval settles it: a later change that comes with a reason goes by its review again.</summary>
    [Test]
    public void After_the_persons_approval_a_later_change_to_the_tests_goes_to_its_review()
    {
        var s = C.ApplyHumanResponse(C.Deserialize(Saved("coding-tests-revised")), false, "retry", null) with { RedTestsEditedSupported = true };
        s = C.Advance(s, Ok, Green(Changed));
        s.PendingWait!.ReasonCode.Should().Be(C.RedTestsEdited);
        s = C.Deserialize(C.Serialize(C.ApplyHumanResponse(s, false, C.ChoiceApproveRedEdit, null)));
        s.RedTestsSha256.Should().Be(Changed);
        C.Advance(s with { Stage = C.Green }, Ok, Green(new string('3', 64))).Stage.Should().Be(C.RedReview);
    }

    private static void AsksThePerson(DesktopCodingState s)
    {
        s.Stage.Should().Be(C.Green);
        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("yours to decide");
        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
            C.ApplyHumanResponse(s, false, "retry", null, by).PendingWait.Should().NotBeNull();
    }

    private static string? Green(string sha) => C.ReceiptJsonFor(C.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt
        {
            Checks = C.RequiredChecks(C.Green).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran the suite: ok" }).ToList(),
            RedTestsSha256 = sha, RedChangeReason = "The test asserted the wrong status.",
        },
    });
}
