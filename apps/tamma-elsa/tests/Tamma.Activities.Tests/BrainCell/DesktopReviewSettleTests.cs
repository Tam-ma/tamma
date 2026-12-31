using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using S = Tamma.ElsaServer.BrainCell.DesktopReviewSettle;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class DesktopReviewSettleTests
{
    private const string Ok = W.OutcomeSucceeded;

    // ── declarations ────────────────────────────────────────────────────

    [Test]
    public void Every_capped_review_stage_declares_its_settler()
    {
        foreach (var (flow, capped, settleBy) in new[]
                 {
                     ("desktop-debug", D.CappedReviewStages, D.SettleBy),
                     ("desktop-coding", C.CappedReviewStages, C.SettleBy),
                 })
        {
            capped.Should().NotBeEmpty(flow);
            foreach (var stage in capped)
            {
                settleBy.Should().ContainKey(stage, $"{flow} caps the review at {stage} and must say who settles it");
                settleBy[stage].Should().BeOneOf(S.Team, S.Orchestrator);
            }
        }
        D.CappedReviewStages.Should().BeEquivalentTo(new[] { D.RootCauseReview, D.Review });
        C.CappedReviewStages.Should().BeEquivalentTo(new[] { C.RedReview, C.SelfReview });
    }

    [Test]
    public void Action_levels_match_the_desktop_matrix()
    {
        S.Levels.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["review.settle.revise"] = 30,
            ["review.settle.accept_minor"] = 45,
            ["review.settle.accept_major"] = 60,
            ["review.settle.accept_protected"] = 90,
            ["review.settle.diff.accept_minor"] = 50,
            ["review.settle.diff.accept_major"] = 70,
            ["review.settle.diff.accept_protected"] = 95,
        });
        S.Stricter(S.ActionAcceptMinor, S.ActionAcceptProtected).Should().Be(S.ActionAcceptProtected);
        S.Stricter(S.ActionAcceptMajor, S.ActionRevise).Should().Be(S.ActionAcceptMajor);
    }

    // ── categories and severities fail closed ───────────────────────────

    [Test]
    public void Only_the_waivable_categories_are_unprotected()
    {
        foreach (var c in new[] { "security", "safety", "correctness", "other", "made-up", null })
            S.IsProtectedCategory(c).Should().BeTrue(c ?? "missing");
        foreach (var c in new[] { "performance", "maintainability", "style", "test", "documentation", "Style" })
            S.IsProtectedCategory(c).Should().BeFalse(c);

        foreach (var sev in new[] { "blocking", "critical", "major", "weird", null })
            S.IsOpen(sev).Should().BeTrue(sev ?? "missing");
        foreach (var sev in new[] { "minor", "nit", "suggestion" })
            S.IsOpen(sev).Should().BeFalse(sev);
    }

    [Test]
    public void A_missing_or_malformed_issue_list_is_a_red_flag()
    {
        S.ReadIssues(null).Should().BeNull();
        S.ReadIssues(new[] { new ReviewIssueRef { Id = "i1", Severity = "major" } }).Should().BeNull("no category");
        S.ReadIssues(new[] { Issue("i1", "major", "style"), Issue("i1", "minor", "style") }).Should().BeNull("duplicate ids");
        S.ReadIssues(new[] { new ReviewIssueRef { Id = "has space", Severity = "major", Category = "style" } }).Should().BeNull();

        var s = S.Begin(1, "review", S.Team, null, 1, 0, null);
        s.ReviewRedFlag.Should().BeTrue();
        S.ActionFor(S.Accept, null).Should().Be(S.ActionAcceptProtected);
    }

    // ── the tally ───────────────────────────────────────────────────────

    [Test]
    public void A_team_majority_accepts_unprotected_majors_at_the_major_level()
    {
        var s = Begin(Issue("i1", "major", "performance"), Issue("i2", "minor", "security"));
        s.ReviewRedFlag.Should().BeFalse("the security issue is minor");

        var t = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"), Vote("reviewer-1", "revise", "c") });
        t.DecidedBy.Should().Be(S.ByMajority);
        t.Decision.Should().Be(S.Accept);
        t.ActionKey.Should().Be(S.ActionAcceptMajor);
        t.Level.Should().Be(60);
        t.Identities.Should().Be(3);
        t.ValidIdentities.Should().Be(3);
        t.Members.Should().Be(3);
        t.Votes.Select(v => v.Voter).Should().Equal(1, 2, 3);
    }

    [Test]
    public void Only_minor_issues_open_accepts_at_the_minor_level_and_revise_is_30()
    {
        var s = Begin(Issue("i1", "minor", "correctness"));
        S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"), Vote("reviewer-1", "accept", "c") })
            .ActionKey.Should().Be(S.ActionAcceptMinor);
        var revise = S.Tally(s, new[] { Vote("orchestrator", "revise", "a"), Vote("author", "revise", "b"), Vote("reviewer-1", "accept", "c") });
        revise.Decision.Should().Be(S.Revise);
        revise.ActionKey.Should().Be(S.ActionRevise);
        revise.Level.Should().Be(30);
    }

    [Test]
    public void An_open_protected_issue_hands_the_decision_to_the_orchestrator()
    {
        var s = Begin(Issue("i1", "major", "safety"), Issue("i2", "blocking", "unknown-cat"));
        var t = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"), Vote("reviewer-1", "accept", "c") });
        t.IsDecided.Should().BeFalse();
        t.Fallback.Should().Be(S.ByOrchestratorRedFlag);
        t.ReviewRedFlag.Should().BeTrue();
        t.RedFlagIssueIds.Should().Equal("i1", "i2");
        S.NextStage(t).Should().Be(S.OrchestratorStage);
    }

    [Test]
    public void A_members_red_flag_overrides_a_majority_and_objections_alone_are_only_recorded()
    {
        var s = Begin(Issue("i1", "major", "performance"), Issue("i2", "major", "style"));
        var flagged = S.Tally(s, new[]
        {
            Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"),
            Vote("reviewer-1", "revise", "c", redFlag: "true", objections: """["i2"]"""),
        });
        flagged.Fallback.Should().Be(S.ByOrchestratorRedFlag);
        flagged.RedFlagSlots.Should().Equal("reviewer-1");
        flagged.RedFlagIssueIds.Should().Equal("i2");

        var objected = S.Tally(s, new[]
        {
            Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"),
            Vote("reviewer-1", "revise", "c", objections: """["i1"]"""),
        });
        objected.DecidedBy.Should().Be(S.ByMajority);
        objected.Votes.Single(v => v.Slot == "reviewer-1").Objections.Should().Equal("i1");
        objected.RedFlagSlots.Should().BeEmpty();
    }

    [Test]
    public void Bad_votes_are_invalid_and_never_lower_the_bar()
    {
        var s = Begin(Issue("i1", "major", "performance"));
        // Two accepts of three, one with a malformed red_flag: no majority.
        var t = S.Tally(s, new[]
        {
            Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b", redFlag: "\"yes\""), Vote("reviewer-1", "revise", "c"),
        });
        t.Fallback.Should().Be(S.ByOrchestratorNoMajority);
        t.ValidVotes.Should().Be(2);

        foreach (var bad in new[]
                 {
                     Vote("author", "accept", "b", redFlag: "true"),                         // red flag without objections
                     Vote("author", "accept", "b", objections: """["nope"]"""),               // not an open issue id
                     Vote("author", "accept", "b", objections: "\"i1\""),                     // not an array
                     Vote("author", "accept", "b", decision: true),                           // the Orchestrator's form
                     Vote("author", "accept", "b", reason: null),                             // no reason
                     Vote("author", "maybe", "b"),                                            // not a choice
                     Vote("author", "accept", account: null),                                 // no identity
                 })
        {
            var r = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), bad, Vote("reviewer-1", "accept", "c") });
            r.Votes.Single(v => v.Slot == "author").Valid.Should().BeFalse();
            r.ValidVotes.Should().Be(2);
        }

        // A missing seat is a voter of its own with no vote.
        S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b") })
            .Should().Match<ReviewSettle>(x => x.DecidedBy == S.ByMajority && x.Identities == 3 && x.ValidIdentities == 2);
        S.Tally(s, new[] { Vote("orchestrator", "accept", "a") }).Fallback.Should().Be(S.ByOrchestratorNoMajority);
    }

    [Test]
    public void Seats_that_share_an_account_and_model_are_one_voter()
    {
        var s = Begin(Issue("i1", "minor", "style"));
        var two = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "A"), Vote("reviewer-1", "revise", "c") });
        two.Identities.Should().Be(2, "account and model compare without case");
        two.Votes.Select(v => v.Voter).Should().Equal(1, 1, 2);
        two.Fallback.Should().Be(S.ByOrchestratorNoMajority, "1 of 2 is not a strict majority");

        var one = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "a"), Vote("reviewer-1", "accept", "a") });
        one.Identities.Should().Be(1);
        one.IsDecided.Should().BeFalse("one identity is never a majority");
        one.Fallback.Should().Be(S.ByOrchestratorNoMajority);

        var split = S.Tally(s, new[] { Vote("orchestrator", "accept", "a"), Vote("author", "revise", "a"), Vote("reviewer-1", "accept", "c") });
        split.ValidIdentities.Should().Be(1, "seats of one identity that disagree cast no vote");
    }

    [Test]
    public void The_orchestrator_decides_and_an_invalid_answer_goes_to_the_person()
    {
        var s = S.Tally(Begin(Issue("i1", "major", "correctness")), new[] { Vote("orchestrator", "accept", "a") });
        var ok = S.DecideByOrchestrator(s, Decision("accept"));
        ok.DecidedBy.Should().Be(S.ByOrchestratorRedFlag);
        ok.ActionKey.Should().Be(S.ActionAcceptProtected);
        ok.Level.Should().Be(90);

        S.DecideByOrchestrator(s, Decision("accept", reason: null)).DecidedBy.Should().Be(S.ByRule);
        S.DecideByOrchestrator(s, Decision("whatever")).DecidedBy.Should().Be(S.ByRule);
        S.DecideByOrchestrator(s, Decision("accept", withVote: true)).Should().Match<ReviewSettle>(x => x.DecidedBy == S.ByRule && x.Decision == S.Person);
        S.DecideByOrchestrator(s, null).Decision.Should().Be(S.Person);

        var noExtra = S.Begin(2, "review", S.Team, new[] { new SettleIssue("i1", "major", "style") }, 1, extraRoundsUsed: 1, null);
        noExtra.ReviseAllowed.Should().BeFalse();
        S.DecideByOrchestrator(noExtra with { Fallback = S.ByOrchestratorNoMajority }, Decision("revise")).DecidedBy.Should().Be(S.ByRule);
    }

    [Test]
    public void An_approved_accept_is_checked_again_and_the_stricter_action_governs()
    {
        var s = S.Tally(Begin(Issue("i1", "major", "style")),
            new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"), Vote("reviewer-1", "accept", "c") });
        var wait = S.WaitFor(s, S.TeamStage, 1, 60, "fix review");
        wait.Kind.Should().Be("action_approval");
        wait.ActionKey.Should().Be(S.ActionAcceptMajor);
        wait.Options.Select(o => o.Id).Should().Equal(S.ChoiceApprove, S.ChoiceRevise, S.ChoiceEscalate);

        var (outcome, accepted) = S.Respond(s, wait, "approve");
        outcome.Should().Be(SettleOutcome.Accept);
        accepted.GoverningActionKey.Should().Be(S.ActionAcceptMajor);
        accepted.GoverningLevel.Should().Be(60);

        // A wait that asked on a weaker action asks again on the stricter one.
        var (again, raised) = S.Respond(s, wait with { ActionKey = S.ActionAcceptMinor }, "approve");
        again.Should().Be(SettleOutcome.AskAgain);
        raised.ActionKey.Should().Be(S.ActionAcceptMajor);

        S.Respond(s, wait, "revise").Outcome.Should().Be(SettleOutcome.Revise);
        S.Respond(s, wait, "escalate").Outcome.Should().Be(SettleOutcome.Escalate);
        S.Respond(s with { ReviseAllowed = false }, wait, "revise").Outcome.Should().Be(SettleOutcome.Escalate);
    }

    // ── the wire and the event carry no text and no names ───────────────

    [Test]
    public void The_filter_replaces_names_and_reasons_and_the_event_has_no_free_text()
    {
        var raw = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Votes = new()
                {
                    RawVote("orchestrator", "accept", "alice@example.com", reason: "SECRET-REASON-TEXT"),
                    RawVote("author", "accept", "bob-account"),
                    RawVote("reviewer-1", "accept", "carol-account"),
                },
            },
        };
        var json = D.ReceiptJsonFor(raw)!;
        json.Should().NotContain("alice").And.NotContain("SECRET-REASON-TEXT").And.NotContain("model-x");
        var filtered = JsonSerializer.Deserialize<StepReceipt>(json, BrainCellWire.Options)!;
        filtered.Settle!.Votes!.Should().OnlyContain(v => v.Identity != null && v.Account == null && v.Reason == "given");

        var t = S.Tally(Begin(Issue("i1", "minor", "style")), filtered.Settle.Votes);
        var data = JsonSerializer.Serialize(S.EventData(D.WorkflowId, t));
        data.Should().NotContain("alice").And.NotContain("SECRET").And.NotContain("model-x").And.NotContain(filtered.Settle.Votes[0].Identity!);
        data.Should().Contain("\"decidedBy\":\"majority\"").And.Contain("\"slot\":\"reviewer-1\"").And.Contain("\"redFlagSlots\"");

        D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt { Votes = new() { RawVote("intruder", "accept", "a") } },
        }).Should().BeNull("unknown seat");
        D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt { Votes = new() { RawVote("author", "accept", "a"), RawVote("author", "accept", "b") } },
        }).Should().BeNull("a seat votes once");
    }

    [Test]
    public void The_filter_keeps_only_closed_values_for_votes_flags_objections_decisions_and_issues()
    {
        var json = D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewIssues = new() { Issue("LEAK-id@x", "LEAK-sev", "free text") },
            Settle = new SettleReceipt
            {
                Decision = "LEAK-decision",
                Votes = new()
                {
                    RawVote("author", "LEAK-vote", "a", decision: true),
                    RawVote("orchestrator", "accept", "b", redFlag: "\"LEAK-flag\""),
                    RawVote("reviewer-1", "accept", "c", objections: """["LEAK: free text"]"""),
                },
            },
        })!;
        json.Should().NotContain("LEAK");
        var filtered = JsonSerializer.Deserialize<StepReceipt>(json, BrainCellWire.Options)!;
        filtered.ReviewIssues.Should().BeNull("a malformed list is stored as missing: still a red flag");

        var t = S.Tally(Begin(Issue("i1", "major", "style")), filtered.Settle!.Votes);
        t.Votes.Should().OnlyContain(v => !v.Valid || v.Slot == "nobody");
        t.Votes.Select(v => v.Vote).Should().OnlyContain(v => v == null || v == "accept");
    }

    [Test]
    public void A_red_flag_may_name_a_minor_issue_the_member_thinks_is_misgraded()
    {
        var s = Begin(Issue("i1", "minor", "security"));
        var t = S.Tally(s, new[]
        {
            Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"),
            Vote("reviewer-1", "revise", "c", redFlag: "true", objections: """["i1"]"""),
        });
        t.Fallback.Should().Be(S.ByOrchestratorRedFlag);
        t.RedFlagIssueIds.Should().Equal("i1");
    }

    [Test]
    public void An_approval_without_a_known_action_asks_again_on_the_derived_one()
    {
        var s = S.Tally(Begin(Issue("i1", "blocking", "performance")),
            new[] { Vote("orchestrator", "accept", "a"), Vote("author", "accept", "b"), Vote("reviewer-1", "accept", "c") });
        var wait = S.WaitFor(s, S.TeamStage, 1, 60, "fix review");
        foreach (var key in new[] { null, "invalid.key" })
        {
            var (outcome, next) = S.Respond(s, wait with { ActionKey = key }, "approve");
            outcome.Should().Be(SettleOutcome.AskAgain, key ?? "null");
            next.ActionKey.Should().Be(S.ActionAcceptMajor);
            next.GoverningActionKey.Should().BeNull();
        }
    }

    // ── desktop-debug ───────────────────────────────────────────────────

    [Test]
    public void Debug_a_stuck_fix_review_goes_to_the_orchestrator_and_a_known_issue_completes()
    {
        var s = AtFixReviewCap();
        s.Stage.Should().Be(D.SettleOrchestrator, "the fix review loop is settled by the Orchestrator, like every review loop");
        s.Settle!.ReviewStage.Should().Be(D.Review);
        s.Settle.Trigger.Should().Be(DesktopReviewProgress.StuckReason);
        var step = D.StepFor(s);
        step.StageId.Should().Be(D.SettleOrchestrator);
        step.Brief.Should().Contain("i1");

        s = D.Advance(s, Ok, LoopDecision("known_issue", when: "backlog"));
        s.PendingWait!.Kind.Should().Be("action_approval");
        D.StepJsonFor(s).Should().BeNull("the run waits for the dial or the person");

        var done = D.ApplyHumanResponse(s, false, "approve");
        done.Stage.Should().Be(D.Complete);
        done.ReasonCode.Should().Be("known_issue");
        done.DeferredAs.Should().Be("known_issue");
    }

    [Test]
    public void Debug_the_orchestrator_gives_at_most_one_direction()
    {
        var s = D.Advance(AtFixReviewCap(), Ok, LoopDecision("revise", direction: "Release the lock first."));
        s.PendingWait!.ActionKey.Should().Be(S.ActionRevise);
        s = D.ApplyHumanResponse(s, false, "approve");
        s.Stage.Should().Be(D.Fix);

        for (var i = 0; i < 2; i++)
        {
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.FixReceipt());
            s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
            s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("i1", "minor", "style")));
        }
        s.Stage.Should().Be(D.SettleOrchestrator, "the same finding came back after the direction and a different approach");
        s.Settle!.Seq.Should().Be(2);
        s.Settle.ReviseAllowed.Should().BeFalse();

        s = D.Advance(s, Ok, LoopDecision("revise", direction: "Again."));
        s.Settle!.DecidedBy.Should().Be(S.ByRule, "a second direction is not the Orchestrator's to give");
        s.PendingWait!.Kind.Should().Be("escalation");
    }

    private static string LoopDecision(string decision, string? direction = null, string? when = null)
        => D.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = decision, Reason = "x", Direction = direction, When = when, Rationale = "the reason",
                Assessment = new()
                {
                    new FindingAssessmentReceipt
                    {
                        Id = "i1", Impact = "cosmetic", Probability = "rare", Severity = "minor",
                        ImpactReason = "a", ProbabilityReason = "b", SeverityReason = "c",
                    },
                },
            },
        }) ?? throw new AssertionException("the receipt was refused");

    [Test]
    public void Debug_root_cause_review_cap_settles_and_an_accept_keeps_the_root_cause()
    {
        var s = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1 };
        var rootCause = s.RootCause;
        s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "major", "maintainability")));
        s.Stage.Should().Be(D.Settle);
        s.Settle!.DocumentSha256.Should().Be(rootCause!.Sha256);

        s = D.Advance(s, Ok, TeamVotes(D.ReceiptJsonFor, "accept", "accept", "accept"));
        s.PendingWait!.ActionKey.Should().Be(S.ActionAcceptMajor);
        s = D.ApplyHumanResponse(s, false, "approve");
        s.Stage.Should().Be(D.Fix);
        s.RootCause.Should().Be(rootCause);
    }

    [Test]
    public void Debug_red_flag_goes_to_the_orchestrator_and_an_invalid_answer_to_the_person()
    {
        var s = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1 };
        s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "blocking", "correctness")));
        s = D.Advance(s, Ok, TeamVotes(D.ReceiptJsonFor, "accept", "accept", "accept"));
        s.Stage.Should().Be(D.SettleOrchestrator);
        D.StepFor(s).Brief.Should().Contain("there is a red flag").And.Contain("r1");

        var person = D.Advance(s, Ok, D.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "maybe", Reason = "x" } })!);
        person.Settle!.DecidedBy.Should().Be(S.ByRule);
        person.PendingWait!.Kind.Should().Be("escalation");
        person.PendingWait.ReasonCode.Should().Be(S.ReasonPerson);
        D.ApplyHumanResponse(person, false, "escalate").Should().Match<DesktopDebugState>(x => x.Stage == D.Escalate && x.ReasonCode == "root_cause_rejected");
        D.ApplyHumanResponse(person, false, "revise").Stage.Should().Be(D.Hypothesize);

        var accepted = D.Advance(s, Ok, D.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "accept", Reason = "x" } })!);
        accepted.Settle!.DecidedBy.Should().Be(S.ByOrchestratorRedFlag);
        accepted.PendingWait!.ActionKey.Should().Be(S.ActionAcceptProtected);
    }

    [Test]
    public void Debug_verify_rejections_past_the_cap_do_not_settle_they_look_for_another_cause()
    {
        var s = AtFixReviewCap(rejectWith: "verify");
        s.Stage.Should().Be(D.Hypothesize);
        s.Settle.Should().BeNull();
    }

    [Test]
    public void Debug_without_settle_choices_keeps_step_failed_and_same_result_on_settle_and_older_json()
    {
        // Without settle_choices (default): non-loop settle stays on settle and asks step_failed (retry / abort).
        var s = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1 };
        s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        s.Stage.Should().Be(D.Settle);
        for (var i = 0; i <= s.RetryLimit; i++)
            s = D.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Stage.Should().Be(D.Settle);
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.ReasonCode.Should().Be("step_failed");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        // Same result twice keeps same_result_after_answer with retry / abort.
        var retried1 = D.ApplyHumanResponse(s, false, D.ChoiceRetry);
        var same1 = D.Advance(retried1, Ok, """{"status":"succeeded"}""");
        same1.Stage.Should().Be(D.Settle);
        same1.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        same1.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        var retried2 = D.ApplyHumanResponse(same1, false, D.ChoiceRetry);
        var same2 = D.Advance(retried2, Ok, """{"status":"succeeded"}""");
        same2.Stage.Should().Be(D.Settle);
        same2.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        same2.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        // Without settle_choices: loop settle (Trigger != null) keeps step_failed and same_result_after_answer.
        var stuck = AtFixReviewCap();
        for (var i = 0; i <= stuck.RetryLimit; i++)
            stuck = D.Advance(stuck, W.OutcomeFailed, """{"status":"failed"}""");
        stuck.Stage.Should().Be(D.SettleOrchestrator);
        stuck.PendingWait!.ReasonCode.Should().Be("step_failed");
        stuck.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        var stuckRetried1 = D.ApplyHumanResponse(stuck, false, D.ChoiceRetry);
        var stuckSame1 = D.Advance(stuckRetried1, W.OutcomeFailed, """{"status":"failed"}""");
        stuckSame1.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        stuckSame1.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        var stuckRetried2 = D.ApplyHumanResponse(stuckSame1, false, D.ChoiceRetry);
        var stuckSame2 = D.Advance(stuckRetried2, W.OutcomeFailed, """{"status":"failed"}""");
        stuckSame2.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        stuckSame2.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);

        // Real persisted state JSON produced by DesktopDebugPolicy.Serialize on origin/main (before settle_choices and marked_answers existed).
        const string olderStateJson = """
            {
              "measuredFailure": null,
              "stage": "settle",
              "protocolVersion": "v2",
              "steps": 7,
              "attempts": {},
              "isRevision": false,
              "waitTimeoutSeconds": 0,
              "environment": "target_runtime",
              "intakeRounds": 0,
              "openQuestions": [],
              "askedKeys": [],
              "instrumentRounds": 0,
              "maxInstrumentRounds": 2,
              "instrumentationAdded": false,
              "instrumentationDisposition": null,
              "missing": [],
              "lastResultCode": "settle|step_failed",
              "answeredResultCode": "settle|step_failed",
              "autoRetriedStages": [],
              "keepCountsOnAutoRetry": true,
              "assumptions": null,
              "originalRequest": null,
              "said": [],
              "reproAttempts": 0,
              "maxReproAttempts": 2,
              "noRepro": false,
              "reproduction": {"kind":"test_report","sha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","byte_len":256},
              "rounds": 1,
              "maxRounds": 1,
              "hypotheses": [{"id":"h1","rank":1,"result":"confirmed"}],
              "ruledOut": 0,
              "confirmedId": "h1",
              "evidence": {"kind":"summary","sha256":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","byte_len":128},
              "rootCause": {"kind":"summary","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","byte_len":512},
              "rootCauseRejected": false,
              "fixRounds": 0,
              "maxFixRounds": 3,
              "fix": null,
              "rejection": [],
              "reviewLoop": null,
              "maxReviewRounds": 10,
              "intakeRoundLimit": 2,
              "retryLimit": 2,
              "rehypothesized": false,
              "settle": {
                "seq": 1,
                "reviewStage": "root_cause_review",
                "mode": "team",
                "issues": [{"id":"r1","severity":"minor","category":"style"}],
                "slots": ["orchestrator","author","reviewer-1"],
                "reviseAllowed": true,
                "extraRoundsUsed": 0,
                "documentSha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "votes": [],
                "members": 3,
                "validVotes": 0,
                "identities": 0,
                "validIdentities": 0,
                "reviewRedFlag": false,
                "redFlagSlots": [],
                "redFlagIssueIds": [],
                "fallback": null,
                "decidedBy": null,
                "decision": null,
                "actionKey": null,
                "level": null,
                "governingActionKey": null,
                "governingLevel": null,
                "trigger": null,
                "resolvedBy": null,
                "resolution": null,
                "loop": null
              },
              "settleExtraRounds": {},
              "loopDirection": null,
              "loopDirectionBy": null,
              "deferredAs": null,
              "fixWhen": null,
              "deferredBy": null,
              "fileIssueSupported": false,
              "filing": null,
              "deferMessage": null,
              "pendingWait": null,
              "waitSeq": 1,
              "lastStage": null,
              "reasonCode": null,
              "message": null
            }
            """;
        var loadedOlder = D.Deserialize(olderStateJson);
        loadedOlder.SettleChoices.Should().BeFalse();
        loadedOlder.MarkedAnswers.Should().BeFalse();
        loadedOlder.RootCause.Should().NotBeNull();
        loadedOlder.RootCause!.ByteLen.Should().Be(512UL);
        loadedOlder.Reproduction!.ByteLen.Should().Be(256UL);
        loadedOlder.Settle.Should().NotBeNull();
        loadedOlder.Settle!.Slots.Should().Equal("orchestrator", "author", "reviewer-1");
        loadedOlder.Settle.Members.Should().Be(3);
        var fromOlder = D.Advance(loadedOlder, Ok, """{"status":"succeeded"}""");
        fromOlder.Stage.Should().Be(D.Settle);
        fromOlder.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        fromOlder.PendingWait.Options.Select(o => o.Id).Should().Equal(D.ChoiceRetry, D.ChoiceStop);
    }

    [Test]
    public void Debug_settle_without_votes_advances_to_orchestrator_then_person_and_handles_same_result()
    {
        var s = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1, SettleChoices = true };
        s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        s.Stage.Should().Be(D.Settle);

        // Two retries stay on settle; the third without votes moves to settle_orchestrator.
        s = D.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Stage.Should().Be(D.Settle);
        s.PendingWait.Should().BeNull();
        s = D.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Stage.Should().Be(D.Settle);
        s.PendingWait.Should().BeNull();
        s = D.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Stage.Should().Be(D.SettleOrchestrator);
        s.PendingWait.Should().BeNull();

        // Without a settle answer at settle_orchestrator, ask the person with review_settle_person.
        var wait1 = D.Advance(s, Ok, """{"status":"succeeded"}""");
        wait1.Stage.Should().Be(D.SettleOrchestrator);
        wait1.PendingWait!.Kind.Should().Be("escalation");
        wait1.PendingWait.ReasonCode.Should().Be(S.ReasonPerson);
        wait1.PendingWait.Options.Select(o => o.Id).Should().Equal(S.ChoiceAccept, S.ChoiceRevise, S.ChoiceEscalate);
        wait1.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);

        // Using the extra round and hitting the cap again leaves only accept and escalate.
        var revised = D.ApplyHumanResponse(wait1, false, S.ChoiceRevise);
        revised.Stage.Should().Be(D.Hypothesize);
        var round2 = D.Advance(revised, Ok, DesktopDebugPolicyTests.Hypotheses("h2"));
        round2 = D.Advance(round2, Ok, DesktopDebugPolicyTests.Results(("h2", D.Confirmed)));
        round2 = D.Advance(round2, Ok, DesktopDebugPolicyTests.RootCauseDoc());
        round2 = D.Advance(round2, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        round2.Stage.Should().Be(D.Settle);
        for (var i = 0; i <= round2.RetryLimit; i++)
            round2 = D.Advance(round2, Ok, """{"status":"succeeded"}""");
        round2.Stage.Should().Be(D.SettleOrchestrator);
        var wait2 = D.Advance(round2, Ok, """{"status":"succeeded"}""");
        wait2.PendingWait!.Kind.Should().Be("escalation");
        wait2.PendingWait.ReasonCode.Should().Be(S.ReasonPerson);
        wait2.PendingWait.Options.Select(o => o.Id).Should().Equal(S.ChoiceAccept, S.ChoiceEscalate);
        wait2.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);

        // Same result twice on a blocked settle step keeps the same result and asks again.
        var blocked = D.Advance(DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1, SettleChoices = true }, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        blocked = D.Advance(blocked, W.OutcomeBlocked, null);
        blocked.PendingWait!.ReasonCode.Should().Be("blocked");
        blocked = D.ApplyHumanResponse(blocked, false, D.ChoiceRetry);
        blocked.Attempts.Should().BeEmpty();
        blocked.AnsweredResultCode.Should().Be("settle|blocked");
        var blockedAgain = D.Advance(blocked, W.OutcomeBlocked, null);
        blockedAgain.Stage.Should().Be(D.Settle);
        blockedAgain.PendingWait!.ReasonCode.Should().Be("blocked");
        blockedAgain.PendingWait.Question.Should().Contain("still blocked right after your answer");

        // Answered failure strictly below the retry limit (0 attempts) advances immediately on the same failure.
        var answeredBelowLimit = D.Advance(DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1, SettleChoices = true }, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")))
            with { Attempts = new Dictionary<string, int>(), LastResultCode = "settle|step_failed", AnsweredResultCode = "settle|step_failed" };
        var fromAnswered = D.Advance(answeredBelowLimit, W.OutcomeFailed, """{"status":"failed"}""");
        fromAnswered.Stage.Should().Be(D.SettleOrchestrator);
        fromAnswered.PendingWait.Should().BeNull();

        // With settle_choices, failing settle_orchestrator on a stuck fix-review loop falls through to the loop wait.
        var stuck = AtFixReviewCap() with { SettleChoices = true };
        for (var i = 0; i <= stuck.RetryLimit; i++)
            stuck = D.Advance(stuck, W.OutcomeFailed, """{"status":"failed"}""");
        stuck.Stage.Should().Be(D.SettleOrchestrator);
        stuck.PendingWait!.Kind.Should().Be("escalation");
        stuck.PendingWait.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        stuck.PendingWait.Options.Select(o => o.Id).Should().Equal(
            DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.ChoiceTechDebt, DesktopLoopSettle.ChoiceTechDebtFixNext,
            DesktopLoopSettle.ChoiceKnownIssue, DesktopLoopSettle.ChoiceKnownIssueFixNext, DesktopLoopSettle.ChoiceAbort);
    }

    [Test]
    public void Debug_settle_without_answer_wait_is_person_only_when_settle_choices_without_marked_answers()
    {
        // Non-loop (review_settle_person) with settle_choices and without marked_answers.
        var nonLoop = DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1, SettleChoices = true, MarkedAnswers = false };
        nonLoop = D.Advance(nonLoop, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        for (var i = 0; i <= nonLoop.RetryLimit; i++)
            nonLoop = D.Advance(nonLoop, Ok, """{"status":"succeeded"}""");
        var wait = D.Advance(nonLoop, Ok, """{"status":"succeeded"}""");
        wait.PendingWait!.ReasonCode.Should().Be(S.ReasonPerson);
        wait.PendingWait.PersonOnly.Should().BeTrue();
        wait.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);

        // Automatic revise, second automatic revise, and authorless revise all leave the same question open.
        var afterAuto1 = D.ApplyHumanResponse(wait, false, S.ChoiceRevise, by: DesktopLoopSettle.ByOrchestrator);
        afterAuto1.Stage.Should().Be(D.SettleOrchestrator);
        afterAuto1.PendingWait!.WaitId.Should().Be(wait.PendingWait.WaitId);
        afterAuto1.PendingWait.HandedOver.Should().BeTrue();
        afterAuto1.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);

        var afterAuto2 = D.ApplyHumanResponse(afterAuto1, false, S.ChoiceRevise, by: DesktopLoopSettle.ByOrchestrator);
        afterAuto2.Stage.Should().Be(D.SettleOrchestrator);
        afterAuto2.PendingWait!.WaitId.Should().Be(wait.PendingWait.WaitId);

        var afterUnknown = D.ApplyHumanResponse(afterAuto2, false, S.ChoiceRevise, by: DesktopLoopSettle.ByUnknown);
        afterUnknown.Stage.Should().Be(D.SettleOrchestrator);
        afterUnknown.PendingWait!.WaitId.Should().Be(wait.PendingWait.WaitId);

        // The person's answer works once and moves the run on.
        D.ApplyHumanResponse(afterUnknown, false, S.ChoiceRevise, by: DesktopLoopSettle.ByPerson).Stage.Should().Be(D.Hypothesize);
        D.ApplyHumanResponse(afterUnknown, false, S.ChoiceAccept, by: DesktopLoopSettle.ByPerson).Stage.Should().Be(D.Fix);
        D.ApplyHumanResponse(afterUnknown, false, S.ChoiceEscalate, by: DesktopLoopSettle.ByPerson).Stage.Should().Be(D.Escalate);

        // Loop (stuck) with settle_choices and without marked_answers.
        var stuck = AtFixReviewCap() with { SettleChoices = true, MarkedAnswers = false };
        for (var i = 0; i <= stuck.RetryLimit; i++)
            stuck = D.Advance(stuck, W.OutcomeFailed, """{"status":"failed"}""");
        stuck.PendingWait!.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        stuck.PendingWait.PersonOnly.Should().BeTrue();
        stuck.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);

        var loopAuto1 = D.ApplyHumanResponse(stuck, false, DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.DirectionIsLocal, by: DesktopLoopSettle.ByOrchestrator);
        loopAuto1.PendingWait!.WaitId.Should().Be(stuck.PendingWait.WaitId);
        loopAuto1.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);
        var loopAuto2 = D.ApplyHumanResponse(loopAuto1, false, DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.DirectionIsLocal, by: DesktopLoopSettle.ByOrchestrator);
        loopAuto2.PendingWait!.WaitId.Should().Be(stuck.PendingWait.WaitId);
        var loopUnknown = D.ApplyHumanResponse(loopAuto2, false, DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.DirectionIsLocal, by: DesktopLoopSettle.ByUnknown);
        loopUnknown.PendingWait!.WaitId.Should().Be(stuck.PendingWait.WaitId);

        var loopPerson = D.ApplyHumanResponse(loopUnknown, false, DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.DirectionIsLocal, by: DesktopLoopSettle.ByPerson);
        loopPerson.Stage.Should().Be(D.Fix);
        loopPerson.PendingWait.Should().BeNull();

        // For a client with both settle_choices and marked_answers, the existing rules of the stuck question apply to this wait.
        var stuckMarked = AtFixReviewCap() with { SettleChoices = true, MarkedAnswers = true };
        for (var i = 0; i <= stuckMarked.RetryLimit; i++)
            stuckMarked = D.Advance(stuckMarked, W.OutcomeFailed, """{"status":"failed"}""");
        stuckMarked.PendingWait!.PersonOnly.Should().BeFalse();
        stuckMarked.PendingWait.AutomaticRound.Should().BeTrue();
        var markedAuto = D.ApplyHumanResponse(stuckMarked, false, DesktopLoopSettle.ChoiceRetry, DesktopLoopSettle.DirectionIsLocal, by: DesktopLoopSettle.ByOrchestrator);
        markedAuto.Stage.Should().Be(D.Fix);
        markedAuto.PendingWait.Should().BeNull();
    }

    /// <summary>The same document again, or another one: a cause the person sent back is replaced only with their approval.</summary>
    [TestCase('d')]
    [TestCase('e')]
    public void After_the_person_sent_a_cause_back_the_next_one_is_their_decision(char document)
    {
        var s = NextCause(D.ApplyHumanResponse(CauseQuestion(), false, S.ChoiceRevise), document);

        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Approved(true));

        s.Stage.Should().NotBe(D.Fix);
        s.PendingWait!.PersonOnly.Should().BeTrue();
        s.PendingWait.Question.Should().Contain("the decision is yours");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(S.ChoiceAccept, S.ChoiceRevise, S.ChoiceEscalate);
        s.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null && !o.Orchestrator);
        s.Settle!.DocumentSha256.Should().Be(new string(document, 64));

        // Nobody else's answer starts the fix, however often it comes.
        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
        {
            var other = s;
            for (var i = 0; i < 3; i++)
            {
                other = D.ApplyHumanResponse(other, false, S.ChoiceAccept, by: by);
                other.Stage.Should().NotBe(D.Fix);
                other.PendingWait!.PersonOnly.Should().BeTrue();
            }
        }

        // Sent back once more, the one after it is theirs too.
        var again = NextCause(D.ApplyHumanResponse(s, false, S.ChoiceRevise), document);
        D.Advance(again, Ok, DesktopDebugPolicyTests.Approved(true)).PendingWait!.PersonOnly.Should().BeTrue();

        // Their approval ends it: a later cause goes by its review again.
        var fix = D.ApplyHumanResponse(s, false, S.ChoiceAccept);
        (fix.Stage, fix.PendingWait).Should().Be((D.Fix, null));
        D.Advance(NextCause(fix with { Stage = D.Hypothesize }, document), Ok, DesktopDebugPolicyTests.Approved(true)).Stage.Should().Be(D.Fix);
    }

    [Test]
    public void A_cause_after_the_persons_refusal_that_its_review_rejects_is_their_decision_too()
    {
        var s = NextCause(D.ApplyHumanResponse(CauseQuestion(), false, S.ChoiceRevise), 'e');
        s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));
        s = D.Advance(s, Ok, TeamVotes(D.ReceiptJsonFor, "accept", "accept", "accept"));

        s.PendingWait!.PersonOnly.Should().BeTrue();
        D.ApplyHumanResponse(s, false, S.ChoiceApprove, by: DesktopLoopSettle.ByOrchestrator).Stage.Should().NotBe(D.Fix);
        D.ApplyHumanResponse(s, false, S.ChoiceApprove).Stage.Should().Be(D.Fix);
    }

    [Test]
    public void Another_round_that_was_only_proposed_is_no_refusal_by_the_person()
    {
        var proposed = D.Advance(AtCappedCauseReview(), Ok, TeamVotes(D.ReceiptJsonFor, "revise", "revise", "accept"));
        proposed.Settle!.Decision.Should().Be(S.Revise);
        foreach (var by in new[] { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByOrchestrator })
        {
            var s = D.ApplyHumanResponse(proposed, false, S.ChoiceApprove, by: by);
            s.Stage.Should().Be(D.Hypothesize);
            D.Advance(NextCause(s, 'e'), Ok, DesktopDebugPolicyTests.Approved(true)).Stage.Should().Be(D.Fix);
        }
    }

    /// <summary>The person ended the debugging at this question: the work that waits for it stops with their answer and asks nothing more.</summary>
    [TestCase(DesktopLoopSettle.ByPerson, true)]
    [TestCase(DesktopLoopSettle.ByUnknown, false)]
    public void Ending_the_debugging_at_the_question_about_its_cause_is_kept_as_the_answer_of_who_gave_it(string by, bool persons)
    {
        var ended = D.TerminalDirective(D.Deserialize(D.Serialize(D.ApplyHumanResponse(CauseQuestion() with { SettleChoices = false }, false, S.ChoiceEscalate, by: by))));
        (ended.Kind, ended.EndedByPerson).Should().Be((DesktopDirectiveKinds.Escalate, persons));

        var coding = C.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2") with { Stage = C.Debug, DebugAvailable = true };
        var after = C.Advance(coding, W.OutcomeFailed, null, JsonSerializer.Serialize(new[]
        {
            new DesktopChildResult("debug-1", "escalated", ended.ReasonCode, ended.Message, ended.StageId, NeedsPerson: ended.NeedsPerson, EndedByPerson: ended.EndedByPerson),
        }, DesktopStepMailbox.Json));
        after.IsTerminal.Should().Be(persons);
        if (persons) after.ReasonCode.Should().Be("user_aborted");
    }

    private static DesktopDebugState AtCappedCauseReview()
        => D.Advance(DesktopDebugPolicyTestsAccess.AtRootCauseReview() with { MaxRounds = 1, SettleChoices = true }, Ok,
            ReviewRejected(D.ReceiptJsonFor, Issue("r1", "minor", "style")));

    private static DesktopDebugState CauseQuestion()
    {
        var s = D.Advance(AtCappedCauseReview(), Ok, TeamVotes(D.ReceiptJsonFor, "accept", "accept", "revise"));
        s.PendingWait!.Options.Select(o => o.Id).Should().Contain(S.ChoiceRevise);
        return s;
    }

    private static DesktopDebugState NextCause(DesktopDebugState s, char document)
    {
        s.Stage.Should().Be(D.Hypothesize);
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Hypotheses("h2"));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Results(("h2", D.Confirmed)));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.RootCauseDoc().Replace(new string('d', 64), new string(document, 64)));
        s.Stage.Should().Be(D.RootCauseReview);
        return s;
    }

    /// <summary>The refused tests again, or other ones: a change to tests the person sent back is theirs to approve.</summary>
    [TestCase(OtherSha, false)]
    [TestCase("3333333333333333333333333333333333333333333333333333333333333333", false)]
    [TestCase(OtherSha, true)]
    public void After_the_person_sent_a_test_change_back_the_next_one_is_their_decision(string sha, bool part)
    {
        var s = C.Advance(AtRedReviewOnLastGreenAttempt(), W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r), Issue("t1", "major", "test")));
        s = C.Advance(s, Ok, TeamVotes(r => C.ReceiptJsonFor(C.Settle, r), "accept", "accept", "revise")) with { IsChild = part };

        s = C.Advance(C.ApplyHumanResponse(s, false, S.ChoiceRevise, null), Ok, TestsAt(C.Green, sha, "The test asserted the wrong status."));

        s.Stage.Should().NotBe(C.RedReview, "no reviewer decides it");
        s.RedTestsSha256.Should().Be(RedSha);
        if (part) C.TerminalDirective(s).NeedsPerson.Should().BeTrue("the issue asks the person");
        else s.PendingWait!.Question.Should().Contain("yours to decide");
    }

    [Test]
    public void Another_round_for_a_test_change_that_was_only_proposed_is_no_refusal_by_the_person()
    {
        var s = C.Advance(AtRedReviewOnLastGreenAttempt(), W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r), Issue("t1", "major", "test")));
        s = C.Advance(s, Ok, TeamVotes(r => C.ReceiptJsonFor(C.Settle, r), "revise", "revise", "accept"));
        s = C.ApplyHumanResponse(s, false, S.ChoiceApprove, null);
        C.Advance(s, Ok, TestsAt(C.Green, OtherSha, "The test asserted the wrong status.")).Stage.Should().Be(C.RedReview);
    }

    [Test]
    public void A_blocked_settle_step_asks_the_person_and_retry_runs_the_settle_again()
    {
        var debug = D.Advance(AtFixReviewCap(), WaitForDesktopStepActivity.OutcomeBlocked, null);
        debug.PendingWait!.ReasonCode.Should().Be("blocked");
        var debugAgain = D.ApplyHumanResponse(debug, false, D.ChoiceRetry);
        debugAgain.IsTerminal.Should().BeFalse("retry is the answer to the blocked question, not a settle answer");
        debugAgain.Stage.Should().Be(D.SettleOrchestrator);
        D.StepJsonFor(debugAgain).Should().NotBeNull();

        var coding = C.Advance(AtRedReviewOnLastGreenAttempt(), W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r), Issue("i1", "minor", "style")));
        DesktopReviewSettle.IsSettleStage(coding.Stage).Should().BeTrue();
        var settleStage = coding.Stage;
        coding = C.Advance(coding, WaitForDesktopStepActivity.OutcomeBlocked, null);
        coding.PendingWait!.ReasonCode.Should().Be("blocked");
        var codingAgain = C.ApplyHumanResponse(coding, false, "retry", null);
        codingAgain.IsTerminal.Should().BeFalse();
        codingAgain.Stage.Should().Be(settleStage);
    }

    // ── desktop-coding ──────────────────────────────────────────────────

    [Test]
    public void Coding_red_review_rejection_on_the_last_green_attempt_settles()
    {
        var s = AtRedReviewOnLastGreenAttempt();
        s = C.Advance(s, W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r), Issue("t1", "major", "test")));
        s.Stage.Should().Be(C.Settle);
        s.Settle!.ReviewStage.Should().Be(C.RedReview);
        s.Settle.DocumentSha256.Should().Be(OtherSha);

        s = C.Advance(s, Ok, TeamVotes(r => C.ReceiptJsonFor(C.Settle, r), "accept", "accept", "revise"));
        s.PendingWait!.ActionKey.Should().Be(S.ActionAcceptMajor);
        var accepted = C.ApplyHumanResponse(s, false, "approve", null);
        accepted.Stage.Should().Be(C.Refactor);
        accepted.RedTestsSha256.Should().Be(OtherSha);
        accepted.RedTestsChanged.Should().BeTrue();

        var revised = C.ApplyHumanResponse(s, false, "revise", null);
        revised.Stage.Should().Be(C.Green);
        revised.RedTestsSha256.Should().Be(RedSha);
        revised.ProposedRedTestsSha256.Should().BeNull();
        revised.Attempts[C.Green].Should().Be(C.DefaultMaxGreenAttempts - 1, "exactly one more green attempt");
    }

    [Test]
    public void Coding_v1_runs_and_earlier_rejections_keep_the_old_path()
    {
        var early = WalkToRedReview(failGreenFirst: 0);
        C.Advance(early, W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r))).Stage.Should().Be(C.Green);

        var v1 = AtRedReviewOnLastGreenAttempt(protocol: "v1");
        var s = C.Advance(v1, W.OutcomeNeedsRevision, ReviewRejected(r => C.ReceiptJsonFor(C.RedReview, r)));
        s.Stage.Should().Be(C.Escalate);
        s.ReasonCode.Should().Be("retries_exhausted", "a rejected change is a refusal, not a failure to debug");
    }

    // ── a red-test change refused twice (coding.red_change_repeat) ──────

    [TestCase(0)]
    [TestCase(C.DefaultMaxGreenAttempts - 1)] // before a settle
    public void A_test_change_refused_twice_asks_the_person_at_once(int failGreenFirst)
    {
        foreach (var (outcome, status) in new[] { (Ok, ReceiptStatus.Succeeded), (W.OutcomeNeedsRevision, ReceiptStatus.NeedsRevision) })
        {
            var s = C.Advance(WalkToRedReview(failGreenFirst), outcome, RefusedAgain(status));
            s.Stage.Should().Be(C.Green);
            s.ProposedRedTestsSha256.Should().Be(OtherSha, "the question is about this change");
            s.RedTestsSha256.Should().Be(RedSha);
            var wait = s.PendingWait!;
            (wait.Kind, wait.ReasonCode).Should().Be(("escalation", "red_tests_edited"));
            wait.Options.Select(o => (o.Id, o.Label)).Should().Equal(
                ("restore_red_tests", "Restore the tests and try again"),
                ("approve_red_edit", "Approve the change to the tests"),
                ("abort", "Stop the run"));
            wait.Question.Should().NotContain("wrong status", "no words of the agent");
        }
    }

    [Test]
    public void The_approved_test_change_goes_on_without_a_second_review_and_holds_for_that_hash_only()
    {
        var asked = C.Advance(WalkToRedReview(1), Ok, RefusedAgain());
        var s = C.ApplyHumanResponse(asked, false, "approve_red_edit", "The spec changed.");
        (s.Stage, s.RedTestsSha256, s.RedTestsChanged).Should().Be((C.Refactor, OtherSha, true));
        s.PendingWait.Should().BeNull();
        s.ProposedRedTestsSha256.Should().BeNull();
        s.LastNotes.Should().BeNull("the refusal is not for the next steps");

        // After the refactor it goes on to verify, held to the approved hash.
        C.ApplyHumanResponse(asked with { RefactorDone = true }, false, "approve_red_edit", null).Stage.Should().Be(C.Verify);
        C.Advance(s, Ok, TestsAt(C.Refactor, RedSha)).Stage.Should().Be(C.Refactor, "the tests are not the approved ones");
        C.Advance(s, Ok, TestsAt(C.Refactor, OtherSha)).Stage.Should().Be(C.Verify);

        // The approved change passes green as it is; another one is reviewed again.
        var green = s with { Stage = C.Green };
        C.Advance(green, Ok, TestsAt(C.Green, OtherSha)).Stage.Should().Be(C.Refactor);
        var third = C.Advance(green, Ok, TestsAt(C.Green, new string('3', 64), "another reason"));
        (third.Stage, third.RedTestsSha256).Should().Be((C.RedReview, OtherSha));
    }

    [Test]
    public void Keeping_the_tests_runs_green_again_with_all_its_attempts()
    {
        var asked = C.Advance(WalkToRedReview(C.DefaultMaxGreenAttempts - 1), Ok, RefusedAgain()) with { DebugRounds = 1, Redesigned = true };
        var s = C.ApplyHumanResponse(asked, false, "restore_red_tests", null);
        (s.Stage, s.RedTestsSha256, s.RedTestsChanged).Should().Be((C.Green, RedSha, false));
        s.PendingWait.Should().BeNull();
        (s.Attempts.Count, s.DebugRounds, s.Redesigned).Should().Be((0, 0, false));
        s.ProposedRedTestsSha256.Should().BeNull();
        s.LastNotes.Should().Contain("Restore them");
        C.StepFor(s).Brief.Should().Contain("The person kept the red tests");
    }

    [Test]
    public void Stopping_at_a_refused_test_change_ends_the_run_with_its_reason()
    {
        var s = C.ApplyHumanResponse(C.Advance(WalkToRedReview(0), Ok, RefusedAgain()), false, "abort", null);
        (s.Stage, s.ReasonCode).Should().Be((C.Escalate, "red_tests_edited"));
    }

    [TestCase("approve_red_edit")]
    [TestCase("restore_red_tests")]
    [TestCase("abort")]
    public void Nobody_but_the_person_answers_for_a_refused_test_change(string choice)
    {
        var asked = C.Advance(WalkToRedReview(0), Ok, RefusedAgain());
        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, "unknown" })
        {
            var s = C.ApplyHumanResponse(asked, false, choice, null, by);
            s.PendingWait!.ReasonCode.Should().Be("red_tests_edited");
            s.PendingWait.WaitId.Should().NotBe(asked.PendingWait!.WaitId);
            (s.RedTestsSha256, s.ProposedRedTestsSha256).Should().Be((RedSha, OtherSha));
        }
    }

    [Test]
    public void A_child_a_v1_run_a_failed_review_and_an_approval_ignore_the_repeated_change()
    {
        foreach (var at in new[] { WalkToRedReview(0) with { IsChild = true }, WalkToRedReview(0, "v1") })
        {
            var s = C.Advance(at, Ok, RefusedAgain());
            s.Stage.Should().Be(C.Green);
            s.PendingWait.Should().BeNull();
            s.Attempts[C.Green].Should().Be(1);
        }
        C.Advance(WalkToRedReview(0), W.OutcomeFailed, RefusedAgain(ReceiptStatus.Failed)).PendingWait.Should().BeNull();
        C.Advance(WalkToRedReview(0), Ok, RefusedAgain(approved: true)).Stage.Should().Be(C.Refactor);
    }

    [Test]
    public void Only_the_known_value_is_taken_and_only_at_red_review()
    {
        C.ReceiptJsonFor(C.RedReview, new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { RedChangeRepeat = "the test is wrong" } }).Should().BeNull();
        C.ReceiptJsonFor(C.RedReview, new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { RedChangeRepeat = "criterion_backed" } }).Should().Contain("red_change_repeat");
        C.ReceiptJsonFor(C.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { RedChangeRepeat = "criterion_backed" } }).Should().NotContain("red_change_repeat");
    }

    private static string RefusedAgain(ReceiptStatus status = ReceiptStatus.Succeeded, bool approved = false)
        => C.ReceiptJsonFor(C.RedReview, new StepReceipt
        {
            Status = status, ReviewApproved = approved, Notes = "Refused.", Coding = new CodingReceipt { RedChangeRepeat = C.RedChangeCriterionBacked },
        }) ?? throw new AssertionException("the receipt was refused");

    private static string TestsAt(string stage, string sha, string? reason = null)
        => C.ReceiptJsonFor(stage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true,
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran the suite: ok" }).ToList(),
                RedTestsSha256 = sha, RedChangeReason = reason,
            },
        }) ?? throw new AssertionException("the receipt was refused");

    // ── helpers ─────────────────────────────────────────────────────────

    private const string RedSha = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherSha = "2222222222222222222222222222222222222222222222222222222222222222";

    private static ReviewIssueRef Issue(string id, string severity, string category)
        => new() { Id = id, Severity = severity, Category = category };

    private static ReviewSettle Begin(params ReviewIssueRef[] issues)
        => S.Begin(1, "review", S.Team, S.ReadIssues(issues), 1, 0, null);

    private static SettleVoteReceipt RawVote(
        string slot, string? vote, string? account = "acct", string? reason = "because",
        string? redFlag = null, string? objections = null, bool decision = false)
        => new()
        {
            Slot = slot, Account = account, Model = "model-x", Vote = vote, Reason = reason,
            RedFlag = redFlag is null ? null : JsonDocument.Parse(redFlag).RootElement.Clone(),
            Objections = objections is null ? null : JsonDocument.Parse(objections).RootElement.Clone(),
            Decision = decision ? JsonDocument.Parse("\"accept\"").RootElement.Clone() : null,
        };

    /// <summary>A vote as the bridge filter leaves it (identity hash, reason marker).</summary>
    private static SettleVoteReceipt Vote(
        string slot, string? vote, string? account = "acct", string? reason = "because",
        string? redFlag = null, string? objections = null, bool decision = false)
        => S.Filter(new SettleReceipt { Votes = new() { RawVote(slot, vote, account, reason, redFlag, objections, decision) } })!.Votes![0];

    private static SettleReceipt Decision(string decision, string? reason = "because", bool withVote = false)
        => S.Filter(new SettleReceipt
        {
            Decision = decision, Reason = reason,
            Vote = withVote ? JsonDocument.Parse("\"accept\"").RootElement.Clone() : null,
        })!;

    private static string TeamVotes(Func<StepReceipt, string?> filter, string orch, string author, string reviewer)
        => filter(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Votes = new()
                {
                    new SettleVoteReceipt { Slot = "orchestrator", Account = "a", Model = "m1", Vote = orch, Reason = "r" },
                    new SettleVoteReceipt { Slot = "author", Account = "b", Model = "m2", Vote = author, Reason = "r" },
                    new SettleVoteReceipt { Slot = "reviewer-1", Account = "c", Model = "m3", Vote = reviewer, Reason = "r" },
                },
            },
        }) ?? throw new AssertionException("the receipt was refused");

    private static string ReviewRejected(Func<StepReceipt, string?> filter, params ReviewIssueRef[] issues)
        => filter(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ReviewApproved = false, ReviewIssues = issues.ToList(),
        }) ?? throw new AssertionException("the receipt was refused");

    /// <summary>Fix → verify → review, rejected by verify one more time than the cap allows, or by review
    /// with the same finding until the review loop is stuck (a first round, then no progress twice).</summary>
    private static DesktopDebugState AtFixReviewCap(string rejectWith = "review")
    {
        var s = DesktopDebugPolicyTestsAccess.AtVerify();
        var rounds = rejectWith == "verify" ? D.DefaultMaxFixRounds + 1 : 3;
        for (var i = 0; i < rounds; i++)
        {
            if (rejectWith == "verify")
            {
                s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt(matches: false));
            }
            else
            {
                s = D.Advance(s, Ok, DesktopDebugPolicyTests.VerifyReceipt());
                s.Stage.Should().Be(D.Review);
                s = D.Advance(s, Ok, ReviewRejected(D.ReceiptJsonFor, Issue("i1", "minor", "style")));
            }
            if (i < rounds - 1)
            {
                s.Stage.Should().Be(D.Fix);
                s = D.Advance(s, Ok, DesktopDebugPolicyTests.FixReceipt());
            }
        }
        return s;
    }

    private static DesktopCodingState AtRedReviewOnLastGreenAttempt(string protocol = "v2")
        => WalkToRedReview(C.DefaultMaxGreenAttempts - 1, protocol);

    private static DesktopCodingState WalkToRedReview(int failGreenFirst, string protocol = "v2")
    {
        var s = C.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t" }), isChild: false, protocolVersion: protocol);
        s = s with { Stage = C.Green, RedTestsSha256 = RedSha };
        for (var i = 0; i < failGreenFirst; i++)
            s = C.Advance(s, W.OutcomeNeedsRevision, C.ReceiptJsonFor(C.Green, new StepReceipt { Status = ReceiptStatus.Failed })!);
        s.Stage.Should().Be(C.Green);
        s = C.Advance(s, Ok, C.ReceiptJsonFor(C.Green, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            TestsPassed = true,
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(C.Green).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran the suite: ok" }).ToList(),
                RedTestsSha256 = OtherSha,
                RedChangeReason = "the test asserted the wrong status",
            },
        })!);
        s.Stage.Should().Be(C.RedReview);
        return s;
    }
}

/// <summary>Reaches into <see cref="DesktopDebugPolicyTests"/>' walk helpers.</summary>
internal static class DesktopDebugPolicyTestsAccess
{
    private const string Ok = W.OutcomeSucceeded;

    public static DesktopDebugState AtRootCauseReview()
    {
        var s = D.Advance(D.Initial(), Ok, DesktopDebugPolicyTests.Intake(D.VerdictReady, D.EnvTargetRuntime));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Gathered(D.EvidenceEnough));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Repro(true));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Hypotheses("h1"));
        s = D.Advance(s, Ok, DesktopDebugPolicyTests.Results(("h1", D.Confirmed)));
        return D.Advance(s, Ok, DesktopDebugPolicyTests.RootCauseDoc());
    }

    public static DesktopDebugState AtVerify()
    {
        var s = D.Advance(AtRootCauseReview(), Ok, DesktopDebugPolicyTests.Approved(true));
        return D.Advance(s, Ok, DesktopDebugPolicyTests.FixReceipt());
    }
}
