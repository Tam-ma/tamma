using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>"Change something first" at the approval of a commit, push, pull request or merge (engine 26, <see cref="ApprovalChanges"/>).</summary>
[TestFixture]
public class ApprovalChangesTests
{
    private const string Unchanged = """{"status":"succeeded","changed":false}""";
    private const string AllMet = """{"status":"succeeded","acceptance":{"criteria":2,"met":2,"unmet":0,"untested":0}}""";
    private const string Orchestrator = DesktopLoopSettle.ByOrchestrator;

    private static DesktopCycleState At(string stage, bool on = true, bool child = false, bool acceptance = false, string label = "tamma:docs", string protocol = "v2")
        => P.Initial($$"""{"title":"Add CSV export","labels":["{{label}}"]}""", child, protocolVersion: protocol, acceptanceSupported: acceptance, approvalChanges: on) with { Stage = stage };

    private static string Asks(string stage) => $$"""{"status":"succeeded","action_outcome":"needs_approval","action_key":"{{P.ActionKeyForStage(stage)}}"}""";
    private static DesktopCycleState Ask(DesktopCycleState s) => P.Advance(s, W.OutcomeNeedsApproval, Asks(s.Stage));
    private static DesktopCycleState Done(DesktopCycleState s, string? receipt = null) => P.Advance(s, W.OutcomeSucceeded, receipt ?? (s.Stage == P.Accept ? AllMet : null));
    private static DesktopCycleState Say(DesktopCycleState s, string choice, string? answer = null) => P.ApplyHumanResponse(s, false, choice, answer);
    private static string[] Ids(PendingHumanWait? w) => w!.Options.Select(o => o.Id).ToArray();

    // ── who gets the choice ─────────────────────────────────────────────

    [TestCase(P.Push, "approve request_changes skip deny")]
    [TestCase(P.OpenPr, "approve request_changes skip deny")]
    [TestCase(P.Merge, "approve request_changes deny")]
    [TestCase(P.Implement, "approve request_changes deny")]
    [TestCase(P.Repair, "approve request_changes deny")]
    public void The_approval_offers_it_only_when_the_client_can_do_it(string stage, string with)
    {
        var asked = Ask(At(stage)).PendingWait!;
        Ids(asked).Should().Equal(with.Split(' '));
        var option = asked.Options.Single(o => o.Id == ApprovalChanges.Choice);
        (option.Label, option.ActionKey).Should().Be(("Change something first", null), "it allows nothing, so it is the person's");

        Ids(Ask(At(stage, on: false)).PendingWait).Should().Equal(with.Split(' ').Where(o => o != ApprovalChanges.Choice));
    }

    [Test]
    public void An_action_that_is_not_the_stages_own_does_not_offer_it()
        => Ids(P.Advance(At(P.Push), W.OutcomeNeedsApproval, """{"action_key":"deploy"}""").PendingWait).Should().NotContain(ApprovalChanges.Choice);

    [Test]
    public void On_a_denied_commit_it_takes_the_place_of_retry()
    {
        Ids(P.Advance(At(P.Implement), W.OutcomeDenied, null).PendingWait).Should().Equal("approve", "request_changes", "abort");
        Ids(P.Advance(At(P.Implement, on: false), W.OutcomeDenied, null).PendingWait).Should().Equal("approve", "retry", "abort");
        Ids(Say(Ask(At(P.Implement)), "deny").PendingWait).Should().Equal("approve", "request_changes", "abort");
    }

    [Test]
    public void A_v1_run_never_has_it() => At(P.Push, protocol: "v1").ApprovalChanges.Should().BeFalse();

    // ── a delivery ──────────────────────────────────────────────────────

    [Test]
    public void A_delivery_goes_to_repair_and_through_every_check_to_a_new_approval([Values(P.Push, P.OpenPr, P.Merge)] string stage, [Values] bool acceptance)
    {
        var s = At(stage, acceptance: acceptance) with
        {
            Attempts = new Dictionary<string, int> { [P.Verify] = 2, [P.Review] = 1 }, Replanned = true, DeliveredViaPr = stage == P.Merge,
            Acceptance = P.AcceptanceAcceptedByPerson, ReviewLoop = new ReviewLoop { Rounds = 4 }, SettleExtraRounds = 1,
        };
        var asked = Ask(s);
        s = Say(asked, "request_changes", "please rename the private-column");

        s.Stage.Should().Be(P.Repair);
        s.Attempts.Should().BeEmpty("it is no failure, and the counts start over");
        (s.ReviewLoop, s.SettleExtraRounds, s.Replanned, s.Acceptance, s.DeliveredViaPr, s.ApprovedActionKey).Should().Be((null, 0, false, null, false, null));
        var step = P.StepFor(s);
        step.Rework.Should().Be(new StepRework { Reason = "changes_requested", WaitId = asked.PendingWait!.WaitId });
        BrainCellWire.Serialize(step).Should().Contain($"\"rework\":{{\"reason\":\"changes_requested\",\"wait_id\":\"{asked.PendingWait.WaitId}\"}}");
        step.Brief.Should().Contain("The person wants a change before the").And.NotContain("Verification failed");
        P.Serialize(s).Should().NotContain("private-column", "what the person wrote stays on the computer");

        foreach (var next in new[] { P.Verify, P.Sync, P.Review }.Concat(acceptance ? new[] { P.Accept } : Array.Empty<string>()).Append(P.Push))
        {
            s = Done(s);
            s.Stage.Should().Be(next);
            s.PendingWait.Should().BeNull();
            (P.StepFor(s).Rework, s.Rework).Should().Be((null, null));
            P.StepFor(s).Brief.Should().Contain("change asked for before the", "a reviewer must not take the change back").And.NotContain("Approval granted");
        }
        Ask(s).PendingWait!.WaitId.Should().NotBe(asked.PendingWait.WaitId, "the new work has an approval of its own");
    }

    [Test]
    public void There_is_no_limit_on_how_often_the_person_asks()
    {
        var s = At(P.Push);
        for (var i = 0; i < 60; i++)
        {
            s = Say(Ask(s), "request_changes");
            for (var k = 0; k < 4; k++) s = Done(s);
            (s.Stage, s.Attempts.Count).Should().Be((P.Push, 0), $"round {i}");
        }
    }

