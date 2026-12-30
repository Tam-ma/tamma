using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The progress rule in the other review→fix loops: desktop-debug's fix review and
/// desktop-issue-cycle's review. A review that sends progressing work back is not counted against
/// the old fixed budget; a stuck loop goes to the flow's settle (debug: team, then the Orchestrator; the cycle: the Orchestrator, which may re-plan).
/// </summary>
[TestFixture]
public class DesktopReviewProgressOtherFlowsTests
{
    private const string Ok = W.OutcomeSucceeded;

    // ── desktop-debug: fix ⇄ verify ⇄ review ────────────────────────────

    [Test]
    public void Debug_fix_review_rounds_that_progress_go_past_the_old_fix_round_cap()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        var rounds = D.DefaultMaxFixRounds + 3;
        for (var i = 0; i < rounds; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, Review(("f" + i, "major", "plan")));
            s.Stage.Should().Be(D.Fix, $"review round {i + 1} made progress");
            s.FixRounds.Should().Be(0, "a progressing review round spends no fix round");
            D.StepFor(s).Brief.Should().Contain("everywhere the same pattern occurs");
            s = D.Advance(s, Ok, Fix((char)('1' + i)));
        }
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        D.Advance(s, Ok, DesktopDebugPolicyTests.Approved(true)).Stage.Should().Be(D.Complete);
    }

    [Test]
    public void Debug_a_repeat_gets_a_different_approach_and_a_second_repeat_settles()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(D.Advance(s, Ok, Review(("leak", "major", "plan"))), Ok, Fix('c'));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(s, Ok, Review(("leak", "major", "plan")));
        s.Stage.Should().Be(D.Fix);
        s.Rejection.Should().Contain(D.DifferentApproach);
        D.StepFor(s).Brief.Should().Contain("leak").And.Contain("different approach");

        s = D.Advance(s, Ok, Fix('e'));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(s, Ok, Review(("leak", "major", "plan")));
        s.Stage.Should().Be(D.SettleOrchestrator, "stuck: the Orchestrator decides first, as in every review loop");
        s.Settle!.Trigger.Should().Be(DesktopReviewProgress.StuckReason);
    }

    [Test]
    public void Debug_a_reviewer_critical_finding_cannot_be_deferred_by_the_orchestrator()
    {
        var s = DebugDecide(StuckDebug("sql_inject", "critical", "security"), "known_issue", Assess("sql_inject", "internal", "theoretical", "minor"), when: "backlog");
        s.PendingWait!.Kind.Should().Be("escalation");
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRiskGuard);
    }

    [TestCase("critical", "security", "known_issue")]
    [TestCase("major", "plan", "tech_debt_fix_next")]
    public void Debug_an_automatic_deferral_leaves_the_question_to_the_person(string severity, string category, string choice)
    {
        var asked = DebugDecide(StuckDebug("f1", severity, category), "person", Assess("f1", "wrong_results", "common", "major"));
        asked.PendingWait!.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);

        var handed = D.ApplyHumanResponse(asked, false, choice, null, DesktopLoopSettle.ByOrchestrator);
        (handed.IsTerminal, handed.DeferredAs, handed.PendingWait!.WaitId, handed.PendingWait.HandedOver)
            .Should().Be((false, null, asked.PendingWait.WaitId, true));
        handed.Should().BeEquivalentTo(asked with { PendingWait = asked.PendingWait.ForThePerson() with { HandedOver = true } });

        var done = D.ApplyHumanResponse(handed, false, choice, null);
        done.DeferredAs.Should().NotBeNull();
        done.DeferredBy.Should().Be(DesktopLoopSettle.ByPerson);
    }

    [Test]
    public void Debug_the_orchestrator_direction_goes_back_to_fix_with_the_direction()
    {
        var s = DebugDecide(StuckDebug(), "revise", Assess("leak", "wrong_results", "common", "major"), direction: "Close the handle in finally.");
        s.PendingWait!.Kind.Should().Be("action_approval");
        s = D.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(D.Fix);
        s.Settle!.ResolvedBy.Should().Be(DesktopLoopSettle.ByOrchestrator);
        D.StepFor(s).Brief.Should().Contain("Close the handle in finally.");
    }

    [Test]
    public void Debug_the_person_direction_reaches_the_fix_brief()
    {
        var s = DebugDecide(StuckDebug(), "person", Assess("leak", "wrong_results", "common", "major"));
        s = D.ApplyHumanResponse(s, false, "retry", "Use a using block.");
        s.Stage.Should().Be(D.Fix);
        s.Settle!.ResolvedBy.Should().Be(DesktopLoopSettle.ByPerson);
        D.StepFor(s).Brief.Should().Contain("Use a using block.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Debug_the_next_review_is_told_the_direction(bool persons)
    {
        const string direction = "Leave the pool as it is.";
        var s = DebugDecide(StuckDebug(), persons ? "person" : "revise", Assess("leak", "wrong_results", "common", "major"), direction: persons ? null : direction);
        s = persons ? D.ApplyHumanResponse(s, false, "retry", direction) : D.ApplyHumanResponse(s, false, "approve", null);
        s = D.Advance(D.Advance(s, Ok, Fix('8')), Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s.Stage.Should().Be(D.Review);
        D.StepFor(s).Brief.Should().Contain(DesktopLoopSettle.DirectionForReview(direction, persons ? DesktopLoopSettle.ByPerson : DesktopLoopSettle.ByOrchestrator).Trim());
    }

    [Test]
    public void Debug_a_replan_looks_for_the_cause_again()
    {
        var s = DebugDecide(StuckDebug(), "replan", Assess("leak", "wrong_results", "common", "major"), direction: "The cause may be the pool, not the handle.");
        s = D.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(D.Hypothesize);
        s.RootCause.Should().BeNull();
    }

    [Test]
    public void Debug_tech_debt_completes_with_the_deferral()
    {
        var s = DebugDecide(StuckDebug(), "tech_debt", Assess("leak", "degraded", "rare", "minor"), when: "fix_next", fix: "Pool the handles.");
        s = D.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(D.Complete);
        s.DeferredAs.Should().Be("tech_debt");
        s.FixWhen.Should().Be("fix_next");
        s.Message.Should().Contain("tech debt");
    }

    [TestCase("stopp")]
    [TestCase("")]
    [TestCase("approve")]
    public void Debug_an_unknown_answer_asks_again(string choice)
    {
        var s = DebugDecide(StuckDebug(), "person", Assess("leak", "wrong_results", "common", "major"));
        var again = D.ApplyHumanResponse(s, false, choice, null);
        again.IsTerminal.Should().BeFalse();
        again.PendingWait.Should().NotBeNull();
        D.ApplyHumanResponse(s, false, "abort", null).ReasonCode.Should().Be("cancelled");
    }

    [Test]
    public void Debug_the_fix_review_brief_asks_for_stable_new_ids_and_the_re_check_list()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s.Stage.Should().Be(D.Review);
        D.StepFor(s).Brief.Should().Contain("review_issues").And.Contain("an id not used before in this run")
            .And.Contain("report each instance now");

        s = D.Advance(D.Advance(s, Ok, Review(("leak", "major", "correctness"))), Ok, Fix('2'));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        D.StepFor(s).Brief.Should().Contain("Re-check every earlier finding (leak)");
    }

    [Test]
    public void Debug_three_review_rounds_with_new_ids_are_not_stuck()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        for (var i = 0; i < 3; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, Review(("r" + i, "major", "correctness")));
            s.Stage.Should().Be(D.Fix, $"round {i + 1} reported new ids");
            s.ReviewLoop!.Strikes.Should().Be(0);
            s = D.Advance(s, Ok, Fix((char)('1' + i)));
        }
    }

    [Test]
    public void Debug_a_review_without_ids_keeps_the_fix_round_budget_then_the_orchestrator_settles()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        for (var i = 0; i < D.DefaultMaxFixRounds; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.Approved(false));
            s.Stage.Should().Be(D.Fix, $"rejection {i + 1} without ids is within the fix-round budget");
            s.ReviewLoop.Should().BeNull("a review without ids is not judged as a progress round");
            s = D.Advance(s, Ok, Fix((char)('1' + i)));
        }
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Approved(false));
        s.Stage.Should().Be(D.SettleOrchestrator);
        s.Settle!.Issues.Should().BeNull("no ids: the Orchestrator cannot defer, only direct or ask the person");
    }

    [TestCase("critical", "performance", false)]
    [TestCase("major", "security", true)]
    [TestCase("critical", "correctness", true)]
    public void Debug_a_critical_root_cause_finding_is_never_accepted_by_the_team_or_the_dial(string severity, string category, bool redFlag)
    {
        var s = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1 };
        s = D.Advance(s, Ok, Review(("r1", severity, category)));
        s.Stage.Should().Be(D.Settle);
        s = D.Advance(s, Ok, AllAccept());
        if (redFlag)
        {
            s.Stage.Should().Be(D.SettleOrchestrator, "a red flag goes to the Orchestrator alone");
            s = D.Advance(s, Ok, D.ReceiptJsonFor(new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "accept", Reason = "x" },
            })!);
        }
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRiskGuard);
        s.PendingWait!.Kind.Should().Be("escalation", "only a person can accept a critical root-cause finding");
    }

    [Test]
    public void Debug_a_fix_that_changed_nothing_is_no_progress()
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(D.Advance(s, Ok, Review(("a1", "major", "plan"))), Ok, Fix('a'));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
        s = D.Advance(s, Ok, Review(("a2", "major", "plan")));
        s.ReviewLoop!.LastReason.Should().Be(DesktopReviewProgress.NoChange, "the same patch hash came back");
    }

    [Test]
    public void Debug_the_review_round_cap_is_config()
    {
        D.Initial().MaxReviewRounds.Should().Be(DesktopReviewProgress.DefaultMaxRounds);
        var s = DesktopDebugPolicyTestsAccess.AtVerify() with { MaxReviewRounds = 2 };
        for (var i = 0; i < 3; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, Review(("f" + i, "major", "plan")));
            if (s.Stage != D.Fix) break;
            s = D.Advance(s, Ok, Fix((char)('1' + i)));
        }
        s.Stage.Should().Be(D.SettleOrchestrator, "the runaway guard settles even while rounds progress");
        s.Settle!.Trigger.Should().Be(DesktopReviewProgress.RoundCapReason);
    }

    // ── desktop-issue-cycle: review → implement ─────────────────────────

    [Test]
    public void Cycle_review_rounds_with_new_finding_ids_go_past_the_review_budget()
    {
        var s = Cycle();
        for (var i = 0; i < C.MaxRetriesFor(C.Review) + 3; i++)
        {
            s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(("f" + i, "major", "acceptance")));
            s.Stage.Should().Be(C.Implement, $"review round {i + 1} made progress");
            s.Attempts.GetValueOrDefault(C.Review).Should().Be(0);
            C.StepFor(s).Brief.Should().Contain("everywhere the same pattern occurs");
        }
    }

    [Test]
    public void Cycle_a_repeated_finding_gets_a_different_approach_then_goes_to_the_orchestrator()
    {
        var s = StuckCycle();
        s.Stage.Should().Be(C.SettleOrchestrator, "stuck: the Orchestrator decides first, not a re-plan by rule");
        s.Settle!.Trigger.Should().Be(DesktopReviewProgress.StuckReason);
        s.Replanned.Should().BeFalse();
        var step = C.StepFor(s);
        step.StageId.Should().Be(C.SettleOrchestrator);
        step.Brief.Should().Contain("replan").And.Contain("tech_debt").And.Contain("known_issue");
    }

    [Test]
    public void Cycle_the_orchestrator_direction_goes_back_to_implement_with_the_direction()
    {
        var s = CycleDecide(StuckCycle(), "revise", Assess("ac1", "wrong_results", "common", "major"), direction: "Sort NaN keys last.");
        s.PendingWait!.Kind.Should().Be("action_approval", "the dial decides whether the Orchestrator has the authority");
        s = C.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(C.Implement);
        s.Settle!.ResolvedBy.Should().Be(DesktopLoopSettle.ByOrchestrator);
        s.Settle.Resolution.Should().Be("direction");
        C.StepFor(s).Brief.Should().Contain("Sort NaN keys last.");

        // Later rounds keep the direction in their briefs.
        s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(("ac9", "major", "acceptance")));
        C.StepFor(s).Brief.Should().Contain("Keep to this direction from the Orchestrator: Sort NaN keys last.");
    }

    [Test]
    public void Cycle_the_orchestrator_may_re_plan()
    {
        var s = CycleDecide(StuckCycle(), "replan", Assess("ac1", "wrong_results", "common", "major"), direction: "Split the parser first.");
        s = C.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(C.Plan);
        s.Settle!.Resolution.Should().Be("replan");
        C.StepFor(s).Brief.Should().Contain("Split the parser first.").And.Contain("new plan");
    }

    [TestCase(true, C.Accept)]
    [TestCase(false, C.Push)]
    public void Cycle_tech_debt_goes_on_as_if_the_review_passed(bool acceptance, string nextStage)
    {
        var s = CycleDecide(StuckCycle(acceptance), "tech_debt", Assess("ac1", "degraded", "rare", "minor"),
            when: "backlog", fix: "Cache the sort key.");
        s = C.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(nextStage);
        s.DeferredAs.Should().Be("tech_debt");
        s.FixWhen.Should().Be("backlog");
        s.DeferredBy.Should().Be(DesktopLoopSettle.ByOrchestrator);
        if (!acceptance) s.Acceptance.Should().Be(C.AcceptanceNotJudged);
    }

    [Test]
    public void Cycle_a_critical_finding_goes_to_the_person_with_every_option()
    {
        var s = CycleDecide(StuckCycle(), "known_issue", Assess("ac1", "data_loss", "common", "critical"), when: "backlog");
        s.PendingWait!.Kind.Should().Be("escalation");
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRiskGuard);
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(
            "retry", "tech_debt_fix_next", "tech_debt", "known_issue_fix_next", "known_issue", "abort");
        s.PendingWait.Question.Should().Contain("data_loss");

        var direction = C.ApplyHumanResponse(s, false, "retry", "Guard the write.");
        direction.Stage.Should().Be(C.Implement);
        direction.Settle!.ResolvedBy.Should().Be(DesktopLoopSettle.ByPerson);
        C.StepFor(direction).Brief.Should().Contain("Guard the write.");

        var known = C.ApplyHumanResponse(s, false, "known_issue_fix_next", null);
        known.DeferredAs.Should().Be("known_issue");
        known.FixWhen.Should().Be("fix_next");
        known.DeferredBy.Should().Be(DesktopLoopSettle.ByPerson);

        var cancelled = C.ApplyHumanResponse(s, false, "abort", null);
        cancelled.Stage.Should().Be(C.Halt);
        cancelled.ReasonCode.Should().Be("cancelled");
    }

    [Test]
    public void Cycle_an_unusable_orchestrator_answer_goes_to_the_person()
    {
        var s = C.Advance(StuckCycle(), W.OutcomeFailed, null);
        s.PendingWait!.Kind.Should().Be("escalation");
        s.Settle!.DecidedBy.Should().Be(DesktopReviewSettle.ByRule);
    }

    [Test]
    public void Cycle_v1_keeps_the_old_end_when_stuck()
    {
        var s = C.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false);
        for (var i = 0; i < 3; i++)
            s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(("ac1", "major", "acceptance")));
        s.Stage.Should().Be(C.Escalate);
        s.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
    }

    [Test]
    public void Cycle_the_runaway_guard_goes_to_the_orchestrator_with_its_own_reason()
    {
        var s = Cycle() with { MaxReviewRounds = 2 };
        for (var i = 0; i < 3 && s.Stage != C.SettleOrchestrator; i++)
            s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(("f" + i, "major", "acceptance")));
        s.Stage.Should().Be(C.SettleOrchestrator);
        s.Settle!.Trigger.Should().Be(DesktopReviewProgress.RoundCapReason);
    }

    [Test]
    public void Cycle_a_review_without_finding_ids_keeps_the_review_budget()
        => C.Advance(Cycle() with { Stage = C.Review }, W.OutcomeNeedsRevision, null).Attempts[C.Review].Should().Be(1);

    // ── helpers ─────────────────────────────────────────────────────────

    private static DesktopCycleState Cycle(bool acceptance = false)
        => C.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false, protocolVersion: "v2", acceptanceSupported: acceptance);

    /// <summary>The same finding three review rounds in a row (a different approach in between): stuck.</summary>
    internal static DesktopCycleState StuckCycle(bool acceptance = false) => StuckCycle(new[] { "ac1" }, acceptance);

    internal static DesktopCycleState StuckCycle(IReadOnlyList<string> ids, bool acceptance = false)
    {
        var s = Cycle(acceptance);
        for (var i = 0; i < 3; i++)
            s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(ids.Select(id => (id, "major", "acceptance")).ToArray()));
        return s;
    }

    private static string AllAccept()
        => D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Votes = new()
                {
                    new SettleVoteReceipt { Slot = "orchestrator", Account = "a", Model = "m1", Vote = "accept", Reason = "r" },
                    new SettleVoteReceipt { Slot = "author", Account = "b", Model = "m2", Vote = "accept", Reason = "r" },
                    new SettleVoteReceipt { Slot = "reviewer-1", Account = "c", Model = "m3", Vote = "accept", Reason = "r" },
                },
            },
        }) ?? throw new AssertionException("the receipt was refused");

    /// <summary>The same fix-review finding three rounds in a row (a different approach in between): stuck.</summary>
    internal static DesktopDebugState StuckDebug(string id = "leak", string severity = "major", string category = "plan") => StuckDebug(new[] { id }, severity, category);

    internal static DesktopDebugState StuckDebug(IReadOnlyList<string> ids, string severity = "major", string category = "plan")
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        for (var i = 0; i < 3; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, Review(ids.Select(id => (id, severity, category)).ToArray()));
            if (s.Stage != D.Fix) break;
            s = D.Advance(s, Ok, Fix((char)('1' + i)));
        }
        return s;
    }

    /// <summary>After a direction: new fixes, and the same finding until the loop is stuck again.</summary>
    internal static DesktopDebugState SameFindingAgain(DesktopDebugState s)
    {
        for (var i = 0; i < 4 && s.Stage == D.Fix; i++)
        {
            s = D.Advance(s, Ok, Fix((char)('4' + i)));
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, Review(("leak", "major", "plan")));
        }
        return s;
    }

    /// <inheritdoc cref="SameFindingAgain(DesktopDebugState)"/>
    internal static DesktopCycleState SameFindingAgain(DesktopCycleState s)
    {
        for (var i = 0; i < 4 && s.Stage == C.Implement; i++)
            s = C.Advance(s with { Stage = C.Review }, W.OutcomeNeedsRevision, CycleReview(("ac1", "major", "acceptance")));
        return s;
    }

    internal static DesktopDebugState DebugDecide(
        DesktopDebugState s, string decision, FindingAssessmentReceipt assessment,
        string? direction = null, string? when = null, string? fix = null)
    {
        s.Stage.Should().Be(D.SettleOrchestrator);
        return D.Advance(s, Ok, D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = decision, Reason = "because", Direction = direction, When = when, SuggestedFix = fix, Rationale = "the reason",
                Assessment = new() { assessment },
            },
        }) ?? throw new AssertionException("the receipt was refused"));
    }

    private static FindingAssessmentReceipt Assess(string id, string impact, string probability, string severity) => new()
    {
        Id = id, Impact = impact, Probability = probability, Severity = severity, Workaround = false,
        ImpactReason = "why impact", ProbabilityReason = "why probability", SeverityReason = "why severity",
    };

    internal static DesktopCycleState CycleDecide(
        DesktopCycleState s, string decision, FindingAssessmentReceipt assessment,
        string? direction = null, string? when = null, string? fix = null)
    {
        s.Stage.Should().Be(C.SettleOrchestrator);
        return C.Advance(s, Ok, BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = decision, Reason = "because", Direction = direction, When = when, SuggestedFix = fix, Rationale = "the reason",
                Assessment = new() { assessment },
            },
        }));
    }

    private static string CycleReview(params (string Id, string Severity, string Category)[] issues)
        => BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.NeedsRevision,
            ReviewApproved = false,
            ReviewIssues = issues.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList(),
        });

    private static string Review(params (string Id, string Severity, string Category)[] issues)
        => D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewApproved = false,
            ReviewIssues = issues.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList(),
        }) ?? throw new AssertionException("the receipt was refused");

    /// <summary>A fix receipt whose patch hash starts at <paramref name="sha"/> + 1 (a new patch each round).</summary>
    private static string Fix(char sha)
        => DesktopDebugPolicyTests.Receipt(
            new DebugReceipt { ReproPassed = true, Checks = DesktopDebugPolicyTests.Checks(D.Fix) },
            tests: true, kinds: new[] { DocumentKind.TestReport, DocumentKind.Patch }, sha: sha);
}
