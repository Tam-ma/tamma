using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using R = Tamma.ElsaServer.BrainCell.DesktopReviewProgress;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The progress rule for review→fix loops, and the route once the agents are stuck: the
/// Orchestrator decides first (continue with a direction, known issue, tech debt) by the risk of
/// each open finding; a person decides only without authority, on the risk guard, or when asked.
/// </summary>
[TestFixture]
public class DesktopReviewProgressTests
{
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    // ── The rule ────────────────────────────────────────────────────────

    [Test]
    public void A_round_that_fixes_its_findings_with_more_tests_and_a_new_change_is_progress()
    {
        var (v1, l1) = R.Judge(null, new[] { "sum" }, true, 40, Sha('1'), 10);
        var (v2, l2) = R.Judge(l1, new[] { "avg" }, true, 42, Sha('2'), 10);
        (v1, v2).Should().Be((ReviewRoundVerdict.Progress, ReviewRoundVerdict.Progress));
        l2.Rounds.Should().Be(2);
        l2.Strikes.Should().Be(0);
        l2.SeenIds.Should().Equal("sum", "avg");
    }

    [TestCase("repeat", R.FindingRepeated)]
    [TestCase("regress", R.TestsRegressed)]
    [TestCase("red", R.TestsRegressed)]
    [TestCase("same", R.NoChange)]
    [TestCase("noids", R.NoIds)]
    public void Each_no_progress_condition_is_one_strike_then_stuck(string kind, string reason)
    {
        var (_, loop) = R.Judge(null, new[] { "sum" }, true, 40, Sha('1'), 10);
        (string[]? ids, bool green, int total, string sha) round = kind switch
        {
            "repeat" => (new[] { "sum" }, true, 42, Sha('2')),
            "regress" => (new[] { "x1" }, true, 38, Sha('2')),
            "red" => (new[] { "x1" }, false, 42, Sha('2')),
            "same" => (new[] { "x1" }, true, 42, Sha('1')),
            _ => (null, true, 42, Sha('2')),
        };
        var (first, l1) = R.Judge(loop, round.ids, round.green, round.total, round.sha, 10);
        first.Should().Be(ReviewRoundVerdict.TryDifferent);
        l1.LastReason.Should().Be(reason);

        // The different approach makes no progress either, for the same kind of reason: stuck.
        var ids = kind == "repeat" ? round.ids : round.ids is null ? null : new[] { "x2" };
        var (second, _) = R.Judge(l1, ids, round.green, kind == "regress" ? 30 : 44, kind == "same" ? Sha('1') : Sha('3'), 10);
        second.Should().Be(ReviewRoundVerdict.Stuck);
    }

    [Test]
    public void Counts_and_hashes_the_client_does_not_report_are_not_checked()
    {
        var (_, l1) = R.Judge(null, new[] { "sum" }, true, null, null, 10);
        R.Judge(l1, new[] { "avg" }, true, null, null, 10).Verdict.Should().Be(ReviewRoundVerdict.Progress);
    }

    [Test]
    public void The_hard_cap_holds_while_rounds_still_progress()
    {
        ReviewLoop? loop = null;
        ReviewRoundVerdict v = default;
        for (var i = 0; i < 4; i++) (v, loop) = R.Judge(loop, new[] { "f" + i }, true, 40 + i, Sha((char)('a' + i)), 3);
        v.Should().Be(ReviewRoundVerdict.CapReached);
        loop!.Rounds.Should().Be(4);
    }

    [Test]
    public void After_a_direction_the_rounds_and_strikes_start_over_but_the_open_ids_stay()
    {
        var (_, l1) = R.Judge(null, new[] { "sum" }, true, 40, Sha('1'), 10);
        var (_, l2) = R.Judge(l1, new[] { "sum" }, true, 40, Sha('2'), 10);
        var after = R.AfterDirection(l2)!;
        (after.Rounds, after.Strikes).Should().Be((0, 0));
        R.Judge(after, new[] { "sum" }, true, 40, Sha('3'), 10).Loop.LastReason.Should().Be(R.FindingRepeated);
    }

    // ── desktop-coding self-review ──────────────────────────────────────

