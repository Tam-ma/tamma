using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The pure rules of <c>desktop-coding</c>: the checklist, red must fail, red tests stay, the caps.</summary>
[TestFixture]
public class DesktopCodingPolicyTests
{
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // ── task kind ───────────────────────────────────────────────────────

    [TestCase(new string[0], true)]
    [TestCase(new[] { "tamma:feature" }, true)]
    [TestCase(new[] { "tamma:backend-bug" }, true)]
    [TestCase(new[] { "tamma:docs" }, false)]
    [TestCase(new[] { "tamma:chore" }, false)]
    [TestCase(new[] { "docs" }, false)]
    [TestCase(new[] { "tamma:investigation" }, false)]
    [TestCase(new[] { "tamma:test" }, false)]
    [TestCase(new[] { "docs", "tamma:backend-bug" }, true)]
    public void Code_tasks_are_everything_but_docs_chore_and_other_non_code_kinds(string[] labels, bool code)
        => P.IsCodeTask(labels).Should().Be(code);

    [Test]
    public void A_bug_task_uses_implement_fix_at_green_and_a_feature_uses_implement_feature()
    {
        var bug = Walk(Start(labels: new[] { "tamma:ui-bug" }), (Design, Ok(Design)), (Red, RedOk()));
        bug.Stage.Should().Be(P.Green);
        P.StepFor(bug).Brief.Should().Contain("developer `implement-fix`");

        var feature = Walk(Start(), (Design, Ok(Design)), (Red, RedOk()));
        P.StepFor(feature).Brief.Should().Contain("developer `implement-feature`");
    }

    // ── the happy path and its briefs ───────────────────────────────────

    [Test]
    public void Happy_path_is_design_red_green_refactor_verify_self_review_complete()
    {
        var s = Start();
        s.Stage.Should().Be(P.Design);
        P.StepFor(s).Brief.Should().Contain("developer `plan-implementation`").And.Contain("error_handling").And.Contain("observability");

        s = Walk(s, (Design, Ok(Design)), (Red, RedOk()));
        s.Stage.Should().Be(P.Green);
        s.RedTestsSha256.Should().Be(RedSha);
        s.TestsWritten.Should().Be(4);

        s = Walk(s, (Green, GreenOk()), (Refactor, RefactorOk()), (Verify, VerifyOk()));
        s.Stage.Should().Be(P.SelfReview);
        P.StepFor(s).Brief.Should().Contain("developer `self-review`");

        s = P.Advance(s, W.OutcomeSucceeded, Ok(P.SelfReview, approved: true));
        s.Stage.Should().Be(P.Complete);

        var result = P.ResultOf(s);
        result.TestsWritten.Should().Be(4);
        result.RedTestsFailed.Should().Be(4);
        result.Checks.Should().Contain(c => c.StageId == P.Verify && c.Id == "logs" && c.Status == P.StatusDone);
        result.Checks.Select(c => c.StageId).Distinct().Should().BeEquivalentTo(P.Design, P.Red, P.Green, P.Refactor, P.Verify, P.SelfReview);
        result.Documents.Should().Contain(d => d.Kind == DocumentKind.TestReport);
        P.ChildOutcomeOf(s).Should().Be("completed");
    }

    [Test]
    public void Every_step_names_its_role_prompt_and_tells_the_agent_to_use_the_projects_own_tools()
    {
        var s = Start();
        foreach (var (stage, role, prompt) in new[]
                 {
                     (P.Design, BrainRole.Planner, "developer `plan-implementation`"),
                     (P.Red, BrainRole.Tester, "tester `write-tests`"),
                     (P.Green, BrainRole.Implementer, "developer `implement-feature`"),
                     (P.RedReview, BrainRole.Reviewer, "senior_developer `code-review`"),
                     (P.Refactor, BrainRole.Implementer, "developer `refactor`"),
                     (P.Verify, BrainRole.Tester, "tester `verify-change`"),
                     (P.SelfReview, BrainRole.Implementer, "developer `self-review`"),
                 })
        {
            var step = P.StepFor(s with { Stage = stage });
            step.Role.Should().Be(role);
            step.Brief.Should().Contain(prompt).And.Contain("project's own tools");
            step.AcceptanceChecks.Should().HaveCount(P.RequiredChecks(stage).Count);
        }
        P.StepFor(s with { Stage = P.Verify }).ExactCalls.Should().Contain(c => c is ExactCall.VerifyGate);
    }

