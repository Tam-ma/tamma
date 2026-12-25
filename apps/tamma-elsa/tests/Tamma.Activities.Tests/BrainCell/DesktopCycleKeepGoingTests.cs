using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The issue cycle does not end unfinished work on its own (v2 root): a step that is not done
/// goes to the stage that can fix it, the same stage running out of attempts goes back to plan,
/// and after that the person is asked and the cycle carries on from the answer.
/// </summary>
[TestFixture]
public class DesktopCycleKeepGoingTests
{
    /// <summary>A docs task by default: its implement stage is one step (a code task's is a desktop-coding child).</summary>
    private static DesktopCycleState At(string stage, string protocol = "v2", bool isChild = false, string labels = """["tamma:docs"]""")
        => P.Initial($$"""{"title":"Add CSV export","labels":{{labels}}}""", isChild, protocolVersion: protocol) with { Stage = stage };

    private static string Notes(string notes) => "{\"status\":\"needs_revision\",\"notes\":\"" + notes + "\"}";

    private static DesktopCycleState Fail(DesktopCycleState s, string stage, int times, string outcome = W.OutcomeNeedsRevision, string notes = "tests fail in export_spec")
    {
        for (var i = 0; i < times; i++) s = P.Advance(s with { Stage = stage }, outcome, Notes(notes));
        return s;
    }

    [Test]
    public void A_step_that_is_not_done_goes_to_the_stage_that_can_fix_it_with_what_failed()
    {
        var s = P.Advance(At(P.Verify), W.OutcomeNeedsRevision, Notes("tests fail in export_spec"));
        s.Stage.Should().Be(P.Repair);
        s.IsRevision.Should().BeTrue();
        P.StepFor(s).Brief.Should().Contain("tests fail in export_spec");

        P.Advance(At(P.Review), W.OutcomeNeedsRevision, null).Stage.Should().Be(P.Implement);
        P.Advance(At(P.Implement), W.OutcomeFailed, null).Stage.Should().Be(P.Implement);
    }

    [Test]
    public void The_same_stage_out_of_attempts_goes_back_to_plan_with_the_failure_history()
    {
        var s = Fail(At(P.Verify), P.Verify, P.MaxRetriesFor(P.Verify) + 1);

        s.IsTerminal.Should().BeFalse();
        s.PendingWait.Should().BeNull();
        s.Stage.Should().Be(P.Plan);
        s.Replanned.Should().BeTrue();
        s.IsRevision.Should().BeTrue();
        s.Attempts.Should().BeEmpty("the new plan gets fresh attempts");
        var brief = P.StepFor(s).Brief;
        brief.Should().Contain("verify stage did not succeed after 4 attempts");
        brief.Should().Contain("tests fail in export_spec");
    }

    [Test]
    public void A_failed_step_out_of_attempts_also_re_plans()
    {
        var s = Fail(At(P.Implement), P.Implement, P.MaxRetriesFor(P.Implement) + 1, W.OutcomeFailed);
        s.Stage.Should().Be(P.Plan);
        s.Replanned.Should().BeTrue();
    }

