using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>desktop-coding</c>: a refusal never starts debugging, a measured failure does, and an unexplained change to passing red tests is asked about (#873).</summary>
[TestFixture]
public class DesktopCodingRefusalTests
{
    private static readonly string RedSha = new('a', 64);
    private static readonly string ChangedSha = new('b', 64);
    private static readonly string LaterSha = new('c', 64);

    // ── a client without the capability ─────────────────────────────────

    [TestCase(ReceiptStatus.Succeeded, "retries_exhausted")]
    [TestCase(ReceiptStatus.Failed, "retries_exhausted")]
    [TestCase(ReceiptStatus.NeedsRevision, "retries_exhausted")]
    [TestCase(ReceiptStatus.Blocked, "blocked")]
    public void Changed_red_tests_that_pass_are_asked_about_and_never_debugged(ReceiptStatus last, string reason)
    {
        foreach (var debug in new[] { false, true })
        {
            var s = Edited(AtGreen(debug: debug), last);
            s.Stage.Should().Be(P.Green, "nothing fails, so there is nothing to debug");
            s.PendingWait!.ReasonCode.Should().Be(reason);
            s.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
            s.PendingWait.Question.Should().Contain("The tests pass").And.Contain("were changed");
        }
    }

    [TestCase(ReceiptStatus.Succeeded)]
    [TestCase(ReceiptStatus.Blocked)]
    public void Continuing_sends_green_back_to_restore_the_red_tests(ReceiptStatus last)
    {
        var asked = Edited(AtGreen(), last);
        foreach (var answer in new[] { null, "Look at the parser." })
        foreach (var keep in new[] { false, true })
        {
            var s = P.ApplyHumanResponse(asked, false, "retry", answer, DesktopLoopSettle.ByPerson, keepCounters: keep);
            s.Stage.Should().Be(P.Green);
            s.PendingWait.Should().BeNull();
            s.RedTestsSha256.Should().Be(RedSha, "continuing approves nothing");
            s.ProposedRedTestsSha256.Should().BeNull();
            var brief = P.StepFor(s).Brief;
            brief.Should().Contain("Restore them");
            if (answer is not null) brief.Should().Contain(answer);
        }
        P.ApplyHumanResponse(asked, false, "abort", null).Stage.Should().Be(P.Escalate);
    }

    // ── a client that can answer red_tests_edited ───────────────────────

    [TestCase(ReceiptStatus.Succeeded)]
    [TestCase(ReceiptStatus.Failed)]
    [TestCase(ReceiptStatus.Blocked)]
    public void The_person_decides_about_exactly_the_change_in_the_last_result(ReceiptStatus last)
    {
        var asked = Edited(AtGreen(debug: true, canAnswer: true), last, LaterSha);
        asked.Stage.Should().Be(P.Green);
        var wait = asked.PendingWait!;
        wait.ReasonCode.Should().Be("red_tests_edited");
        wait.Options.Select(o => o.Id).Should().Equal("restore_red_tests", "approve_red_edit", "abort");
        wait.Question.Should().Contain("The tests pass").And.Contain("no reason was given").And.NotContain("refused again");

        // Only the person, whose question stays open.
        var again = P.ApplyHumanResponse(asked, false, "approve_red_edit", null, DesktopLoopSettle.ByOrchestrator);
        again.PendingWait.Should().BeEquivalentTo(wait with { PersonOnly = true, HandedOver = true });
        again.RedTestsSha256.Should().Be(RedSha);

        var approved = P.ApplyHumanResponse(again, false, "approve_red_edit", null);
        (approved.Stage, approved.RedTestsSha256, approved.RedTestsChanged)
            .Should().Be((last == ReceiptStatus.Succeeded ? P.Refactor : P.Green, LaterSha, true));
        // Held to that change: an earlier one is not approved.
        Green(approved with { Stage = P.Green }, ReceiptStatus.Succeeded, true, ChangedSha).Stage.Should().Be(P.Green);

        var restored = P.ApplyHumanResponse(asked, false, "restore_red_tests", null);
        (restored.Stage, restored.RedTestsSha256, restored.Attempts.Count).Should().Be((P.Green, RedSha, 0));
        P.StepFor(restored).Brief.Should().Contain("Restore them");
        P.ApplyHumanResponse(asked, false, "abort", null).ReasonCode.Should().Be("red_tests_edited");
    }

    [TestCase(ReceiptStatus.Blocked, "it is blocked")]
    [TestCase(ReceiptStatus.Failed, "it failed")]
    [TestCase(ReceiptStatus.NeedsRevision, "needs a revision")]
    [TestCase(null, "evidence is missing for: red_tests_pass, design_followed")]
    public void Approving_the_change_does_not_accept_a_result_that_did_not_count(ReceiptStatus? last, string missing)
    {
        var s = Green(Green(AtGreen(canAnswer: true), ReceiptStatus.Succeeded, true, ChangedSha), ReceiptStatus.Succeeded, true, ChangedSha);
        s = P.Advance(s, last switch
        {
            null => W.OutcomeSucceeded, ReceiptStatus.Blocked => W.OutcomeBlocked, ReceiptStatus.Failed => W.OutcomeFailed, _ => W.OutcomeNeedsRevision,
        }, P.ReceiptJsonFor(P.Green, new StepReceipt
        {
            Status = last ?? ReceiptStatus.Succeeded, TestsPassed = true, Notes = "No access to the fixture.", Coding = new CodingReceipt { RedTestsSha256 = LaterSha },
        }));
        s.PendingWait!.ReasonCode.Should().Be("red_tests_edited");

        s = P.ApplyHumanResponse(s, false, "approve_red_edit", null);
        (s.Stage, s.RedTestsSha256, s.PendingWait).Should().Be((P.Green, LaterSha, null));
        var brief = P.StepFor(s).Brief;
        brief.Should().Contain("approved the change to the red tests").And.Contain(missing);
        if (last is not null) brief.Should().Contain("No access to the fixture.");

        // Held to the approved change: it passes as it is, another one is refused.
        Green(s, ReceiptStatus.Succeeded, true, LaterSha).Stage.Should().Be(P.Refactor);
        Green(s, ReceiptStatus.Succeeded, true, RedSha).Stage.Should().Be(P.Green);
    }

    [Test]
    public void An_approved_result_that_counted_keeps_its_checks_and_documents()
    {
        var s = Green(Green(AtGreen(canAnswer: true), ReceiptStatus.Succeeded, true, ChangedSha), ReceiptStatus.Succeeded, true, ChangedSha);
        var receipt = BrainCellWire.Deserialize<StepReceipt>(Receipt(P.Green, ReceiptStatus.Succeeded, true, LaterSha))!;
        receipt.Documents.Add(new DocumentSummary { Kind = DocumentKind.Patch, Sha256 = new string('d', 64), ByteLen = 10 });
        s = P.ApplyHumanResponse(P.Advance(s, W.OutcomeSucceeded, P.ReceiptJsonFor(P.Green, receipt)), false, "approve_red_edit", null);
        s.Stage.Should().Be(P.Refactor);
        s.Checks.Select(c => c.Id).Should().Equal(P.RequiredChecks(P.Green));
        s.Documents.Should().ContainSingle().Which.Kind.Should().Be("patch");
    }

    [Test]
    public void A_green_that_counts_with_the_approved_change_starts_every_count_over()
    {
        var s = Edited(Fail(Fail(AtGreen(debug: true, canAnswer: true))) with { RefactorDone = true }, ReceiptStatus.Succeeded);
        s = P.ApplyHumanResponse(s, false, "approve_red_edit", null);
        s.Stage.Should().Be(P.Verify);
        s.Attempts.Should().BeEmpty();

        var lint = P.Advance(s, W.OutcomeNeedsRevision, Verify(tests: true, failedCheck: "lint"));
        (lint.Stage, lint.PendingWait).Should().Be((P.Green, null));
        P.Advance(s, W.OutcomeNeedsRevision, Verify(tests: false, failedCheck: null)).Stage.Should().Be(P.Green, "the failures before were fixed");
    }

    [Test]
    public void The_retry_of_the_older_question_is_no_choice_at_the_new_one()
    {
        var asked = Edited(AtGreen(canAnswer: true), ReceiptStatus.Succeeded);
        var s = P.ApplyHumanResponse(asked, false, "retry", "Go on.", DesktopLoopSettle.ByOrchestrator);
        s.PendingWait!.ReasonCode.Should().Be("red_tests_edited");
        s.ProposedRedTestsSha256.Should().Be(ChangedSha, "the question is still about the change");
    }

    [Test]
    public void A_blocked_step_asks_at_once_and_a_failed_one_when_it_is_out_of_attempts()
    {
        Green(AtGreen(canAnswer: true), ReceiptStatus.Blocked, true, ChangedSha).PendingWait!.ReasonCode.Should().Be("red_tests_edited");
        var failed = Green(AtGreen(canAnswer: true), ReceiptStatus.Failed, true, ChangedSha);
        failed.PendingWait.Should().BeNull();
        P.StepFor(failed).Brief.Should().Contain("Restore them");
        // A change with a reason goes to review, and a block with failing tests stays the general question.
        Green(AtGreen(canAnswer: true), ReceiptStatus.Succeeded, true, ChangedSha, "the test was wrong").Stage.Should().Be(P.RedReview);
        Green(AtGreen(canAnswer: true), ReceiptStatus.Blocked, false, ChangedSha).PendingWait!.ReasonCode.Should().Be("blocked");
    }

    [Test]
    public void State_from_before_this_change_loads_and_goes_on()
    {
        var json = JsonNode.Parse(P.Serialize(Green(AtGreen(), ReceiptStatus.Succeeded, true, ChangedSha)))!.AsObject();
        json.Remove("lastTestsPassed").Should().BeTrue();
        json.Remove("redTestsEditedSupported").Should().BeTrue();
        var s = P.Deserialize(json.ToJsonString());
        (s.LastTestsPassed, s.RedTestsEditedSupported).Should().Be((null, false));
        s = Green(Green(s, ReceiptStatus.Succeeded, true, ChangedSha), ReceiptStatus.Succeeded, true, ChangedSha);
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        P.Deserialize(P.Serialize(s)).LastTestsPassed.Should().BeTrue();

        // Its count held refusals and failures alike, so what it counted starts no debug run.
        var mixed = s with { PendingWait = null, ProposedRedTestsSha256 = null, Attempts = new Dictionary<string, int> { [P.Green] = 2 } };
        Fail(mixed).PendingWait.Should().BeNull();
        Fail(Fail(Fail(mixed))).PendingWait!.ReasonCode.Should().Be("needs_debug");
    }

    // ── refusals and measured failures have a count each ───────────────

    [TestCase(false)]
    [TestCase(true)]
    public void Only_refusals_never_debug(bool debug)
    {
        foreach (var reply in new Func<DesktopCodingState, DesktopCodingState>[]
                 {
                     s => Green(s, ReceiptStatus.Failed, passed: true, RedSha), // nothing fails
                     s => Green(s, ReceiptStatus.Failed, passed: null, RedSha), // no measurement
                     s => Green(s, ReceiptStatus.NeedsRevision, passed: null, RedSha),
                     s => Green(s, ReceiptStatus.NeedsRevision, passed: true, RedSha),
                     s => Green(s, ReceiptStatus.Succeeded, passed: null, RedSha),
                     s => Green(s, ReceiptStatus.Succeeded, passed: true, null), // no hash
                     s => P.Advance(s, W.OutcomeSucceeded, P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true })), // no evidence
                     s => P.Advance(s, W.OutcomeFailed, null),
                 })
        {
            var s = AtGreen(debug: debug);
            for (var i = 1; i < P.DefaultMaxGreenAttempts; i++)
            {
                s = reply(s);
                (s.Stage, s.PendingWait).Should().Be((P.Green, null));
            }
            s = reply(s);
            s.Stage.Should().Be(P.Green);
            s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
            s.PendingWait.Question.Should().Contain("was not accepted 3 times").And.NotContain("were changed");
            P.ApplyHumanResponse(s, false, "retry", "Commit it.").Attempts.Should().BeEmpty();
        }
    }

    /// <summary>The change was rejected, or the review did not succeed. A v2 run settles a rejection on the last attempt, as before.</summary>
    [TestCase(ReceiptStatus.Succeeded, true)]
    [TestCase(ReceiptStatus.NeedsRevision, true)]
    [TestCase(ReceiptStatus.Failed, true)]
    [TestCase(ReceiptStatus.Failed, false)]
    [TestCase(ReceiptStatus.Succeeded, false)]
    public void A_red_review_that_does_not_accept_never_debugs(ReceiptStatus status, bool child)
    {
        var s = AtGreen(child, debug: true) with { Attempts = new Dictionary<string, int> { [P.GreenFailures] = 2 } };
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
        {
            (s.Stage, s.PendingWait).Should().Be((P.Green, null));
            s = Green(s, ReceiptStatus.Succeeded, true, ChangedSha, "the test was wrong");
            s.Stage.Should().Be(P.RedReview);
            s = P.Advance(s, status switch
            {
                ReceiptStatus.Succeeded => W.OutcomeSucceeded,
                ReceiptStatus.Failed => W.OutcomeFailed,
                _ => W.OutcomeNeedsRevision,
            }, P.ReceiptJsonFor(P.RedReview, new StepReceipt { Status = status, ReviewApproved = status == ReceiptStatus.Failed ? null : false }));
            s.Attempts[P.GreenFailures].Should().Be(2);
        }
        if (status == ReceiptStatus.Succeeded) s.Stage.Should().Be(P.Settle);
        else if (child) (s.Stage, s.ReasonCode).Should().Be((P.Escalate, "retries_exhausted"));
        else s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Two_refusals_and_one_failing_run_go_back_to_green(bool failFirst)
    {
        var s = AtGreen(debug: true);
        if (failFirst) s = Fail(s);
        s = Green(Green(s, ReceiptStatus.Succeeded, true, ChangedSha), ReceiptStatus.Failed, null, RedSha);
        if (!failFirst) s = Fail(s);
        (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        P.StepFor(s).Brief.Should().Contain("## Revision 3");
    }

    /// <summary>Every order of refusals and failing runs comes to a question or to debugging within both limits together.</summary>
    [Test]
    public void Refusals_and_failures_in_any_order_come_to_an_end()
    {
        const int bound = 2 * P.DefaultMaxGreenAttempts - 1;
        foreach (var debug in new[] { false, true })
        for (var order = 0; order < 1 << bound; order++)
        {
            var s = AtGreen(debug: debug, canAnswer: true);
            int refusals = 0, failures = 0;
            for (var i = 0; i < bound && s.PendingWait is null && s.Stage == P.Green; i++)
            {
                if ((order >> i & 1) == 0) { refusals++; s = Green(s, ReceiptStatus.Succeeded, true, ChangedSha); }
                else { failures++; s = Fail(s); }
            }
            var why = $"order {order}: {refusals} refusals, {failures} failures";
            if (failures == P.DefaultMaxGreenAttempts)
                (debug ? s.Stage : s.PendingWait?.ReasonCode).Should().Be(debug ? P.Debug : "needs_debug", why);
            else
            {
                refusals.Should().Be(P.DefaultMaxGreenAttempts, why);
                s.PendingWait!.ReasonCode.Should().Be("red_tests_edited", why);
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void The_full_budget_of_failing_runs_debugs_with_refusals_in_between(bool debug)
    {
        var s = Fail(AtGreen(debug: debug), "case 1 fails");
        s = Fail(Green(s, ReceiptStatus.Succeeded, true, ChangedSha), "case 2 fails");
        s = Fail(Green(s, ReceiptStatus.Succeeded, true, null), debug ? "case 3 fails" : null);
        if (!debug)
        {
            s.PendingWait!.ReasonCode.Should().Be("needs_debug");
            s.PendingWait.Question.Should().Contain("failed 3 times against its tests");
            P.ApplyHumanResponse(s, false, "retry", "The cache key.").Attempts.Values.Should().OnlyContain(n => n == 0);
            return;
        }
        s.Stage.Should().Be(P.Debug);
        P.FanOutJsonFor(s).Should().Contain("case 3 fails").And.Contain("failed 3 times").And.NotContain("without a stated reason");
    }

    [Test]
    public void Debugging_is_never_told_about_a_refusal()
    {
        var s = Fail(Fail(AtGreen(debug: true)));
        s = Fail(Green(s, ReceiptStatus.Succeeded, true, ChangedSha));
        s.Stage.Should().Be(P.Debug);
        P.FanOutJsonFor(s).Should().Contain("The red tests do not pass").And.NotContain("without a stated reason");
    }

    [Test]
    public void Verify_counts_what_it_measured()
    {
        DesktopCodingState Twice(string? check, bool tests = true)
        {
            var s = AtGreen(debug: true) with { Stage = P.Verify, RefactorDone = true };
            for (var i = 0; i < 2; i++)
                s = P.Advance(s, W.OutcomeNeedsRevision, Verify(tests, check)) with { Stage = P.Verify };
            return s;
        }
        // Nothing says what failed: a refusal, so there is nothing to debug.
        P.Advance(Twice(null), W.OutcomeNeedsRevision, Verify(tests: true, failedCheck: null)).PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        // Only the linter: no bug to find either.
        P.Advance(Twice("lint"), W.OutcomeNeedsRevision, Verify(tests: true, failedCheck: "lint")).PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        // Failing tests, or a change that does not work when it is run: the cause is missing.
        P.Advance(Twice(null, tests: false), W.OutcomeNeedsRevision, Verify(tests: false, failedCheck: null)).Stage.Should().Be(P.Debug);
        P.Advance(Twice("run"), W.OutcomeNeedsRevision, Verify(tests: true, failedCheck: "run")).Stage.Should().Be(P.Debug);
        P.Advance(Twice("run"), W.OutcomeNeedsRevision, Verify(tests: true, failedCheck: "lint")).Stage.Should().Be(P.Green, "another one");
    }

    [TestCase(true, "v2")]
    [TestCase(false, "v1")]
    public void A_child_or_v1_run_ends_without_saying_that_the_tests_failed(bool child, string protocol)
    {
        var edited = Edited(AtGreen(child, protocol), ReceiptStatus.Succeeded);
        (edited.Stage, edited.ReasonCode).Should().Be((P.Escalate, "red_tests_edited"));
        edited.Message.Should().Contain("The tests pass");

        var refused = AtGreen(child, protocol);
        for (var i = 0; i < 3; i++) refused = Green(refused, ReceiptStatus.Failed, passed: true, RedSha);
        (refused.Stage, refused.ReasonCode).Should().Be((P.Escalate, "retries_exhausted"));
        refused.Message.Should().Contain("Its last test run passed");

        Fail(Fail(Fail(AtGreen(child, protocol)))).ReasonCode.Should().Be("needs_debug");
    }

    [Test]
    public void A_pass_before_an_unmeasured_result_is_not_mentioned()
    {
        var s = Green(Green(AtGreen(), ReceiptStatus.Succeeded, true, ChangedSha), ReceiptStatus.Succeeded, true, ChangedSha);
        s = Green(s, ReceiptStatus.Failed, null, ChangedSha);
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        s.PendingWait.Question.Should().NotContain("test run passed");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>Three replies with the tests passing and the red tests changed for no stated reason, the last one <paramref name="last"/>.</summary>
    private static DesktopCodingState Edited(DesktopCodingState s, ReceiptStatus last, string? sha = null)
    {
        s = Green(s, ReceiptStatus.Succeeded, passed: true, ChangedSha);
        s = Green(s, ReceiptStatus.Succeeded, passed: true, ChangedSha);
        (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        return Green(s, last, passed: true, sha ?? ChangedSha);
    }

    private static DesktopCodingState Green(DesktopCodingState s, ReceiptStatus status, bool? passed, string? sha, string? reason = null)
        => P.Advance(s, status switch
        {
            ReceiptStatus.Succeeded => W.OutcomeSucceeded,
            ReceiptStatus.Failed => W.OutcomeFailed,
            ReceiptStatus.Blocked => W.OutcomeBlocked,
            _ => W.OutcomeNeedsRevision,
        }, Receipt(P.Green, status, passed, sha, reason));

    private static DesktopCodingState Fail(DesktopCodingState s, string? notes = null)
        => P.Advance(s, W.OutcomeFailed, P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false, Notes = notes }));

    private static string Verify(bool tests, string? failedCheck)
        => P.ReceiptJsonFor(P.Verify, new StepReceipt
        {
            Status = ReceiptStatus.NeedsRevision, TestsPassed = tests,
            Coding = new CodingReceipt
            {
                Checks = P.RequiredChecks(P.Verify).Select(id => new CodingCheck
                {
                    Id = id, Status = id == failedCheck ? P.StatusFailed : P.StatusDone, Evidence = "ran it: see the output",
                }).ToList(),
            },
        })!;

    private static string Receipt(string stage, ReceiptStatus status, bool? passed, string? sha, string? reason = null)
        => P.ReceiptJsonFor(stage, new StepReceipt
        {
            Status = status, TestsPassed = passed,
            Coding = new CodingReceipt
            {
                Checks = P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = "ran the suite: ok" }).ToList(),
                RedTestsSha256 = sha, RedChangeReason = reason,
            },
        }) ?? throw new AssertionException("the receipt was refused");

    private static DesktopCodingState AtGreen(bool child = false, string protocol = "v2", bool debug = false, bool canAnswer = false)
        => P.Initial(BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = "Export orders." }), child, protocol, debug, redTestsEditedSupported: canAnswer)
            with { Stage = P.Green, RedTestsSha256 = RedSha, TestsWritten = 4, RedTestsFailed = 4 };
}