    // ── evidence ────────────────────────────────────────────────────────

    [Test]
    public void A_receipt_without_evidence_is_sent_back_with_the_missing_items()
    {
        var receipt = Receipt(Design, checks: P.RequiredChecks(P.Design).Select(id => (id, P.StatusDone, id == "logging" ? "" : "read src/; ok")).ToArray());
        var s = P.Advance(Start(), W.OutcomeSucceeded, receipt);
        s.Stage.Should().Be(P.Design);
        s.IsRevision.Should().BeTrue();
        s.LastNotes.Should().Contain("logging");
    }

    [Test]
    public void Na_needs_a_reason_and_must_do_items_cannot_be_na()
    {
        var withNa = new CodingReceipt { Checks = P.RequiredChecks(P.Verify).Select(id => Check(id, id == "traces" ? P.StatusNotApplicable : P.StatusDone, "project has no tracer; checked deps")).ToList() };
        P.EvidenceGaps(P.Verify, withNa).Should().BeEmpty();

        var testsNa = new CodingReceipt { Checks = P.RequiredChecks(P.Verify).Select(id => Check(id, id == "tests" ? P.StatusNotApplicable : P.StatusDone, "ran the command; fine")).ToList() };
        P.EvidenceGaps(P.Verify, testsNa).Should().Equal("tests");

        var failed = new CodingReceipt { Checks = P.RequiredChecks(P.Verify).Select(id => Check(id, id == "logs" ? P.StatusFailed : P.StatusDone, "ran the command; fine")).ToList() };
        P.EvidenceGaps(P.Verify, failed).Should().Equal("logs");
    }

    // ── red must fail for the right reason ──────────────────────────────

    [Test]
    public void Red_tests_that_already_pass_are_flagged_and_rewritten()
    {
        var s = Walk(Start(), (Design, Ok(Design)));
        s = P.Advance(s, W.OutcomeSucceeded, RedOk(written: 4, failed: 3));
        s.Stage.Should().Be(P.Red);
        s.RedRewrites.Should().Be(1);
        s.LastNotes.Should().Contain("1 of the 4 new tests already pass");
        P.StepFor(s).Brief.Should().Contain("Revision");
    }

    [TestCase(P.FailTestError)]
    [TestCase(P.FailEnvironment)]
    [TestCase(null)]
    public void Red_tests_failing_for_the_wrong_reason_are_rewritten(string? reason)
    {
        var s = Walk(Start(), (Design, Ok(Design)));
        s = P.Advance(s, W.OutcomeSucceeded, RedOk(reason: reason));
        s.Stage.Should().Be(P.Red);
        s.LastNotes.Should().Contain("wrong reason");
    }

    [Test]
    public void Red_needs_a_real_run_the_generated_count_is_not_a_failure_count()
    {
        // No test report from the run: the counts are not trusted.
        P.JudgeRed(Parse(RedOk(report: false))).Should().Be(P.RedVerdict.NoRunEvidence);
        // More failures than tests written cannot come from a real run of those tests.
        P.JudgeRed(Parse(RedOk(written: 2, failed: 5))).Should().Be(P.RedVerdict.NoRunEvidence);
        P.JudgeRed(Parse(RedOk(written: 0, failed: 0))).Should().Be(P.RedVerdict.NoRunEvidence);
        P.JudgeRed(Parse(RedOk(reason: P.FailMissingCode))).Should().Be(P.RedVerdict.Accepted);
    }

