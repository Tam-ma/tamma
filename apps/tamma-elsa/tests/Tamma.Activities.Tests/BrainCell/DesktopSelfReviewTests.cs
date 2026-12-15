using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Self-review in <c>desktop-coding</c>: only major findings tied to the task block; minor ones and
/// new edge cases are noted; the last attempt settles instead of running out.
/// </summary>
[TestFixture]
public class DesktopSelfReviewTests
{
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    /// <summary>
    /// Benchmark cmp7: tests green every round, and each self-review rejects over a new edge case
    /// nobody asked for (SUM cancellation, the same in AVERAGE, a NaN sort key) plus the same minor
    /// finding (temp folders left by tests). On main the child ran out with retries_exhausted.
    /// </summary>
    [Test]
    public void Cmp7_new_edge_cases_each_round_with_tests_green_complete_with_notes()
    {
        var s = AtSelfReview(Start(isChild: true));
        var rounds = new[]
        {
            Rejected(("sum_cancel", "major", "edge_case"), ("temp_dirs", "minor", "test")),
            Rejected(("avg_cancel", "major", "edge_case"), ("temp_dirs", "minor", "test")),
            Rejected(("nan_sort_key", "major", "edge_case"), ("temp_dirs", "minor", "test")),
        };
        foreach (var receipt in rounds)
        {
            s.Stage.Should().Be(P.SelfReview);
            s = P.Advance(s, W.OutcomeNeedsRevision, receipt);
            if (s.IsTerminal) break;
            s = BackToSelfReview(s);
        }

        s.Stage.Should().Be(P.Complete, $"ended {s.ReasonCode}: {s.Message}");
        s.ReasonCode.Should().NotBe("retries_exhausted");
        P.ChildOutcomeOf(s).Should().Be("completed");
        var result = P.ResultOf(s);
        result.ReviewNotes.Should().NotBeNull();
        result.ReviewNotes!.Select(n => n.Id).Should().Contain(new[] { "sum_cancel", "temp_dirs" });
        result.ReviewNotes.Should().Contain(n => n.Id == "sum_cancel" && n.Severity == "major" && n.Category == "edge_case");
        result.Checks.Should().Contain(c => c.StageId == P.SelfReview, "a needs_revision self-review still has its checks merged");
    }

