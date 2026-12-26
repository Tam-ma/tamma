using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Port of tamma-desktop #538 ("the answer changes what happens next, and the cap survives it"):
/// after the person answers "continue", the counters start over. Before this, the same result
/// then got a whole new round of attempts before Tamma asked again, so a step nothing could fix
/// looped for an hour, one answer at a time. Now that same result, coming back before its stage
/// succeeds or another result comes in between, asks again at once. A result is closed codes
/// (stage, why, what was missing), never the reply's text.
/// </summary>
[TestFixture]
public class DesktopSameResultAfterAnswerTests
{
    private static string Failed(string notes) => "{\"status\":\"failed\",\"notes\":\"" + notes + "\"}";

    // ── debug ───────────────────────────────────────────────────────────

    private static DesktopDebugState DebugAt(string stage) => D.Initial() with { Stage = stage };

    private static string EvidenceMissing()
        => DesktopDebugPolicyTests.Receipt(new DebugReceipt { Evidence = D.EvidenceEnough });

    private static DesktopDebugState DebugFailUntilAsked(DesktopDebugState s, Func<int, string?> receipt, string outcome)
    {
        for (var i = 0; i <= D.MaxRetries; i++) s = D.Advance(s, outcome, receipt(i));
        s.PendingWait.Should().NotBeNull();
        return s;
    }

    [Test]
    public void Debug_the_same_missing_evidence_right_after_the_answer_asks_again_at_once()
    {
        var asked = DebugFailUntilAsked(DebugAt(D.Gather), _ => EvidenceMissing(), W.OutcomeSucceeded);
        asked.PendingWait!.ReasonCode.Should().Be("evidence_missing");

        var answered = D.ApplyHumanResponse(asked, false, D.ChoiceRetry);
        answered.Attempts.Should().BeEmpty("the answer still starts the counters over");

        var again = D.Advance(answered, W.OutcomeSucceeded, EvidenceMissing());
        again.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        again.Stage.Should().Be(D.Gather);
        again.PendingWait.Question.Should().Contain("right after your answer").And.Contain("check:data");
        again.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        // Each answer gets one try: the same result asks again, every time.
        var twice = D.Advance(D.ApplyHumanResponse(again, false, D.ChoiceRetry), W.OutcomeSucceeded, EvidenceMissing());
        twice.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
    }

    [Test]
    public void Debug_a_reworded_failure_is_still_the_same_result()
    {
        var asked = DebugFailUntilAsked(DebugAt(D.Gather), i => Failed($"attempt {i}: npm says wrangler is missing"), W.OutcomeFailed);
        asked.PendingWait!.ReasonCode.Should().Be("step_failed");

        var again = D.Advance(D.ApplyHumanResponse(asked, false, D.ChoiceRetry), W.OutcomeFailed,
            Failed("now it says: command not found: wrangler"));
        again.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
    }

    [Test]
    public void Debug_a_different_result_after_the_answer_gets_the_normal_attempts()
    {
        var asked = DebugFailUntilAsked(DebugAt(D.Gather), _ => EvidenceMissing(), W.OutcomeSucceeded);
        var answered = D.ApplyHumanResponse(asked, false, D.ChoiceRetry);

        var different = D.Advance(answered, W.OutcomeFailed, Failed("x"));
        different.PendingWait.Should().BeNull("a different result is progress of a kind; the normal cap applies");
        different.Attempts[D.Gather].Should().Be(1);
        different.AnsweredResultCode.Should().BeNull();

        // …and the answered result coming back after that is counted, not asked about.
        D.Advance(different, W.OutcomeSucceeded, EvidenceMissing()).PendingWait.Should().BeNull();
    }

    [Test]
    public void Debug_success_of_the_answered_stage_forgets_the_answered_result()
    {
        var asked = DebugFailUntilAsked(DebugAt(D.Gather), _ => EvidenceMissing(), W.OutcomeSucceeded);
        var passed = D.Advance(D.ApplyHumanResponse(asked, false, D.ChoiceRetry), W.OutcomeSucceeded,
            DesktopDebugPolicyTests.Gathered(D.EvidenceEnough));

        passed.Stage.Should().Be(D.Reproduce);
        passed.AnsweredResultCode.Should().BeNull();
    }

    // ── coding ──────────────────────────────────────────────────────────

    private static DesktopCodingState CodingAtDesign()
        => C.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t" }), isChild: false, protocolVersion: "v2");

    private static DesktopCodingState CodingFailUntilAsked(DesktopCodingState s)
    {
        for (var i = 0; i < C.MaxRetriesFor(s, C.Design); i++) s = C.Advance(s, W.OutcomeFailed, Failed($"try {i}"));
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        return s;
    }

