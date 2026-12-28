using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A failed verification goes to who can fix it, with what failed. A step that passed starts its count over, so failures
/// that were each fixed do not add up, while the same one coming back does. A denied commit is a question, in both flows.
/// </summary>
[TestFixture]
public class DesktopVerifyProgressTests
{
    // ── A failed verification ───────────────────────────────────────────

    [TestCase("build")]
    [TestCase("run")]
    [TestCase("lint")]
    public void A_failed_check_goes_to_the_developer_with_the_failing_output(string check)
    {
        var s = Send(AtVerify(), Failed(check, "build_import", notes: "tsc: cannot find module './totals'"));
        (s.Stage, s.IsRevision, s.PendingWait).Should().Be((P.Green, true, null));
        P.StepFor(s).Brief.Should().Contain("cannot find module './totals'").And.Contain(check).And.Contain("build_import");
        Send(s, GreenOk()).Stage.Should().Be(P.Verify, "verification runs again on the changed code");
    }

    /// <summary>The machine or the network: once more on the same code, at no attempt. Then it is a failure like any other.</summary>
    [Test]
    public void Only_a_failure_of_the_machine_is_run_again_and_only_once()
    {
        var before = AtVerify();
        var broken = Failed("build", null, "registry timed out", P.FailEnvironment);
        var s = Send(before, broken);
        (s.Stage, s.PendingWait).Should().Be((P.Verify, null));
        s.Attempts.Should().BeEquivalentTo(before.Attempts, "it says nothing about the code");
        P.StepFor(s).Brief.Should().Contain("registry timed out");

        Send(s, broken).Stage.Should().Be(P.Green, "the second time it is not chance");
        Send(s, VerifyOk()).Stage.Should().Be(P.SelfReview);
        // After a fix it may happen again, and gets its one more try again.
        var fixedCode = Send(Send(Send(s, broken), GreenOk()), broken);
        fixedCode.Stage.Should().Be(P.Verify);
    }