    [Test]
    public void Red_keeps_trying_three_times_then_designs_again()
    {
        var s = Walk(Start(), (Design, Ok(Design)));
        for (var i = 0; i < 2; i++)
        {
            s = P.Advance(s, W.OutcomeSucceeded, RedOk(written: 2, failed: 0));
            s.Stage.Should().Be(P.Red);
        }
        s = P.Advance(s, W.OutcomeSucceeded, RedOk(written: 2, failed: 0));
        s.Stage.Should().Be(P.Design);
        s.Redesigned.Should().BeTrue();

        // A child or a v1 run cannot be asked: it keeps the old end and its parent carries on.
        var child = Walk(Start(isChild: true), (Design, Ok(Design)));
        for (var i = 0; i < 3; i++) child = P.Advance(child, W.OutcomeSucceeded, RedOk(written: 2, failed: 0));
        child.Stage.Should().Be(P.Escalate);
        child.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void The_red_receipt_drops_tests_passed_so_failing_red_tests_are_not_a_failed_step()
    {
        var json = P.ReceiptJsonFor(P.Red, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false });
        json.Should().NotContain("tests_passed");
        P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false })
            .Should().Contain("\"tests_passed\":false");
    }

    // ── green may not edit the red tests ────────────────────────────────

    [Test]
    public void Green_that_changed_the_red_tests_without_a_reason_is_rejected()
    {
        var s = Walk(Start(), (Design, Ok(Design)), (Red, RedOk()));
        s = P.Advance(s, W.OutcomeSucceeded, GreenOk(sha: OtherSha));
        s.Stage.Should().Be(P.Green);
        s.IsRevision.Should().BeTrue();
        s.LastNotes.Should().Contain("edited without a stated reason");
        s.RedTestsSha256.Should().Be(RedSha);
    }

    [Test]
    public void A_stated_red_test_change_goes_to_a_reviewer_who_can_accept_it()
    {
        var s = Walk(Start(), (Design, Ok(Design)), (Red, RedOk()));
        s = P.Advance(s, W.OutcomeSucceeded, GreenOk(sha: OtherSha, reason: "TC3 asserted the wrong status code"));
        s.Stage.Should().Be(P.RedReview);
        P.StepFor(s).Role.Should().Be(BrainRole.Reviewer);

        var accepted = P.Advance(s, W.OutcomeSucceeded, Ok(P.RedReview, approved: true));
        accepted.Stage.Should().Be(P.Refactor);
        accepted.RedTestsSha256.Should().Be(OtherSha);
        accepted.RedTestsChanged.Should().BeTrue();

        var rejected = P.Advance(s, W.OutcomeNeedsRevision, Ok(P.RedReview, approved: false));
        rejected.Stage.Should().Be(P.Green);
        rejected.RedTestsSha256.Should().Be(RedSha);
        rejected.LastNotes.Should().Contain("did not accept");
    }

    [Test]
    public void Refactor_must_keep_the_tests_green_and_the_red_tests_unchanged()
    {
        var s = Walk(Start(), (Design, Ok(Design)), (Red, RedOk()), (Green, GreenOk()));
        s.Stage.Should().Be(P.Refactor);
        P.Advance(s, W.OutcomeSucceeded, RefactorOk(sha: OtherSha)).Stage.Should().Be(P.Refactor);
        P.Advance(s, W.OutcomeSucceeded, RefactorOk()).Stage.Should().Be(P.Verify);
    }

    [Test]
    public void A_verify_failure_goes_back_to_green_and_then_straight_to_verify()
    {
        var s = Walk(Start(), (Design, Ok(Design)), (Red, RedOk()), (Green, GreenOk()), (Refactor, RefactorOk()));
        s = P.Advance(s, W.OutcomeNeedsRevision, Ok(P.Verify));
        s.Stage.Should().Be(P.Green);
        s.Attempts[P.Green].Should().Be(1);
        s = P.Advance(s, W.OutcomeSucceeded, GreenOk());
        s.Stage.Should().Be(P.Verify, "the refactor already ran");
    }

    // ── review fixes ────────────────────────────────────────────────────

    [Test]
    public void A_commit_that_needs_approval_asks_the_person_and_so_does_a_denied_one()
    {
        var s = AtGreen(Start());
        var asked = P.Advance(s, W.OutcomeNeedsApproval, GreenOk());
        asked.IsTerminal.Should().BeFalse();
        asked.PendingWait!.ReasonCode.Should().Be("action_needs_approval");
        P.ApplyHumanResponse(asked, false, "retry", null).Stage.Should().Be(P.Green);
        P.Advance(s, W.OutcomeDenied, GreenOk()).PendingWait!.ReasonCode.Should().Be("action_denied");

        // A child cannot ask: it hands back to its parent, which carries on.
        P.Advance(AtGreen(Start(isChild: true)), W.OutcomeNeedsApproval, GreenOk()).ReasonCode.Should().Be("action_needs_approval");

        var kept = P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.NeedsApproval })!;
        W.OutcomeForReceipt(kept).Should().Be(W.OutcomeNeedsApproval, "the filter keeps the action outcome");
    }

    [Test]
    public void Null_documents_are_refused_or_treated_as_none()
    {
        var withNull = JsonSerializer.Deserialize<StepReceipt>("""{"status":"succeeded","documents":[null]}""", BrainCellWire.Options)!;
        P.ReceiptJsonFor(P.Green, withNull).Should().BeNull();
        var none = JsonSerializer.Deserialize<StepReceipt>("""{"status":"succeeded","documents":null}""", BrainCellWire.Options)!;
        P.ReceiptJsonFor(P.Green, none).Should().NotBeNull();
    }

    [Test]
    public void An_empty_test_report_is_not_a_run()
    {
        var empty = P.ReceiptJsonFor(P.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 0 } },
            Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 1, TestsFailed = 1, FailReason = P.FailAssertion, RedTestsSha256 = RedSha },
        });
        P.JudgeRed(Parse(empty!)).Should().Be(P.RedVerdict.NoRunEvidence);
    }

    [Test]
    public void The_reviewer_of_a_red_test_change_sees_the_reason_and_both_hashes()
    {
        var s = AtGreen(Start());
        s = P.Advance(s, W.OutcomeSucceeded, GreenOk(sha: OtherSha, reason: "TC3 asserted the wrong currency"));
        s.Stage.Should().Be(P.RedReview);
        var brief = P.StepFor(s).Brief;
        brief.Should().Contain("TC3 asserted the wrong currency").And.Contain(RedSha).And.Contain(OtherSha);
    }

    [Test]
    public void A_revision_with_no_behaviour_change_may_add_no_tests()
    {
        var s = Walk(Start(labels: new[] { P.RevisionLabel }), (Design, Ok(Design)));
        P.StepFor(s).Brief.Should().Contain("This is a revision");
        s = P.Advance(s, W.OutcomeSucceeded, RedOk(written: 0));
        s.Stage.Should().Be(P.Green);
        s.RedTestsSha256.Should().Be(RedSha);

        // Without the revision label, zero tests is not a red run.
        var plain = Walk(Start(), (Design, Ok(Design)));
        P.Advance(plain, W.OutcomeSucceeded, RedOk(written: 0)).Stage.Should().Be(P.Red);
    }

    // Port of tamma-desktop #627: gridcalc-sort v0.1.54. The done check sent the work back for a
    // test of a string the code already showed. The repair's new tests passed from the start, as
    // they must, and red refused them as "already pass" until the run stopped.
    [Test]
    public void A_revisions_new_tests_may_already_pass()
    {
        var revision = Walk(Start(labels: new[] { P.RevisionLabel }), (Design, Ok(Design)));
        revision = P.Advance(revision, W.OutcomeSucceeded, RedOk(written: 6, failed: 0));
        revision.Stage.Should().Be(P.Green);
        revision.RedTestsSha256.Should().Be(RedSha);
        revision.TestsWritten.Should().Be(6);
        revision.RedTestsFailed.Should().Be(0);
        revision.RedRewrites.Should().Be(0);

        // A first run is still sent back.
        var first = Walk(Start(), (Design, Ok(Design)));
        first = P.Advance(first, W.OutcomeSucceeded, RedOk(written: 6, failed: 0));
        first.Stage.Should().Be(P.Red);
        first.RedRewrites.Should().Be(1);
    }

    // Review of tamma-desktop #627, finding 6: a revision that adds no tests moves on only when
    // red's run is otherwise accepted. A run with an old test that broke, or no run at all, is
    // sent back as on a first run.
    [TestCase(P.FailTestError)]
    [TestCase(P.FailEnvironment)]
    public void A_revision_without_tests_is_not_let_past_a_run_that_failed_for_the_wrong_reason(string reason)
    {
        var s = Walk(Start(labels: new[] { P.RevisionLabel }), (Design, Ok(Design)));
        P.Advance(s, W.OutcomeSucceeded, RedOk(written: 0, reason: reason)).Stage.Should().Be(P.Red);
    }

    // Review of the #627 port: as in Desktop's red_verdict, the reason is judged before the
    // counts, so a run that failed for the wrong reason is sent back as that, on any run.
    [TestCase(0, 0, P.FailTestError, true)]
    [TestCase(6, 0, P.FailTestError, true)]
    [TestCase(6, 0, P.FailEnvironment, false)]
    [TestCase(6, 6, P.FailTestError, false)]
    public void A_wrong_reason_is_judged_before_the_counts(int written, int failed, string reason, bool revision)
    {
        var s = Walk(Start(labels: revision ? new[] { P.RevisionLabel } : Array.Empty<string>()), (Design, Ok(Design)));
        var receipt = BrainCellWire.Deserialize<StepReceipt>(RedOk(written: written, failed: failed, reason: reason));
        P.JudgeRed(receipt).Should().Be(P.RedVerdict.WrongReason);
        s = P.Advance(s, W.OutcomeSucceeded, RedOk(written: written, failed: failed, reason: reason));
        s.Stage.Should().Be(P.Red);
        s.RedRewrites.Should().Be(1);
    }

    [Test]
    public void A_receipt_without_documents_is_no_run()
    {
        var receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = null!,
            Coding = new CodingReceipt { TestsWritten = 0, TestsFailed = 0, FailReason = P.FailAssertion, RedTestsSha256 = new string('a', 64) },
        };
        P.RevisionMovesOn(receipt).Should().BeNull();
        P.JudgeRed(receipt).Should().Be(P.RedVerdict.NoRunEvidence);
    }

    [Test]
    public void A_revision_without_tests_needs_a_run_and_a_hash_of_the_tests_it_keeps()
    {
        var s = Walk(Start(labels: new[] { P.RevisionLabel }), (Design, Ok(Design)));
        P.Advance(s, W.OutcomeSucceeded, RedOk(written: 0, report: false)).Stage.Should().Be(P.Red);
        var noHash = P.ReceiptJsonFor(P.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
            Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 0, TestsFailed = 0, FailReason = P.FailAssertion },
        })!;
        P.Advance(s, W.OutcomeSucceeded, noHash).Stage.Should().Be(P.Red);
    }

    [Test]
    public void The_third_green_failure_hands_off_even_when_mixed_with_verify_failures()
    {
        var s = Walk(Start(protocol: "v1"), (Design, Ok(Design)), (Red, RedOk()), (Green, GreenOk()), (Refactor, RefactorOk()));
        s = P.Advance(s, W.OutcomeNeedsRevision, Failing(P.Verify));   // 1: verify fails
        s = P.Advance(s, W.OutcomeNeedsRevision, Failing(P.Green));    // 2: green fails
        s.Stage.Should().Be(P.Green);
        s = P.Advance(s, W.OutcomeNeedsRevision, Failing(P.Green));    // 3
        s.ReasonCode.Should().Be("needs_debug");
    }

    [Test]
    public void An_automatic_retry_without_a_root_cause_asks_again()
    {
        var s = FailGreen(AtGreen(Start(protocol: "v2")), 3);
        var again = P.ApplyHumanResponse(s, false, "retry", "  ", DesktopLoopSettle.ByOrchestrator);
        again.PendingWait!.ReasonCode.Should().Be("needs_debug");
        again.PendingWait.WaitId.Should().NotBe(s.PendingWait!.WaitId);
        again.PendingWait.Question.Should().StartWith("A retry needs the root cause");
    }

    // ── debug hand-off ──────────────────────────────────────────────────

    [Test]
    public void Green_failing_n_times_in_a_v2_root_without_desktop_debug_pauses_for_a_root_cause_then_retries()
    {
        var s = AtGreen(Start(protocol: "v2"));
        s = FailGreen(s, 3);
        s.Stage.Should().Be(P.Green);
        s.PendingWait.Should().NotBeNull();
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        s = P.ApplyHumanResponse(s, timedOut: false, "retry", "The cache key ignores the tenant id");
        s.Stage.Should().Be(P.Green);
        s.DebugRounds.Should().Be(1);
        s.Attempts[P.Green].Should().Be(0);
        P.StepFor(s).Brief.Should().Contain("Root cause: The cache key ignores the tenant id");
    }

    [Test]
    public void Green_failing_in_a_child_or_v1_run_reports_needs_debug()
    {
        var child = FailGreen(AtGreen(Start(isChild: true, protocol: "v2")), 3);
        child.Stage.Should().Be(P.Escalate);
        child.ReasonCode.Should().Be("needs_debug");
        P.ChildOutcomeOf(child).Should().Be("escalated");

        var v1 = FailGreen(AtGreen(Start(protocol: "v1")), 3);
        v1.ReasonCode.Should().Be("needs_debug");
    }

    [Test]
    public void With_desktop_debug_registered_a_root_hands_off_to_a_debug_child_then_retries_green()
    {
        var s = FailGreen(AtGreen(Start(protocol: "v2", debugAvailable: true)), 3);
        s.Stage.Should().Be(P.Debug);
        P.StepJsonFor(s).Should().BeNull();
        var children = JsonSerializer.Deserialize<List<DesktopChildRequest>>(P.FanOutJsonFor(s)!, DesktopStepMailbox.Json)!;
        children.Should().ContainSingle().Which.WorkflowId.Should().Be(P.DebugWorkflowId);

        var retried = P.Advance(s, W.OutcomeSucceeded, null);
        retried.Stage.Should().Be(P.Green);
        retried.DebugRounds.Should().Be(1);
        retried.LastNotes.Should().Be(P.DebugNote);

        // A debug child that did not complete spends a debug round and debugging runs again.
        var again = P.Advance(s, W.OutcomeFailed, null);
        again.Stage.Should().Be(P.Debug);
        again.DebugRounds.Should().Be(1);
        P.Advance(s with { ProtocolVersion = "v1" }, W.OutcomeFailed, null).ReasonCode.Should().Be("debug_failed");
    }

    [Test]
    public void Debug_rounds_are_capped_then_the_run_designs_again_and_then_asks_the_person()
    {
        var s = AtGreen(Start(protocol: "v2"));
        for (var round = 0; round < P.MaxDebugRounds; round++)
        {
            s = FailGreen(s, 3);
            s.PendingWait!.ReasonCode.Should().Be("needs_debug");
            s = P.ApplyHumanResponse(s, false, "retry", "root cause");
        }
        s = FailGreen(s, 3);
        s.Stage.Should().Be(P.Design, "out of attempts goes back to design first");
        s.Redesigned.Should().BeTrue();
        s.IsRevision.Should().BeTrue();
        s.DebugRounds.Should().Be(0);
        P.StepFor(s).Brief.Should().Contain("The design has to change");

        s = P.Advance(s, W.OutcomeSucceeded, Ok(Design));
        s.Stage.Should().Be(P.Green, "the accepted red tests are kept");
        for (var round = 0; round < P.MaxDebugRounds; round++)
        {
            s = FailGreen(s, 3);
            s = P.ApplyHumanResponse(s, false, "retry", "root cause");
        }
        s = FailGreen(s, 3);
        s.IsTerminal.Should().BeFalse("only the person ends unfinished work");
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        var carried = P.ApplyHumanResponse(s, false, "retry", "use the streaming writer");
        carried.Stage.Should().Be(P.Green);
        carried.Redesigned.Should().BeFalse();
        carried.Attempts.Should().BeEmpty();
        carried.LastNotes.Should().Be("use the streaming writer");
        P.ApplyHumanResponse(s, false, "abort", null).Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void The_green_cap_is_policy_and_configurable()
    {
        var s = AtGreen(Start(protocol: "v1", maxGreen: 2));
        s = P.Advance(s, W.OutcomeFailed, Failing(P.Green));
        s.Stage.Should().Be(P.Green);
        s = P.Advance(s, W.OutcomeFailed, Failing(P.Green));
        s.ReasonCode.Should().Be("needs_debug", "the second failure spends a budget of 2");
    }

    [Test]
    public void A_blocked_step_asks_the_person_on_a_root_and_hands_back_from_a_child()
    {
        var asked = P.Advance(AtGreen(Start()), W.OutcomeBlocked, null);
        asked.IsTerminal.Should().BeFalse();
        asked.PendingWait!.ReasonCode.Should().Be("blocked");
        asked.PendingWait.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);
        var carried = P.ApplyHumanResponse(asked, false, "retry", "the fixture is in tests/data");
        carried.Stage.Should().Be(P.Green);
        P.StepFor(carried).Brief.Should().Contain("the fixture is in tests/data");
        P.ApplyHumanResponse(asked, false, "abort", null).ReasonCode.Should().Be("blocked");

        P.Advance(AtGreen(Start(isChild: true)), W.OutcomeBlocked, null).ReasonCode.Should().Be("blocked");
        P.Advance(AtGreen(Start(protocol: "v1")), W.OutcomeBlocked, null).ReasonCode.Should().Be("blocked");
    }

    [Test]
    public void The_step_cap_ends_only_a_v1_run()
    {
        var v1 = Start(protocol: "v1") with { Steps = P.MaxSteps };
        P.Advance(v1, W.OutcomeSucceeded, Ok(Design)).ReasonCode.Should().Be("step_budget_exhausted");

        var v2 = Start() with { Steps = P.MaxSteps * 10 };
        P.Advance(v2, W.OutcomeSucceeded, Ok(Design)).Stage.Should().Be(P.Red);
    }

    // ── receipt limits ──────────────────────────────────────────────────

    [Test]
    public void Receipts_outside_the_limits_are_refused()
    {
        StepReceipt R(CodingReceipt c) => new() { Status = ReceiptStatus.Succeeded, Coding = c };
        P.ReceiptJsonFor(P.Verify, R(new CodingReceipt { Checks = new() { Check("Bad Id", P.StatusDone, "x") } })).Should().BeNull();
        P.ReceiptJsonFor(P.Verify, R(new CodingReceipt { Checks = new() { Check("logs", "maybe", "x") } })).Should().BeNull();
        P.ReceiptJsonFor(P.Verify, R(new CodingReceipt { Checks = new() { Check("logs", P.StatusDone, new string('e', 1_001)) } })).Should().BeNull();
        P.ReceiptJsonFor(P.Red, R(new CodingReceipt { FailReason = "flaky" })).Should().BeNull();
        P.ReceiptJsonFor(P.Red, R(new CodingReceipt { RedTestsSha256 = "abc" })).Should().BeNull();
        P.ReceiptJsonFor(P.Red, R(new CodingReceipt { TestsWritten = -1 })).Should().BeNull();
        P.ReceiptJsonFor(P.Verify, R(new CodingReceipt { Checks = Enumerable.Range(0, 17).Select(i => Check("c" + (char)('a' + i), P.StatusDone, "ok ok ok")).ToList() })).Should().BeNull();
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private const string Design = P.Design;
    private const string Red = P.Red;
    private const string Green = P.Green;
    private const string Refactor = P.Refactor;
    private const string Verify = P.Verify;

    private static DesktopCodingState Start(
        bool isChild = false, string protocol = "v2", bool debugAvailable = false, int maxGreen = 3, params string[] labels)
        => P.Initial(
            BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = "Export orders.", Labels = labels.ToList() }),
            isChild, protocol, debugAvailable, maxGreen);

    private static DesktopCodingState Walk(DesktopCodingState s, params (string Stage, string Receipt)[] steps)
    {
        foreach (var (stage, receipt) in steps)
        {
            s.Stage.Should().Be(stage);
            s = P.Advance(s, W.OutcomeSucceeded, receipt);
        }
        return s;
    }

    private static DesktopCodingState AtGreen(DesktopCodingState s) => Walk(s, (Design, Ok(Design)), (Red, RedOk()));

    private static DesktopCodingState FailGreen(DesktopCodingState s, int times)
    {
        for (var i = 0; i < times; i++) s = P.Advance(s, W.OutcomeNeedsRevision, Failing(P.Green));
        return s;
    }

    /// <summary>The client's own run of the tests fails.</summary>
    private static string Failing(string stage) => P.ReceiptJsonFor(stage, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false })!;

    private static CodingCheck Check(string id, string status, string evidence) => new() { Id = id, Status = status, Evidence = evidence };

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => Check(id, P.StatusDone, $"ran the project's command for {id}; all good")).ToList();

    private static string Receipt(string stage, (string Id, string Status, string Evidence)[] checks)
        => P.ReceiptJsonFor(stage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Coding = new CodingReceipt { Checks = checks.Select(c => Check(c.Id, c.Status, c.Evidence)).ToList() },
        })!;

    private static string Ok(string stage, bool? approved = null) => P.ReceiptJsonFor(stage, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        ReviewApproved = approved,
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    })!;

    private static string RedOk(int written = 4, int? failed = null, string? reason = P.FailAssertion, bool report = true)
        => P.ReceiptJsonFor(P.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = report
                ? new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } }
                : new(),
            Coding = new CodingReceipt
            {
                Checks = AllDone(P.Red), TestsWritten = written, TestsFailed = failed ?? written,
                FailReason = reason, RedTestsSha256 = RedSha,
            },
        })!;

    private static string GreenOk(string sha = RedSha, string? reason = null) => P.ReceiptJsonFor(P.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = sha, RedChangeReason = reason },
    })!;

    private static string RefactorOk(string sha = RedSha) => P.ReceiptJsonFor(P.Refactor, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = sha },
    })!;

    private static string VerifyOk() => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    })!;

    private static StepReceipt Parse(string json) => BrainCellWire.Deserialize<StepReceipt>(json);
}