    [Test]
    public void Coding_the_same_failure_right_after_the_answer_asks_again_at_once()
    {
        var answered = C.ApplyHumanResponse(CodingFailUntilAsked(CodingAtDesign()), false, "retry", "use the existing CSV writer");
        answered.Attempts.Should().BeEmpty();

        var again = C.Advance(answered, W.OutcomeFailed, Failed("reworded, but the same failure"));
        again.PendingWait!.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        again.Stage.Should().Be(C.Design);
        again.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
    }

    [Test]
    public void Coding_a_different_result_after_the_answer_gets_the_normal_attempts()
    {
        var answered = C.ApplyHumanResponse(CodingFailUntilAsked(CodingAtDesign()), false, "retry", "use the existing CSV writer");

        var different = C.Advance(answered, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        different.PendingWait.Should().BeNull();
        different.Stage.Should().Be(C.Design, "a receipt without the design evidence is sent back");
        different.AnsweredResultCode.Should().BeNull();

        C.Advance(different, W.OutcomeFailed, Failed("x")).PendingWait.Should().BeNull();
    }

    // ── issue cycle ─────────────────────────────────────────────────────

    private static DesktopCycleState CycleAt(string stage)
        => P.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false, protocolVersion: "v2") with { Stage = stage };

    private static DesktopCycleState CycleFail(DesktopCycleState s, string stage, int times, string outcome = W.OutcomeNeedsRevision)
    {
        for (var i = 0; i < times; i++)
            s = P.Advance(s with { Stage = stage }, outcome, "{\"status\":\"needs_revision\",\"notes\":\"round " + i + "\"}");
        return s;
    }