    [Test]
    public void The_notes_reach_the_complete_body_as_ids_and_closed_values()
    {
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision, Rejected(("temp_dirs", "minor", "test")));
        var json = P.TerminalDirective(s).CodingResultJson!;
        json.Should().Contain("\"review_notes\"").And.Contain("\"temp_dirs\"").And.Contain("\"minor\"");
        json.Should().NotContain("review_settled", "false is left out");
    }

    [Test]
    public void An_approval_with_minor_findings_completes_with_them_noted()
    {
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeSucceeded,
            SelfReview(approved: true, issues: new[] { ("naming", "nit", "style"), ("temp_dirs", "minor", "test") }));
        s.Stage.Should().Be(P.Complete);
        P.ResultOf(s).ReviewNotes!.Select(n => n.Id).Should().BeEquivalentTo("naming", "temp_dirs");
    }

    [Test]
    public void A_major_finding_tied_to_an_acceptance_criterion_blocks()
    {
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision,
            Rejected(("ac2_missing", "major", "acceptance"), ("temp_dirs", "minor", "test")));
        s.Stage.Should().Be(P.Green);
        s.IsRevision.Should().BeTrue();
        s.LastNotes.Should().Contain("ac2_missing (major, acceptance)").And.Contain("Noted, not required now: temp_dirs");
        s.ReviewNotes.Select(n => n.Id).Should().Equal("temp_dirs");
    }

    [TestCase("plan")]
    [TestCase("regression")]
    public void A_major_finding_tied_to_the_plan_or_a_regression_blocks(string category)
        => P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision, Rejected(("f1", "major", category)))
            .Stage.Should().Be(P.Green);

    [TestCase("minor")]
    [TestCase("nit")]
    [TestCase("major")]
    public void A_security_finding_blocks_at_any_severity(string severity)
        => P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision, Rejected(("sec1", severity, "security")))
            .Stage.Should().Be(P.Green);

    [Test]
    public void An_approval_that_lists_a_security_finding_still_blocks()
        => P.Advance(AtSelfReview(Start()), W.OutcomeSucceeded,
                SelfReview(approved: true, issues: new[] { ("sec1", "minor", "security") }))
            .Stage.Should().Be(P.Green);

    [Test]
    public void A_minor_finding_tied_to_an_acceptance_criterion_is_a_note()
        => P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision, Rejected(("ac_wording", "minor", "acceptance")))
            .Stage.Should().Be(P.Complete);

    [Test]
    public void A_repeated_acceptance_finding_is_never_settled_and_the_child_runs_out_as_before()
    {
        var s = RejectThreeTimes(Start(isChild: true), _ => Rejected(("ac2_missing", "major", "acceptance")));
        s.Stage.Should().Be(P.Escalate);
        s.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void A_repeated_security_finding_is_never_settled()
    {
        var s = RejectThreeTimes(Start(isChild: true), _ => Rejected(("sec1", "major", "security")));
        s.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void A_repeated_major_regression_finding_stays_blocking_on_the_last_attempt_with_tests_green()
    {
        var s = AtSelfReview(Start(isChild: true));
        for (var round = 0; round < 2; round++)
        {
            s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(("regress_sort", "major", "regression"), ("temp_dirs", "minor", "test")));
            s.Stage.Should().Be(P.Green);
            s = BackToSelfReview(s);
        }
        s.Attempts[P.SelfReview].Should().Be(2, "the next self-review is the last attempt");

        s = P.Advance(s, W.OutcomeNeedsRevision,
            SelfReview(approved: false, testsPassed: true, issues: new[] { ("regress_sort", "major", "regression"), ("temp_dirs", "minor", "test") }));
        s.Stage.Should().Be(P.Escalate, "a regression is never settled, however often it repeats");
        s.ReasonCode.Should().Be("retries_exhausted");
        s.ReviewSettled.Should().BeFalse();
    }

    [Test]
    public void A_repeated_acceptance_finding_on_a_root_run_goes_back_to_design_not_complete()
    {
        var s = RejectThreeTimes(Start(), _ => Rejected(("ac2_missing", "major", "acceptance")));
        s.Stage.Should().Be(P.Design);
        s.Redesigned.Should().BeTrue();
        s.SelfReviewBaseline.Should().BeNull("the counters start over with the new design");
    }

    [Test]
    public void The_last_attempt_settles_when_a_plan_finding_keeps_repeating_with_the_tests_green()
    {
        var s = RejectThreeTimes(Start(isChild: true), _ => Rejected(("plan_logging", "major", "plan"), ("temp_dirs", "minor", "test")));
        s.Stage.Should().Be(P.Complete, $"ended {s.ReasonCode}: {s.Message}");
        var result = P.ResultOf(s);
        result.ReviewSettled.Should().BeTrue();
        result.ReviewNotes!.Select(n => n.Id).Should().BeEquivalentTo("plan_logging", "temp_dirs");
        s.Message.Should().Contain("settled");
    }

    [Test]
    public void The_last_attempt_does_not_settle_a_new_blocking_finding()
    {
        var s = RejectThreeTimes(Start(isChild: true), round => round < 2
            ? Rejected(("plan_logging", "major", "plan"))
            : Rejected(("plan_logging", "major", "plan"), ("plan_errors", "major", "plan")));
        s.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void A_later_round_notes_a_new_edge_case_but_still_blocks_on_a_new_acceptance_finding()
    {
        var s = AtSelfReview(Start());
        s = P.Advance(s, W.OutcomeNeedsRevision, Rejected(("plan_logging", "major", "plan")));
        s.SelfReviewBaseline!.Select(i => i.Id).Should().Equal("plan_logging");
        s = BackToSelfReview(s);
        P.StepFor(s).Brief.Should().Contain("Re-check only the earlier findings (plan_logging)");

        P.Advance(s, W.OutcomeNeedsRevision, Rejected(("nan_sort_key", "major", "edge_case")))
            .Stage.Should().Be(P.Complete, "a new edge case in a later round is a note");
        P.Advance(s, W.OutcomeNeedsRevision, Rejected(("ac3_missing", "major", "acceptance")))
            .Stage.Should().Be(P.Green, "a new blocking finding still blocks");
    }

    [Test]
    public void Failing_tests_at_self_review_block_even_with_only_minor_findings()
    {
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision,
            SelfReview(approved: false, testsPassed: false, issues: new[] { ("temp_dirs", "minor", "test") }));
        s.Stage.Should().Be(P.Green);
        s.LastNotes.Should().Contain("failing tests");

        P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision,
                SelfReview(approved: true, testsPassed: false, issues: new[] { ("temp_dirs", "minor", "test") }))
            .Stage.Should().Be(P.Green);
    }

    [Test]
    public void A_receipt_without_review_approved_never_passes_even_with_only_minor_findings()
    {
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeSucceeded,
            SelfReview(approved: null, issues: new[] { ("temp_dirs", "minor", "test") }));
        s.Stage.Should().Be(P.Green);
        s.IsRevision.Should().BeTrue();
    }

    [Test]
    public void A_failed_self_review_step_never_passes()
        => P.Advance(AtSelfReview(Start()), W.OutcomeFailed,
                SelfReview(approved: false, issues: new[] { ("temp_dirs", "minor", "test") }, status: ReceiptStatus.Failed))
            .Stage.Should().Be(P.Green);

    [Test]
    public void A_rejection_without_a_finding_list_keeps_the_old_rule_and_runs_out()
    {
        var s = RejectThreeTimes(Start(isChild: true), _ => SelfReview(approved: false));
        s.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void A_rejection_with_nothing_blocking_still_needs_checklist_evidence()
    {
        var receipt = P.ReceiptJsonFor(P.SelfReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ReviewApproved = false, TestsPassed = true,
            ReviewIssues = Issues(("temp_dirs", "minor", "test")),
            Coding = new CodingReceipt { Checks = new() { new CodingCheck { Id = "tests", Status = P.StatusFailed, Evidence = "temp dirs left behind" } } },
        })!;
        var s = P.Advance(AtSelfReview(Start()), W.OutcomeNeedsRevision, receipt);
        s.Stage.Should().Be(P.SelfReview);
        s.LastNotes.Should().Contain("missing evidence for: error_handling");
    }

    [Test]
    public void The_self_review_brief_says_what_blocks_and_how_to_report_findings()
    {
        var brief = P.StepFor(AtSelfReview(Start())).Brief;
        brief.Should().Contain("review_issues").And.Contain("acceptance").And.Contain("security")
            .And.Contain("Do not look for edge cases").And.NotContain("Re-check only");
        brief.Should().NotContain("when nothing is left to fix");
    }

    [Test]
    public void The_bridge_keeps_the_finding_list_of_a_self_review_receipt()
    {
        var json = Rejected(("sum_cancel", "Major", "Edge_Case"));
        BrainCellWire.Deserialize<StepReceipt>(json).ReviewIssues!.Single()
            .Should().BeEquivalentTo(new ReviewIssueRef { Id = "sum_cancel", Severity = "major", Category = "edge_case" });
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static DesktopCodingState Start(bool isChild = false)
        => P.Initial(
            BrainCellWire.Serialize(new IssueContext { Title = "Add SUM and AVERAGE", Summary = "Spreadsheet functions.", Labels = new() }),
            isChild, "v2");

    private static DesktopCodingState AtSelfReview(DesktopCodingState s)
    {
        s = Step(s, P.Design, Ok(P.Design));
        s = Step(s, P.Red, RedOk());
        s = Step(s, P.Green, GreenOk());
        s = Step(s, P.Refactor, RefactorOk());
        s = Step(s, P.Verify, VerifyOk());
        s.Stage.Should().Be(P.SelfReview);
        return s;
    }

    /// <summary>Up to three self-review rejections (tests green), going back through green and verify in between.</summary>
    private static DesktopCodingState RejectThreeTimes(DesktopCodingState s, Func<int, string> receipt)
    {
        s = AtSelfReview(s);
        for (var round = 0; round < 3; round++)
        {
            s.Stage.Should().Be(P.SelfReview);
            s = P.Advance(s, W.OutcomeNeedsRevision, receipt(round));
            if (s.IsTerminal || s.Stage != P.Green) break;
            s = BackToSelfReview(s);
        }
        return s;
    }

    /// <summary>Self-review sent the work back: green fixes it, verify passes, self-review runs again.</summary>
    private static DesktopCodingState BackToSelfReview(DesktopCodingState s)
    {
        s = Step(s, P.Green, GreenOk());
        return Step(s, P.Verify, VerifyOk());
    }

    private static DesktopCodingState Step(DesktopCodingState s, string stage, string receipt)
    {
        s.Stage.Should().Be(stage);
        return P.Advance(s, W.OutcomeSucceeded, receipt);
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}; all good" }).ToList();

    private static List<ReviewIssueRef> Issues(params (string Id, string Severity, string Category)[] issues)
        => issues.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList();

    /// <summary>A self-review receipt that rejects (review_approved: false) with tests green.</summary>
    private static string Rejected(params (string Id, string Severity, string Category)[] issues)
        => SelfReview(approved: false, issues: issues);

    private static string SelfReview(
        bool? approved, bool? testsPassed = true, (string Id, string Severity, string Category)[]? issues = null,
        ReceiptStatus status = ReceiptStatus.Succeeded)
        => P.ReceiptJsonFor(P.SelfReview, new StepReceipt
        {
            Status = status,
            ReviewApproved = approved,
            TestsPassed = testsPassed,
            ReviewIssues = issues is null ? null : Issues(issues),
            Coding = new CodingReceipt { Checks = AllDone(P.SelfReview) },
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

    private static string GreenOk() => P.ReceiptJsonFor(P.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha },
    })!;

    private static string RefactorOk() => P.ReceiptJsonFor(P.Refactor, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    })!;

    private static string VerifyOk() => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    })!;
}