    [Test]
    public void Work_that_came_back_as_it_was_is_told_and_asked_again([Values(P.Push, P.OpenPr, P.Merge)] string stage)
    {
        var before = At(stage) with { Acceptance = P.AcceptanceJudged, DeliveredViaPr = stage == P.Merge };
        var asked = Ask(before);
        var again = P.Advance(Say(asked, "request_changes"), W.OutcomeSucceeded, Unchanged);

        again.Stage.Should().Be(stage);
        again.PendingWait!.Question.Should().StartWith("The work came back without a change.").And.Contain("What was tried and why nothing changed").And.Contain(P.ActionKeyForStage(stage));
        again.PendingWait.WaitId.Should().NotBe(asked.PendingWait!.WaitId);
        Ids(again.PendingWait).Should().Equal(Ids(asked.PendingWait));
        (again.Acceptance, again.DeliveredViaPr).Should().Be((before.Acceptance, before.DeliveredViaPr), "it is still the work that was accepted");

        var yes = Say(again, "approve");
        (yes.Stage, yes.ApprovedActionKey).Should().Be((stage, P.ActionKeyForStage(stage)));
        P.StepFor(yes).Rework.Should().BeNull();
        P.StepFor(Say(again, "request_changes")).Rework!.WaitId.Should().Be(again.PendingWait.WaitId);
    }

    [Test]
    public void A_repair_that_fails_or_whose_commit_asks_is_still_about_the_change_but_no_longer_new_work()
    {
        var s = Say(Ask(At(P.Push)), "request_changes");
        // The commit of the change needs an approval too.
        var commit = Ask(s);
        (commit.Stage, commit.PendingWait!.ActionKey).Should().Be((P.Repair, "commit"));
        var approved = Say(commit, "approve");
        P.StepFor(approved).Rework.Should().BeNull("the client would do the work a second time");
        P.StepFor(approved).Brief.Should().Contain("Approval granted for action `commit`").And.NotContain("Verification failed");
        P.StepFor(Say(commit, "request_changes")).Rework!.WaitId.Should().Be(commit.PendingWait.WaitId);

        var failed = P.Advance(s, W.OutcomeFailed, null);
        (failed.Stage, failed.Attempts[P.Verify]).Should().Be((P.Repair, 1), "what fails after it counts as usual");
        P.StepFor(failed).Rework.Should().BeNull();
        P.StepFor(failed).Brief.Should().NotContain("Verification failed");
        P.StepFor(P.Advance(Done(failed), W.OutcomeFailed, null)).Brief.Should().Contain("Verification failed", "that repair is about the verification");
    }

    [Test]
    public void The_step_says_the_same_when_the_run_is_read_back()
    {
        var s = Say(Ask(At(P.Merge)), "request_changes");
        var read = P.Deserialize(P.Serialize(s));
        P.StepJsonFor(read).Should().Be(P.StepJsonFor(s));
        P.Serialize(At(P.Merge, on: false)).Should().NotContain("approvalChanges").And.NotContain("rework", "a run without it is stored as before");
    }

    [Test]
    public void Nobody_but_the_person_asks_for_a_change()
    {
        var asked = Ask(At(P.Push));
        P.ApplyHumanResponse(asked, false, "request_changes", null, Orchestrator).Should().BeSameAs(asked);
        // An answer that names nobody changes nothing either, but it may have been the person's: the question is theirs from then on.
        var unnamed = P.ApplyHumanResponse(asked, false, "request_changes", null, DesktopLoopSettle.ByUnknown);
        (unnamed.Stage, unnamed.Rework, unnamed.PendingWait!.WaitId, unnamed.PendingWait.PersonOnly).Should().Be((asked.Stage, asked.Rework, asked.PendingWait!.WaitId, true));
    }

    // ── a commit ────────────────────────────────────────────────────────

    [TestCase("tamma:docs")]
    [TestCase("tamma:feature")]
    public void A_commit_goes_back_to_the_stage_that_asked(string label)
    {
        foreach (var asked in new[] { Ask(At(P.Implement, label: label) with { FannedOut = true, ApprovedActionKey = "commit" }), P.Advance(At(P.Implement, label: label) with { FannedOut = true, ApprovedActionKey = "commit" }, W.OutcomeDenied, null) })
        {
            var s = Say(asked, "request_changes");
            s.Stage.Should().Be(P.Implement);
            P.IsFanOutStage(s).Should().BeFalse("a new coding run would start again at the design");
            P.StepFor(s).Rework!.WaitId.Should().Be(asked.PendingWait!.WaitId);
            var again = P.Advance(s, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval","changed":false}""");
            again.PendingWait!.Question.Should().StartWith("The work came back without a change.");
            again.PendingWait.ReasonCode.Should().Be(asked.PendingWait.ReasonCode);
            Ask(s).PendingWait!.Question.Should().NotContain("without a change", "nobody said it is unchanged");
        }
    }

    // ── a subtask ───────────────────────────────────────────────────────

    [TestCase(P.Implement)]
    [TestCase(P.Repair)]
    public void A_subtask_asks_for_its_own_commit(string stage)
    {
        var old = Ask(At(stage, on: false, child: true));
        (old.Stage, old.ReasonCode).Should().Be((P.Escalate, "needs_approval_in_child"), "an older client cannot answer it");

        var asked = Ask(At(stage, child: true));
        (asked.Stage, asked.PendingWait!.TimeoutSeconds).Should().Be((stage, Tamma.Activities.BrainCell.WaitForHumanResponseActivity.NoTimeout));
        P.StepFor(Say(asked, "request_changes")).Rework.Should().NotBeNull();
        Say(asked, "approve").ApprovedActionKey.Should().Be("commit");

        var denied = Say(asked, "deny");
        denied.PendingWait!.ReasonCode.Should().Be(P.CommitDenied);
        P.Advance(At(stage, child: true), W.OutcomeDenied, null).PendingWait!.ReasonCode.Should().Be(P.CommitDenied);
        var stopped = Say(denied, "abort");
        (stopped.Stage, stopped.ReasonCode).Should().Be((P.Halt, "cancelled"), "the parent would ask the same question again");
    }

    // ── coding ──────────────────────────────────────────────────────────

    private static DesktopCodingState Coding(string stage, bool on = true, bool child = false)
        => C.Initial("""{"title":"t","labels":["tamma:feature"]}""", child, "v2", approvalChanges: on) with { Stage = stage };