    [Test]
    public void Cmp7_with_counts_and_change_hashes_carries_on_while_each_round_progresses()
    {
        var s = AtSelfReview(Start(isChild: true));
        var findings = new[] { "sum_order", "avg_order", "nan_sort_key" };
        for (var i = 0; i < findings.Length; i++)
        {
            s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(42 + 2 * i, Sha((char)('1' + i)), (findings[i], "major", "acceptance"), ("temp_dirs", "minor", "test")));
            s.Stage.Should().Be(P.Green, $"round {i + 1} progressed");
            s.AlternativeAttempt.Should().BeFalse();
            s.LastNotes.Should().Contain(findings[i]).And.Contain("everywhere the same pattern occurs").And.Contain("a test for each place");
            s = BackToSelfReview(s, 44 + 2 * i, Sha((char)('a' + i)));
        }
        s = P.Advance(s, W.OutcomeSucceeded, SelfReview(true, 48, Sha('f'), ("temp_dirs", "minor", "test")));
        s.Stage.Should().Be(P.Complete);
        P.ResultOf(s).DeferredAs.Should().BeNull("nothing was deferred: the work was finished");
    }

    [Test]
    public void A_repeat_then_a_successful_different_approach_continues()
    {
        var s = AtSelfReview(Start(isChild: true));
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40, Sha('1'), ("sum_order", "major", "acceptance")));
        s = BackToSelfReview(s, 40, Sha('2'));
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40, Sha('2'), ("sum_order", "major", "acceptance")));

        s.Stage.Should().Be(P.Green);
        s.AlternativeAttempt.Should().BeTrue();
        s.LastNotes.Should().Contain("previous fix was rejected").And.Contain("sum_order").And.Contain("different approach");
        var green = P.StepFor(s);
        green.RecommendedTier.Should().Be(ModelTier.Frontier, "the different approach runs on another model tier");
        green.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Tier.Should().Be(ModelTier.Frontier);

        s = BackToSelfReview(s, 42, Sha('3'));
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(42, Sha('3'), ("avg_order", "major", "acceptance")));
        s.Stage.Should().Be(P.Green, "the different approach fixed it: progress");
        s.SelfReviewLoop!.Strikes.Should().Be(0);
        P.StepFor(s).RecommendedTier.Should().Be(ModelTier.Balanced);
    }

    [Test]
    public void The_same_finding_rejected_after_a_different_approach_is_stuck_and_goes_to_the_Orchestrator()
    {
        var s = Stuck(isChild: true);
        s.Stage.Should().Be(P.SettleOrchestrator);
        s.Settle!.Trigger.Should().Be(R.StuckReason);
        s.Settle.Mode.Should().Be(DesktopReviewSettle.Orchestrator);
        s.IsTerminal.Should().BeFalse("stuck is not an end, and not the person yet");
        var step = P.StepFor(s);
        step.Role.Should().Be(BrainRole.Orchestrator);
        step.Brief.Should().Contain("stuck").And.Contain("settle.assessment").And.Contain("tech_debt").And.Contain("known_issue")
            .And.Contain("settle.direction").And.Contain("fix_next").And.Contain("cannot accept a critical finding");
    }

    [Test]
    public void The_runaway_guard_goes_the_same_route_with_its_own_reason()
    {
        var s = AtSelfReview(P.Initial(Issue(), true, "v2", maxReviewRounds: 2));
        for (var i = 0; i < 3; i++)
        {
            s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40 + i, Sha((char)('1' + i)), ("f" + i, "major", "acceptance")));
            if (s.Stage != P.Green) break;
            s = BackToSelfReview(s, 41 + i, Sha((char)('a' + i)));
        }
        s.Stage.Should().Be(P.SettleOrchestrator);
        s.Settle!.Trigger.Should().Be(R.RoundCapReason, "a guard stop is not a stuck question");
        P.StepFor(s).Brief.Should().Contain("runaway guard");
    }

    [Test]
    public void The_round_cap_is_config_with_a_generous_default()
    {
        Start().MaxReviewRounds.Should().Be(10);
        P.Initial(Issue(), false, "v2", maxReviewRounds: 0).MaxReviewRounds.Should().Be(10);
        P.Initial(Issue(), false, "v2", maxReviewRounds: 500).MaxReviewRounds.Should().Be(R.MaxMaxRounds);
    }

    [Test]
    public void A_v1_run_cannot_settle_and_escalates_stuck()
    {
        var s = AtSelfReview(P.Initial(Issue(), false, "v1"));
        s = RepeatTwice(s);
        s.Stage.Should().Be(P.Escalate);
        s.ReasonCode.Should().Be(R.StuckReason);
    }

    // ── The Orchestrator decides ────────────────────────────────────────

    [Test]
    public void Orchestrator_continue_with_a_direction_resumes_and_the_direction_reaches_the_next_prompts()
    {
        var s = Decide(Stuck(), "revise", Assess("sum_order", "wrong_results", "common", "major"),
            direction: "Use Kahan summation in one shared helper for SUM and AVERAGE");
        s.PendingWait!.Kind.Should().Be("action_approval", "the run's dial decides whether the Orchestrator has the authority");
        s.PendingWait.ActionKey.Should().Be(DesktopReviewSettle.ActionRevise);
        s.PendingWait.Options[0].Id.Should().Be("approve");

        s = P.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(P.Green);
        s.Settle!.ResolvedBy.Should().Be("orchestrator");
        s.Settle.Resolution.Should().Be("direction");
        P.StepFor(s).Brief.Should().Contain("Use Kahan summation in one shared helper");
        s = BackToSelfReview(s, 44, Sha('9'));
        P.StepFor(s).Brief.Should().Contain("Use Kahan summation in one shared helper", "the reviewer gets the direction too");
        s.SelfReviewLoop!.Strikes.Should().Be(0);
    }

    [Test]
    public void Orchestrator_replan_redesigns_first_and_keeps_the_red_tests()
    {
        var s = Decide(Stuck(), "replan", Assess("sum_order", "wrong_results", "common", "major"),
            direction: "Move the aggregate functions into one evaluator");
        s = P.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(P.Design);
        s.Settle!.Resolution.Should().Be("replan");
        P.StepFor(s).Brief.Should().Contain("Move the aggregate functions into one evaluator");
        P.Advance(s, W.OutcomeSucceeded, Ok(P.Design)).Stage.Should().Be(P.Green, "the accepted red tests stay");
    }

    [Test]
    public void Orchestrator_known_issue_on_a_low_unlikely_finding_completes_done_with_a_known_issue()
    {
        var s = Decide(Stuck(category: "plan"), "known_issue", Assess("sum_order", "cosmetic", "rare", "minor"), when: "backlog");
        s.Settle!.Loop!.Recommended.Should().Be(DesktopFindingRisk.KnownIssue);
        s = P.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(P.Complete);
        var result = P.ResultOf(s);
        (result.DeferredAs, result.FixWhen, result.DeferredBy).Should().Be(("known_issue", "backlog", "orchestrator"));
        result.ReviewSettled.Should().BeTrue();
        result.ReviewNotes!.Select(n => n.Id).Should().Contain("sum_order");
        s.Message.Should().Contain("known issue").And.Contain("backlog");
    }

    [Test]
    public void Orchestrator_tech_debt_on_a_medium_finding_carries_its_priority_and_needs_a_suggested_fix()
    {
        var assessed = Assess("sum_order", "degraded", "common", "major");
        DesktopFindingRisk.Read(new List<FindingAssessmentReceipt> { assessed }, new[] { "sum_order" })!.Single()
            .Should().Match<FindingAssessment>(a => DesktopFindingRisk.RecommendFor(a) == DesktopFindingRisk.TechDebt && DesktopFindingRisk.PriorityOf(a) == "p1");

        var withoutFix = Decide(Stuck(category: "plan"), "tech_debt", assessed, when: "fix_next");
        withoutFix.PendingWait!.Kind.Should().Be("escalation", "tech debt without a suggested fix goes to the person");

        // The reviewer said medium (minor on this scale), so the Orchestrator's minor stands.
        var s = Decide(Stuck(category: "plan", severity: "medium"), "tech_debt", Assess("sum_order", "degraded", "rare", "minor"), when: "backlog", fix: "Share one accumulator");
        s = P.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(P.Complete);
        var result = P.ResultOf(s);
        (result.DeferredAs, result.Priority).Should().Be(("tech_debt", "p2"));
        s.Settle!.Loop!.SuggestedFix.Should().Be("Share one accumulator");
    }

    [Test]
    public void A_critical_finding_blocks_Orchestrator_acceptance_and_goes_to_a_person()
    {
        var s = Decide(Stuck(), "known_issue", Assess("sum_order", "wrong_results", "common", "major"), when: "backlog", rationale: "ship it");
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRiskGuard);
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.ReasonCode.Should().Be(R.StuckReason);
        s.PendingWait.Question.Should().Contain("critical").And.Contain("impact wrong_results").And.Contain("Recommended: continue with a direction");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(
            "retry", P.ChoiceTechDebtFixNext, P.ChoiceTechDebt, P.ChoiceKnownIssueFixNext, P.ChoiceKnownIssue, "abort");
    }

    [Test]
    public void The_person_card_lists_the_recommended_option_first()
    {
        var s = Decide(Stuck(category: "plan", severity: "medium"), "person", Assess("sum_order", "cosmetic", "rare", "minor"));
        s.PendingWait!.Options[0].Id.Should().Be(P.ChoiceKnownIssue);
        s.PendingWait.Options.Last().Id.Should().Be("abort");
    }

    [Test]
    public void A_departure_from_the_risk_guidance_without_a_rationale_goes_to_the_person()
    {
        var s = Decide(Stuck(category: "plan"), "tech_debt", Assess("sum_order", "cosmetic", "rare", "minor"), when: "backlog", fix: "later", rationale: null);
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRule);
        s.PendingWait!.Kind.Should().Be("escalation");
    }

    // ── The person decides ──────────────────────────────────────────────

    [TestCase("retry", "Drop nan_sort_key: NaN cannot be typed in the UI", P.Green)]
    [TestCase(P.ChoiceKnownIssue, null, P.Complete)]
    [TestCase(P.ChoiceKnownIssueFixNext, null, P.Complete)]
    [TestCase(P.ChoiceTechDebt, "Use a total order for NaN", P.Complete)]
    [TestCase(P.ChoiceTechDebtFixNext, null, P.Complete)]
    [TestCase("abort", null, P.Halt)]
    public void Each_person_answer_routes(string choice, string? answer, string stage)
    {
        var s = Decide(Stuck(), "person", Assess("sum_order", "wrong_results", "common", "major"));
        s.PendingWait!.Options.Should().HaveCount(6);
        s = P.ApplyHumanResponse(s, false, choice, answer);
        s.Stage.Should().Be(stage);
        s.Settle!.ResolvedBy.Should().Be("person");
        switch (choice)
        {
            case "retry":
                P.StepFor(s).Brief.Should().Contain(answer!);
                s.Settle.Resolution.Should().Be("direction");
                break;
            case "abort":
                s.ReasonCode.Should().Be("cancelled");
                s.Settle.Resolution.Should().Be("cancel");
                break;
            default:
                var result = P.ResultOf(s);
                result.DeferredAs.Should().Be(choice.StartsWith("tech_debt") ? "tech_debt" : "known_issue");
                result.FixWhen.Should().Be(choice.EndsWith("fix_next") ? "fix_next" : "backlog");
                result.DeferredBy.Should().Be("person");
                if (answer is not null) s.Settle.Loop!.SuggestedFix.Should().Be(answer);
                break;
        }
    }

    [Test]
    public void An_automatic_continue_without_a_direction_asks_again()
    {
        var s = Decide(Stuck(), "person", Assess("sum_order", "wrong_results", "common", "major"));
        s = P.ApplyHumanResponse(s, false, "retry", "  ", DesktopLoopSettle.ByOrchestrator);
        s.PendingWait!.Question.Should().StartWith("A direction needs text");
        s.Stage.Should().Be(P.SettleOrchestrator);
    }

    [Test]
    public void A_person_decision_in_a_child_escalates_stuck_to_the_parent()
    {
        var s = Decide(Stuck(isChild: true), "person", Assess("sum_order", "wrong_results", "common", "major"));
        s.Stage.Should().Be(P.Escalate);
        s.ReasonCode.Should().Be(R.StuckReason);
        s.Settle!.Resolution.Should().Be("handed_to_parent");
    }

    [Test]
    public void The_event_carries_the_path_and_the_risk_assessment()
    {
        var s = Decide(Stuck(category: "plan"), "known_issue", Assess("sum_order", "cosmetic", "rare", "minor"), when: "backlog");
        s = P.ApplyHumanResponse(s, false, "approve", null);
        var data = DesktopReviewSettle.EventData(P.WorkflowId, s.Settle!);
        data["trigger"].Should().Be(R.StuckReason);
        data["resolvedBy"].Should().Be("orchestrator");
        data["resolution"].Should().Be("known_issue");
        data["when"].Should().Be("backlog");
        var assessed = ((IEnumerable<Dictionary<string, object?>>)data["assessment"]!).Single();
        assessed["impact"].Should().Be("cosmetic");
        assessed["impactReason"].Should().Be("why impact");
    }

    [Test]
    public void The_bridge_keeps_the_new_counts_and_hash_and_refuses_bad_ones()
    {
        var json = Rejected(41, Sha('4'), ("f", "major", "acceptance"));
        var c = BrainCellWire.Deserialize<StepReceipt>(json).Coding!;
        (c.TestsTotal, c.ChangeSha256).Should().Be((41, Sha('4')));
        P.ReceiptJsonFor(P.SelfReview, new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { ChangeSha256 = "nope" } })
            .Should().BeNull();
        P.ReceiptJsonFor(P.SelfReview, new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { TestsTotal = -1 } })
            .Should().BeNull();
    }

    [Test]
    public void The_self_review_brief_asks_for_every_instance_at_once_and_a_recheck_of_what_the_fix_touched()
    {
        var s = AtSelfReview(Start());
        P.StepFor(s).Brief.Should().Contain("Report everything at once").And.Contain("coding.tests_total");
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40, Sha('1'), ("sum_order", "major", "acceptance")));
        s = BackToSelfReview(s, 42, Sha('2'));
        P.StepFor(s).Brief.Should().Contain("Re-check every earlier finding (sum_order)").And.Contain("everything the latest fix touched");
    }

    // ── review fixes: the guard, answers, back-and-forth, absent values, expiry ──

    [TestCase("critical", "acceptance")]
    [TestCase("major", "security")]
    [TestCase("minor", "security")]
    public void A_reviewer_critical_or_security_finding_rated_low_by_the_orchestrator_still_goes_to_a_person(string severity, string category)
    {
        var s = StuckOn("sql_inject", severity, category);
        s.Stage.Should().Be(P.SettleOrchestrator);
        s = Decide(s, "known_issue", Assess("sql_inject", "internal", "theoretical", "minor"), when: "backlog");
        s.PendingWait!.Kind.Should().Be("escalation", "only a person can accept a critical finding");
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRiskGuard);
        var rated = s.Settle.Loop!.Assessment!.Single();
        rated.Severity.Should().Be("critical", "the Orchestrator's rating is never below the reviewer's");
        rated.SeverityReason.Should().Contain("raised from minor");
    }

    [TestCase(null, "major")]
    [TestCase("severe", "major")]
    [TestCase("high", "major")]
    [TestCase("blocker", "critical")]
    [TestCase("medium", "minor")]
    [TestCase("style", "trivial")]
    public void An_unknown_reviewer_severity_fails_closed(string? reviewer, string expected)
        => DesktopFindingRisk.ReviewerSeverity(reviewer).Should().Be(expected);

    [TestCase("security", true)]
    [TestCase("Security-Injection", true)]
    [TestCase("vulnerability", true)]
    [TestCase("appsec", true)]
    [TestCase("correctness", false)]
    public void Security_categories_are_recognised_by_their_name(string category, bool security)
        => DesktopFindingRisk.IsSecurity(category).Should().Be(security);

    [Test]
    public void A_duplicate_finding_id_uses_its_most_severe_entry()
    {
        var floored = DesktopFindingRisk.FloorByReviewer(
            DesktopFindingRisk.Read(new List<FindingAssessmentReceipt> { Assess("x", "internal", "rare", "minor") }, new[] { "x" })!,
            new[] { new SettleIssue("x", "minor", "plan"), new SettleIssue("x", "critical", "plan") });
        floored.Single().Severity.Should().Be("critical");
    }

    [Test]
    public void The_orchestrator_may_rate_a_finding_higher_than_the_reviewer()
    {
        var s = Decide(Stuck(), "revise", Assess("sum_order", "wrong_results", "common", "critical"), direction: "Fix the order");
        s.Settle!.Loop!.Assessment!.Single().Severity.Should().Be("critical");
    }

    [TestCase("aprove")]
    [TestCase("")]
    [TestCase("approve")]
    public void An_unknown_answer_on_the_person_card_asks_again_and_cancels_nothing(string choice)
    {
        var s = Decide(Stuck(), "person", Assess("sum_order", "wrong_results", "common", "major"));
        s.PendingWait!.Kind.Should().Be("escalation");
        var again = P.ApplyHumanResponse(s, false, choice, null);
        again.IsTerminal.Should().BeFalse("only an explicit abort cancels");
        again.Stage.Should().Be(P.SettleOrchestrator);
        again.PendingWait!.Kind.Should().Be("escalation");
        again.PendingWait.Question.Should().Contain(choice.Length == 0 ? "No option was chosen" : "is not one of the options");
        again.Settle!.ResolvedBy.Should().BeNull();
    }

    [Test]
    public void A_typo_on_the_orchestrator_approval_card_asks_again()
    {
        var s = Decide(Stuck(), "revise", Assess("sum_order", "wrong_results", "common", "major"), direction: "Fix the order");
        var again = P.ApplyHumanResponse(s, false, "aprove", null);
        again.IsTerminal.Should().BeFalse();
        again.PendingWait!.Kind.Should().Be("action_approval");
        P.ApplyHumanResponse(again, false, "abort", null).ReasonCode.Should().Be("cancelled");
    }

    [Test]
    public void The_self_review_brief_says_a_new_finding_gets_a_new_id()
        => P.SelfReviewRules.Should().Contain("a new finding gets an id not used before in this run")
            .And.Contain("an earlier finding keeps its id");

    [Test]
    public void Findings_that_alternate_between_rounds_are_stuck_not_the_round_cap()
    {
        var (v1, l1) = R.Judge(null, new[] { "A" }, true, null, null, 10);
        var (v2, l2) = R.Judge(l1, new[] { "B" }, true, null, null, 10);
        var (v3, l3) = R.Judge(l2, new[] { "A" }, true, null, null, 10);
        var (v4, l4) = R.Judge(l3, new[] { "B" }, true, null, null, 10);
        new[] { v1, v2, v3, v4 }.Should().Equal(
            ReviewRoundVerdict.Progress, ReviewRoundVerdict.Progress, ReviewRoundVerdict.TryDifferent, ReviewRoundVerdict.Stuck);
        l3.LastReason.Should().Be(R.FindingRepeated);
        l4.Repeated.Should().Equal("B");
    }

    [Test]
    public void A_round_that_reports_no_change_hash_is_not_compared_with_an_older_one()
    {
        var s = AtSelfReview(Start());
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40, Sha('1'), ("a1", "major", "acceptance")));
        s = BackToSelfReview(s, null, null);
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(null, null, ("a2", "major", "acceptance")));
        s.Stage.Should().Be(P.Green);
        s.SelfReviewLoop!.LastReason.Should().BeNull("a missing hash is skipped, not the last round's hash");
        s.SelfReviewLoop.ChangeChecked.Should().BeFalse();
        s.SelfReviewLoop.TestsCountChecked.Should().BeFalse();
        s.SelfReviewLoop.Strikes.Should().Be(0);
        DesktopSettleEvents.RoundData("desktop-coding", P.SelfReview, s.SelfReviewLoop)["changeCheck"].Should().Be("skipped");
    }

    [Test]
    public void An_expired_loop_settle_wait_says_what_was_waiting()
    {
        var s = Decide(Stuck(), "person", Assess("sum_order", "wrong_results", "common", "major"));
        var expired = P.ApplyHumanResponse(s, true, null, null);
        expired.ReasonCode.Should().Be("wait_expired");
        expired.Message.Should().Contain("self-review loop").And.Contain("stuck").And.NotContain("debug");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static string Sha(char c) => new(c, 64);

    private static string Issue() => BrainCellWire.Serialize(new IssueContext { Title = "Sort rows", Summary = "AC-4.", Labels = new() });

    private static DesktopCodingState Start(bool isChild = false) => P.Initial(Issue(), isChild, "v2");

    /// <summary>The same blocking finding three rounds in a row (with a different approach in between): stuck.</summary>
    internal static DesktopCodingState Stuck(bool isChild = false, string category = "acceptance", string severity = "major")
        => RepeatTwice(AtSelfReview(Start(isChild)), category, severity: severity);

    private static DesktopCodingState StuckOn(string id, string severity, string category)
        => RepeatTwice(AtSelfReview(Start()), category, id, severity);

    internal static DesktopCodingState StuckOnAll(IReadOnlyList<string> ids) => RepeatTwice(AtSelfReview(Start()), ids.Select(id => (id, "major", "acceptance")).ToArray());

    private static DesktopCodingState RepeatTwice(DesktopCodingState s, string category = "acceptance", string id = "sum_order", string severity = "major")
        => RepeatTwice(s, (id, severity, category));

    private static DesktopCodingState RepeatTwice(DesktopCodingState s, params (string Id, string Severity, string Category)[] issues)
    {
        for (var i = 0; i < 3; i++)
        {
            s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(40, Sha((char)('1' + i)), issues));
            if (s.Stage != P.Green) break;
            s = BackToSelfReview(s, 40, Sha((char)('a' + i)));
        }
        return s;
    }

    /// <summary>From green: a new change, and the same blocking finding in its self-review.</summary>
    internal static DesktopCodingState SameFindingAgain(DesktopCodingState s, int round)
        => P.Advance(BackToSelfReview(s, 40, Sha((char)('a' + round))), W.OutcomeNeedsRevision, Rejected(40, Sha((char)('1' + round)), ("sum_order", "major", "acceptance")));

    internal static FindingAssessmentReceipt Assess(string id, string impact, string probability, string severity) => new()
    {
        Id = id, Impact = impact, Probability = probability, Severity = severity, Workaround = false,
        ImpactReason = "why impact", ProbabilityReason = "why probability", SeverityReason = "why severity",
    };

    internal static DesktopCodingState Decide(
        DesktopCodingState s, string decision, FindingAssessmentReceipt assessment,
        string? direction = null, string? when = null, string? fix = null, string? rationale = "the reason")
    {
        s.Stage.Should().Be(P.SettleOrchestrator);
        var receipt = P.ReceiptJsonFor(P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = decision, Reason = "because", Direction = direction, When = when, SuggestedFix = fix, Rationale = rationale,
                Assessment = new() { assessment },
            },
        })!;
        return P.Advance(s, W.OutcomeSucceeded, receipt);
    }

    private static DesktopCodingState AtSelfReview(DesktopCodingState s)
    {
        s = Step(s, P.Design, Ok(P.Design));
        s = Step(s, P.Red, RedOk());
        s = Step(s, P.Green, GreenOk(40, Sha('0')));
        s = Step(s, P.Refactor, RefactorOk());
        s = Step(s, P.Verify, VerifyOk(40));
        s.Stage.Should().Be(P.SelfReview);
        return s;
    }

    private static DesktopCodingState BackToSelfReview(DesktopCodingState s, int? total, string? sha)
    {
        s = Step(s, P.Green, GreenOk(total, sha));
        return Step(s, P.Verify, VerifyOk(total));
    }

    private static DesktopCodingState Step(DesktopCodingState s, string stage, string receipt)
    {
        s.Stage.Should().Be(stage);
        return P.Advance(s, W.OutcomeSucceeded, receipt);
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}; all good" }).ToList();

    private static string Rejected(int? total, string? sha, params (string Id, string Severity, string Category)[] issues)
        => SelfReview(false, total, sha, issues);

    private static string SelfReview(bool approved, int? total, string? sha, params (string Id, string Severity, string Category)[] issues)
        => P.ReceiptJsonFor(P.SelfReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewApproved = approved,
            TestsPassed = true,
            ReviewIssues = issues.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList(),
            Coding = new CodingReceipt { Checks = AllDone(P.SelfReview), TestsTotal = total, ChangeSha256 = sha },
        })!;

    private static string Ok(string stage) => P.ReceiptJsonFor(stage, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    })!;

    private static string RedOk() => P.ReceiptJsonFor(P.Red, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt
        {
            Checks = AllDone(P.Red), TestsWritten = 40, TestsFailed = 40, FailReason = P.FailAssertion, RedTestsSha256 = RedSha,
        },
    })!;

    private static string GreenOk(int? total, string? sha) => P.ReceiptJsonFor(P.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha, TestsTotal = total, ChangeSha256 = sha },
    })!;

    private static string RefactorOk() => P.ReceiptJsonFor(P.Refactor, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    })!;

    private static string VerifyOk(int? total) => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify), TestsTotal = total },
    })!;
}
