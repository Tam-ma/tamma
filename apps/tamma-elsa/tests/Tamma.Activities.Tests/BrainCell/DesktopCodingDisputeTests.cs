using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using D = Tamma.ElsaServer.BrainCell.DesktopRefusals;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>desktop-coding</c>: a refusal can be disputed once, on what was measured, and each outcome goes where the flow sends it (#875).</summary>
[TestFixture]
public class DesktopCodingDisputeTests
{
    private static readonly string RedSha = new('a', 64);
    private static readonly string EditedSha = new('b', 64);
    private static readonly string ChangeSha = new('c', 64);
    private static readonly string Evidence = new('e', 64);
    private static readonly string Evidence2 = new('f', 64);
    private static readonly string PlanSha = new('d', 64);
    private const string Dispute1 = "dp-0000000000000001";
    private const string AllRoutes = """
        {"refusal_wrong":"continue","refusal_agreed":"same_stage","real_bug":"flow:desktop-debug","tests_change":"stage:red_review","design_change":"stage:design"}
        """;

    // ── what Desktop names itself (tamma-desktop #1146) ─────────────────

    [TestCase("existing_tests_edited", D.BlobEqual)]
    [TestCase("new_tests_pass_on_base", D.TestFailed)]
    public void The_clients_two_newest_refusals_can_be_disputed_and_lifted(string code, string fact)
    {
        var s = Send(AtGreen(), Result(status: ReceiptStatus.NeedsRevision, refusal: code));
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeTrue();
        s = DisputeWith(s, Check(D.Lifted, new[] { Fact(fact) }, D.RefusalWrong));
        (s.Stage, s.PendingWait).Should().Be((P.Refactor, null));
    }

    [TestCase("existing_tests_edited")]
    [TestCase("tracked_test_weakened")]
    [TestCase("guarded_diff_too_large")]
    public void Lifting_a_refusal_about_other_tests_does_not_hide_an_edit_of_the_red_tests(string code)
    {
        var s = Send(AtGreen(), Result(status: ReceiptStatus.NeedsRevision, refusal: code, sha: EditedSha, reason: "the tests were wrong"));
        P.StepFor(s).Refusal!.Code.Should().Be(code);
        s = DisputeWith(s, Lift());
        (s.Stage, s.RedTestsSha256, s.RedTestsChanged).Should().Be((P.Green, RedSha, false));
    }

    [TestCase(D.CheckUnavailable, D.StateAbsent, true)]
    [TestCase(D.CommandNotFound, D.StateAbsent, true)]
    [TestCase(D.CheckDenied, D.StateDenied, false)]
    [TestCase(D.CheckFailed, D.StateFailing, false)]
    public void Only_a_tool_that_is_absent_is_missing(string fact, string state, bool missing)
        => Offered(Check(D.Upheld, new[] { new RefusalFact { Code = fact, ToolState = state } }, All)).Contains(D.ToolMissing).Should().Be(missing);

    [Test]
    public void A_tool_state_that_does_not_fit_its_fact_is_refused()
    {
        bool Valid(string fact, string? state) => D.IsValidWire(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Verification = Check(D.Upheld, new[] { new RefusalFact { Code = fact, ToolState = state } }, D.Unsettled),
        });
        Valid(D.CheckUnavailable, null).Should().BeTrue();
        Valid(D.CheckUnavailable, D.StateDenied).Should().BeFalse();
        Valid(D.CheckDenied, D.StateAbsent).Should().BeFalse();
        Valid(D.TestFailed, D.StateFailing).Should().BeFalse();
    }

    // ── the refusal on the next step ────────────────────────────────────

    [Test]
    public void The_next_step_names_the_refusal()
    {
        var s = Edited(AtGreen());
        var refusal = P.StepFor(s).Refusal!;
        refusal.RefusalId.Should().MatchRegex("^rf-[0-9a-f]{16}$");
        (refusal.Code, refusal.Stage, refusal.SubjectSha256, refusal.MeasuredSeq, refusal.DisputeAllowed, refusal.DisputeId)
            .Should().Be(("red_tests_edited", P.Green, EditedSha, 10u, true, null));
        // The parent and a child share a run id, so it follows from the instance.
        P.StepFor(Edited(AtGreen(instance: "other"))).Refusal!.RefusalId.Should().NotBe(refusal.RefusalId);
        // An accepted result has none.
        P.StepFor(Good(s)).Refusal.Should().BeNull();
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void Without_the_capability_or_the_routes_nothing_changes(bool capability, bool routes)
    {
        var with = AtGreen(capability: capability, routes: routes ? AllRoutes : null);
        var without = AtGreen(capability: false, routes: null);
        foreach (var reply in new Func<DesktopCodingState, DesktopCodingState>[] { s => Edited(s), s => Failing(s), s => NoEvidence(s), s => Good(s) })
        {
            (with, without) = (reply(with), reply(without));
            P.StepJsonFor(with).Should().Be(P.StepJsonFor(without)).And.NotContain("refusal_id");
            with.PendingWait.Should().BeEquivalentTo(without.PendingWait);
            with.RefusalEvents.Should().BeEmpty();
        }
    }

    [Test]
    public void A_dispute_nobody_agreed_on_is_dropped_and_said()
    {
        var s = Edited(AtGreen(capability: false));
        var next = Send(s, Dispute("rf-0000000000000001", Lift()));
        next.Attempts[P.Green].Should().Be(2, "it is an ordinary reply");
        next.RefusalEvents.Should().ContainSingle().Which.Reason.Should().Be("unsupported");
    }

    [TestCase("evidence_missing")]
    [TestCase("tests_not_run")]
    [TestCase("red_hash_missing")]
    public void The_cell_names_its_own_refusals(string code)
    {
        var s = code switch
        {
            "evidence_missing" => NoEvidence(AtGreen()),
            "tests_not_run" => Send(AtGreen(), Result(passed: null)),
            _ => Send(AtGreen(), Result(sha: null)),
        };
        P.StepFor(s).Refusal!.Code.Should().Be(code);
    }

    [Test]
    public void The_clients_own_refusal_is_named_and_one_that_cannot_be_disputed_says_so()
    {
        var weakened = Send(AtGreen(), Result(status: ReceiptStatus.NeedsRevision, refusal: "tracked_test_weakened"));
        P.StepFor(weakened).Refusal!.Should().Match<StepRefusal>(r => r.Code == "tracked_test_weakened" && r.DisputeAllowed);
        var stopped = Send(AtGreen(), Result(status: ReceiptStatus.NeedsRevision, refusal: "turn_stopped"));
        P.StepFor(stopped).Refusal!.DisputeAllowed.Should().BeFalse();
        var next = Send(stopped, Dispute(P.StepFor(stopped).Refusal!.RefusalId, Lift()));
        Refused(next).Should().Be("not_disputable");
        next.Attempts[P.Green].Should().Be(2);
        // A step's own "not done", without a code, is not a refusal.
        P.StepFor(Send(AtGreen(), Result(status: ReceiptStatus.NeedsRevision))).Refusal.Should().BeNull();
    }

    [Test]
    public void A_measured_failure_is_never_a_refusal()
    {
        P.StepFor(Failing(AtGreen())).Refusal.Should().BeNull();
        P.StepFor(Failing(Edited(AtGreen()))).Refusal.Should().BeNull();
    }

    // ── refusal_wrong ───────────────────────────────────────────────────

    [Test]
    public void A_lifted_refusal_gives_its_attempt_back_and_the_result_counts()
    {
        var s = Failing(AtGreen());
        s = Edited(s) with { DebugRounds = 1 };
        s = DisputeWith(s, Lift());
        (s.Stage, s.PendingWait, s.RedTestsSha256, s.RedTestsChanged).Should().Be((P.Refactor, null, RedSha, false));
        s.Attempts.Should().BeEmpty("the result counts, so green passed and what failed before it is fixed");
        s.DebugRounds.Should().Be(1);
        s.Checks.Select(c => c.Id).Should().Equal(P.RequiredChecks(P.Green));
        s.RefusalEvents.Select(e => e.Kind).Should().Equal("disputed", "verified", "fault", "settled", "routed");
        s.RefusalEvents.Single(e => e.Kind == "settled").Should().Match<RefusalEvent>(e => e.Outcome == "refusal_wrong" && e.Reason == "tamma");
    }

    [Test]
    public void A_lifted_result_faces_every_other_check()
    {
        foreach (var (name, refused) in new (string, Func<DesktopCodingState, DesktopCodingState>)[]
                 {
                     ("it did not succeed", s => Send(s, Result(ReceiptStatus.Failed, sha: EditedSha))),
                     ("no evidence", s => Send(s, Result(sha: EditedSha, checks: false))),
                 })
        {
            var s = refused(AtGreen());
            P.StepFor(s).Refusal!.Code.Should().Be("red_tests_edited", name);
            s = DisputeWith(s, Lift());
            (s.Stage, s.PendingWait).Should().Be((P.Green, null), name);
            s.Attempts.GetValueOrDefault(P.Green).Should().Be(0, name);
            s.Checks.Should().BeEmpty(name);
        }
    }

    [TestCase(null)]
    [TestCase("9999999999999999999999999999999999999999999999999999999999999999")]
    public void Code_that_changed_since_the_refusal_is_not_accepted_with_it(string? now)
    {
        var s = DisputeWith(Edited(AtGreen()), Lift(), change: now);
        (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        s.Attempts.GetValueOrDefault(P.Green).Should().Be(0, "at no cost");
    }

    [Test]
    public void The_attempt_comes_back_once_for_the_same_thing()
    {
        var s = DisputeWith(Edited(AtGreen()), Lift(), change: null);
        s = Edited(s, seq: 30);
        s.Attempts[P.Green].Should().Be(1);
        s = DisputeWith(s, Lift(seq: 31, evidence: Evidence2), id: "dp-0000000000000002", evidence: Evidence2, change: null);
        s.RefusalEvents.Should().Contain(e => e.Kind == "fault");
        s.Attempts[P.Green].Should().Be(1, "given back once");
    }

    [TestCase(D.Upheld, D.BlobEqual)]
    [TestCase(D.Lifted, D.BlobDiffers)]
    [TestCase(D.Lifted, D.TestPassed)]
    [TestCase(D.Lifted, D.RefUnresolved)]
    public void Words_alone_never_lift_a_refusal(string verdict, string fact)
    {
        var s = DisputeWith(Edited(AtGreen()), Check(verdict, new[] { Fact(fact) }, D.RefusalWrong, D.RefusalAgreed, D.Unsettled));
        s.PendingWait!.ReasonCode.Should().Be("refusal_disputed");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("refusal_agreed", "unsettled", "abort");
        s.Attempts[P.Green].Should().Be(1);
        s.RefusalEvents.Should().NotContain(e => e.Kind == "fault");
    }

    [Test]
    public void A_hash_that_is_not_the_accepted_one_does_not_lift()
    {
        var odd = Lift() with { Facts = new() { Fact(D.BlobEqual) with { ExpectedSha256 = RedSha, ObservedSha256 = EditedSha } } };
        DisputeWith(Edited(AtGreen()), odd).PendingWait.Should().NotBeNull();
        var other = Lift() with { Measured = new RefusalMeasurement { TestsTotal = 4, TestsFailed = 0, FailedChecks = new(), RedTestsSha256 = EditedSha } };
        DisputeWith(Edited(AtGreen()), other).PendingWait.Should().NotBeNull();
    }

    [Test]
    public void Missing_evidence_cannot_be_disputed_away()
        => DisputeWith(NoEvidence(AtGreen()), Check(D.Lifted, new[] { Fact(D.TestPassed) }, D.RefusalWrong, D.RefusalAgreed, D.Unsettled))
            .PendingWait!.Options.Select(o => o.Id).Should().NotContain("refusal_wrong");

    [TestCase(4, P.Green)]
    [TestCase(3, null)]
    public void Red_tests_that_do_fail_are_accepted_when_all_of_them_do(int failing, string? stage)
    {
        var s = AtGreen() with { Stage = P.Red, RedTestsSha256 = null, TestsWritten = 0, RedTestsFailed = 0 };
        s = Send(s, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = PlanSha, ByteLen = 9 } },
            Coding = new CodingReceipt
            {
                Checks = Checks(P.Red), TestsWritten = 4, TestsFailed = 1, FailReason = P.FailAssertion, RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha, MeasuredSeq = 10,
            },
        });
        P.StepFor(s).Refusal!.Code.Should().Be("tests_already_pass");
        s = DisputeWith(s, Check(D.Lifted, new[] { Fact(D.TestFailed) with { Count = failing } }, D.RefusalWrong, D.RefusalAgreed, D.Unsettled));
        if (stage is null)
        {
            s.PendingWait!.ReasonCode.Should().Be("refusal_disputed");
            return;
        }
        (s.Stage, s.RedTestsSha256, s.RedTestsFailed, s.RedRewrites).Should().Be((stage, RedSha, 4, 0));
    }

    // ── one dispute ─────────────────────────────────────────────────────

    [Test]
    public void A_refusal_is_disputed_once_and_the_same_thing_again_only_on_something_new()
    {
        var s = Answer(DisputeWith(Edited(AtGreen()), Uphold()), "refusal_agreed");
        var id = P.StepFor(s).Refusal!;
        id.DisputeAllowed.Should().BeFalse();
        var again = Send(s, Dispute(id.RefusalId, Uphold(seq: 21, evidence: Evidence2), Evidence2));
        Refused(again).Should().Be("already_disputed");
        again.Attempts[P.Green].Should().Be(2);

        // Refused again for the same thing: the old measurement and the old evidence are not new.
        s = Edited(s, seq: 15);
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeFalse("nothing was measured since");
        Refused(DisputeWith(s, Uphold(seq: 15, evidence: Evidence2), evidence: Evidence2)).Should().Be("no_new_evidence");

        var newer = Edited(Answer(DisputeWith(Edited(AtGreen()), Uphold()), "refusal_agreed"), seq: 25);
        P.StepFor(newer).Refusal!.DisputeAllowed.Should().BeTrue();
        Refused(DisputeWith(newer, Uphold(seq: 26))).Should().Be("no_new_evidence", "the evidence is the same");
        DisputeWith(newer, Uphold(seq: 26, evidence: Evidence2), evidence: Evidence2).PendingWait!.ReasonCode.Should().Be("refusal_disputed");
    }

    [Test]
    public void A_dispute_spends_no_attempt_and_an_unknown_one_does()
    {
        var s = Edited(AtGreen());
        DisputeWith(s, Uphold()).Attempts[P.Green].Should().Be(1);
        var unknown = Send(s, Dispute("rf-ffffffffffffffff", Uphold()));
        Refused(unknown).Should().Be("unknown_refusal");
        unknown.Attempts[P.Green].Should().Be(2);
        Refused(Send(AtGreen(), Dispute("rf-ffffffffffffffff", Uphold()))).Should().Be("unknown_refusal");
    }

    // ── verify_refusal ──────────────────────────────────────────────────

    [TestCase(true)]
    [TestCase(false)]
    public void A_check_that_is_missing_or_old_is_asked_for_once(bool missing)
    {
        var s = DisputeWith(Edited(AtGreen()), missing ? null : Lift(seq: 10));
        s.Stage.Should().Be("verify_refusal");
        var step = P.StepFor(s);
        step.ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.VerifyRefusal(P.StepFor(Edited(AtGreen())).Refusal!.RefusalId, Dispute1, Evidence));
        step.Refusal.Should().BeNull();

        Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, Verification = For(s, Lift()) }).Stage.Should().Be(P.Refactor);
        foreach (var useless in new[] { null, For(s, Lift(seq: 10)), For(s, Lift()) with { DisputeId = "dp-00000000000000ff" }, For(s, Lift()) with { EvidenceSha256 = Evidence2 } })
        {
            var stands = Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, Verification = useless });
            (stands.Stage, stands.PendingWait, stands.IsRevision).Should().Be((P.Green, null, true), "nobody is asked while attempts are left");
            stands.Attempts[P.Green].Should().Be(1);
            P.StepFor(stands).Refusal!.DisputeAllowed.Should().BeFalse();
        }
        // The step itself failed, so what it says does not count.
        var failed = Send(s, new StepReceipt { Status = ReceiptStatus.Failed, Verification = For(s, Lift()) });
        (failed.Stage, failed.PendingWait, failed.Attempts[P.Green]).Should().Be((P.Green, null, 1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_refusal_that_stands_is_a_normal_retry_until_the_attempts_run_out(bool child)
    {
        var s = Send(DisputeWith(Edited(AtGreen(child: child)), null), new StepReceipt { Status = ReceiptStatus.Failed });
        // The same thing again: only with evidence not seen before.
        s = Edited(s, seq: 30);
        s.PendingWait.Should().BeNull();
        Refused(DisputeWith(s, Lift(seq: 31))).Should().Be("no_new_evidence");
        s = Edited(s, seq: 32);
        if (child) (s.Stage, s.ReasonCode).Should().Be((P.Escalate, "red_tests_edited"));
        else s.PendingWait!.ReasonCode.Should().Be("red_tests_edited");
    }

    [Test]
    public void An_inconclusive_check_leaves_the_refusal_standing_unless_it_found_something()
    {
        var s = DisputeWith(Edited(AtGreen()), Check(D.Inconclusive, new[] { Fact(D.RefUnresolved) }, All));
        (s.Stage, s.PendingWait, s.Attempts[P.Green]).Should().Be((P.Green, null, 1));
        Offered(Check(D.Inconclusive, new[] { Fact(D.CheckUnavailable) }, All)).Should().Contain(D.ToolMissing);
    }

    // ── a dispute the client makes itself, before any model turn (tamma-desktop #1146) ──

    [Test]
    public void A_dispute_with_a_lifted_check_in_the_same_receipt_needs_no_other_step()
    {
        var s = Edited(AtGreen());
        var receipt = Dispute(P.StepFor(s).Refusal!.RefusalId, Lift() with
        {
            Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 0, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha },
        }, change: ChangeSha);
        s = Send(s, receipt);
        (s.Stage, s.PendingWait, s.Attempts.GetValueOrDefault(P.Green)).Should().Be((P.Refactor, null, 0));
        s.RefusalEvents.Select(e => e.Kind).Should().Equal("disputed", "verified", "fault", "settled", "routed");
    }

    // ── a result that needs no dispute ──────────────────────────────────

    [TestCase(true)]
    [TestCase(false)]
    public void A_complete_good_result_with_a_dispute_is_accepted(bool verified)
    {
        var s = Edited(AtGreen());
        var receipt = Result(seq: 12);
        var dispute = Dispute(P.StepFor(s).Refusal!.RefusalId, verified ? Uphold() : null);
        s = Send(s, new StepReceipt { Status = receipt.Status, TestsPassed = receipt.TestsPassed, Coding = receipt.Coding, Dispute = dispute.Dispute, Verification = dispute.Verification });
        (s.Stage, s.PendingWait, s.Refusal).Should().Be((P.Refactor, null, null));
        Refused(s).Should().Be("not_needed");
        s.Checks.Select(c => c.Id).Should().Equal(P.RequiredChecks(P.Green));
    }

    [Test]
    public void Of_a_receipt_with_a_dispute_no_text_is_kept()
    {
        var receipt = Result(sha: EditedSha, evidence: "secret evidence of the run", reason: "secret reason");
        var json = P.ReceiptJsonFor(P.Green, new StepReceipt
        {
            Status = receipt.Status, TestsPassed = true, Coding = receipt.Coding, Notes = "secret notes", Dispute = Dispute("rf-0000000000000001", null).Dispute,
        });
        json.Should().NotContain("secret").And.Contain(Dispute1);
    }

    // ── only what this check measured, and only when it is the newest ───

    [TestCase("tests_not_run")]
    [TestCase("tests_not_passing")]
    [TestCase("no_evidence")]
    public void Whether_the_tests_pass_comes_only_from_this_check(string code)
    {
        // An older run passed.
        var s = Send(Edited(AtGreen(), seq: 5), code == "tests_not_run" ? Result(passed: null) : Result(ReceiptStatus.NeedsRevision, passed: null, refusal: code));
        P.StepFor(s).Refusal!.Code.Should().Be(code);
        RefusalMeasurement Ran(int failed, string? change = null, int total = 9)
            => new() { TestsTotal = total, TestsFailed = failed, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = change ?? ChangeSha };
        DesktopCodingState After(RefusalMeasurement? measured, params string[] facts)
            => DisputeWith(s, Check(D.Lifted, facts.Select(Fact), D.RefusalWrong) with { Measured = measured });

        After(Ran(0), D.TestPassed).Stage.Should().Be(P.Refactor);
        After(null, D.TestPassed).Stage.Should().Be(P.Green, "the check has no run of its own");
        After(Ran(0), D.TestPassed, D.TestFailed).Stage.Should().Be(P.Green);
        After(Ran(2), D.TestPassed).Stage.Should().Be(P.Green);
        After(Ran(0, total: 0), D.TestPassed).Stage.Should().Be(P.Green, "nothing ran");
        After(Ran(0, change: EditedSha), D.TestPassed).Stage.Should().Be(P.Green, "it ran on other code");
    }

    [TestCase("wrong_fail_reason")]
    [TestCase("test_error")]
    public void Why_the_red_tests_fail_is_not_contradicted_by_their_failing(string code)
        => D.LiftRule(code).Should().Be(D.LiftedBy.Never);

    [Test]
    public void Equal_files_need_both_hashes()
    {
        foreach (var (expected, observed) in new (string?, string?)[] { (null, null), (RedSha, null), (null, RedSha) })
        {
            var s = DisputeWith(Edited(AtGreen()), Lift() with { Facts = new() { new RefusalFact { Code = D.BlobEqual, ExpectedSha256 = expected, ObservedSha256 = observed } } });
            s.RefusalEvents.Should().NotContain(e => e.Kind == "fault");
        }
    }

    [Test]
    public void A_check_older_than_the_newest_run_is_not_used()
    {
        // The refusal has no number of its own; the run before it was number 30 and failed nothing.
        var s = Send(Failing(AtGreen(), seq: 30), Result(checks: false, passed: true, sha: EditedSha, seq: 40));
        var old = Uphold(seq: 35) with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha } };
        var asked = DisputeWith(s, old);
        (asked.Stage, asked.LastMeasured!.Seq).Should().Be((P.VerifyRefusal, 40u));

        var unnumbered = Send(Failing(AtGreen(), seq: 30), Result(passed: null));
        P.StepFor(unnumbered).Refusal!.MeasuredSeq.Should().BeNull();
        DisputeWith(unnumbered, old with { MeasuredSeq = 30 }).Stage.Should().Be(P.VerifyRefusal);
        DisputeWith(unnumbered, old with { MeasuredSeq = 29 }).LastMeasured!.Seq.Should().Be(30);

        // A receipt that reports the check's own run is not older than it.
        var same = Send(Edited(AtGreen()), new StepReceipt
        {
            Status = ReceiptStatus.NeedsRevision, TestsPassed = true, Coding = new CodingReceipt { ChangeSha256 = ChangeSha, MeasuredSeq = 20, TestsTotal = 9, TestsFailed = 0 },
            Dispute = Dispute(P.StepFor(Edited(AtGreen())).Refusal!.RefusalId, null).Dispute,
            Verification = Lift() with { RefusalId = P.StepFor(Edited(AtGreen())).Refusal!.RefusalId },
        });
        same.Stage.Should().Be(P.Refactor);
    }

    // ── the refund has a limit ──────────────────────────────────────────

    [TestCase(P.Green)]
    [TestCase(P.Refactor)]
    public void A_new_subject_every_round_does_not_go_on_for_ever(string stage)
    {
        var s = AtGreen() with { Stage = stage };
        uint seq = 100;
        var rounds = 0;
        for (; rounds < 200 && s.Stage == stage && s.PendingWait is null; rounds++)
        {
            seq += 2;
            s = Send(s, new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision, TestsPassed = true,
                Refusal = new RefusalReport { Code = "tracked_test_weakened", SubjectSha256 = D.HashOf(seq.ToString()), MeasuredSeq = seq },
                Coding = new CodingReceipt { RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha, MeasuredSeq = seq },
            });
            if (s.Refusal is not null) s = DisputeWith(s, Lift(seq: seq + 1), id: $"dp-{seq:x16}");
        }
        rounds.Should().BeLessThanOrEqualTo(2 * P.MaxRetriesFor(AtGreen(), stage) + 1);
    }

    [Test]
    public void After_the_limit_a_lift_still_corrects_the_result()
    {
        var spent = Enumerable.Range(0, 3).Select(i => new DisputedSubject($"{P.Verify}|x|{i}", Array.Empty<string>(), Refunded: true)).ToList();
        var s = DisputeWith(Edited(AtGreen()) with { Disputed = spent }, Lift());
        s.Stage.Should().Be(P.Refactor);
        s.Disputed.Last().Refunded.Should().BeFalse("verify and green share their attempts");
    }

    [Test]
    public void In_a_child_a_check_that_cannot_be_made_goes_back_to_the_step()
    {
        var s = Send(DisputeWith(Edited(AtGreen(child: true)), null), new StepReceipt { Status = ReceiptStatus.Failed });
        (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeFalse();
    }

    [Test]
    public void The_check_running_out_of_time_ends_like_any_step()
        => P.Advance(DisputeWith(Edited(AtGreen()), null), W.OutcomeExpired, null).ReasonCode.Should().Be("wait_expired");

    // ── which outcomes are allowed ──────────────────────────────────────

    [TestCase("requirement", "requirement_unclear", true)]
    [TestCase("requirement", "design_change", false)]
    [TestCase("design", "design_change", true)]
    [TestCase("design", "requirement_unclear", false)]
    public void A_document_only_counts_for_its_own_outcome(string kind, string outcome, bool allowed)
    {
        var facts = new[] { Fact(D.DocMatch) with { Kind = kind, ExpectedSha256 = PlanSha, ObservedSha256 = PlanSha }, Fact(D.TestFailed) };
        Offered(Check(D.Upheld, facts, All)).Contains(outcome).Should().Be(allowed);
        Offered(Check(D.Upheld, facts[..1], All)).Should().NotContain(outcome, "it also needs something measured");
        Offered(Check(D.Upheld, new[] { facts[0] with { Code = D.DocMismatch }, facts[1] }, All)).Should().NotContain(outcome);
    }

    [Test]
    public void A_design_claim_is_about_the_design_of_this_run()
    {
        var facts = new[] { Fact(D.DocMatch) with { Kind = "design", ExpectedSha256 = EditedSha, ObservedSha256 = EditedSha }, Fact(D.TestFailed) };
        Offered(Check(D.Upheld, facts, All)).Should().NotContain("design_change");
    }

    [Test]
    public void A_missing_tool_is_what_was_measured_and_not_what_was_denied()
    {
        Offered(Check(D.Upheld, new[] { Fact(D.CommandNotFound) }, All)).Should().Contain("tool_missing");
        Offered(Check(D.Upheld, new[] { Fact(D.CheckUnavailable) }, All)).Should().Contain("tool_missing");
        Offered(Uphold() with { AllowedOutcomes = All.ToList() }).Should().NotContain("tool_missing");
    }

    [Test]
    public void Only_outcomes_in_both_lists_count_and_a_difference_is_said()
    {
        var s = DisputeWith(Edited(AtGreen()), Check(D.Upheld, new[] { Fact(D.BlobDiffers) }, D.Unsettled, D.RealBug));
        s.PendingWait!.Options.Select(o => o.Id).Should().Equal("unsettled", "abort");
        s.PendingWait.Options.Should().OnlyContain(o => !o.Orchestrator, "the person decides");
        var verified = s.RefusalEvents.Single(e => e.Kind == "verified").Data;
        verified["onlyClient"].Should().BeEquivalentTo(new[] { "real_bug" });
        verified["onlyCell"].Should().BeEquivalentTo(new[] { "refusal_agreed" });
    }

    [Test]
    public void The_orchestrator_may_pick_what_the_flow_sends_somewhere()
    {
        var s = DisputeWith(Edited(AtGreen()), Check(D.Upheld, new[] { Fact(D.BlobDiffers), Fact(D.CommandNotFound) }, All), reason: PlanSha);
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal(
            ("refusal_agreed", true), ("tests_change", true), ("tool_missing", false), ("unsettled", false), ("abort", false));

        var unrouted = DisputeWith(Edited(AtGreen(routes: """{"refusal_agreed":"person"}""")), Lift());
        unrouted.PendingWait!.Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal(
            ("refusal_agreed", false), ("unsettled", false), ("refusal_wrong", false), ("abort", false));
        Answer(unrouted, "refusal_wrong").Stage.Should().Be(P.Refactor);
        Answer(unrouted, "refusal_wrong", by: DesktopLoopSettle.ByOrchestrator).PendingWait.Should().NotBeNull("only the person");
        Answer(unrouted, "real_bug").PendingWait.Should().NotBeNull("it was not offered");
    }

    // ── where each outcome goes ─────────────────────────────────────────

    [Test]
    public void Agreed_goes_back_to_the_stage_with_the_direction()
    {
        var s = Answer(DisputeWith(Edited(AtGreen()), Uphold()), "refusal_agreed", "Put the file back.", DesktopLoopSettle.ByOrchestrator);
        (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        s.Attempts[P.Green].Should().Be(1);
        P.StepFor(s).Brief.Should().Contain("Put the file back.");
        s.RefusalEvents.Select(e => (e.Kind, e.Outcome, e.Reason)).Should().Equal(
            ("settled", "refusal_agreed", "orchestrator"), ("routed", "refusal_agreed", "same_stage"));
        JsonSerializer.Serialize(s.RefusalEvents).Should().NotContain("Put the file");
    }

    [Test]
    public void Unsettled_by_the_person_goes_on_with_the_answer_and_abort_stops()
    {
        var asked = DisputeWith(Edited(AtGreen()), Uphold());
        var s = Answer(asked, "unsettled", "Look at the fixture.");
        (s.Stage, s.PendingWait, s.RedTestsSha256).Should().Be((P.Green, null, RedSha));
        P.StepFor(s).Brief.Should().Contain("Look at the fixture.");
        var stopped = Answer(asked, "abort");
        (stopped.Stage, stopped.ReasonCode).Should().Be((P.Escalate, "refusal_disputed"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_real_bug_is_the_latest_measured_failure_and_goes_to_debugging(bool child)
    {
        var bug = Uphold() with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha } };
        var s = Answer(DisputeWith(Edited(AtGreen(child: child)), bug), "real_bug");
        s.Attempts[P.Green].Should().Be(1);
        s.Attempts.Should().NotContainKey(P.GreenFailures);
        if (child)
        {
            (s.Stage, s.ReasonCode).Should().Be((P.Escalate, "needs_debug"));
            return;
        }
        // The client starts debugging on this wait by itself: the person is not asked a second time.
        (s.PendingWait!.ReasonCode, s.PendingWait.PersonOnly, s.PendingWait.HandedOver).Should().Be(("needs_debug", false, false));
        s.PendingWait.Question.Should().NotContain("failed 3 times");
        P.MeasuredFailureOf(s).Should().BeEquivalentTo(new MeasuredFailure
        {
            MeasuredSeq = 20, Stage = P.Green, TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha,
        });
        P.ApplyHumanResponse(s, false, "retry", "The cache key.").DebugRounds.Should().Be(1);
    }

    /// <summary>Only the person's own word starts debugging. From anybody else it stays the question it was, for the person.</summary>
    [TestCase(DesktopLoopSettle.ByOrchestrator, false)]
    [TestCase(DesktopLoopSettle.ByUnknown, false)]
    [TestCase(DesktopLoopSettle.ByOrchestrator, true)]
    [TestCase(DesktopLoopSettle.ByUnknown, true)]
    public void A_bug_somebody_else_sees_is_the_persons_question(string by, bool child)
    {
        var bug = Uphold() with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha } };
        var asked = DisputeWith(Edited(AtGreen(child: child)), bug);
        var s = Answer(asked, "real_bug", by: by);
        (s.IsTerminal, s.Stage).Should().Be((false, asked.Stage));
        (s.PendingWait!.WaitId, s.PendingWait.ReasonCode, s.PendingWait.PersonOnly, s.PendingWait.HandedOver).Should().Be((asked.PendingWait!.WaitId, "refusal_disputed", true, true));
        s.PendingWait.Options.Should().OnlyContain(o => !o.Orchestrator && o.ActionKey == null).And.Contain(o => o.Id == "real_bug");
        (s.CommitApproved, s.CommitSentBack, s.DebugRounds).Should().Be((false, asked.CommitSentBack, 0));
        Answer(s, "real_bug", by: by).PendingWait!.WaitId.Should().Be(asked.PendingWait.WaitId);

        var persons = Answer(P.Deserialize(P.Serialize(s)), "real_bug");
        if (child) (persons.Stage, persons.ReasonCode).Should().Be((P.Escalate, "needs_debug"));
        else (persons.PendingWait!.ReasonCode, persons.PendingWait.PersonOnly).Should().Be(("needs_debug", false));
        persons.CommitApproved.Should().BeFalse("it allows no commit");
    }

    /// <summary>A question saved with the earlier label comes once more with the present one before anything starts.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void A_choice_under_its_earlier_label_is_asked_again_with_the_present_one(bool child)
    {
        var bug = Uphold() with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha, ChangeSha256 = ChangeSha } };
        var asked = DisputeWith(Edited(AtGreen(child: child)), bug);
        var earlier = P.Deserialize(P.Serialize(asked with
        {
            PendingWait = asked.PendingWait! with { Options = asked.PendingWait.Options.Select(o => o.Id == "real_bug" ? o with { Label = "It is a bug: debug it" } : o).ToList() },
        }));

        var s = Answer(earlier, "real_bug", "It is the cache key.");

        (s.IsTerminal, s.Stage, s.DebugRounds, s.CommitApproved).Should().Be((false, asked.Stage, 0, false));
        (s.PendingWait!.ReasonCode, s.PendingWait.PersonOnly).Should().Be(("refusal_disputed", true));
        s.PendingWait.WaitId.Should().NotBe(asked.PendingWait!.WaitId);
        s.PendingWait.Options.Single(o => o.Id == "real_bug").Label.Should().Be("It is a bug: find the cause and repair it");
        s.Said.Should().ContainSingle(w => w.Text == "It is the cache key.");
        var second = Answer(s, "real_bug");
        if (child) second.ReasonCode.Should().Be("needs_debug");
        else second.PendingWait!.ReasonCode.Should().Be("needs_debug");
        // Every other choice means what it meant.
        Answer(earlier, "unsettled", "Look at the fixture.").PendingWait.Should().BeNull();
    }

    [Test]
    public void The_persons_words_about_changing_the_tests_are_whole_in_the_next_brief()
    {
        var match = Check(D.Upheld, new[] { Fact(D.DocMatch) with { Kind = "requirement", ExpectedSha256 = PlanSha, ObservedSha256 = PlanSha } }, All);
        var words = "Change them so. " + string.Concat(Enumerable.Repeat("word ", 770)) + "to the end.";
        P.StepFor(Answer(DisputeWith(Send(AtGreen(), Result(passed: null)), match), "tests_change", words)).Brief.Should().Contain(words);
    }

    [Test]
    public void A_failure_that_a_later_run_passed_or_with_other_red_tests_is_no_bug()
    {
        var s = Failing(AtGreen(), seq: 5);
        Offered(Uphold() with { AllowedOutcomes = All.ToList() }, Edited(s)).Should().NotContain("real_bug", "the tests passed since");
        var other = Uphold() with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = EditedSha } };
        Offered(other).Should().NotContain("real_bug");
        var lintOnly = Uphold() with { AllowedOutcomes = All.ToList(), Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 0, FailedChecks = new(), RedTestsSha256 = RedSha } };
        Offered(lintOnly).Should().NotContain("real_bug");
    }

    [Test]
    public void An_edit_with_a_stated_reason_goes_to_the_review_and_without_one_it_does_not()
    {
        var differs = Check(D.Upheld, new[] { Fact(D.BlobDiffers) }, All);
        Offered(differs).Should().NotContain("tests_change");
        var s = Answer(DisputeWith(Edited(AtGreen()), differs, reason: PlanSha), "tests_change", by: DesktopLoopSettle.ByOrchestrator);
        (s.Stage, s.ProposedRedTestsSha256, s.RedTestsSha256).Should().Be((P.RedReview, EditedSha, RedSha));
        var step = P.StepFor(s);
        step.Refusal!.DisputeId.Should().Be(Dispute1);
        step.Refusal.DisputeAllowed.Should().BeFalse();

        var accepted = Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true });
        (accepted.Stage, accepted.RedTestsSha256, accepted.RedTestsChanged).Should().Be((P.Refactor, EditedSha, true));
        var rejected = Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = false });
        (rejected.Stage, rejected.RedTestsSha256, rejected.Attempts[P.Green]).Should().Be((P.Green, RedSha, 2));
    }

    /// <summary>The person had the tests restored: a dispute about a later change brings it to them, not to a reviewer.</summary>
    [Test]
    public void After_a_restore_a_disputed_edit_is_the_persons_to_decide()
    {
        var differs = Check(D.Upheld, new[] { Fact(D.BlobDiffers) }, All);
        var s = Answer(DisputeWith(Edited(AtGreen() with { RedTestsKeptByPerson = true }), differs, reason: PlanSha), "tests_change", by: DesktopLoopSettle.ByOrchestrator);
        (s.Stage, s.RedTestsSha256, s.ProposedRedTestsSha256).Should().Be((P.Green, RedSha, EditedSha));
        s.PendingWait!.ReasonCode.Should().Be(P.RedTestsEdited);
        var approved = P.ApplyHumanResponse(P.Deserialize(P.Serialize(s)), false, P.ChoiceApproveRedEdit, null);
        approved.RedTestsSha256.Should().Be(EditedSha);
    }

    [Test]
    public void A_persons_stop_in_a_part_ends_the_whole_issue()
    {
        var asked = DisputeWith(Edited(AtGreen(child: true)), Uphold());
        asked.PendingWait!.Options.Single(o => o.Id == "abort").Label.Should().Be("Stop the whole issue");
        var stopped = Answer(asked, "abort");
        (stopped.Stage, stopped.ReasonCode).Should().Be((P.Halt, "cancelled"));
        var tool = Ended(InFlow("tool_missing", child: true), "stopped_by_person", person: true);
        (tool.Stage, tool.ReasonCode).Should().Be((P.Halt, "cancelled"));
        Ended(InFlow("tool_missing", child: true), "stopped_by_person", person: false).ReasonCode.Should().NotBe("cancelled", "the cell has no person's choice on record");
    }

    [Test]
    public void Accepting_the_edit_does_not_accept_a_result_that_did_not_count()
    {
        var s = Send(AtGreen(), Result(ReceiptStatus.Failed, sha: EditedSha));
        s = Answer(DisputeWith(s, Check(D.Upheld, new[] { Fact(D.BlobDiffers) }, All), reason: PlanSha), "tests_change");
        s = Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true });
        (s.Stage, s.RedTestsSha256).Should().Be((P.Green, EditedSha));
    }

    [Test]
    public void Tests_nobody_edited_yet_need_the_requirement_and_go_back_to_the_stage()
    {
        var match = Check(D.Upheld, new[] { Fact(D.DocMatch) with { Kind = "requirement", ExpectedSha256 = PlanSha, ObservedSha256 = PlanSha } }, All);
        var refused = Send(AtGreen(), Result(passed: null));
        Offered(Uphold() with { AllowedOutcomes = All.ToList() }, refused).Should().NotContain("tests_change");
        var s = Answer(DisputeWith(refused, match), "tests_change");
        (s.Stage, s.Attempts[P.Green], s.ProposedRedTestsSha256).Should().Be((P.Green, 1, null));
        P.StepFor(s).Brief.Should().Contain("coding.red_change_reason");
    }

    [Test]
    public void A_design_that_does_not_work_goes_back_to_design_and_keeps_the_red_tests()
    {
        var facts = new[] { Fact(D.DocMatch) with { Kind = "design", ExpectedSha256 = PlanSha, ObservedSha256 = PlanSha }, Fact(D.TestFailed) };
        var s = Answer(DisputeWith(Edited(AtGreen()), Check(D.Upheld, facts, All)), "design_change", "Use a queue.");
        (s.Stage, s.RedTestsSha256, s.Attempts[P.Green]).Should().Be((P.Design, RedSha, 1));
        P.StepFor(s).Brief.Should().Contain("Use a queue.");
        P.StepFor(s).Refusal.Should().BeNull();
    }

    // ── the person's decision about a changed test ──────────────────────

    [Test]
    public void A_dispute_never_answers_replaces_or_reopens_the_red_tests_question()
    {
        var s = Edited(Edited(Edited(AtGreen())));
        s.PendingWait!.ReasonCode.Should().Be("red_tests_edited", "the last refusal asks at once");
        s = P.ApplyHumanResponse(s, false, "restore_red_tests", null);
        P.StepFor(s).Refusal.Should().BeNull();
        s = Edited(s, seq: 40);
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeFalse("the person decided about exactly this change");
        Refused(DisputeWith(s, Lift(seq: 41, evidence: Evidence2), evidence: Evidence2)).Should().Be("not_disputable");
    }

    // ── the capability goes away ────────────────────────────────────────

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    public void Without_the_capability_an_open_dispute_ends_with_the_refusal_standing(bool child, bool atWait)
    {
        var s = DisputeWith(Edited(AtGreen(child: child)), atWait ? Uphold() : null) with { RefusalDisputeSupported = false };
        s = atWait ? P.ApplyHumanResponse(s, false, P.ChoiceUnsupported, null, "auto") : Send(s, new StepReceipt { Status = ReceiptStatus.Failed });
        s.Stage.Should().Be(P.Green);
        s.PendingWait.Should().BeNull("it is a normal retry");
        s.Attempts[P.Green].Should().Be(1);
        s.RefusalEvents.Should().Contain(e => e.Kind == "settled" && e.Outcome == "unsettled");
        P.StepFor(s).Refusal.Should().BeNull();
    }

    // ── the flows a refusal can start ───────────────────────────────────

    [TestCase("tool_missing", "tool-availability", D.CommandNotFound, "tool_missing", "missing_code=exit_127")]
    [TestCase("tool_missing", "tool-availability", D.CheckUnavailable, "tool_missing", "missing_code=unavailable_check")]
    [TestCase("requirement_unclear", "requirement-question", null, "tests_wrong", "question_code=requirement_unclear")]
    [TestCase("requirement_unclear", "requirement-question", null, "requirement_conflict", "question_code=requirement_conflict")]
    public void A_routed_outcome_starts_its_flow_with_closed_codes(string outcome, string flow, string? fact, string claim, string code)
    {
        foreach (var child in new[] { false, true })
        {
            var asked = AskedFor(outcome, AtGreen(child: child, routes: FlowRoutes, flows: true), fact, claim);
            asked.PendingWait!.Options.Single(o => o.Id == outcome).Orchestrator.Should().BeTrue();
            var s = Answer(asked, outcome, "SECRET", DesktopLoopSettle.ByOrchestrator);
            (s.Stage, s.PendingWait).Should().Be(("refusal_flow", null));
            var start = W.SubFlowOf(P.StepJsonFor(s))!;
            start.WorkflowId.Should().Be(flow);
            start.Inputs!.Select(i => $"{i.Key}={i.Value}").Should().BeEquivalentTo(
                outcome == "tool_missing" ? new[] { code, "needed_for=green", "from_run_id=run-1" } : new[] { code, "from_run_id=run-1" });
            JsonSerializer.Serialize(start).Should().NotContain("SECRET").And.NotContain("Export orders");
            P.FanOutJsonFor(s).Should().BeNull();
            s.Attempts[P.Green].Should().Be(1);
            s.RefusalEvents.Select(e => (e.Kind, e.Outcome, e.Reason)).Should().Equal(("settled", outcome, "orchestrator"), ("routed", outcome, "flow:" + flow));
        }
    }

    [TestCase("requirement_unclear", "answered")]
    [TestCase("tool_missing", "available")]
    [TestCase("tool_missing", "alternative")]
    [TestCase("tool_missing", "proceed_without")]
    public void An_answer_sends_the_work_back_to_the_same_stage(string outcome, string result)
    {
        var s = Ended(InFlow(outcome), result);
        (s.Stage, s.PendingWait, s.Attempts[P.Green]).Should().Be((P.Green, null, 1));
        var step = P.StepFor(s);
        step.Brief.Should().Contain(result);
        step.Refusal!.DisputeAllowed.Should().BeFalse();
        s.RefusalEvents.Should().ContainSingle(e => e.Kind == "routed" && e.Reason == "same_stage").Which.Data["result"].Should().Be(result);
    }

    [TestCase("requirement_unclear", "declined")]
    [TestCase("requirement_unclear", "timed_out")]
    [TestCase("requirement_unclear", "available")]
    [TestCase("tool_missing", "answered")]
    [TestCase("tool_missing", "completed")]
    [TestCase("tool_missing", "escalated")]
    [TestCase("tool_missing", "halted")]
    [TestCase("tool_missing", "stopped_by_person")]
    [TestCase("tool_missing", null)]
    public void Without_an_answer_the_refusal_stands_as_a_normal_retry(string outcome, string? result)
    {
        foreach (var child in new[] { false, true })
        {
            var s = Ended(InFlow(outcome, child), result);
            (s.Stage, s.PendingWait, s.Attempts[P.Green]).Should().Be((P.Green, null, 1));
            P.StepFor(s).Refusal!.DisputeAllowed.Should().BeFalse();
            // And the attempts it has left are used like any.
            s = Edited(Edited(s, 60), 61);
            (s.PendingWait is not null || s.IsTerminal).Should().BeTrue();
        }
    }

    [Test]
    public void A_tool_that_is_not_available_goes_to_the_person()
    {
        foreach (var child in new[] { false, true })
        {
            var s = P.Deserialize(P.Serialize(Ended(InFlow("tool_missing", child), "not_available")));
            s.PendingWait!.ReasonCode.Should().Be(P.RefusalDisputed);
            s.PendingWait.Options.Should().OnlyContain(o => !o.Orchestrator);
            Answer(s, "refusal_agreed", by: DesktopLoopSettle.ByOrchestrator).PendingWait!.Options.Should().OnlyContain(o => !o.Orchestrator);
            // The same outcome again is the person's own answer. It does not start the flow a second time.
            var again = Answer(s, "tool_missing", "Use the other runner.");
            (again.Stage, again.PendingWait).Should().Be((P.Green, null));
            P.StepFor(again).Brief.Should().Contain("Use the other runner.");
        }
    }

    [Test]
    public void The_persons_stop_in_the_flow_ends_the_run()
    {
        var s = Ended(InFlow("tool_missing"), "stopped_by_person", person: true);
        (s.Stage, s.ReasonCode).Should().Be((P.Escalate, "refusal_disputed"));
    }

    /// <summary>The receipt that brings the result does not count: a good result is not used, and only what the person decided or has to decide still is.</summary>
    [TestCase("requirement_unclear", "answered", false, false)]
    [TestCase("requirement_unclear", "answered", true, true)]
    [TestCase("requirement_unclear", "declined", true, false)]
    [TestCase("tool_missing", "available", false, false)]
    [TestCase("tool_missing", "alternative", false, false)]
    [TestCase("tool_missing", "alternative", true, true)]
    [TestCase("tool_missing", "proceed_without", false, false)]
    [TestCase("tool_missing", "install_requested", true, true)]
    [TestCase("tool_missing", "not_available", false, true)]
    public void A_receipt_that_does_not_count_takes_away_only_a_good_result(string outcome, string result, bool answered, bool asked)
    {
        foreach (var child in new[] { false, true })
        {
            var s = NotJoined(InFlow(outcome, child, install: true), result, person: answered && result == "install_requested", answered: answered);
            // The record names what a question came from, and a good result as not taken.
            s.RefusalEvents.Last(e => e.Kind == "routed").Data["result"].Should().Be(result == "not_available" ? result : "escalated");
            s = P.Deserialize(P.Serialize(s));
            (s.Stage, s.PendingWait is not null, s.Attempts[P.Green], s.VouchedTools.Count).Should().Be((P.Green, asked, 1, 0));
            if (asked) s.PendingWait!.Options.Should().OnlyContain(o => !o.Orchestrator);
            else P.StepFor(s).Brief.Should().NotContain(result);
            // The answer goes to the stage, not to a second flow.
            if (asked) s = Answer(s, outcome, "Use the other runner.");
            (s.Stage, s.PendingWait).Should().Be((P.Green, null));
        }
    }

    private static readonly string?[] Endings =
        { "available", "alternative", "proceed_without", "install_requested", "answered", "declined", "not_available", "stopped_by_person", null };

    /// <summary>
    /// Every way one of the two flows can end x how the child itself ended x what the person did in it x whether the receipt counts x whether the
    /// client still supports the flows. What has to come of it is written down here by hand. A halted child has no named outcome.
    /// What the person stops ends a coding run below an issue as <c>cancelled</c>, which stops the issue, and one of its own as escalated.
    /// </summary>
    [Test]
    public void Whatever_the_flow_brings_a_stop_and_a_question_hold_and_only_a_counting_receipt_brings_a_good_result(
        [Values("tool_missing", "requirement_unclear")] string outcome, [ValueSource(nameof(Endings))] string? named, [Values("completed", "escalated", "halted")] string how)
    {
        if (how == "halted" && named is not null) Assert.Ignore("a halted child has no named outcome");
        var tool = outcome == "tool_missing";
        var wrong = new List<string>();
        foreach (var (answered, ended) in new[] { (false, false), (true, false), (true, true) })
        foreach (var counts in new[] { true, false })
        foreach (var support in new[] { "all", "no flows", "no disputes" })
        foreach (var level in new[] { false, true })
        {
            var child = new DesktopChildResult("child", how, FlowOutcome: named, EndedByPerson: ended, AnsweredByPerson: answered);
            var receipt = CatalogFlowPolicy.ChildReceiptJson(new StepReceipt { Status = counts ? ReceiptStatus.Succeeded : ReceiptStatus.Failed }, child);
            var s = (tool ? InToolFlow(Cargo, level) : InFlow(outcome, level, install: true)) with
                { RefusalFlowsSupported = support == "all", RefusalDisputeSupported = support != "no disputes" };
            s = P.Advance(P.Deserialize(P.Serialize(s)), W.OutcomeForFanIn(receipt, new[] { child }, new[] { "child" }), receipt,
                JsonSerializer.Serialize(new[] { child }, DesktopStepMailbox.Json));

            var stops = tool && named == "stopped_by_person" && ended;
            var good = tool ? named is "available" or "alternative" or "proceed_without" || (named == "install_requested" && ended) : named == "answered";
            var used = good && how == "completed" && counts && support == "all";
            var asks = support == "all" && ((tool && named == "not_available") || (good && !used && answered));
            var vouched = used && !answered && named is ("available" or "alternative");
            var right = stops ? (s.Stage, s.ReasonCode) == (level ? (P.Halt, "cancelled") : (P.Escalate, P.RefusalDisputed))
                : !s.IsTerminal && s.Stage == P.Green && s.PendingWait is not null == asks
                  && (!asks || s.PendingWait!.Options.All(o => !o.Orchestrator))
                  && s.VouchedTools.Count == (vouched ? 1 : 0)
                  && (asks || named is null || P.StepFor(s).Brief!.Contains($"({named})") == used);
            if (!right) wrong.Add($"answered {answered}, ended {ended}, counts {counts}, {support}, child run {level}: {s.Stage}, asks {s.PendingWait is not null}, vouched {s.VouchedTools.Count}");
        }
        wrong.Should().BeEmpty();
    }

    /// <summary>Nothing was vouched for, so the tool is looked into when it is missing somewhere else.</summary>
    [TestCase("available")]
    [TestCase("alternative")]
    public void A_receipt_that_does_not_count_vouches_for_no_tool(string result)
    {
        var s = MissingAt(P.Refactor, NotJoined(InToolFlow(Cargo), result), Cargo);
        s.RefusalEvents.Should().NotContain(e => e.Kind == "flow_skipped");
        Answer(s, "tool_missing", by: DesktopLoopSettle.ByOrchestrator).Stage.Should().Be("refusal_flow");
    }

    [Test]
    public void The_persons_install_choice_sends_the_work_back_to_the_same_stage()
    {
        foreach (var child in new[] { false, true })
        {
            var s = Ended(InFlow("tool_missing", child, install: true), "install_requested", person: true);
            (s.Stage, s.PendingWait, s.IsTerminal, s.Attempts[P.Green]).Should().Be((P.Green, null, false, 1));
            var step = P.StepFor(s);
            step.Brief.Should().Contain("install_requested").And.Contain("action levels");
            step.Refusal!.DisputeAllowed.Should().BeFalse();
            s.RefusalEvents.Should().ContainSingle(e => e.Kind == "routed" && e.Reason == "same_stage").Which.Data["result"].Should().Be("install_requested");
        }
    }

    /// <summary>Not the person's own choice, a flow version below engine 23, or the other flow: no reason to install anything.</summary>
    [TestCase("tool_missing", true, false)]
    [TestCase("tool_missing", false, true)]
    [TestCase("requirement_unclear", true, true)]
    public void Any_other_install_request_leaves_the_refusal_standing(string outcome, bool install, bool person)
    {
        var s = Ended(InFlow(outcome, install: install), "install_requested", person);
        (s.Stage, s.PendingWait, s.Attempts[P.Green]).Should().Be((P.Green, null, 1));
        P.StepFor(s).Brief.Should().NotContain("install_requested");
    }

    [TestCase("available")]
    [TestCase("alternative")]
    public void A_tool_the_agent_vouched_for_goes_to_the_person_when_it_is_missing_again(string result)
    {
        foreach (var child in new[] { false, true })
        {
            var s = MissingAt(P.Refactor, Ended(InToolFlow(Cargo, child), result), Cargo);
            s.PendingWait!.ReasonCode.Should().Be(P.RefusalDisputed);
            s.PendingWait.Options.Should().OnlyContain(o => !o.Orchestrator).And.Contain(o => o.Id == "tool_missing");
            var skipped = s.RefusalEvents.Should().ContainSingle(e => e.Kind == "flow_skipped").Subject;
            (skipped.Stage, skipped.Outcome, skipped.Reason).Should().Be((P.Refactor, "tool_missing", "tool_vouched_for"));
            skipped.Data.Should().Contain("toolSha256", Cargo).And.Contain("flow", "tool-availability").And.Contain("earlierInstanceId", "child").And.ContainKey("code");
            // And the person's answer does not start it either.
            var answered = Answer(P.Deserialize(P.Serialize(s)), "tool_missing", "Use make.");
            (answered.Stage, answered.PendingWait).Should().Be((P.Refactor, null));
        }
    }

    [TestCase("available", Cargo, true, Make)]
    [TestCase("available", null, true, Cargo)]
    [TestCase("available", Cargo, true, null)]
    [TestCase("available", Cargo, false, Cargo)]
    [TestCase("proceed_without", Cargo, true, Cargo)]
    [TestCase(null, Cargo, true, Cargo)]
    public void Any_other_missing_tool_starts_its_flow(string? result, string? first, bool rules, string? second)
    {
        var s = MissingAt(P.Refactor, Ended(InToolFlow(first, rules: rules), result), second);
        s.RefusalEvents.Should().NotContain(e => e.Kind == "flow_skipped");
        s.PendingWait!.Options.Single(o => o.Id == "tool_missing").Orchestrator.Should().BeTrue();
        Answer(s, "tool_missing", by: DesktopLoopSettle.ByOrchestrator).Stage.Should().Be("refusal_flow");
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void A_tool_a_person_answered_about_is_not_the_agents_word(bool ended, bool answered)
    {
        var s = MissingAt(P.Refactor, Ended(InToolFlow(Cargo), "available", person: ended, answered: answered), Cargo);
        s.PendingWait!.Options.Single(o => o.Id == "tool_missing").Orchestrator.Should().BeTrue();
    }

    /// <summary>The field is optional, so a bad one is as good as none: the receipt counts, nothing is remembered, and an event says so without the value.</summary>
    [TestCase("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", D.CommandNotFound)]
    [TestCase("9f8e7d6c5b", D.CommandNotFound)]
    [TestCase("", D.CheckUnavailable)]
    [TestCase(Cargo, D.CheckDenied)]
    [TestCase(Cargo, D.TestFailed)]
    public void A_malformed_tool_hash_is_as_good_as_none(string sha, string code)
    {
        var facts = new List<RefusalFact> { Fact(D.CommandNotFound), new() { Code = code, ToolSha256 = sha } };
        DesktopCodingState Asked(bool rules) => DisputeWith(Edited(AtGreen(routes: FlowRoutes, flows: true, install: rules)), Missing(D.CommandNotFound) with { Facts = facts }, claim: "tool_missing");
        var s = Asked(rules: true);
        var warned = s.RefusalEvents.Should().ContainSingle(e => e.Kind == "tool_sha256_invalid").Subject;
        (warned.Stage, warned.Reason, warned.Data["factCode"]).Should().Be((P.Green, code, code));
        if (sha.Length > 0) (JsonSerializer.Serialize(s.RefusalEvents) + P.Serialize(s)).Should().NotContain(sha);
        s = Answer(s, "tool_missing", by: DesktopLoopSettle.ByOrchestrator);
        s.Stage.Should().Be("refusal_flow");
        s = MissingAt(P.Refactor, Ended(s, "available"), Cargo);
        s.RefusalEvents.Should().NotContain(e => e.Kind == "flow_skipped" || e.Kind == "tool_sha256_invalid");
        s.PendingWait!.Options.Single(o => o.Id == "tool_missing").Orchestrator.Should().BeTrue();
        // Below engine 23 the field means nothing.
        Asked(rules: false).RefusalEvents.Should().NotContain(e => e.Kind == "tool_sha256_invalid");
    }

    [Test]
    public void A_malformed_hash_after_a_vouched_tool_skips_nothing()
    {
        var s = MissingAt(P.Refactor, Ended(InToolFlow(Cargo), "available"), Cargo.Replace('1', 'A'));
        s.RefusalEvents.Select(e => e.Kind).Should().Contain("tool_sha256_invalid").And.NotContain("flow_skipped");
        Answer(s, "tool_missing", by: DesktopLoopSettle.ByOrchestrator).Stage.Should().Be("refusal_flow");
    }

    /// <summary>Which of two tools the flow was about is not known, so neither is vouched for.</summary>
    [Test]
    public void Two_missing_tools_in_one_check_vouch_for_none()
    {
        var two = Missing(D.CommandNotFound) with { Facts = new() { Tool(Cargo), Tool(Make) } };
        var s = Answer(DisputeWith(Edited(AtGreen(routes: FlowRoutes, flows: true, install: true)), two, claim: "tool_missing"), "tool_missing", by: DesktopLoopSettle.ByOrchestrator);
        MissingAt(P.Refactor, Ended(s, "available"), Cargo).RefusalEvents.Should().NotContain(e => e.Kind == "flow_skipped");
    }

    [Test]
    public void Without_the_capability_or_the_route_the_outcome_is_the_persons()
    {
        foreach (var s in new[]
        {
            AskedFor("tool_missing", AtGreen(routes: FlowRoutes)),
            AskedFor("tool_missing", AtGreen(flows: true)),
            AskedFor("tool_missing", AtGreen(routes: FlowRoutes, flows: true)) with { RefusalFlowsSupported = false },
        })
        {
            Answer(s, "tool_missing", "Use make.").Stage.Should().Be(P.Green);
            P.StepFor(Answer(s, "tool_missing", "Use make.")).Brief.Should().Contain("Use make.");
        }
        AskedFor("tool_missing", AtGreen(routes: FlowRoutes)).PendingWait!.Options.Single(o => o.Id == "tool_missing").Orchestrator.Should().BeFalse();
    }

    [Test]
    public void The_same_refusal_starts_the_flow_once()
    {
        var s = Edited(Ended(InFlow("tool_missing"), "available"), 60);
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeTrue("there is a newer run");
        s = DisputeWith(s, Missing(D.CommandNotFound) with { MeasuredSeq = 61, EvidenceSha256 = Evidence2 }, id: "dp-0000000000000002", evidence: Evidence2, claim: "tool_missing");
        s.PendingWait!.Options.Single(o => o.Id == "tool_missing").Orchestrator.Should().BeFalse("the flow was tried");
        Answer(s, "tool_missing").Stage.Should().Be(P.Green);
    }

    [Test]
    public void The_flow_running_out_of_the_runs_own_time_ends_like_any_step()
    {
        var s = P.Advance(InFlow("tool_missing"), W.OutcomeExpired, null);
        (s.Stage, s.ReasonCode).Should().Be((P.Halt, "wait_expired"));
    }

    [Test]
    public void A_new_missing_tool_every_round_does_not_go_on_for_ever()
    {
        var s = AtGreen(routes: FlowRoutes, flows: true);
        var starts = 0;
        uint seq = 100;
        for (var i = 0; i < 40 && s.Stage == P.Green && s.PendingWait is null; i++)
        {
            seq += 2;
            s = Send(s, Result(sha: seq.ToString("x64"), seq: seq));
            if (s.PendingWait is not null || s.IsTerminal) break;
            s = DisputeWith(s, Missing(D.CommandNotFound) with { MeasuredSeq = seq + 1 }, id: $"dp-{seq:x16}", claim: "tool_missing");
            s = Answer(s, "tool_missing", by: DesktopLoopSettle.ByOrchestrator);
            if (s.Stage != "refusal_flow") continue;
            starts++;
            s = Ended(s, "available");
        }
        (s.PendingWait is not null || s.IsTerminal).Should().BeTrue();
        starts.Should().BeInRange(1, 3);
    }

    // ── it ends, and it leaks nothing ───────────────────────────────────

    /// <summary>Every order of refusals, failures, disputes that are lifted, upheld, unchecked or refused comes to a question or an end.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Every_order_comes_to_an_end(bool child)
    {
        const int moves = 5, depth = 6;
        for (var order = 0; order < (int)Math.Pow(moves, depth); order++)
        {
            var s = AtGreen(child: child);
            uint seq = 100;
            var rest = order;
            for (var i = 0; i < 60 && s.Stage == P.Green && s.PendingWait is null; i++)
            {
                // After the given order the last kind of move repeats, which is where a loop would show.
                var move = rest % moves;
                if (i < depth - 1) rest /= moves;
                seq += 2;
                s = P.StepFor(s).Refusal is null || move < 2 ? move == 0 ? Failing(s, seq) : Edited(s, seq)
                    : move switch
                    {
                        2 => DisputeWith(s, Lift(seq: seq), id: Id(seq), change: null),
                        3 => DisputeWith(s, null, id: Id(seq)),
                        _ => DisputeWith(s, Uphold(seq: seq), id: Id(seq)),
                    };
                if (s.Stage == P.VerifyRefusal) s = Send(s, new StepReceipt { Status = ReceiptStatus.Failed });
                if (s.PendingWait?.ReasonCode == P.RefusalDisputed) s = Answer(s, "refusal_agreed", by: DesktopLoopSettle.ByOrchestrator);
            }
            (s.PendingWait is not null || s.IsTerminal).Should().BeTrue($"order {order} still runs at {s.Stage}");
        }

        static string Id(uint n) => $"dp-{n:x16}";
    }

    [Test]
    public void The_state_and_the_events_hold_no_words_of_the_agent()
    {
        var s = Send(AtGreen(), Result(sha: EditedSha, notes: "secret words", evidence: "secret evidence of the run"));
        s = Send(s, Dispute(P.StepFor(s).Refusal!.RefusalId, null, notes: "secret claim"));
        P.Serialize(s).Should().NotContain("secret evidence").And.NotContain("secret claim");
        s = Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, Verification = For(s, Uphold()), Notes = "secret answer" });
        P.Serialize(s).Should().NotContain("secret evidence").And.NotContain("secret claim").And.NotContain("secret answer");
        JsonSerializer.Serialize(s.RefusalEvents).Should().NotContain("secret");
        // Events are for the activity to record, not for the state to keep.
        P.Deserialize(P.Serialize(s)).RefusalEvents.Should().BeEmpty();
    }

    [Test]
    public void A_run_carries_on_from_its_stored_state()
    {
        var s = P.Deserialize(P.Serialize(DisputeWith(Edited(AtGreen()), null)));
        s = P.Deserialize(P.Serialize(Send(s, new StepReceipt { Status = ReceiptStatus.Succeeded, Verification = For(s, Uphold()) })));
        s = P.Deserialize(P.Serialize(Answer(s, "refusal_agreed")));
        s.Stage.Should().Be(P.Green);
        P.StepFor(s).Refusal!.DisputeAllowed.Should().BeFalse();
    }

    // ── shapes and routes ───────────────────────────────────────────────

    [Test]
    public void Anything_but_the_agreed_codes_is_refused()
    {
        var (dispute, check) = (Dispute("rf-0000000000000001", null).Dispute!, Lift());
        Read(dispute, check).Should().NotBeNull();
        foreach (var bad in new[]
                 {
                     dispute with { ClaimCode = "I did not edit it" }, dispute with { RefusalId = "rf-1" }, dispute with { DisputeId = "x" },
                     dispute with { EvidenceSha256 = "x" }, dispute with { EvidenceCount = 0 }, dispute with { ReasonSha256 = "because" },
                 })
            Read(bad, check).Should().BeNull(bad.ToString());
        foreach (var bad in new[]
                 {
                     check with { Verdict = "sure" }, check with { AllowedOutcomes = new() { "other" } }, check with { Facts = new() { Fact("read it") } },
                     check with { Facts = new() { Fact(D.DocMatch) } }, check with { Facts = Enumerable.Repeat(Fact(D.TestFailed), 17).ToList() },
                 })
            Read(dispute, bad).Should().BeNull(bad.ToString());
        Read(null, null, new RefusalReport { Code = "other", SubjectSha256 = RedSha }).Should().BeNull();

        static string? Read(RefusalDispute? d, RefusalVerification? v, RefusalReport? r = null)
            => P.ReceiptJsonFor(P.Green, new StepReceipt { Status = ReceiptStatus.NeedsRevision, Dispute = d, Verification = v, Refusal = r });
    }

    [TestCase("""{"refusal_wrong":"continue","unsettled":"person"}""", true)]
    [TestCase("""{"requirement_unclear":"person"}""", true)]
    [TestCase("{}", false)]
    [TestCase("[]", false)]
    [TestCase("not json", false)]
    [TestCase("""{"refusal_wrong":"same_stage"}""", false)]
    [TestCase("""{"unsettled":"same_stage"}""", false)]
    [TestCase("""{"requirement_unclear":"flow:requirement-question","tool_missing":"flow:tool-availability"}""", true)]
    [TestCase("""{"tool_missing":"flow:requirement-question"}""", false)]
    [TestCase("""{"unsettled":"flow:tool-availability"}""", false)]
    [TestCase("""{"requirement_unclear":"flow:desktop-debug"}""", false)]
    [TestCase("""{"real_bug":"flow:other"}""", false)]
    [TestCase("""{"other":"person"}""", false)]
    [TestCase("""{"real_bug":1}""", false)]
    [TestCase("""{"real_bug":"person","real_bug":"flow:desktop-debug"}""", false)]
    public void Routes_are_checked(string json, bool ok)
    {
        (D.RouteProblems(json).Count == 0).Should().Be(ok);
        (D.ReadRoutes(json) is not null).Should().Be(ok);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private const string FlowRoutes = """
        {"refusal_agreed":"same_stage","requirement_unclear":"flow:requirement-question","tool_missing":"flow:tool-availability"}
        """;

    private const string Cargo = "1111111111111111111111111111111111111111111111111111111111111111", Make = "2222222222222222222222222222222222222222222222222222222222222222";

    private static RefusalFact Tool(string? sha) => new() { Code = D.CommandNotFound, ToolSha256 = sha };

    private static DesktopCodingState InToolFlow(string? tool, bool child = false, bool rules = true)
        => Answer(DisputeWith(Edited(AtGreen(child: child, routes: FlowRoutes, flows: true, install: rules)), Missing(D.CommandNotFound) with { Facts = new() { Tool(tool) } }, claim: "tool_missing"),
            "tool_missing", by: DesktopLoopSettle.ByOrchestrator);

    /// <summary>The run went on to <paramref name="stage"/>, where a result is refused under another code and the tool is missing.</summary>
    private static DesktopCodingState MissingAt(string stage, DesktopCodingState s, string? tool)
    {
        s.Stage.Should().Be(P.Green);
        s = NoEvidence(s with { Stage = stage, Refusal = null });
        return DisputeWith(s, Missing(D.CommandNotFound) with { Facts = new() { Tool(tool) }, MeasuredSeq = 61, EvidenceSha256 = Evidence2 },
            id: "dp-0000000000000002", evidence: Evidence2, claim: "tool_missing");
    }

    private static RefusalVerification Missing(string fact) => Check(D.Upheld, new[] { Fact(fact) }, All);

    private static DesktopCodingState AskedFor(string outcome, DesktopCodingState s, string? fact = null, string claim = "tool_missing")
        => DisputeWith(Edited(s), outcome == "tool_missing" ? Missing(fact ?? D.CommandNotFound)
            : Check(D.Upheld, new[] { new RefusalFact { Code = D.DocMatch, Kind = "requirement", ExpectedSha256 = PlanSha, ObservedSha256 = PlanSha }, Fact(D.TestFailed) }, All), claim: claim);

    private static DesktopCodingState InFlow(string outcome, bool child = false, bool install = false)
        => Answer(AskedFor(outcome, AtGreen(child: child, routes: FlowRoutes, flows: true, install: install)), outcome, by: DesktopLoopSettle.ByOrchestrator);

    /// <summary>What the bridge resumes with: the code comes from the cell's own record of the child; without one nothing started.</summary>
    private static DesktopCodingState Ended(DesktopCodingState s, string? result, bool person = false, bool answered = false)
        => P.Advance(P.Deserialize(P.Serialize(s)), result is null ? W.OutcomeFailed : W.OutcomeSucceeded,
            result is null ? null : BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, Result = result }),
            JsonSerializer.Serialize(new[] { new DesktopChildResult("child", "completed", FlowOutcome: result, EndedByPerson: person, AnsweredByPerson: answered) }, DesktopStepMailbox.Json));

    /// <summary>The same as the bridge resumes with when the receipt that brings the result does not count.</summary>
    private static DesktopCodingState NotJoined(DesktopCodingState s, string result, bool person = false, bool answered = false)
    {
        var child = new DesktopChildResult("child", "completed", FlowOutcome: result, EndedByPerson: person, AnsweredByPerson: answered);
        return P.Advance(P.Deserialize(P.Serialize(s)), W.OutcomeFailed, CatalogFlowPolicy.ChildReceiptJson(new StepReceipt { Status = ReceiptStatus.Failed }, child),
            JsonSerializer.Serialize(new[] { child }, DesktopStepMailbox.Json));
    }

    private static readonly string[] All =
    {
        D.RefusalWrong, D.RefusalAgreed, D.RealBug, D.TestsChange, D.DesignChange, D.RequirementUnclear, D.ToolMissing, D.Unsettled,
    };

    private static DesktopCodingState AtGreen(bool child = false, bool capability = true, string? routes = AllRoutes, string instance = "inst-1", bool flows = false, bool install = false)
        => P.Initial(BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = "Export orders." }), child, "v2",
                redTestsEditedSupported: true, refusalRoutes: routes, refusalDisputeSupported: capability, instanceId: instance, refusalFlowsSupported: flows, runId: "run-1", missingToolRulesSupported: install)
            with { Stage = P.Green, RedTestsSha256 = RedSha, TestsWritten = 4, RedTestsFailed = 4, Documents = new[] { new DesktopDocumentRef("plan", PlanSha, 5) } };

    private static DesktopCodingState Send(DesktopCodingState s, StepReceipt receipt)
    {
        var json = P.ReceiptJsonFor(s.Stage, receipt) ?? throw new AssertionException("the receipt was refused");
        return P.Advance(s, W.OutcomeForReceipt(json, W.RequiredFlagsFor(P.StepJsonFor(s), P.WorkflowId)), json);
    }

    private static List<CodingCheck> Checks(string stage, string evidence = "ran the suite: ok")
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = evidence }).ToList();

    private static StepReceipt Result(ReceiptStatus status = ReceiptStatus.Succeeded, bool? passed = true, string? sha = "same", bool checks = true, uint seq = 10,
        string? refusal = null, string? notes = null, string evidence = "ran the suite: ok", string? reason = null) => new()
    {
        Status = status, TestsPassed = passed, Notes = notes,
        Refusal = refusal is null ? null : new RefusalReport { Code = refusal, SubjectSha256 = EditedSha, MeasuredSeq = seq },
        Coding = new CodingReceipt
        {
            Checks = checks ? Checks(P.Green, evidence) : null, RedTestsSha256 = sha == "same" ? RedSha : sha, ChangeSha256 = ChangeSha, RedChangeReason = reason,
            TestsTotal = 9, TestsFailed = passed == false ? 2 : 0, MeasuredSeq = passed is null ? null : seq,
        },
    };

    private static DesktopCodingState Edited(DesktopCodingState s, uint seq = 10) => Send(s, Result(sha: EditedSha, seq: seq));
    private static DesktopCodingState Failing(DesktopCodingState s, uint seq = 10) => Send(s, Result(ReceiptStatus.Failed, passed: false, seq: seq));
    private static DesktopCodingState NoEvidence(DesktopCodingState s) => Send(s, Result(checks: false));
    private static DesktopCodingState Good(DesktopCodingState s) => Send(s, Result());

    /// <summary>A fact as the client sends it: the same file has the same hash twice.</summary>
    private static RefusalFact Fact(string code) => new() { Code = code, ExpectedSha256 = code == D.BlobEqual ? RedSha : null, ObservedSha256 = code == D.BlobEqual ? RedSha : null };

    private static RefusalVerification Check(string verdict, IEnumerable<RefusalFact> facts, params string[] allowed) => new()
    {
        RefusalId = "rf-0000000000000001", DisputeId = Dispute1, Verdict = verdict, Facts = facts.ToList(), MeasuredSeq = 20, EvidenceSha256 = Evidence, AllowedOutcomes = allowed.ToList(),
    };

    private static RefusalVerification Lift(uint seq = 20, string? evidence = null)
        => Check(D.Lifted, new[] { Fact(D.BlobEqual) }, D.RefusalWrong, D.RefusalAgreed, D.Unsettled) with { MeasuredSeq = seq, EvidenceSha256 = evidence ?? Evidence };

    private static RefusalVerification Uphold(uint seq = 20, string? evidence = null)
        => Check(D.Upheld, new[] { Fact(D.BlobDiffers) }, D.RefusalAgreed, D.Unsettled) with { MeasuredSeq = seq, EvidenceSha256 = evidence ?? Evidence };

    private static StepReceipt Dispute(string refusalId, RefusalVerification? check, string? evidence = null, string id = Dispute1, string? change = null, string? reason = null, string? notes = null, string claim = "not_edited") => new()
    {
        Status = ReceiptStatus.NeedsRevision, Notes = notes,
        Dispute = new RefusalDispute { RefusalId = refusalId, DisputeId = id, ClaimCode = claim, EvidenceSha256 = evidence ?? Evidence, EvidenceCount = 1, ReasonSha256 = reason },
        Verification = check is null ? null : check with { RefusalId = refusalId, DisputeId = id },
        Coding = change is null ? null : new CodingReceipt { ChangeSha256 = change },
    };

    private static DesktopCodingState DisputeWith(DesktopCodingState s, RefusalVerification? check, string id = Dispute1, string? evidence = null, string? change = "same", string? reason = null, string claim = "not_edited")
        => Send(s, Dispute(P.StepFor(s).Refusal!.RefusalId, check, evidence, id, change == "same" ? ChangeSha : change, reason, claim: claim));

    /// <summary>The check for the dispute <paramref name="s"/> asks about.</summary>
    private static RefusalVerification For(DesktopCodingState s, RefusalVerification check)
    {
        var call = (ExactCall.VerifyRefusal)P.StepFor(s).ExactCalls.Single();
        return check with { RefusalId = call.RefusalId, DisputeId = call.DisputeId };
    }

    private static DesktopCodingState Answer(DesktopCodingState s, string choice, string? answer = null, string by = DesktopLoopSettle.ByPerson)
        => P.ApplyHumanResponse(s, false, choice, answer, by);

    private static IEnumerable<string> Offered(RefusalVerification check, DesktopCodingState? s = null)
        => DisputeWith(s ?? Edited(AtGreen()), check).PendingWait!.Options.Select(o => o.Id);

    private static string? Refused(DesktopCodingState s) => s.RefusalEvents.Single(e => e.Kind == "dispute_refused").Reason;
}
