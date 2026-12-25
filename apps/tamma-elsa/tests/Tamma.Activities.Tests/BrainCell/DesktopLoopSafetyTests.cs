using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using L = Tamma.ElsaServer.BrainCell.DesktopLoopSettle;
using O = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressOtherFlowsTests;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using S = Tamma.ElsaServer.BrainCell.DesktopReviewSettle;
using T = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressTests;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A run never throws its work away or goes round unseen on its own: a settle that cannot be reached goes to who may
/// decide, a person's answer is acted on, and an automatic one that brings nothing new becomes the person's question.
/// </summary>
[TestFixture]
public class DesktopLoopSafetyTests
{
    private static readonly string[] Failures = { W.OutcomeFailed, W.OutcomeNeedsRevision, W.OutcomeSucceeded };

    // ── A settle step that keeps failing ────────────────────────────────

    /// <summary>Failed, sent back, or succeeded without a usable answer: the Orchestrator's decision goes to the person.</summary>
    [TestCaseSource(nameof(Failures))]
    public void A_stuck_self_review_whose_decision_step_keeps_failing_asks_the_person_and_keeps_the_work(string outcome)
    {
        var stuck = T.Stuck();
        var s = UntilItLeaves(stuck, outcome);
        (s.IsTerminal, s.Stage, s.Redesigned).Should().Be((false, P.SettleOrchestrator, false), "the work is kept, not designed again");
        s.PendingWait!.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        s.PendingWait.Options.Select(o => o.Id).Should().Contain(new[] { L.ChoiceRetry, L.ChoiceKnownIssue, L.ChoiceTechDebt, L.ChoiceAbort });
        s.SelfReviewLoop.Should().BeEquivalentTo(stuck.SelfReviewLoop, "the loop remembers what it tried");
        s.RedTestsSha256.Should().Be(stuck.RedTestsSha256);

        s = P.ApplyHumanResponse(s, false, L.ChoiceRetry, "Sort by the raw value.");
        (s.Stage, s.LoopDirection).Should().Be((P.Green, "Sort by the raw value."));
        s.SelfReviewLoop!.SeenIds.Should().Contain("sum_order");
        s.Attempts.Should().NotContainKey(P.SettleOrchestrator, "a later settle has its own attempts");
    }

    [Test]
    public void A_stuck_self_review_in_a_child_hands_the_decision_to_the_parent()
    {
        var s = UntilItLeaves(T.Stuck(isChild: true), W.OutcomeFailed);
        (s.Stage, s.ReasonCode, s.Settle!.Resolution).Should().Be((P.Escalate, DesktopReviewProgress.StuckReason, "handed_to_parent"));
    }

    /// <summary>A refused test change: without votes the Orchestrator decides, and without the Orchestrator the person does.</summary>
    [TestCaseSource(nameof(Failures))]
    public void A_refused_test_change_whose_vote_keeps_failing_goes_to_the_Orchestrator_and_then_to_the_person(string outcome)
    {
        foreach (var isChild in new[] { false, true })
        {
            var refused = Refused(isChild);
            var s = UntilItLeaves(refused, outcome);
            (s.IsTerminal, s.Stage, s.PendingWait, s.Redesigned).Should().Be((false, P.SettleOrchestrator, null, false));
            s.ProposedRedTestsSha256.Should().Be(refused.ProposedRedTestsSha256);
            s.Attempts.Should().NotContainKey(P.Settle);

            s = UntilItLeaves(s, outcome);
            (s.IsTerminal, s.Stage).Should().Be((false, P.SettleOrchestrator));
            s.PendingWait!.ReasonCode.Should().Be(S.ReasonPerson);
            s.PendingWait.Options.Select(o => o.Id).Should().Equal(S.ChoiceAccept, S.ChoiceRevise, S.ChoiceEscalate);
            s.SelfReviewLoop.Should().BeEquivalentTo(refused.SelfReviewLoop);

            var kept = P.ApplyHumanResponse(s, false, S.ChoiceAccept, null);
            (kept.RedTestsSha256, kept.Stage).Should().Be((refused.ProposedRedTestsSha256, P.Refactor));
        }
    }