    [Test]
    public void A_coding_run_asks_for_its_commit_and_takes_a_change([Values(C.Red, C.Green, C.Refactor)] string stage, [Values] bool child)
    {
        var s = Coding(stage, child: child) with { Attempts = new Dictionary<string, int> { [C.Green] = 2 }, DebugRounds = 1, Redesigned = true };
        var asked = C.Advance(s, W.OutcomeNeedsApproval, Asks(P.Implement));
        (asked.Stage, asked.PendingWait!.Kind, asked.PendingWait.ActionKey, asked.PendingWait.ReasonCode).Should().Be((stage, "action_approval", "commit", "action_approval_required"));
        Ids(asked.PendingWait).Should().Equal("approve", "request_changes", "deny");

        var change = C.ApplyHumanResponse(asked, false, "request_changes", "private-words");
        (change.Stage, change.Attempts.Count, change.DebugRounds, change.Redesigned).Should().Be((stage, 0, 0, false));
        C.StepFor(change).Rework!.WaitId.Should().Be(asked.PendingWait.WaitId);
        C.StepFor(change).Brief.Should().Contain("The person wants a change before the commit").And.Contain("why nothing changed");
        C.Serialize(change).Should().NotContain("private-words");
        C.ApplyHumanResponse(asked, false, "request_changes", null, Orchestrator).Should().BeSameAs(asked);

        var same = C.Advance(change, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval","changed":false}""");
        (same.Stage, same.Attempts.Count).Should().Be((stage, 0));
        same.PendingWait!.Question.Should().StartWith("The work came back without a change.");

        var yes = C.ApplyHumanResponse(asked, false, "approve", null);
        (yes.Stage, yes.Attempts[C.Green], C.StepFor(yes).Rework).Should().Be((stage, 2, null));
        C.StepFor(yes).Brief.Should().Contain("The person approved the commit");

        var denied = C.ApplyHumanResponse(asked, false, "deny", null);
        Ids(denied.PendingWait).Should().Equal("approve", "request_changes", "abort");
        var stopped = C.ApplyHumanResponse(denied, false, "abort", null);
        (stopped.Stage, stopped.ReasonCode).Should().Be(child ? (C.Halt, "cancelled") : (C.Escalate, P.CommitDenied));
    }

    [Test]
    public void A_coding_run_of_an_older_client_is_as_it_was()
    {
        Ids(C.Advance(Coding(C.Green, on: false), W.OutcomeNeedsApproval, Asks(P.Implement)).PendingWait).Should().Equal("retry", "abort");
        C.Advance(Coding(C.Green, on: false, child: true), W.OutcomeNeedsApproval, Asks(P.Implement)).ReasonCode.Should().Be("action_needs_approval");
    }

    // ── debug ───────────────────────────────────────────────────────────

    [Test]
    public void The_fix_of_a_bug_asks_for_its_commit_and_takes_a_change()
    {
        var s = D.Initial(approvalChanges: true) with { Stage = D.Fix, FixRounds = 2, Attempts = new Dictionary<string, int> { [D.Fix] = 1 } };
        var asked = D.Advance(s, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval"}""");
        Ids(asked.PendingWait).Should().Equal("approve", "request_changes", "deny");
        asked.PendingWait!.TimeoutSeconds.Should().Be(Tamma.Activities.BrainCell.WaitForHumanResponseActivity.NoTimeout);

        var change = D.ApplyHumanResponse(asked, false, "request_changes", "private-words");
        (change.Stage, change.FixRounds, change.Attempts.Count).Should().Be((D.Fix, 0, 0));
        D.StepFor(change).Rework!.WaitId.Should().Be(asked.PendingWait.WaitId);
        D.StepFor(change).Brief.Should().Contain("The person wants a change before the commit").And.Contain("why nothing changed");
        D.Serialize(change).Should().NotContain("private-words");
        D.Advance(change, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval","changed":false}""")
            .PendingWait!.Question.Should().StartWith("The work came back without a change.");

        var yes = D.ApplyHumanResponse(asked, false, "approve", null);
        D.StepFor(yes).Brief.Should().Contain("The person approved the commit");
        D.StepFor(yes).Rework.Should().BeNull();
        D.Advance(yes, W.OutcomeFailed, null).CommitApproved.Should().BeFalse();

        var denied = D.ApplyHumanResponse(asked, false, "deny", null);
        Ids(denied.PendingWait).Should().Equal("approve", "request_changes", "abort");
        // The question stays, and from here on it is the person's alone.
        D.ApplyHumanResponse(denied, false, "approve", null, Orchestrator).Should().BeEquivalentTo(
            denied with { PendingWait = denied.PendingWait! with { HandedOver = true } });
        D.ApplyHumanResponse(denied, false, "abort", null).ReasonCode.Should().Be(P.CommitDenied);

        D.Advance(s with { ApprovalChanges = false }, W.OutcomeNeedsApproval, null).PendingWait.Should().BeNull("an older client's receipt is an attempt, as before");
    }

    // ── abort label in a part of an issue cycle ─────────────────────────