    /// <summary>Verify out of attempts, re-planned, out of attempts again: the person is asked.</summary>
    private static DesktopCycleState CycleVerifyAsked()
    {
        var s = CycleFail(CycleAt(P.Verify), P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        s = CycleFail(s, P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        return s;
    }

    [Test]
    public void Cycle_verify_failing_the_same_way_after_the_answer_and_a_repair_asks_again_at_once()
    {
        var answered = P.ApplyHumanResponse(CycleVerifyAsked(), false, "retry", "the export needs the new locale flag");
        answered.Stage.Should().Be(P.Repair);

        var repaired = P.Advance(answered, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        repaired.Stage.Should().Be(P.Verify);

        var again = P.Advance(repaired, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\",\"notes\":\"still red, other words\"}");
        again.IsTerminal.Should().BeFalse();
        again.PendingWait!.ReasonCode.Should().Be(P.SameResultAfterAnswer);
        again.PendingWait.Question.Should().Contain("right after your answer").And.Contain("still red, other words");
        again.PendingWait.Kind.Should().Be("escalation");
    }

    [Test]
    public void Cycle_a_different_result_in_between_gets_the_normal_attempts()
    {
        var answered = P.ApplyHumanResponse(CycleVerifyAsked(), false, "retry", "the export needs the new locale flag");

        var repairFailed = P.Advance(answered, W.OutcomeFailed, Failed("x"));
        repairFailed.PendingWait.Should().BeNull();
        repairFailed.AnsweredResultCode.Should().BeNull();

        // The verify failure after that is counted against the normal budget, not asked about.
        var repaired = P.Advance(repairFailed, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        var verifyFailed = P.Advance(repaired, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\",\"notes\":\"still red\"}");
        verifyFailed.PendingWait.Should().BeNull();
        verifyFailed.Attempts[P.Verify].Should().Be(2, "repair and verify share one budget: the repair failure and this one");
    }

    [Test]
    public void Cycle_a_base_branch_that_moves_again_right_after_the_answer_asks_again_at_once()
    {
        // Out of attempts on a moving base after a re-plan: the person is asked.
        var s = CycleAt(P.Sync) with { Replanned = true, Attempts = new Dictionary<string, int> { ["base_moved"] = P.MaxRetriesFor(P.Verify) } };
        s = P.Advance(s, W.OutcomeSucceeded, "{\"status\":\"succeeded\",\"changed\":true}");
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");

        var answered = P.ApplyHumanResponse(s, false, "retry", "merge main once more");
        answered.Stage.Should().Be(P.Verify);
        var verified = P.Advance(answered, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        verified.Stage.Should().Be(P.Sync);

        var movedAgain = P.Advance(verified, W.OutcomeSucceeded, "{\"status\":\"succeeded\",\"changed\":true}");
        movedAgain.PendingWait!.ReasonCode.Should().Be(P.SameResultAfterAnswer);
        movedAgain.PendingWait.Question.Should().Contain("moved again right after your answer");

        // A sync that changes nothing is sync's success: the answered result is forgotten.
        P.Advance(verified, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}").AnsweredResultCode.Should().BeNull();
    }

    [Test]
    public void A_result_is_closed_codes_never_the_reply_text()
    {
        var s = CycleVerifyAsked();
        s.LastResultCode.Should().Be($"{P.Verify}|retries_exhausted");
        s.LastResultCode.Should().NotContain("round", "the reply's notes never reach the result");
    }

    [Test]
    public void Debug_a_hypothesis_id_does_not_reach_the_result_and_each_kind_counts_once()
    {
        D.ResultOf(D.Experiment, new[] { "prediction:h7", "one_variable:h7", "prediction:h9" })
            .Should().Be($"{D.Experiment}|evidence_missing|one_variable,prediction");
        D.ResultOf(D.Gather, new[] { "check:data", "evidence_document" })
            .Should().Be(D.ResultOf(D.Gather, new[] { "evidence_document", "check:data", "check:data" }), "order and repeats do not matter");
        D.ResultOf(D.Gather, null).Should().Be($"{D.Gather}|step_failed");
    }

    // ── coding: more paths ──────────────────────────────────────────────

    private static string DesignReceipt() => C.ReceiptJsonFor(C.Design, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Coding = new CodingReceipt
        {
            Checks = C.RequiredChecks(C.Design).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "read src/; ok" }).ToList(),
        },
    })!;

    [Test]
    public void Coding_success_of_the_answered_stage_forgets_the_answered_result()
    {
        var answered = C.ApplyHumanResponse(CodingFailUntilAsked(CodingAtDesign()), false, "retry", "use the existing CSV writer");
        answered.AnsweredResultCode.Should().Be($"{C.Design}|{C.Design}|");

        var designed = C.Advance(answered, W.OutcomeSucceeded, DesignReceipt());
        designed.Stage.Should().NotBe(C.Design);
        designed.AnsweredResultCode.Should().BeNull();
    }

    [Test]
    public void Coding_a_question_after_debugging_failed_remembers_debugging_not_an_older_green_result()
    {
        var s = CodingAtDesign() with
        {
            Stage = C.Debug, DebugAvailable = true, Redesigned = true,
            DebugRounds = C.MaxDebugRounds - 1, LastResultCode = $"{C.Green}|{C.Green}|",
        };
        var asked = C.Advance(s, W.OutcomeFailed, null);
        asked.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        asked.LastResultCode.Should().Be($"{C.Debug}|debug_failed");

        var answered = C.ApplyHumanResponse(asked, false, "retry", "the cache key is wrong");
        answered.Stage.Should().Be(C.Green);
        C.Advance(answered, W.OutcomeFailed, Failed("green fails")).PendingWait.Should().BeNull(
            "the person answered the debugging question, not a green failure");
    }

    [Test]
    public void Persisted_state_round_trips_the_results_and_an_old_state_without_them_loads()
    {
        var answered = C.ApplyHumanResponse(CodingFailUntilAsked(CodingAtDesign()), false, "retry", "x");
        var back = C.Deserialize(C.Serialize(answered));
        back.LastResultCode.Should().Be(answered.LastResultCode);
        back.AnsweredResultCode.Should().Be(answered.AnsweredResultCode);

        var old = System.Text.Json.Nodes.JsonNode.Parse(C.Serialize(CodingAtDesign()))!.AsObject();
        old.Remove("lastResultCode");
        old.Remove("answeredResultCode");
        var loaded = C.Deserialize(old.ToJsonString());
        loaded.AnsweredResultCode.Should().BeNull();
        loaded.Stage.Should().Be(C.Design);
    }

    [Test]
    public void Cycle_success_of_the_answered_stage_forgets_the_answered_result()
    {
        var answered = P.ApplyHumanResponse(CycleVerifyAsked(), false, "retry", "the export needs the new locale flag");
        var repaired = P.Advance(answered, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        var verified = P.Advance(repaired, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");

        verified.AnsweredResultCode.Should().BeNull();
        verified.Stage.Should().NotBe(P.Verify);
    }

    [Test]
    public void A_blocked_question_answered_tracks_blocked_on_new_runs_and_remembers_nothing_on_old_runs()
    {
        var blocked = P.Advance(CycleAt(P.Implement), W.OutcomeBlocked, null);
        blocked.PendingWait!.ReasonCode.Should().Be("blocked");
        P.ApplyHumanResponse(blocked, false, "retry", "installed it").AnsweredResultCode.Should().Be($"{P.Implement}|blocked");

        var old = CycleAt(P.Implement) with { KeepCountsOnAutoRetry = false };
        var oldBlocked = P.Advance(old, W.OutcomeBlocked, null);
        P.ApplyHumanResponse(oldBlocked, false, "retry", "installed it").AnsweredResultCode.Should().BeNull();
    }
}