    /// <summary>A blocked settle step asks as every step does. The answer runs it again, and the loop keeps its memory.</summary>
    [Test]
    public void A_blocked_decision_step_keeps_the_loop_after_the_answer()
    {
        var stuck = T.Stuck();
        var s = P.Advance(stuck, W.OutcomeBlocked, null);
        s.PendingWait!.ReasonCode.Should().Be("blocked");
        s = P.ApplyHumanResponse(s, false, "retry", null);
        (s.Stage, s.PendingWait).Should().Be((P.SettleOrchestrator, null));
        s.SelfReviewLoop.Should().BeEquivalentTo(stuck.SelfReviewLoop);
    }

    /// <summary>A run that asked the old question here before the update goes on to the one with the real choices.</summary>
    [Test]
    public void A_run_that_was_asked_at_the_decision_step_before_the_update_goes_on()
    {
        var old = Json(T.Stuck() with
        {
            Redesigned = true, Attempts = new Dictionary<string, int> { [P.SettleOrchestrator] = 3 }, LastResultCode = "settle_orchestrator|settle_orchestrator|",
            PendingWait = new PendingHumanWait { WaitId = "w", Kind = "escalation", Purpose = null, ReasonCode = "retries_exhausted", Question = "?" },
        });
        var s = P.ApplyHumanResponse(P.Deserialize(old), false, "retry", null);
        (s.Stage, s.SelfReviewLoop is not null).Should().Be((P.SettleOrchestrator, true));
        UntilItLeaves(s, W.OutcomeFailed).PendingWait!.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
    }

    // ── A retry without a text ──────────────────────────────────────────

    [TestCase(null)]
    [TestCase("  ")]
    public void A_persons_retry_without_a_text_is_acted_on(string? answer)
    {
        var debug = NeedsDebug();
        var s = P.ApplyHumanResponse(debug, false, "retry", answer);
        (s.Stage, s.PendingWait, s.DebugRounds).Should().Be((P.Green, null, debug.DebugRounds + 1));
        P.StepFor(s).Brief.Should().Contain("in the thread on this computer");

        s = P.ApplyHumanResponse(UntilItLeaves(T.Stuck(), W.OutcomeFailed), false, "retry", answer);
        (s.Stage, s.PendingWait, s.Settle!.ResolvedBy).Should().Be((P.Green, null, L.ByPerson));
        s.Said.Should().NotContain(x => x.By == L.ByPerson, "the sentence is Tamma's, not the person's");
        P.StepFor(s).Brief.Should().Contain("in the thread on this computer");

        var cycle = C.ApplyHumanResponse(C.Advance(O.StuckCycle(), W.OutcomeFailed, null), false, "retry", answer);
        (cycle.Stage, cycle.PendingWait, cycle.Settle!.ResolvedBy).Should().Be((C.Implement, null, L.ByPerson));
        cycle.Said.Should().NotContain(x => x.By == L.ByPerson);
        C.StepFor(cycle).Brief.Should().Contain("in the thread on this computer");
    }

    [TestCase(L.ByOrchestrator)]
    [TestCase(L.ByUnknown)]
    public void An_automatic_retry_without_a_text_is_asked_again(string by)
    {
        var s = P.ApplyHumanResponse(NeedsDebug(), false, "retry", " ", by);
        s.PendingWait!.Question.Should().StartWith("A retry needs the root cause");
        s = P.ApplyHumanResponse(UntilItLeaves(T.Stuck(), W.OutcomeFailed), false, "retry", null, by);
        s.PendingWait!.Question.Should().StartWith("A direction needs text");
    }