    [Test]
    public void Missing_evidence_alone_repeats_the_check_and_changes_no_code()
    {
        var s = Send(AtVerify(), P.ReceiptJsonFor(P.Verify, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
            Coding = new CodingReceipt { Checks = AllDone(P.Verify).Where(c => c.Id != "logs").ToList() },
        })!);
        (s.Stage, s.LastNotes!.Contains("logs")).Should().Be((P.Verify, true));
    }

    [Test]
    public void The_same_problem_three_times_is_no_progress_and_the_question_says_so()
    {
        var s = AtVerify();
        for (var i = 0; i < 2; i++) s = Send(Send(s, Failed("tests", "sum_wrong", "expected 4")), GreenOk());
        s = Send(s, Failed("tests", "sum_wrong", "expected 4"));
        // needs_debug is a question the Orchestrator may answer when it has the authority (AutomaticAnswers).
        (s.PendingWait!.ReasonCode, s.PendingWait.PersonOnly).Should().Be(("needs_debug", false));
        s.PendingWait.Question.Should().Contain("Verification failed 3 times on the same problem (sum_wrong)");

        var after = P.ApplyHumanResponse(s, false, "retry", "The sum skips the header.", DesktopLoopSettle.ByOrchestrator);
        after.Stage.Should().Be(P.Green);
        after = Send(Send(after, GreenOk()), Failed("tests", "sum_wrong", "expected 4"));
        after.Stage.Should().Be(P.Green, "the count starts over with a root cause");
    }

    [Test]
    public void Different_problems_are_progress_until_the_last_resort()
    {
        var s = AtVerify();
        for (var i = 1; i < s.MaxReviewRounds; i++)
        {
            s = Send(s, Failed("tests", $"problem_{i}", "x"));
            (s.Stage, s.PendingWait).Should().Be((P.Green, null), $"round {i}");
            s = Send(s, GreenOk());
        }
        s = Send(s, Failed("tests", "problem_last", "x"));
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");
        s.PendingWait.Question.Should().Contain("Verification failed 10 times without one that passed");
    }

    [Test]
    public void The_brief_asks_for_the_cause_and_for_ids_that_stay()
    {
        var s = AtVerify();
        P.StepFor(s).Brief.Should().Contain("coding.fail_reason").And.Contain("review_issues").And.Contain("environment");
        s = Send(Send(s, Failed("tests", "sum_wrong", "x")), GreenOk());
        P.StepFor(s).Brief.Should().Contain("sum_wrong", "the same problem has to keep its id");
    }

    // ── Counts start over after a success ───────────────────────────────

    [Test]
    public void Failures_that_were_each_fixed_do_not_add_up()
    {
        var s = AtGreen();
        for (var i = 0; i < 2; i++) s = Send(s, GreenFailed());
        s = Send(Send(s, GreenOk()), Ok(P.Refactor));
        s = Send(s, Failed("tests", "first", "x"));
        for (var i = 0; i < 2; i++) s = Send(s, GreenFailed());
        (s.Stage, s.PendingWait).Should().Be((P.Green, null), "the two before were fixed");
        s = Send(s, GreenFailed());
        s.PendingWait!.ReasonCode.Should().Be("needs_debug", "three in a row are not");
    }

    [Test]
    public void A_problem_that_keeps_coming_back_after_a_pass_is_no_progress()
    {
        var s = AtVerify();
        foreach (var round in new[] { 1, 2 })
        {
            s = Send(Send(s, Failed("tests", "flaky_order", "x")), GreenOk());
            s = Send(s, VerifyOk());
            s.Stage.Should().Be(P.SelfReview);
            s = Send(s, ReviewFinding($"finding_{round}"));
            s = Send(s, GreenOk());
            s.Stage.Should().Be(P.Verify);
        }
        s = Send(s, Failed("tests", "flaky_order", "x"));
        s.PendingWait!.Question.Should().Contain("3 times on the same problem (flaky_order)");
    }

    [Test]
    public void A_reviewers_no_is_not_forgotten_by_the_green_before_it()
    {
        var s = AtGreen();
        for (var i = 0; i < 2; i++)
        {
            s = Send(s, GreenOk(new string('b', 64), "The test was wrong."));
            s.Stage.Should().Be(P.RedReview);
            s = Send(s, P.ReceiptJsonFor(P.RedReview, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = false })!);
            s.Stage.Should().Be(P.Green);
        }
        s = Send(s, GreenOk(new string('b', 64), "The test was wrong."));
        s = Send(s, P.ReceiptJsonFor(P.RedReview, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = false })!);
        s.Stage.Should().Be(P.Settle, "three refusals in a row are settled");
    }

    [Test]
    public void In_the_issue_cycle_a_pass_starts_the_count_of_that_stage_over()
    {
        var s = At(C.Verify);
        for (var i = 0; i < 3; i++) s = C.Advance(C.Advance(s, W.OutcomeNeedsRevision, null), W.OutcomeSucceeded, null);
        (s.Stage, s.Replanned).Should().Be((C.Verify, false));
        s = C.Advance(s, W.OutcomeSucceeded, null);
        s = C.Advance(s, W.OutcomeSucceeded, "{\"changed\":true}");
        (s.Stage, s.Replanned).Should().Be((C.Verify, false), "the base moved, and nothing failed since");
        s = C.Advance(s, W.OutcomeNeedsRevision, null);
        (s.Stage, s.Replanned).Should().Be((C.Repair, false));
    }

    [Test]
    public void In_the_issue_cycle_what_keeps_going_round_still_ends()
    {
        // The base moves every time, and every verification passes.
        var s = At(C.Sync);
        for (var i = 0; i < 4; i++)
        {
            s.Stage.Should().Be(C.Sync);
            s = C.Advance(s, W.OutcomeSucceeded, "{\"changed\":true}");
            if (s.Stage == C.Verify) s = C.Advance(s, W.OutcomeSucceeded, null);
        }
        (s.Stage, s.Replanned).Should().Be((C.Plan, true));

        // Acceptance finds gaps every time, and every review passes.
        s = At(C.Accept);
        for (var i = 0; i < 3; i++)
        {
            s.Stage.Should().Be(C.Accept);
            s = C.Advance(s, W.OutcomeNeedsRevision, null);
            while (s.Stage is C.Implement or C.Verify or C.Sync or C.Review) s = C.Advance(s, W.OutcomeSucceeded, null);
        }
        (s.Stage, s.Replanned).Should().Be((C.Plan, true));

        // The change to deliver is another one every time, and it is verified every time.
        s = At(C.Push);
        for (var i = 0; i < 4; i++)
        {
            s.Stage.Should().Be(C.Push);
            s = C.Advance(s, W.OutcomeNeedsRevision, null);
            while (s.PendingWait is null && s.Stage != C.Push)
                s = C.Advance(s, W.OutcomeSucceeded, s.Stage == C.Accept ? Accepted : null);
        }
        s.PendingWait!.ReasonCode.Should().Be(C.UnverifiedChange);
    }

    // ── A denied commit ─────────────────────────────────────────────────

    [TestCase("approve", P.Green)]
    [TestCase("retry", P.Green)]
    [TestCase("abort", P.Escalate)]
    public void In_coding_the_person_chooses_what_a_denied_commit_means(string choice, string stage)
    {
        var s = P.Advance(AtGreen(), W.OutcomeDenied, GreenOk());
        DeniedWait(s.PendingWait!);
        s.RedTestsSha256.Should().Be(Sha, "the work is kept");

        // Nobody else may say that it goes in after all.
        P.ApplyHumanResponse(s, false, "approve", null, DesktopLoopSettle.ByOrchestrator).PendingWait!.ReasonCode.Should().Be("action_denied");

        var after = P.ApplyHumanResponse(s, false, choice, choice == "retry" ? "Split it in two." : null);
        (after.Stage, after.PendingWait).Should().Be((stage, null));
        after.Attempts.Should().BeEmpty();
        if (choice == "abort") after.ReasonCode.Should().Be("action_denied");
        if (choice == "approve") P.StepFor(after).Brief.Should().Contain("commit it as it is");
        if (choice == "retry") P.StepFor(after).Brief.Should().Contain("Split it in two.");
    }

    [TestCase("approve", C.Implement)]
    [TestCase("retry", C.Implement)]
    [TestCase("abort", C.NotDelivered)]
    public void In_the_issue_cycle_the_person_chooses_what_a_denied_commit_means(string choice, string stage)
    {
        // Denied by the person's rules, by the person at the approval, and in the part that did the coding.
        var asked = C.Advance(At(C.Implement), W.OutcomeNeedsApproval, "{\"action_key\":\"commit\"}");
        var child = JsonSerializer.Serialize(new[]
        {
            new { runId = "c", outcome = "escalated", reasonCode = "action_denied", stageId = "green", message = "The green step's commit was denied." },
        });
        foreach (var s in new[]
                 {
                     C.Advance(At(C.Implement), W.OutcomeDenied, "{\"action_key\":\"commit\"}"),
                     C.ApplyHumanResponse(asked, false, "deny", null),
                     C.Advance(At(C.Implement, code: true), W.OutcomeFailed, null, child),
                 })
        {
            DeniedWait(s.PendingWait!);
            C.ApplyHumanResponse(s, false, "approve", null, DesktopLoopSettle.ByOrchestrator).PendingWait!.ReasonCode.Should().Be("action_denied");
            var after = C.ApplyHumanResponse(s, false, choice, choice == "retry" ? "Split it in two." : null);
            (after.Stage, after.PendingWait).Should().Be((stage, null));
            if (choice == "retry") (C.IsFanOutStage(after) ? C.FanOutJsonFor(after) : C.StepJsonFor(after)).Should().Contain("Split it in two.");
            if (choice != "approve") continue;
            // Also for a code task: a new coding run would start again at the design, without the approval.
            C.IsFanOutStage(after).Should().BeFalse();
            C.StepJsonFor(after).Should().Contain("commit it as it is").And.Contain("commit");
            // A coding part that stopped there still has its later stages to do.
            var committed = C.Advance(after, W.OutcomeSucceeded, "{}");
            (committed.Stage, C.IsFanOutStage(committed)).Should().Be(s.DelegatesCoding ? (C.Implement, true) : (C.Verify, false));
            DeniedWait(C.Advance(after, W.OutcomeDenied, "{\"action_key\":\"commit\"}").PendingWait!);
        }
        // The approval is for that one commit: later work goes through coding again.
        var code = C.ApplyHumanResponse(C.Advance(At(C.Implement, code: true), W.OutcomeFailed, null, child), false, "approve", null);
        C.IsFanOutStage(C.Advance(code, W.OutcomeFailed, "{}")).Should().BeTrue();
    }

    [Test]
    public void In_coding_an_empty_retry_after_a_denied_commit_says_that_it_was_denied()
    {
        var s = P.Advance(AtGreen() with { LastNotes = "Old notes." }, W.OutcomeDenied, GreenOk());
        P.StepFor(P.ApplyHumanResponse(s, false, "retry", null)).Brief.Should().Contain(C.CommitDeniedNote.Trim()).And.NotContain("Old notes.");
        P.StageLabel(P.Green, waitingForHuman: true, "action_denied").Should().Contain("commit was denied");
    }

    [Test]
    public void Nobody_but_the_person_moves_a_denied_commit_with_a_test_change_open()
    {
        var s = P.Advance(AtGreen() with { ProposedRedTestsSha256 = new string('b', 64), LastNotes = "As it was." }, W.OutcomeDenied, GreenOk());
        s = s with { ProposedRedTestsSha256 = new string('b', 64) };
        var after = P.ApplyHumanResponse(s, false, "retry", null, DesktopLoopSettle.ByOrchestrator);
        after.PendingWait!.ReasonCode.Should().Be("action_denied");
        after.ProposedRedTestsSha256.Should().Be(s.ProposedRedTestsSha256);
    }

    [Test]
    public void Only_lint_failing_never_leads_to_a_debug_round()
    {
        var s = AtVerify() with { FailureNotes = "An old test failure, fixed long ago." };
        for (var i = 0; i < 3; i++)
        {
            s = Send(s, P.ReceiptJsonFor(P.Verify, new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision, TestsPassed = true, LintPassed = false, Notes = "unused import",
                Coding = new CodingReceipt { Checks = AllDone(P.Verify), RedTestsSha256 = Sha },
            }));
            if (i < 2) s = Send(s, GreenOk());
        }
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted", "there is no bug to find, so the person is asked what to do");
        s.PendingWait.Question.Should().NotContain("An old test failure");
    }

    [Test]
    public void A_denied_commit_in_a_repair_goes_back_to_the_repair()
    {
        var s = C.Advance(C.Advance(At(C.Verify), W.OutcomeNeedsRevision, null), W.OutcomeDenied, "{\"action_key\":\"commit\"}");
        C.ApplyHumanResponse(s, false, "approve", null).Stage.Should().Be(C.Repair);
    }

    [Test]
    public void Who_cannot_be_asked_keeps_the_end_and_denied_delivery_keeps_its_fallback()
    {
        P.Advance(AtGreen(isChild: true), W.OutcomeDenied, GreenOk()).ReasonCode.Should().Be("action_denied");
        P.Advance(AtGreen(protocol: "v1"), W.OutcomeDenied, GreenOk()).ReasonCode.Should().Be("action_denied");
        C.Advance(At(C.Implement, isChild: true), W.OutcomeDenied, null).ReasonCode.Should().Be("action_denied_in_child");
        C.Advance(At(C.Implement, protocol: "v1"), W.OutcomeDenied, null).Stage.Should().Be(C.NotDelivered);
        C.Advance(At(C.Push), W.OutcomeDenied, null).Stage.Should().Be(C.Merge);
    }

    [Test]
    public void Only_a_person_answers_a_denied_commit_whatever_the_client()
    {
        foreach (var flow in new[] { P.WorkflowId, C.RootWorkflowId, C.ChildWorkflowId, DesktopDebugPolicy.WorkflowId })
            C.OnlyAPersonAnswers(flow, "action_denied").Should().BeTrue();
    }

    // ── Open runs ───────────────────────────────────────────────────────

    /// <summary>A run from before this change has none of its marks, and goes on as it began.</summary>
    [Test]
    public void An_open_run_keeps_the_behaviour_it_started_with()
    {
        var s = Old(AtVerify());
        s = Send(s, Failed("build", "a", "x"));
        s.Stage.Should().Be(P.Verify);
        P.Advance(Old(AtGreen()), W.OutcomeDenied, GreenOk()).ReasonCode.Should().Be("action_denied");

        var json = System.Text.Json.Nodes.JsonNode.Parse(C.Serialize(At(C.Implement)))!.AsObject();
        json.Remove("progressRules");
        var cycle = C.Deserialize(json.ToJsonString());
        C.Advance(cycle, W.OutcomeDenied, null).Stage.Should().Be(C.NotDelivered);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private const string Accepted = "{\"acceptance\":{\"criteria\":1,\"met\":1,\"unmet\":0,\"untested\":0}}";
    private static readonly string Sha = new('a', 64);

    private static DesktopCodingState Old(DesktopCodingState s)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(P.Serialize(s))!.AsObject();
        json.Remove("progressRules");
        return P.Deserialize(json.ToJsonString());
    }

    private static void DeniedWait(PendingHumanWait wait)
    {
        // The client grants the commit on a person's "approve" of an action_approval that names it.
        (wait.Kind, wait.ReasonCode, wait.ActionKey, wait.PersonOnly).Should().Be(("action_approval", "action_denied", "commit", true));
        wait.Options.Select(o => o.Id).Should().Equal("approve", "retry", "abort");
        wait.Question.Should().Contain("denied").And.Contain("kept");
    }

    private static DesktopCycleState At(string stage, bool isChild = false, string protocol = "v2", bool code = false)
        => C.Initial(BrainCellWire.Serialize(new IssueContext
        {
            Title = "Add CSV export", Summary = "Export orders.", Labels = code ? new() : new() { "tamma:chore" },
        }), isChild, protocolVersion: protocol, acceptanceSupported: true) with { Stage = stage };

    private static DesktopCodingState AtGreen(bool isChild = false, string protocol = "v2")
    {
        var s = P.Initial(BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = "Export orders." }), isChild, protocol);
        return s with { Stage = P.Green, RedTestsSha256 = Sha, TestsWritten = 4, RedTestsFailed = 4 };
    }

    private static DesktopCodingState AtVerify() => Send(Send(AtGreen(), GreenOk()), Ok(P.Refactor));

    private static DesktopCodingState Send(DesktopCodingState s, string receipt)
        => P.Advance(s, W.OutcomeForReceipt(receipt, W.RequiredFlagsFor(P.StepJsonFor(s), P.WorkflowId)), receipt);

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the command for {id}; all good" }).ToList();

    private static string Ok(string stage) => P.ReceiptJsonFor(stage, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, Coding = new CodingReceipt { Checks = AllDone(stage), RedTestsSha256 = Sha },
    })!;

    private static string GreenOk(string? sha = null, string? reason = null) => P.ReceiptJsonFor(P.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = sha ?? Sha, RedChangeReason = reason },
    })!;

    private static string GreenFailed() => P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false })!;

    private static string VerifyOk() => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true, Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    })!;

    /// <summary>The agent did its work and reports a check that failed.</summary>
    private static string Failed(string check, string? id, string notes, string? reason = null) => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = check != "tests", LintPassed = check != "lint", Notes = notes,
        ReviewIssues = id is null ? null : new() { new ReviewIssueRef { Id = id, Severity = "major", Category = "regression" } },
        Coding = new CodingReceipt
        {
            FailReason = reason,
            Checks = AllDone(P.Verify).Select(c => c.Id == check ? new CodingCheck { Id = c.Id, Status = P.StatusFailed, Evidence = "it failed: see notes" } : c).ToList(),
        },
    })!;

    private static string ReviewFinding(string id) => P.ReceiptJsonFor(P.SelfReview, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, ReviewApproved = false, TestsPassed = true,
        ReviewIssues = new() { new ReviewIssueRef { Id = id, Severity = "major", Category = "acceptance" } },
        Coding = new CodingReceipt { Checks = AllDone(P.SelfReview) },
    })!;
}