    [Test]
    public void Abort_says_stop_the_whole_issue_only_in_a_part_where_it_ends_the_parent()
    {
        static string AbortLabel(PendingHumanWait? wait) => wait!.Options.Single(o => o.Id == "abort").Label;

        // Denied commit: subtask and coding child end the whole issue; root runs keep "Stop this work".
        AbortLabel(P.Advance(At(P.Implement, child: true), W.OutcomeDenied, null).PendingWait).Should().Be("Stop the whole issue");
        AbortLabel(P.Advance(At(P.Implement, child: false), W.OutcomeDenied, null).PendingWait).Should().Be("Stop this work");
        AbortLabel(C.Advance(Coding(C.Green, child: true), W.OutcomeDenied, null).PendingWait).Should().Be("Stop the whole issue");
        AbortLabel(C.Advance(Coding(C.Green, child: false), W.OutcomeDenied, null).PendingWait).Should().Be("Stop this work");
        AbortLabel(D.ApplyHumanResponse(
            D.Advance(D.Initial(approvalChanges: true) with { Stage = D.Fix }, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval"}"""),
            false, "deny", null).PendingWait).Should().Be("Stop this work");

        // Stuck review loop settle: coding child ends the whole issue; standalone coding and root cycle keep "Cancel the run".
        var assessment = DesktopReviewProgressTests.Assess("sum_order", "degraded", "rare", "minor");
        var childLoop = DesktopReviewProgressTests.Decide(DesktopReviewProgressTests.Stuck(isChild: true), "revise", assessment, direction: "Try another way.");
        AbortLabel(childLoop.PendingWait).Should().Be("Stop the whole issue");
        var stoppedChild = C.ApplyHumanResponse(childLoop, false, "abort", null);
        (stoppedChild.Stage, stoppedChild.ReasonCode).Should().Be((C.Halt, "cancelled"), "id stays abort and ends the parent as cancelled");

        var rootLoop = DesktopReviewProgressTests.Decide(DesktopReviewProgressTests.Stuck(isChild: false), "revise", assessment, direction: "Try another way.");
        AbortLabel(rootLoop.PendingWait).Should().Be("Cancel the run");

        var settle = DesktopReviewSettle.Begin(1, P.Review, "tamma",
            new[] { new SettleIssue("f1", "medium", "plan") }, 1, 0, documentSha256: null) with { Trigger = DesktopReviewProgress.StuckReason };
        var decided = DesktopReviewSettle.DecideLoop(settle,
            new SettleReceipt { Decision = "revise", Reason = "because", Direction = "Try another way.", Rationale = "r" });
        AbortLabel(DesktopLoopSettle.WaitFor(decided, P.SettleOrchestrator, 1, 60, "stuck", null, "")).Should().Be("Cancel the run");

        // Disputed refusal in a coding child the person's stop ends the whole issue too, and the label says so.
        var redSha = new string('a', 64);
        var editedSha = new string('b', 64);
        var evidence = new string('e', 64);
        var disputed = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", isChild: true, "v2",
                refusalRoutes: """{"refusal_wrong":"continue","refusal_agreed":"same_stage"}""",
                refusalDisputeSupported: true, instanceId: "inst-1", runId: "run-1")
            with { Stage = C.Green, RedTestsSha256 = redSha };
        disputed = C.Advance(disputed, W.OutcomeSucceeded, C.ReceiptJsonFor(C.Green, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true,
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(C.Green).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran the suite: ok" }).ToList(),
                RedTestsSha256 = editedSha, MeasuredSeq = 10,
            },
        })!);
        var refusalId = C.StepFor(disputed).Refusal!.RefusalId;
        disputed = C.Advance(disputed, W.OutcomeSucceeded, C.ReceiptJsonFor(C.Green, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Dispute = new RefusalDispute { RefusalId = refusalId, DisputeId = "dp-0000000000000001", ClaimCode = "not_edited", EvidenceSha256 = evidence, EvidenceCount = 1 },
            Verification = new RefusalVerification
            {
                RefusalId = refusalId, DisputeId = "dp-0000000000000001", Verdict = DesktopRefusals.Upheld, EvidenceSha256 = evidence, MeasuredSeq = 11,
                Facts = new() { new RefusalFact { Code = DesktopRefusals.BlobDiffers, ExpectedSha256 = redSha, ObservedSha256 = editedSha } },
                AllowedOutcomes = new() { DesktopRefusals.RefusalAgreed, DesktopRefusals.Unsettled },
            },
        })!);
        disputed.PendingWait!.ReasonCode.Should().Be(C.RefusalDisputed);
        AbortLabel(disputed.PendingWait).Should().Be("Stop the whole issue");
        var stoppedDispute = C.ApplyHumanResponse(disputed, false, "abort", null);
        (stoppedDispute.Stage, stoppedDispute.ReasonCode).Should().Be((C.Halt, "cancelled"), "the person is not asked the same again in the parent");
    }

    // ── review fixes (job 5: points 2, 3, 6) ────────────────────────────

    [TestCase("skip")]
    [TestCase("deny")]
    public void Rework_at_local_merge_keeps_the_persons_local_only_delivery_choice(string pushChoice)
    {
        // Full history: plan -> implement -> verify -> sync -> review -> accept -> push (skipped/denied -> local merge)
        // -> merge (request_changes) -> repair -> verify -> sync -> review -> accept -> straight to merge.
        var s = At(P.Plan, acceptance: true);
        foreach (var stage in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept })
            s = Done(s);
        s.Stage.Should().Be(P.Push);

        var pushAsked = Ask(s);
        s = Say(pushAsked, pushChoice);
        s.Stage.Should().Be(P.Merge);
        s.DeliveredViaPr.Should().BeFalse();

        var mergeAsked = Ask(s);
        s = Say(mergeAsked, "request_changes");
        s.Stage.Should().Be(P.Repair);

        foreach (var next in new[] { P.Verify, P.Sync, P.Review, P.Accept, P.Merge })
        {
            s = Done(s);
            s.Stage.Should().Be(next, "local-only choice must survive rework without offering push or open_pr again");
        }

        // Contrast: when push and open_pr were NOT declined (PR delivery), rework at merge still goes back through push -> open_pr -> merge.
        var pr = At(P.Plan, acceptance: true);
        foreach (var stage in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept, P.Push, P.OpenPr })
            pr = Done(pr);
        pr.Stage.Should().Be(P.Merge);
        pr.DeliveredViaPr.Should().BeTrue();
        pr = Say(Ask(pr), "request_changes");
        foreach (var next in new[] { P.Verify, P.Sync, P.Review, P.Accept, P.Push, P.OpenPr, P.Merge })
        {
            pr = Done(pr);
            pr.Stage.Should().Be(next);
        }
    }

    [Test]
    public void Commit_approval_note_does_not_leak_into_later_stage_briefs()
    {
        var redSha = new string('a', 64);
        var s = Coding(C.Red);
        var asked = C.Advance(s, W.OutcomeNeedsApproval, Asks(P.Implement));
        var approved = C.ApplyHumanResponse(asked, false, "approve", null);
        C.StepFor(approved).Brief.Should().Contain(ApprovalChanges.CommitApprovedNote);

        // Red succeeds without notes -> Green runs and fails without notes -> Green retry must not carry commit approval text.
        var redReceipt = C.ReceiptJsonFor(C.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = false,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(C.Red).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran tests: ok" }).ToList(),
                TestsWritten = 3, TestsFailed = 3, FailReason = C.FailAssertion, RedTestsSha256 = redSha,
            },
        })!;
        var green = C.Advance(approved, W.OutcomeSucceeded, redReceipt);
        green.Stage.Should().Be(C.Green);
        C.StepFor(green).Brief.Should().NotContain(ApprovalChanges.CommitApprovedNote);

        var greenFailed = C.Advance(green, W.OutcomeFailed, """{"status":"failed","tests_passed":false}""");
        greenFailed.Stage.Should().Be(C.Green);
        C.StepFor(greenFailed).Brief.Should().NotContain(ApprovalChanges.CommitApprovedNote);

        // Approval is also cleared if the approved stage itself fails without notes.
        var redFailed = C.Advance(approved, W.OutcomeFailed, """{"status":"failed"}""");
        redFailed.Stage.Should().Be(C.Red);
        C.StepFor(redFailed).Brief.Should().NotContain(ApprovalChanges.CommitApprovedNote);
    }

    [Test]
    public void Rework_resets_settle_extra_rounds_in_coding_and_debug_for_person_only()
    {
        var coding = Coding(C.Green) with { SettleExtraRounds = new Dictionary<string, int> { [C.SelfReview] = 1 } };
        var codingAsked = C.Advance(coding, W.OutcomeNeedsApproval, Asks(P.Implement));
        C.ApplyHumanResponse(codingAsked, false, "request_changes", null, Orchestrator).SettleExtraRounds[C.SelfReview].Should().Be(1);
        C.ApplyHumanResponse(codingAsked, false, "request_changes", null, DesktopLoopSettle.ByPerson).SettleExtraRounds.Should().BeEmpty();

        var debug = D.Initial(approvalChanges: true) with
        {
            Stage = D.Fix,
            SettleExtraRounds = new Dictionary<string, int> { [D.Review] = 1 },
        };
        var debugAsked = D.Advance(debug, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval"}""");
        D.ApplyHumanResponse(debugAsked, false, "request_changes", null, Orchestrator).SettleExtraRounds[D.Review].Should().Be(1);
        D.ApplyHumanResponse(debugAsked, false, "request_changes", null, DesktopLoopSettle.ByPerson).SettleExtraRounds.Should().BeEmpty();
    }

    // ── review 2 fixes (points 2 & 5) ───────────────────────────────────

    [Test]
    public void Denied_commit_and_rework_notes_do_not_leak_across_coding_debug_cycle_and_subtask()
    {
        var redSha = new string('a', 64);
        var redReceipt = C.ReceiptJsonFor(C.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = false,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(C.Red).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran tests: ok" }).ToList(),
                TestsWritten = 3, TestsFailed = 3, FailReason = C.FailAssertion, RedTestsSha256 = redSha,
            },
        })!;

        // 1. Coding: denied commit -> approve ("The person let the commit go in after all").
        var codingDenied = C.Advance(Coding(C.Red), W.OutcomeDenied, null);
        var codingAfterAll = C.ApplyHumanResponse(codingDenied, false, "approve", null);
        C.StepFor(codingAfterAll).Brief.Should().Contain("The person let the commit go in after all");
        var codingGreen = C.Advance(codingAfterAll, W.OutcomeSucceeded, redReceipt);
        codingGreen.Stage.Should().Be(C.Green);
        var codingGreenFailed = C.Advance(codingGreen, W.OutcomeFailed, """{"status":"failed"}""");
        codingGreenFailed.Stage.Should().Be(C.Green);
        C.StepFor(codingGreenFailed).Brief.Should().NotContain("The person let the commit go in after all");
        var codingRedFailed = C.Advance(codingAfterAll, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(codingRedFailed).Brief.Should().NotContain("The person let the commit go in after all");

        // 2. Coding: denied commit -> retry without answer ("The commit was denied").
        var codingDeniedOld = C.Advance(Coding(C.Red, on: false), W.OutcomeDenied, null);
        var codingRetry = C.ApplyHumanResponse(codingDeniedOld, false, "retry", null);
        C.StepFor(codingRetry).Brief.Should().Contain(P.CommitDeniedNote.Trim());
        var codingRetryGreen = C.Advance(codingRetry, W.OutcomeSucceeded, redReceipt);
        var codingRetryGreenFailed = C.Advance(codingRetryGreen, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(codingRetryGreenFailed).Brief.Should().NotContain(P.CommitDeniedNote.Trim());

        // 3. Coding: approval -> request_changes ("The person wants a change before the commit").
        var codingAsked = C.Advance(Coding(C.Red), W.OutcomeNeedsApproval, Asks(P.Implement));
        var codingRework = C.ApplyHumanResponse(codingAsked, false, "request_changes", null);
        C.StepFor(codingRework).Brief.Should().Contain("The person wants a change before the commit");
        var codingReworkGreen = C.Advance(codingRework, W.OutcomeSucceeded, redReceipt);
        var codingReworkGreenFailed = C.Advance(codingReworkGreen, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(codingReworkGreenFailed).Brief.Should().NotContain("The person wants a change before the commit");

        // 4. Debug: denied commit -> approve and normal approval -> approve.
        var debugDenied = D.Advance(D.Initial(approvalChanges: true) with { Stage = D.Fix }, W.OutcomeDenied, null);
        var debugApproved = D.ApplyHumanResponse(debugDenied, false, "approve", null);
        D.StepFor(debugApproved).Brief.Should().Contain(ApprovalChanges.CommitApprovedNote);
        var debugFailed = D.Advance(debugApproved, W.OutcomeFailed, null);
        D.StepFor(debugFailed).Brief.Should().NotContain(ApprovalChanges.CommitApprovedNote);

        // 5. Cycle root: denied commit -> approve, denied commit -> retry, and push -> request_changes.
        var cycleDenied = P.Advance(At(P.Implement), W.OutcomeDenied, null);
        var cycleAfterAll = Say(cycleDenied, "approve");
        P.StepFor(cycleAfterAll).Brief.Should().Contain("The person let the commit go in after all");
        var cycleImplFailed = P.Advance(cycleAfterAll, W.OutcomeFailed, null);
        P.StepFor(cycleImplFailed).Brief.Should().NotContain("The person let the commit go in after all");
        var cycleVerifyFailed = P.Advance(Done(cycleAfterAll), W.OutcomeFailed, null);
        cycleVerifyFailed.Stage.Should().Be(P.Repair);
        P.StepFor(cycleVerifyFailed).Brief.Should().NotContain("The person let the commit go in after all");

        var cycleDeniedOld = P.Advance(At(P.Implement, on: false), W.OutcomeDenied, null);
        var cycleRetry = Say(cycleDeniedOld, "retry");
        P.StepFor(cycleRetry).Brief.Should().Contain(P.CommitDeniedNote.Trim());
        var cycleRetryRepair = P.Advance(Done(cycleRetry), W.OutcomeFailed, null);
        P.StepFor(cycleRetryRepair).Brief.Should().NotContain(P.CommitDeniedNote.Trim());

        var cycleRework = Say(Ask(At(P.Push)), "request_changes");
        P.StepFor(cycleRework).Brief.Should().Contain("The person wants a change before the push");
        var cycleReworkRepair = P.Advance(Done(cycleRework), W.OutcomeFailed, null);
        cycleReworkRepair.Stage.Should().Be(P.Repair);
        P.StepFor(cycleReworkRepair).Brief.Should().NotContain("The person wants a change before the push");

        // 6. Cycle subtask: denied commit -> approve and approval -> request_changes.
        var subDenied = P.Advance(At(P.Implement, child: true), W.OutcomeDenied, null);
        var subAfterAll = Say(subDenied, "approve");
        P.StepFor(subAfterAll).Brief.Should().Contain("The person let the commit go in after all");
        var subFailed = P.Advance(subAfterAll, W.OutcomeFailed, null);
        P.StepFor(subFailed).Brief.Should().NotContain("The person let the commit go in after all");
        var subVerifyFailed = P.Advance(Done(subAfterAll), W.OutcomeFailed, null);
        subVerifyFailed.Stage.Should().Be(P.Repair);
        P.StepFor(subVerifyFailed).Brief.Should().NotContain("The person let the commit go in after all");

        var subRework = Say(Ask(At(P.Implement, child: true)), "request_changes");
        P.StepFor(subRework).Brief.Should().Contain("The person wants a change before the commit");
        var subReworkFailed = P.Advance(subRework, W.OutcomeFailed, null);
        P.StepFor(subReworkFailed).Brief.Should().NotContain("The person wants a change before the commit");
    }

    [Test]
    public void Local_only_delivery_applies_only_to_person_rework_in_an_opted_in_run()
    {
        // 1. Run without approval_changes: skip push -> unverified merge -> verify -> sync -> review -> accept
        //    must still offer push, exactly as on origin/main.
        var old = At(P.Plan, on: false, acceptance: true);
        foreach (var _ in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept }) old = Done(old);
        old = Say(Ask(old), "skip");
        old.Stage.Should().Be(P.Merge);
        old = P.Advance(old, W.OutcomeNeedsRevision, """{"status":"needs_revision","notes":"unverified"}""");
        old.Stage.Should().Be(P.Verify);
        foreach (var next in new[] { P.Sync, P.Review, P.Accept, P.Push })
        {
            old = Done(old);
            old.Stage.Should().Be(next, "non-opted-in runs must stay identical to origin/main");
        }

        // 2. Opted-in run: skip push -> unverified merge (not person rework) still offers push again.
        var unverified = At(P.Plan, on: true, acceptance: true);
        foreach (var _ in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept }) unverified = Done(unverified);
        unverified = Say(Ask(unverified), "skip");
        unverified.Stage.Should().Be(P.Merge);
        unverified = P.Advance(unverified, W.OutcomeNeedsRevision, """{"status":"needs_revision","notes":"unverified"}""");
        unverified.Stage.Should().Be(P.Verify);
        foreach (var next in new[] { P.Sync, P.Review, P.Accept, P.Push })
        {
            unverified = Done(unverified);
            unverified.Stage.Should().Be(next, "unverified merge is not person rework");
        }

        // 3. Opted-in run: skip push -> merge -> request_changes -> repair -> ... -> merge (local-only for that rework),
        //    then if that merge later gets unverified (not person rework), push is offered again (not permanent).
        var rework = At(P.Plan, on: true, acceptance: true);
        foreach (var _ in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept }) rework = Done(rework);
        rework = Say(Ask(rework), "skip");
        rework.Stage.Should().Be(P.Merge);
        rework = Say(Ask(rework), "request_changes");
        foreach (var next in new[] { P.Verify, P.Sync, P.Review, P.Accept, P.Merge })
        {
            rework = Done(rework);
            rework.Stage.Should().Be(next);
        }
        rework = P.Advance(rework, W.OutcomeNeedsRevision, """{"status":"needs_revision","notes":"unverified"}""");
        rework.Stage.Should().Be(P.Verify);
        foreach (var next in new[] { P.Sync, P.Review, P.Accept, P.Push })
        {
            rework = Done(rework);
            rework.Stage.Should().Be(next, "local-only must not be permanent after rework reaches merge");
        }
    }

    // ── review 3 fixes (points 1 & 2) ───────────────────────────────────

    [Test]
    public void Nested_rework_and_unchanged_answers_preserve_local_only_delivery()
    {
        DesktopCycleState AtLocalMergeRework()
        {
            var s = At(P.Plan, on: true, acceptance: true);
            foreach (var _ in new[] { P.Plan, P.Implement, P.Verify, P.Sync, P.Review, P.Accept }) s = Done(s);
            s = Say(Ask(s), "skip");
            s.Stage.Should().Be(P.Merge);
            s = Say(Ask(s), "request_changes");
            s.Stage.Should().Be(P.Repair);
            s.LocalDeliveryOnly.Should().BeTrue();
            return s;
        }

        // 1. Nested request_changes at repair's commit keeps LocalDeliveryOnly -> goes to merge, not push.
        var nested = AtLocalMergeRework();
        nested = Ask(nested);
        nested.PendingWait!.ActionKey.Should().Be("commit");
        nested = Say(nested, "request_changes");
        nested.Stage.Should().Be(P.Repair);
        nested.LocalDeliveryOnly.Should().BeTrue("second request_changes at repair must not clear local-only choice");
        foreach (var next in new[] { P.Verify, P.Sync, P.Review, P.Accept, P.Merge })
        {
            nested = Done(nested);
            nested.Stage.Should().Be(next);
        }

        // 2. Nested request_changes at repair's commit followed by changed: false (AskUnchanged) -> approve -> merge.
        var nestedUnchanged = AtLocalMergeRework();
        nestedUnchanged = Say(Ask(nestedUnchanged), "request_changes");
        nestedUnchanged = P.Advance(nestedUnchanged, W.OutcomeNeedsApproval, """{"status":"succeeded","action_outcome":"needs_approval","changed":false}""");
        nestedUnchanged.Stage.Should().Be(P.Repair);
        nestedUnchanged.PendingWait!.Question.Should().StartWith("The work came back without a change.");
        nestedUnchanged.LocalDeliveryOnly.Should().BeTrue("AskUnchanged at repair must preserve local-only choice");
        nestedUnchanged = Say(nestedUnchanged, "approve");
        foreach (var next in new[] { P.Verify, P.Sync, P.Review, P.Accept, P.Merge })
        {
            nestedUnchanged = Done(nestedUnchanged);
            nestedUnchanged.Stage.Should().Be(next);
        }

        // 3. Unchanged answer straight back to local merge preserves LocalDeliveryOnly, while a later DeliveryNotVerified still offers push.
        var mergeUnchanged = AtLocalMergeRework();
        mergeUnchanged = P.Advance(mergeUnchanged, W.OutcomeSucceeded, """{"status":"succeeded","action_outcome":"done","changed":false}""");
        mergeUnchanged.Stage.Should().Be(P.Merge);
        mergeUnchanged.LocalDeliveryOnly.Should().BeTrue("AskUnchanged must not drop local-only choice");
        var approved = Say(mergeUnchanged, "approve");
        var unverified = P.Advance(approved, W.OutcomeNeedsRevision, """{"status":"needs_revision","notes":"unverified"}""");
        unverified.Stage.Should().Be(P.Verify);
        foreach (var next in new[] { P.Sync, P.Review, P.Accept, P.Push })
        {
            unverified = Done(unverified);
            unverified.Stage.Should().Be(next);
        }
    }

    [Test]
    public void Saved_engine_25_coding_state_moves_only_generated_commit_note_into_one_shot_field()
    {
        var redSha = new string('a', 64);
        var redReceipt = C.ReceiptJsonFor(C.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = false,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
            Coding = new CodingReceipt
            {
                Checks = C.RequiredChecks(C.Red).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ran tests: ok" }).ToList(),
                TestsWritten = 3, TestsFailed = 3, FailReason = C.FailAssertion, RedTestsSha256 = redSha,
            },
        })!;

        // 1. Saved engine-25 state (no stateVersion) holding generated CommitAfterAll(null) in LastNotes (LastNotesBy == null).
        var savedNoText = C.Serialize(Coding(C.Red, on: false) with
        {
            StateVersion = 0,
            IsRevision = true,
            LastNotes = P.CommitAfterAll(null),
            LastNotesBy = null,
            CommitNote = null,
        });
        var loadedNoText = C.Deserialize(savedNoText);
        loadedNoText.StateVersion.Should().Be(C.CurrentStateVersion);
        loadedNoText.CommitNote.Should().Be(P.CommitAfterAll(null));
        loadedNoText.LastNotes.Should().BeNull();
        C.StepFor(loadedNoText).Brief.Should().Contain("The person let the commit go in after all");
        var green = C.Advance(loadedNoText, W.OutcomeSucceeded, redReceipt);
        green.Stage.Should().Be(C.Green);
        var greenFailed = C.Advance(green, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(greenFailed).Brief.Should().NotContain("The person let the commit go in after all");

        // 2. Saved engine-25 state holding CommitAfterAll(personText): only the engine-generated sentence moves to CommitNote; the person's note stays in LastNotes.
        var savedWithText = C.Serialize(Coding(C.Red, on: false) with
        {
            StateVersion = 0,
            IsRevision = true,
            LastNotes = P.CommitAfterAll("keep the helper small"),
            LastNotesBy = null,
            CommitNote = null,
        });
        var loadedWithText = C.Deserialize(savedWithText);
        loadedWithText.CommitNote.Should().Be(P.CommitAfterAll(null));
        loadedWithText.LastNotes.Should().Be("keep the helper small");
        loadedWithText.LastNotesBy.Should().Be(DesktopLoopSettle.ByPerson);
        C.StepFor(loadedWithText).Brief.Should().Contain("The person let the commit go in after all").And.Contain("keep the helper small");
        var green2 = C.Advance(loadedWithText, W.OutcomeSucceeded, redReceipt);
        var green2Failed = C.Advance(green2, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(green2Failed).Brief.Should().NotContain("The person let the commit go in after all").And.Contain("keep the helper small");

        // 3. Saved engine-25 state with a person's own note (LastNotesBy != null) is never moved, even if it matches the generated text.
        foreach (var note in new[] { "Please keep the public API stable", P.CommitAfterAll(null) })
        {
            var savedPerson = C.Serialize(Coding(C.Red, on: false) with
            {
                StateVersion = 0,
                IsRevision = true,
                LastNotes = note,
                LastNotesBy = DesktopLoopSettle.ByPerson,
                CommitNote = null,
            });
            var loadedPerson = C.Deserialize(savedPerson);
            loadedPerson.CommitNote.Should().BeNull();
            loadedPerson.LastNotes.Should().Be(note);
            loadedPerson.LastNotesBy.Should().Be(DesktopLoopSettle.ByPerson);
        }

        // 4. Saved engine-25 state holding generated CommitDeniedNote + PersonsWordsAreLocal moves to CommitNote too.
        var deniedGenerated = P.CommitDeniedNote + DesktopLoopSettle.PersonsWordsAreLocal;
        var savedDenied = C.Serialize(Coding(C.Red, on: false) with
        {
            StateVersion = 0,
            IsRevision = true,
            LastNotes = deniedGenerated,
            LastNotesBy = null,
            CommitNote = null,
        });
        var loadedDenied = C.Deserialize(savedDenied);
        loadedDenied.CommitNote.Should().Be(deniedGenerated);
        loadedDenied.LastNotes.Should().BeNull();
        var greenDenied = C.Advance(loadedDenied, W.OutcomeSucceeded, redReceipt);
        var greenDeniedFailed = C.Advance(greenDenied, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(greenDeniedFailed).Brief.Should().NotContain(P.CommitDeniedNote.Trim());
    }

    private sealed record LegacyCodingStateWithoutVersion
    {
        public required string Stage { get; init; }
        public required bool IsChild { get; init; }
        public required string IssueJson { get; init; }
        public bool ApprovalChanges { get; init; }
        public bool CommitApproved { get; init; }
        public string? LastNotes { get; init; }
    }

    [Test]
    public void Versioned_coding_state_blocks_receipt_spoofing_migrates_once_clears_approval_on_rework_and_rolls_back()
    {
        // 1. New state whose denied-commit receipt notes repeat CommitApprovedNote or CommitAfterAll stays unchanged on loading.
        foreach (var spoofedNote in new[] { ApprovalChanges.CommitApprovedNote, P.CommitAfterAll(null) })
        {
            var deniedReceipt = BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Failed,
                ActionOutcome = ActionOutcome.Denied,
                Notes = spoofedNote,
            });
            var denied = C.Advance(Coding(C.Red), W.OutcomeDenied, deniedReceipt);
            denied.PendingWait.Should().NotBeNull();
            denied.CommitApproved.Should().BeFalse();

            var json = C.Serialize(denied);
            JsonNode.Parse(json)!["stateVersion"].Should().NotBeNull("new state must carry a state version");
            JsonNode.Parse(json)!["stateVersion"]!.GetValue<int>().Should().Be(C.CurrentStateVersion);
            var reloaded = C.Deserialize(json);
            reloaded.CommitApproved.Should().BeFalse("receipt notes must never set CommitApproved on load");
            reloaded.CommitNote.Should().BeNull("new versioned state must not be migrated");
            reloaded.LastNotes.Should().Be(spoofedNote);

            // And asking for changes at that denied commit produces a brief with only the rework instruction.
            var rework = C.ApplyHumanResponse(reloaded, false, "request_changes", null);
            rework.CommitApproved.Should().BeFalse();
            C.StepFor(rework).Brief.Should().Contain("The person wants a change before the commit")
                .And.NotContain(ApprovalChanges.CommitApprovedNote);
        }

        // 2. Old engine-25 state (no stateVersion) is migrated once and never again on subsequent loads,
        //    and never derives CommitApproved = true from LastNotes.
        var oldObj = JsonNode.Parse(C.Serialize(Coding(C.Red, on: false) with
        {
            IsRevision = true,
            LastNotes = P.CommitAfterAll(null),
            LastNotesBy = null,
            CommitNote = null,
            CommitApproved = false,
        }))!.AsObject();
        oldObj.Remove("stateVersion");
        var migratedOnce = C.Deserialize(oldObj.ToJsonString());
        migratedOnce.CommitNote.Should().Be(P.CommitAfterAll(null));
        migratedOnce.LastNotes.Should().BeNull();
        migratedOnce.CommitApproved.Should().BeFalse();
        JsonNode.Parse(C.Serialize(migratedOnce))!["stateVersion"]!.GetValue<int>().Should().Be(C.CurrentStateVersion);

        // After migration, a subsequent receipt whose notes repeat the sentence is NOT migrated on the next load.
        var afterReceipt = migratedOnce with { CommitNote = null, LastNotes = P.CommitAfterAll(null), LastNotesBy = null };
        var loadedAgain = C.Deserialize(C.Serialize(afterReceipt));
        loadedAgain.CommitNote.Should().BeNull("already-versioned state must not be migrated again");
        loadedAgain.LastNotes.Should().Be(P.CommitAfterAll(null));
        loadedAgain.CommitApproved.Should().BeFalse();

        // Even an unversioned record whose LastNotes equals CommitApprovedNote must never set CommitApproved = true.
        var oldSpoof = JsonNode.Parse(C.Serialize(Coding(C.Red, on: false) with
        {
            IsRevision = true,
            LastNotes = ApprovalChanges.CommitApprovedNote,
            LastNotesBy = null,
            CommitNote = null,
            CommitApproved = false,
        }))!.AsObject();
        oldSpoof.Remove("stateVersion");
        var loadedOldSpoof = C.Deserialize(oldSpoof.ToJsonString());
        loadedOldSpoof.CommitApproved.Should().BeFalse("migration must never derive CommitApproved from text");

        // An unversioned engine-25 record that already moved to green (!IsRevision) with stale CommitAfterAll drops it cleanly.
        var oldAdvanced = JsonNode.Parse(C.Serialize(Coding(C.Green, on: false) with
        {
            IsRevision = false,
            LastNotes = P.CommitAfterAll(null),
            LastNotesBy = null,
            CommitNote = null,
        }))!.AsObject();
        oldAdvanced.Remove("stateVersion");
        var loadedOldAdvanced = C.Deserialize(oldAdvanced.ToJsonString());
        loadedOldAdvanced.StateVersion.Should().Be(C.CurrentStateVersion);
        loadedOldAdvanced.CommitNote.Should().BeNull();
        loadedOldAdvanced.LastNotes.Should().BeNull();
        var oldAdvancedFailed = C.Advance(loadedOldAdvanced, W.OutcomeFailed, """{"status":"failed"}""");
        C.StepFor(oldAdvancedFailed).Brief.Should().NotContain("The person let the commit go in after all");

        // 3. ChangeFirst clears an existing CommitApproved flag in both coding and debug so the brief has only changes.
        var codingWithApproval = C.Advance(Coding(C.Red), W.OutcomeNeedsApproval, Asks(P.Implement)) with { CommitApproved = true };
        var codingRework = C.ApplyHumanResponse(codingWithApproval, false, "request_changes", null);
        codingRework.CommitApproved.Should().BeFalse();
        C.StepFor(codingRework).Brief.Should().Contain("The person wants a change before the commit")
            .And.NotContain(ApprovalChanges.CommitApprovedNote);

        var debugWithApproval = D.Advance(D.Initial(approvalChanges: true) with { Stage = D.Fix }, W.OutcomeNeedsApproval,
            """{"status":"succeeded","action_outcome":"needs_approval"}""") with { CommitApproved = true };
        var debugRework = D.ApplyHumanResponse(debugWithApproval, false, "request_changes", null);
        debugRework.CommitApproved.Should().BeFalse();
        D.StepFor(debugRework).Brief.Should().Contain("The person wants a change before the commit")
            .And.NotContain(ApprovalChanges.CommitApprovedNote);

        // 4. Rollback: an engine without the StateVersion property can still deserialize the new state cleanly.
        var fresh = Coding(C.Red) with { LastNotes = "keep me" };
        var freshJson = C.Serialize(fresh);
        JsonNode.Parse(freshJson)!["stateVersion"]!.GetValue<int>().Should().Be(C.CurrentStateVersion);
        var rolledBack = JsonSerializer.Deserialize<LegacyCodingStateWithoutVersion>(freshJson, C.StateJson);
        rolledBack.Should().NotBeNull();
        (rolledBack!.Stage, rolledBack.IsChild, rolledBack.ApprovalChanges, rolledBack.LastNotes)
            .Should().Be((C.Red, false, true, "keep me"));
    }
}