    /// <summary>The same question in all three flows with a stuck review: an answer that brings no direction counts, and the person's starts over.</summary>
    [Test]
    public void An_empty_automatic_direction_makes_the_question_the_persons_in_every_flow()
    {
        var coding = UntilItLeaves(T.Stuck(), W.OutcomeFailed);
        var cycle = C.Advance(O.StuckCycle(), W.OutcomeFailed, null);
        var debug = D.Initial() with { Stage = D.SettleOrchestrator, Settle = coding.Settle! with { ReviewStage = D.Review }, PendingWait = coding.PendingWait };
        for (var i = 1; i <= 3; i++)
        {
            coding = P.ApplyHumanResponse(P.Deserialize(P.Serialize(coding)), false, "retry", null, L.ByOrchestrator);
            cycle = C.ApplyHumanResponse(C.Deserialize(C.Serialize(cycle)), false, "retry", null, L.ByOrchestrator);
            debug = D.ApplyHumanResponse(D.Deserialize(D.Serialize(debug)), false, "retry", null, L.ByOrchestrator);
            foreach (var wait in new[] { coding.PendingWait, cycle.PendingWait, debug.PendingWait })
                (wait!.PersonOnly, wait.AutomaticRound).Should().Be((i >= 2, i < 2), $"answer {i}");
        }
        var goesOn = P.ApplyHumanResponse(coding, false, "retry", null);
        goesOn.Stage.Should().Be(P.Green);
        P.DirectionForReview(goesOn).Should().StartWith(" The person said to carry on.").And.NotContain("\"", "Tamma's sentence is not the person's");
        C.ApplyHumanResponse(cycle, false, "retry", null).Stage.Should().Be(C.Implement);
        D.ApplyHumanResponse(debug, false, "retry", null).Stage.Should().Be(D.Fix);
    }

    /// <summary>The Orchestrator's own choice can still be approved after an empty answer, by the person once it is theirs.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void An_empty_automatic_direction_does_not_take_the_Orchestrators_choice_away(bool isChild)
    {
        var s = T.Decide(T.Stuck(isChild), "revise", T.Assess("sum_order", "wrong_results", "common", "major"), direction: "Sort by the raw value.");
        for (var i = 1; i <= 2; i++)
        {
            s = P.ApplyHumanResponse(s, false, "retry", null, L.ByOrchestrator);
            s.PendingWait!.Options.Select(o => o.Id).Should().StartWith(S.ChoiceApprove);
            s.PendingWait.PersonOnly.Should().Be(i == 2);
        }
        s = P.ApplyHumanResponse(s, false, S.ChoiceApprove, null);
        (s.Stage, s.LoopDirection).Should().Be((P.Green, "Sort by the raw value."));
    }

    // ── What a debug run says about itself ──────────────────────────────

    [TestCase(L.ByPerson, "the person chose")]
    [TestCase(L.ByOrchestrator, "the Orchestrator chose")]
    [TestCase(L.ByUnknown, "the unknown author chose")]
    public void Going_on_without_a_reproduction_says_who_chose_it(string by, string text)
    {
        var s = D.Initial() with { Stage = D.Reproduce, PendingWait = new PendingHumanWait { WaitId = "w", Kind = "escalation", Purpose = null, ReasonCode = "not_reproduced", Question = "?" } };
        s = D.ApplyHumanResponse(s, false, D.ChoiceNoRepro, null, by);
        D.StepFor(D.Deserialize(D.Serialize(s))).Brief.Should().Contain(text + " to go on without one");
        D.StepFor(s with { NoReproBy = null }).Brief.Should().Contain("it was decided to go on without one");
    }

