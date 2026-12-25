using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A push, pull request or merge whose change is no longer the verified one (<c>needs_revision</c>) goes back to
/// verify, then through sync and review again (engine 20). It spends the shared verify budget.
/// </summary>
[TestFixture]
public class DesktopUnverifiedDeliveryTests
{
    private const string Unverified = """{"status":"needs_revision","notes":"git_action.unverified_change"}""";
    private const string AllMet = """{"status":"succeeded","acceptance":{"criteria":2,"met":2,"unmet":0,"untested":0}}""";

    private static DesktopCycleState At(string stage, bool acceptance = false)
        => P.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", isChild: false, protocolVersion: "v2", acceptanceSupported: acceptance) with { Stage = stage };

    private static DesktopCycleState Done(DesktopCycleState s, string? receipt = null) => P.Advance(s, W.OutcomeSucceeded, receipt);

    /// <summary>From verify to <paramref name="stage"/>, every step in between done.</summary>
    private static DesktopCycleState DriveTo(DesktopCycleState s, string stage)
    {
        for (var i = 0; s.Stage != stage; i++)
        {
            i.Should().BeLessThan(10, $"the run gets to {stage}");
            s = Done(s, s.Stage == P.Accept ? AllMet : null);
        }
        return s;
    }

    [Test]
    public void It_is_verified_synced_and_reviewed_again_before_it_is_delivered([Values(P.Push, P.OpenPr, P.Merge)] string stage, [Values] bool acceptance)
    {
        var s = P.Advance(At(stage, acceptance), W.OutcomeNeedsRevision, Unverified);
        s.Stage.Should().Be(P.Verify);
        s.PendingWait.Should().BeNull("nobody has to approve anything");
        s.Attempts[P.UnverifiedChange].Should().Be(1, "a verification that passes does not give it back");
        P.StepFor(s).Brief.Should().NotContain("not accepted", "nothing was wrong with the last verification");

        s = Done(s);
        s.Stage.Should().Be(P.Sync);
        s = Done(s);
        s.Stage.Should().Be(P.Review);
        s = Done(s);
        if (acceptance)
        {
            s.Stage.Should().Be(P.Accept);
            s = Done(s, AllMet);
        }
        s.Stage.Should().Be(P.Push, "the new content is pushed first, whichever stage found it");
        DriveTo(s, stage).Stage.Should().Be(stage);
    }

    [Test]
    public void The_last_result_and_any_accepted_change_belong_to_the_old_content()
    {
        var approved = P.ApplyHumanResponse(P.Advance(At(P.Push), W.OutcomeNeedsApproval, """{"action_key":"push"}"""), false, "approve", null);
        approved.ApprovedActionKey.Should().Be("push");
        var s = P.Advance(approved with { Acceptance = P.AcceptanceAcceptedByPerson }, W.OutcomeNeedsRevision, Unverified);
        s.Acceptance.Should().BeNull("a person accepted the earlier content");
        var again = DriveTo(s, P.Push);
        again.ApprovedActionKey.Should().BeNull();
        P.StepFor(again).Brief.Should().NotContain("Approval granted");
        P.Advance(again, W.OutcomeNeedsApproval, """{"action_key":"push"}""").PendingWait!.Kind.Should().Be("action_approval", "the push asks again");
    }

    [Test]
    public void A_pull_request_with_the_old_content_does_not_count_as_delivered()
    {
        var merge = Done(At(P.OpenPr));
        merge.DeliveredViaPr.Should().BeTrue();
        var s = DriveTo(P.Advance(merge, W.OutcomeNeedsRevision, Unverified), P.Push);
        s = P.Advance(P.Advance(s, W.OutcomeDenied, null), W.OutcomeDenied, null);
        s.Stage.Should().Be(P.NotDelivered);
    }

    [Test]
    public void When_the_verify_budget_runs_out_the_person_is_asked_why([Values(P.Push, P.OpenPr, P.Merge)] string stage)
    {
        var s = At(stage);
        for (var i = 0; i < P.MaxRetriesFor(P.Verify); i++)
        {
            s = P.Advance(s, W.OutcomeNeedsRevision, Unverified);
            s.Stage.Should().Be(P.Verify);
            s = DriveTo(s, stage);
        }
        s = P.Advance(s, W.OutcomeNeedsRevision, Unverified);
        var wait = s.PendingWait!;
        (wait.Kind, wait.ReasonCode, wait.ActionKey).Should().Be(("escalation", P.UnverifiedChange, null), "there is no action to approve");
        wait.Question.Should().Contain("no longer the one that was verified");
        wait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        s.Replanned.Should().BeFalse("a new plan cannot help");

        var stopped = P.ApplyHumanResponse(s, false, "abort", null);
        (stopped.Stage, stopped.ReasonCode).Should().Be((P.Escalate, P.UnverifiedChange));

        var answered = P.ApplyHumanResponse(s, false, "retry", "I stopped the other editor");
        answered.Stage.Should().Be(P.Verify, "delivering it again cannot work before it is verified");
        P.StepFor(answered).Brief.Should().Contain("I stopped the other editor");

        // The same thing straight after the answer asks again at once.
        var same = P.Advance(DriveTo(answered, stage), W.OutcomeNeedsRevision, Unverified);
        same.PendingWait!.ReasonCode.Should().Be(P.SameResultAfterAnswer);
        P.ApplyHumanResponse(same, false, "retry", null).Stage.Should().Be(P.Verify);
    }