    [Test]
    public void Out_of_attempts_again_after_the_re_plan_asks_the_person_and_carries_on_from_the_answer()
    {
        var s = Fail(At(P.Verify), P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        s = Fail(s, P.Verify, P.MaxRetriesFor(P.Verify) + 1, notes: "still red");

        s.IsTerminal.Should().BeFalse("only the person ends unfinished work");
        var wait = s.PendingWait!;
        wait.Kind.Should().Be("escalation");
        wait.ReasonCode.Should().Be("retries_exhausted");
        wait.Question.Should().Contain("verify").And.Contain("still red");
        wait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        wait.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout, "a question waits until it is answered");

        var carried = P.ApplyHumanResponse(s, false, "retry", "the export needs the new locale flag");
        carried.IsTerminal.Should().BeFalse();
        carried.Stage.Should().Be(P.Repair);
        carried.Replanned.Should().BeFalse("the next no-progress loop re-plans first again");
        carried.Attempts.Should().BeEmpty();
        P.StepFor(carried).Brief.Should().Contain("the export needs the new locale flag");

        var stopped = P.ApplyHumanResponse(s, false, "abort", null);
        stopped.Stage.Should().Be(P.Escalate);
        stopped.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void The_cycle_never_ends_itself_however_often_it_fails()
    {
        var s = At(P.Verify);
        for (var i = 0; i < 200; i++)
        {
            s = s.PendingWait is not null
                ? P.ApplyHumanResponse(s, false, "retry", "try again")
                : P.Advance(s with { Stage = s.Stage == P.Plan ? P.Verify : s.Stage }, W.OutcomeNeedsRevision, null);
            s.IsTerminal.Should().BeFalse();
        }
        s.HumanEscalations.Should().BeGreaterThan(2, "there is no limit on how often the person is asked");
    }

    [Test]
    public void Plan_out_of_attempts_asks_the_person_directly()
    {
        var s = Fail(At(P.Plan), P.Plan, P.MaxRetriesFor(P.Plan) + 1);
        s.Stage.Should().Be(P.Plan);
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public void A_delivery_action_that_keeps_failing_asks_the_person_instead_of_planning_again()
    {
        var s = Fail(At(P.Push), P.Push, P.MaxRetriesFor(P.Push) + 1, W.OutcomeFailed, "remote rejected the push");
        s.Stage.Should().Be(P.Push);
        s.PendingWait!.ReasonCode.Should().Be("step_failed");
        s.PendingWait.Question.Should().Contain("remote rejected the push");
        P.ApplyHumanResponse(s, false, "retry", "I fixed the remote").Stage.Should().Be(P.Push);
    }

    [Test]
    public void Acceptance_gaps_out_of_attempts_re_plan_with_a_pointer_to_the_gap_file_only()
    {
        var s = Fail(At(P.Accept), P.Accept, P.MaxRetriesFor(P.Accept) + 1, notes: "AC-2 secret gap text");
        s.Stage.Should().Be(P.Plan);
        P.StepFor(s).Brief.Should().Contain("acceptance.json").And.NotContain("secret gap text");
    }

    [Test]
    public void A_re_plan_asks_for_the_plan_decision_again()
    {
        var s = At(P.Verify, labels: """["tamma:docs","plan-approval"]""") with { PlanApproved = true };
        s = Fail(s, P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        s.Stage.Should().Be(P.Plan);
        s.PlanApproved.Should().BeFalse();
        P.Advance(s, W.OutcomeSucceeded, null).PendingWait!.Kind.Should().Be("plan_decision");
    }

    [Test]
    public void Blocked_asks_the_person_every_time_and_carries_on_from_the_answer()
    {
        var s = At(P.Implement);
        for (var i = 0; i < 5; i++)
        {
            s = P.Advance(s, W.OutcomeBlocked, Notes("no access to the staging database"));
            s.IsTerminal.Should().BeFalse();
            s.PendingWait!.ReasonCode.Should().Be("blocked");
            s.PendingWait.Question.Should().Contain("no access to the staging database");
            s = P.ApplyHumanResponse(s, false, "retry", "use the local fixture instead");
            s.Stage.Should().Be(P.Implement);
            P.StepFor(s).Brief.Should().Contain("use the local fixture instead");
        }
    }

    [Test]
    public void A_fan_out_child_that_gave_up_does_not_end_the_parent()
    {
        var fanOut = At(P.Implement, labels: """["tamma:docs","fanout"]""");
        P.IsFanOutStage(fanOut).Should().BeTrue();

        var s = P.Advance(fanOut, W.OutcomeFailed, null);
        s.IsTerminal.Should().BeFalse();
        s.Stage.Should().Be(P.Implement);
        s.IsRevision.Should().BeTrue();
        s.Attempts[P.Implement].Should().Be(1);
        P.StepFor(s).Brief.Should().Contain(P.ChildNotCompletedNote);
    }

    [Test]
    public void A_coding_child_that_gave_up_is_run_again_as_a_revision()
    {
        var code = At(P.Implement, labels: "[]");
        code.DelegatesCoding.Should().BeTrue();

        var s = P.Advance(code, W.OutcomeFailed, null);
        s.IsTerminal.Should().BeFalse();
        s.Stage.Should().Be(P.Implement);
        P.FanOutJsonFor(s).Should().Contain(DesktopCodingPolicy.WorkflowId).And.Contain(DesktopCodingPolicy.RevisionLabel);
    }

    // ── An escalated child pauses the parent with the child's reason ──

    private static string Children(params DesktopChildResult[] children)
        => System.Text.Json.JsonSerializer.Serialize(children, DesktopStepMailbox.Json);

    private static readonly DesktopChildResult EscalatedAtGreen = new(
        "child-1", "escalated", ReasonCode: "blocked", Message: "The green step reported it is blocked.", StageId: "green");

    [Test]
    public void An_escalated_coding_child_pauses_the_parent_with_its_reason_instead_of_a_new_child_from_design()
    {
        var code = At(P.Implement, labels: "[]");
        code.DelegatesCoding.Should().BeTrue();

        var s = P.Advance(code, W.OutcomeFailed, null,
            Children(EscalatedAtGreen, new DesktopChildResult("child-2", "completed")));

        s.IsTerminal.Should().BeFalse();
        P.IsFanOutStage(s).Should().BeFalse("a paused parent spawns no new child until the person answers");
        P.FanOutJsonFor(s).Should().BeNull();
        s.PendingWait.Should().NotBeNull();
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.ReasonCode.Should().Be("child_escalated");
        s.PendingWait.Question.Should().Contain("green").And.Contain("blocked")
            .And.Contain("The green step reported it is blocked.");
        s.PendingWait.Options.Select(o => o.Id).Should().BeEquivalentTo("retry", "abort");
    }

    [Test]
    public void An_escalated_fan_out_child_pauses_the_parent_and_the_answer_goes_into_the_next_implement()
    {
        var s = P.Advance(At(P.Implement, labels: """["tamma:docs","fanout"]"""), W.OutcomeFailed, null,
            Children(EscalatedAtGreen));
        s.PendingWait!.ReasonCode.Should().Be("child_escalated");

        s = P.ApplyHumanResponse(s, false, "retry", "the check needs the local database; skip it");
        s.Stage.Should().Be(P.Implement);
        s.PendingWait.Should().BeNull();
        P.StepFor(s).Brief.Should().Contain("the check needs the local database; skip it");

        var stopped = P.ApplyHumanResponse(
            P.Advance(At(P.Implement, labels: "[]"), W.OutcomeFailed, null, Children(EscalatedAtGreen)), false, "abort", null);
        stopped.Stage.Should().Be(P.Escalate);
        stopped.ReasonCode.Should().Be("child_not_completed");
    }

    [Test]
    public void A_fan_in_that_failed_with_no_escalated_child_keeps_implementing_again()
    {
        // Every child completed but the parent's own receipt failed: not an escalated child.
        var s = P.Advance(At(P.Implement, labels: "[]"), W.OutcomeFailed, null,
            Children(new DesktopChildResult("child-1", "completed")));
        s.PendingWait.Should().BeNull();
        s.Stage.Should().Be(P.Implement);
        s.Attempts[P.Implement].Should().Be(1);
        P.FanOutJsonFor(s).Should().Contain(DesktopCodingPolicy.RevisionLabel);
    }

    [Test]
    public void V1_still_ends_on_an_escalated_child()
    {
        var s = P.Advance(At(P.Implement, "v1", labels: """["tamma:docs","fanout"]"""), W.OutcomeFailed, null,
            Children(EscalatedAtGreen));
        s.Stage.Should().Be(P.Escalate);
        s.ReasonCode.Should().Be("child_not_completed");
        s.PendingWait.Should().BeNull();
    }

    [Test]
    public void A_halted_fan_out_child_still_ends_the_parent_because_the_person_cancelled_it()
    {
        var s = P.Advance(At(P.Implement, labels: """["tamma:docs","fanout"]"""), W.OutcomeBlocked, null);
        s.Stage.Should().Be(P.Escalate);
        s.ReasonCode.Should().Be("child_not_completed");
    }

    [Test]
    public void There_is_no_step_cap_on_v2()
    {
        var s = P.Advance(At(P.Plan) with { Steps = 10_000 }, W.OutcomeSucceeded, null);
        s.Stage.Should().Be(P.Implement);
    }

    [Test]
    public void A_base_branch_that_keeps_moving_re_plans_instead_of_ending()
    {
        var s = At(P.Sync) with { Attempts = new Dictionary<string, int> { ["base_moved"] = P.MaxRetriesFor(P.Verify) } };
        s = P.Advance(s, W.OutcomeSucceeded, "{\"status\":\"succeeded\",\"changed\":true}");
        s.Stage.Should().Be(P.Plan);
        s.Replanned.Should().BeTrue();
    }

    [Test]
    public void Retry_after_a_moving_base_verifies_before_it_reviews()
    {
        var s = At(P.Sync) with { Replanned = true, Attempts = new Dictionary<string, int> { ["base_moved"] = P.MaxRetriesFor(P.Verify) } };
        s = P.Advance(s, W.OutcomeSucceeded, "{\"status\":\"succeeded\",\"changed\":true}");
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");

        s = P.ApplyHumanResponse(s, false, "retry", "the base is quiet now");
        s.Stage.Should().Be(P.Verify, "the last base change was never verified");
        P.Advance(s, W.OutcomeSucceeded, null).Stage.Should().Be(P.Sync);
    }

    [Test]
    public void A_blocked_parent_receipt_at_fan_in_is_not_a_halted_child()
    {
        var done = new[] { new DesktopChildResult("a", "completed") };
        W.OutcomeForFanIn("{\"status\":\"blocked\"}", done, new[] { "a" }).Should().Be(W.OutcomeFailed);
        W.OutcomeForFanIn(null, new[] { new DesktopChildResult("a", "halted") }, new[] { "a" }).Should().Be(W.OutcomeBlocked);
    }

    [Test]
    public void A_question_has_a_deadline_only_when_the_issue_asks_for_one()
    {
        P.Initial("{\"title\":\"t\"}", false, protocolVersion: "v2").HumanWaitTimeoutSeconds
            .Should().Be(WaitForHumanResponseActivity.NoTimeout);

        var timed = At(P.Implement, labels: """["tamma:docs","wait-timeout:120"]""");
        timed.HumanWaitTimeoutSeconds.Should().Be(120);
        var waiting = P.Advance(timed, W.OutcomeBlocked, null);
        waiting.PendingWait!.TimeoutSeconds.Should().Be(120);
        P.ApplyHumanResponse(waiting, timedOut: true, null, null).ReasonCode.Should().Be("wait_expired");
    }

    // ── v1 clients and children cannot be asked: they keep the old ends ──

    [Test]
    public void V1_keeps_its_ends()
    {
        var spent = Fail(At(P.Verify, "v1"), P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        spent.Stage.Should().Be(P.Escalate);
        spent.ReasonCode.Should().Be("retries_exhausted");

        Fail(At(P.Implement, "v1"), P.Implement, P.MaxRetriesFor(P.Implement) + 1, W.OutcomeFailed)
            .ReasonCode.Should().Be("step_failed");
        P.Advance(At(P.Implement, "v1"), W.OutcomeBlocked, null).ReasonCode.Should().Be("blocked");
        P.Advance(At(P.Implement, "v1", labels: """["tamma:docs","fanout"]"""), W.OutcomeFailed, null)
            .ReasonCode.Should().Be("child_not_completed");
        P.Advance(At(P.Plan, "v1") with { Steps = P.MaxSteps }, W.OutcomeSucceeded, null)
            .ReasonCode.Should().Be("step_budget_exhausted");
    }

    [Test]
    public void A_subtask_child_hands_back_to_its_parent()
    {
        var spent = Fail(At(P.Verify, isChild: true), P.Verify, P.MaxRetriesFor(P.Verify) + 1);
        spent.Stage.Should().Be(P.Escalate);
        spent.ReasonCode.Should().Be("retries_exhausted");
        P.ChildOutcomeOf(spent).Should().Be("escalated", "the parent reads this as an escalated part and asks the person with its reason");
        P.Advance(At(P.Implement, isChild: true), W.OutcomeBlocked, null).ReasonCode.Should().Be("blocked");
    }
}