    [Test]
    public void A_client_that_cannot_file_issues_is_recorded_as_such_by_a_debug_run()
    {
        var receipt = D.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Blocked, Notes = "unsupported: private words" }, D.FileIssue)!;
        receipt.Should().NotContain("private");
        var filing = new DesktopFiling { By = L.ByPerson, Kind = DesktopFindingRisk.TechDebt, When = DesktopFindingRisk.WhenBacklog, Title = "t", Body = "b" };
        var s = D.Advance(D.Initial() with { Stage = D.FileIssue, Filing = filing }, W.OutcomeBlocked, receipt);
        (s.Stage, s.Filing!.Reason).Should().Be((D.Complete, DesktopFileIssue.Unsupported));
    }

    // ── A filing that ran out of time ───────────────────────────────────

    [Test]
    public void A_filing_that_ran_out_of_time_says_that_nothing_was_filed_and_what_it_was_about()
    {
        var s = P.Advance(DesktopFileIssueTests.CodingDeferred("tech_debt", "backlog"), W.OutcomeExpired, null);
        s.Stage.Should().Be(P.Complete, "the change is done");
        var result = DesktopFileIssue.ResultOf(s.Filing!, null);
        (result.Filed, result.NotFiledReason).Should().Be((false, "timed_out"));
        foreach (var text in new[] { s.Message, result.Summary })
            text.Should().Contain("not filed (timed_out)").And.Contain("ran out of time").And.Contain(s.Filing!.Title).And.Contain("sum_order");
    }

    // ── "Cancel the run" in a part of the issue cycle ───────────────────

    [Test]
    public void A_part_the_person_cancelled_ends_the_issue_cycle_as_cancelled_by_the_person()
    {
        var cancelled = new DesktopChildResult("child-1", "halted", ReasonCode: "cancelled",
            Message: "The person cancelled the run when the self-review loop could not go on by itself.", StageId: P.SettleOrchestrator);
        var s = C.Advance(Implementing(), W.OutcomeBlocked, null, Children(cancelled, new DesktopChildResult("child-2", "completed")));
        (s.Stage, s.ReasonCode).Should().Be((C.Halt, "cancelled"));
        s.Message.Should().StartWith(cancelled.Message).And.Contain("whole issue");
        C.TerminalDirective(s).Kind.Should().Be(DesktopDirectiveKinds.Halt);
    }

    [TestCase("wait_expired")]
    [TestCase("run_expired")]
    [TestCase(null)]
    public void A_part_that_ended_otherwise_is_not_called_cancelled(string? reason)
    {
        var s = C.Advance(Implementing(), W.OutcomeBlocked, null, Children(new DesktopChildResult("child-1", "halted", ReasonCode: reason)));
        (s.Stage, s.ReasonCode).Should().Be((C.Escalate, "child_not_completed"));
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>The same result until the run leaves the stage or asks. It must within the three attempts of a stage.</summary>
    private static DesktopCodingState UntilItLeaves(DesktopCodingState s, string outcome)
    {
        var from = s.Stage;
        var receipt = outcome == W.OutcomeSucceeded ? P.ReceiptJsonFor(from, new StepReceipt { Status = ReceiptStatus.Succeeded }) : null;
        for (var i = 0; i < 3 && s is { IsTerminal: false, PendingWait: null } && s.Stage == from; i++) s = P.Advance(P.Deserialize(P.Serialize(s)), outcome, receipt);
        (s.Stage != from || s.PendingWait is not null).Should().BeTrue($"{outcome} at {from}");
        return s;
    }

    private static DesktopCodingState NeedsDebug()
    {
        var s = T.Stuck() with { Stage = P.Green, Settle = null };
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            s = P.Advance(s, W.OutcomeFailed, P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false }));
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");
        return s;
    }

    /// <summary>The team votes on a change to the red tests that the reviewer refused.</summary>
    private static DesktopCodingState Refused(bool isChild)
    {
        var proposed = new string('b', 64);
        return T.Stuck(isChild) with
        {
            Stage = P.Settle, ProposedRedTestsSha256 = proposed, ProposedRedChangeReason = "The test read the wrong column.", RefactorDone = false,
            Settle = S.Begin(1, P.RedReview, P.SettleBy[P.RedReview], new[] { new SettleIssue("wrong_test", "minor", "test") }, 1, 0, proposed),
        };
    }

    private static DesktopCycleState Implementing()
        => C.Initial("""{"title":"t","labels":["tamma:docs","fanout"]}""", isChild: false, protocolVersion: "v2") with { Stage = C.Implement };

    private static string Children(params DesktopChildResult[] children) => JsonSerializer.Serialize(children, DesktopStepMailbox.Json);

    private static string Json(DesktopCodingState s) => P.Serialize(s);
}