    [Test]
    public void It_has_as_many_attempts_as_verify()
    {
        var s = At(P.Merge) with { Attempts = new Dictionary<string, int> { [P.UnverifiedChange] = P.MaxRetriesFor(P.Verify) } };
        P.Advance(s, W.OutcomeNeedsRevision, Unverified).PendingWait!.ReasonCode.Should().Be(P.UnverifiedChange);
    }

    [Test]
    public void A_delivery_that_failed_is_tried_again_as_before([Values(P.Push, P.OpenPr, P.Merge)] string stage)
    {
        var s = P.Advance(At(stage), W.OutcomeFailed, """{"status":"failed","notes":"remote said no"}""");
        s.Stage.Should().Be(stage);
        s = P.Advance(s, W.OutcomeFailed, """{"status":"failed","notes":"remote said no"}""");
        s.PendingWait!.ReasonCode.Should().Be("step_failed");
        P.ApplyHumanResponse(s, false, "retry", "fixed").Stage.Should().Be(stage);
    }

    [Test]
    public void A_blocked_delivery_after_that_goes_on_at_the_delivery()
    {
        var s = DriveTo(P.Advance(At(P.Push), W.OutcomeNeedsRevision, Unverified), P.Push);
        P.ApplyHumanResponse(P.Advance(s, W.OutcomeBlocked, null), false, "retry", "the remote is back").Stage.Should().Be(P.Push);
    }

    [TestCase("v1", false)]
    [TestCase("v1", true)]
    [TestCase("v2", true)]
    public void V1_and_child_runs_keep_their_endings(string protocol, bool isChild)
    {
        var s = At(P.Push) with { ProtocolVersion = protocol, IsChild = isChild };
        s = P.Advance(s, W.OutcomeNeedsRevision, Unverified);
        s.Stage.Should().Be(P.Push);
        s = P.Advance(s, W.OutcomeNeedsRevision, Unverified);
        (s.Stage, s.ReasonCode).Should().Be((P.Escalate, "retries_exhausted"));
    }

    /// <summary>What engine 19 stored for a run whose push waits for an approval, as it is in a live cell.</summary>
    private const string StoredByEngine19 = """
        {"stage":"push","isChild":false,"issueJson":"{\u0022title\u0022:\u0022Add CSV export\u0022,\u0022summary\u0022:\u0022\u0022,\u0022labels\u0022:[\u0022tamma:docs\u0022]}","attempts":{},"lastResultCode":null,"answeredResultCode":null,"steps":6,"fanOutWidth":0,"fannedOut":false,"delegatesCoding":false,"lastNotes":null,"isRevision":false,"lastStage":null,"pendingWait":{"waitId":"wait-push-1","kind":"action_approval","reasonCode":"action_approval_required","question":"Approval requested for action \u0027push\u0027 at stage \u0027push\u0027.","options":[{"id":"approve","label":"Approve push"},{"id":"skip","label":"Skip push and merge locally"},{"id":"deny","label":"Deny push"}],"actionKey":"push","timeoutSeconds":-1,"questions":null,"assumed":null,"assumptionReason":null,"originalReasonCode":"action_denied"},"waitSeq":1,"humanEscalations":0,"replanned":false,"humanWaitTimeoutSeconds":-1,"planApproved":false,"approvedActionKey":null,"protocolVersion":"v2","acceptanceSupported":false,"acceptance":"not_judged","deliveredViaPr":false,"reviewLoop":null,"maxReviewRounds":10,"stepBudget":40,"stageRetries":null,"fanOutLabels":null,"settle":null,"settleExtraRounds":0,"loopDirection":null,"deferredAs":null,"fixWhen":null,"deferredBy":null,"fileIssueSupported":false,"filing":null,"afterFilingStage":null,"childDeferrals":[],"reasonCode":null,"message":null}
        """;

    [Test]
    public void A_run_started_on_engine_19_finishes()
    {
        var s = P.ApplyHumanResponse(P.Deserialize(StoredByEngine19), false, "approve", null);
        s.Stage.Should().Be(P.Push);
        s = DriveTo(P.Advance(s, W.OutcomeNeedsRevision, Unverified), P.Merge);
        Done(s).Stage.Should().Be(P.Complete);
    }
}
