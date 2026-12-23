using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>on_fail</c> and <c>only_on_fail</c>: explicit undo stages in a catalog flow.</summary>
[TestFixture]
public class BrainCellOnFailTests
{
    private static CatalogStageSpec Stage(string id, string? onFail = null, bool undo = false,
        string kind = CatalogStageKinds.Work, int retries = 0, string? onRevise = null, string? approval = null, params string[] reads) => new()
    {
        StageId = id,
        Title = id,
        Role = "developer",
        Kind = kind,
        MaxRetries = retries,
        OnFail = onFail is null ? null : new CatalogOnFail { Goto = onFail },
        OnlyOnFail = undo,
        OnReviseStage = onRevise,
        HumanApprovalAction = approval,
        ReadsStages = reads.Length == 0 ? null : reads.ToList(),
    };

    private static CatalogFlowState Start(params CatalogStageSpec[] stages) => Start(60, stages);

    private static CatalogFlowState Start(int maxSteps, params CatalogStageSpec[] stages)
        => CatalogFlowPolicy.Initial("sample", JsonSerializer.Serialize(new CatalogFlowSpec { Stages = stages.ToList(), MaxSteps = maxSteps }));

    private static IReadOnlyList<string> Problems(params CatalogStageSpec[] stages)
        => CatalogFlowPolicy.ValidateSpec(JsonSerializer.Serialize(new CatalogFlowSpec { Stages = stages.ToList() }));

    private static CatalogFlowState Send(CatalogFlowState state, string outcome, ReceiptStatus status, ActionOutcome? action = null)
    {
        BrainCellFlowRegistry.TryParseCanonicalRole("developer", out var role);
        return CatalogFlowPolicy.Advance(state, outcome,
            BrainCellWire.Serialize(new StepReceipt { Status = status, ExecutedRole = role, ActionOutcome = action }));
    }

    private static CatalogFlowState Pass(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeSucceeded, ReceiptStatus.Succeeded);
    private static CatalogFlowState Break(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeFailed, ReceiptStatus.Failed);

    private static readonly CatalogStageSpec[] TwoChanges =
    {
        Stage("first", onFail: "undo-first"),
        Stage("second", onFail: "undo-second"),
        Stage("undo-second", undo: true),
        Stage("undo-first", undo: true, reads: new[] { "first", "second" }),
        Stage("report"),
    };

    [Test]
    public void A_run_without_a_failure_skips_the_undo_stages()
    {
        var state = Pass(Pass(Start(TwoChanges)));
        state.CurrentStageId.Should().Be("report");
        Pass(state).TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
        Pass(Start(Stage("a", onFail: "u"), Stage("u", undo: true))).TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
    }

    [Test]
    public void A_failure_runs_the_undo_stages_in_order_and_ends_as_failed_and_undone()
    {
        var state = Break(Pass(Start(TwoChanges)));
        state.CurrentStageId.Should().Be("undo-second");
        state = Pass(state);
        state.CurrentStageId.Should().Be("undo-first");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("first", "second");

        state = Pass(state);
        var end = CatalogFlowPolicy.TerminalDirective(state);
        end.Kind.Should().Be(DesktopDirectiveKinds.Escalate);
        end.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonFailedAndUndone);
        end.Message.Should().Contain("'second'").And.Contain("stage_failed");
        CatalogFlowPolicy.RunOutcomeOf(state).Should().Be("escalated");
    }

    [Test]
    public void A_failure_in_the_first_change_undoes_only_that_one()
    {
        var state = Break(Start(TwoChanges));
        state.CurrentStageId.Should().Be("undo-first");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal(new[] { "first" }, "\"second\" never ran, and the undo must not be stopped for that");
    }

    [Test]
    public void The_budget_does_not_say_the_next_stage_ran()
    {
        var state = Pass(Start(1, Stage("a", onFail: "u"), Stage("b", onFail: "u"), Stage("u", undo: true, reads: new[] { "a", "b" })));
        state.CurrentStageId.Should().Be("u");
        state.StagesWithResult.Should().Equal("a");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("a");
    }

    [Test]
    public void Retries_come_before_undo()
    {
        var state = Break(Start(Stage("a", onFail: "u", retries: 1), Stage("u", undo: true)));
        state.CurrentStageId.Should().Be("a");
        Break(state).CurrentStageId.Should().Be("u");
    }

    [Test]
    public void A_failed_undo_stops_and_names_both_stages()
    {
        var end = CatalogFlowPolicy.TerminalDirective(Break(Break(Start(TwoChanges))));
        end.Kind.Should().Be(DesktopDirectiveKinds.Escalate);
        end.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);
        end.Message.Should().Contain("'first'").And.Contain("'undo-first'");
    }

    [Test]
    public void A_refused_action_ends_without_undo_and_a_blocked_one_undoes()
    {
        var start = Start(TwoChanges);
        var denied = Send(start, WaitForDesktopStepActivity.OutcomeDenied, ReceiptStatus.Failed, ActionOutcome.Denied);
        denied.IsTerminal.Should().BeTrue();
        denied.ReasonCode.Should().Be("blocked");

        Send(start, WaitForDesktopStepActivity.OutcomeBlocked, ReceiptStatus.Blocked).CurrentStageId.Should().Be("undo-first");
    }

    [Test]
    public void A_no_before_a_stage_starts_ends_without_undo()
    {
        var state = Start(Stage("a", onFail: "u", approval: "sample.apply"), Stage("u", undo: true));
        var end = CatalogFlowPolicy.ApplyHumanResponse(state, timedOut: false, choice: "decline", DesktopLoopSettle.ByPerson);
        end.TerminalKind.Should().Be(DesktopDirectiveKinds.NotDelivered);
    }

    [TestCase(false, "approval_declined")]
    [TestCase(true, "wait_expired")]
    public void A_gate_after_a_change_can_lead_to_undo(bool expired, string reason)
    {
        var state = Pass(Start(
            Stage("change", onFail: "u"), Stage("keep", onFail: "u", kind: CatalogStageKinds.Gate), Stage("u", undo: true)));
        var declined = CatalogFlowPolicy.ApplyHumanResponse(state, expired, expired ? null : "decline", expired ? DesktopLoopSettle.ByUnknown : DesktopLoopSettle.ByPerson);
        declined.CurrentStageId.Should().Be("u");
        declined.FailedReasonCode.Should().Be(reason);

        CatalogFlowPolicy.ApplyHumanResponse(state, false, "Approve", DesktopLoopSettle.ByPerson).TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
    }

    [Test]
    public void Refusing_the_undo_is_reported_as_undo_failed()
    {
        var state = Break(Start(Stage("a", onFail: "u"), Stage("u", undo: true, approval: "sample.undo")));
        CatalogFlowPolicy.IsAwaitingApproval(state).Should().BeTrue();
        CatalogFlowPolicy.ApplyHumanResponse(state, false, "decline", DesktopLoopSettle.ByPerson).ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);
    }

    [Test]
    public void The_step_budget_does_not_cut_an_undo_short()
    {
        var state = Break(Start(1, Stage("a", onFail: "u1"), Stage("u1", undo: true), Stage("u2", undo: true)));
        state = Pass(Pass(state));
        state.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    [Test]
    public void A_step_that_ran_on_the_last_of_the_budget_is_still_undone()
    {
        var stages = new[] { Stage("a"), Stage("b", onFail: "u"), Stage("c"), Stage("u", undo: true) };
        Break(Pass(Start(2, stages))).CurrentStageId.Should().Be("u");

        // "b" changed something and "c" can no longer run.
        var stopped = Pass(Pass(Start(2, stages)));
        stopped.CurrentStageId.Should().Be("u");
        stopped.FailedReasonCode.Should().Be("step_budget_exhausted");
    }

    [Test]
    public void The_budget_stops_before_the_next_step_and_never_before_a_gate()
    {
        Pass(Start(1, Stage("a"), Stage("b"))).ReasonCode.Should().Be("step_budget_exhausted");
        Pass(Start(1, Stage("a"))).TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);

        var gate = Pass(Start(1, Stage("a"), Stage("ok", kind: CatalogStageKinds.Gate), Stage("b")));
        gate.CurrentStageId.Should().Be("ok");
        CatalogFlowPolicy.ApplyHumanResponse(gate, false, "approve", DesktopLoopSettle.ByPerson).ReasonCode.Should().Be("step_budget_exhausted");
    }

    [Test]
    public void An_action_still_waiting_for_approval_is_not_done()
    {
        var start = Start(TwoChanges);
        var waiting = Send(start, WaitForDesktopStepActivity.OutcomeNeedsApproval, ReceiptStatus.Succeeded, ActionOutcome.NeedsApproval);
        waiting.TerminalKind.Should().Be(DesktopDirectiveKinds.Escalate);
        waiting.ReasonCode.Should().Be("approval_missing");

        Send(Break(start), WaitForDesktopStepActivity.OutcomeNeedsApproval, ReceiptStatus.Succeeded, ActionOutcome.NeedsApproval)
            .ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);
    }

    [TestCase(null, CatalogFlowPolicy.ReasonUndoFailed)]
    [TestCase(ActionOutcome.Done, CatalogFlowPolicy.ReasonFailedAndUndone)]
    public void An_undo_action_must_be_confirmed(ActionOutcome? action, string reason)
    {
        var undo = Stage("u", undo: true, kind: CatalogStageKinds.Bookkeeping) with { ActionKey = "sample.undo" };
        var state = Break(Start(Stage("a", onFail: "u"), undo));
        CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
                BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = action }))
            .ReasonCode.Should().Be(reason);
    }

    [Test]
    public void A_wrong_role_an_unreadable_receipt_and_a_used_up_revision_all_lead_to_undo()
    {
        var start = Start(TwoChanges);
        CatalogFlowPolicy.Advance(start, WaitForDesktopStepActivity.OutcomeSucceeded, "not json").CurrentStageId.Should().Be("undo-first");
        CatalogFlowPolicy.Advance(start, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded })).CurrentStageId.Should().Be("undo-first");

        var looping = CatalogFlowPolicy.Initial("sample", JsonSerializer.Serialize(new CatalogFlowSpec
        {
            MaxReviseRounds = 0,
            Stages = new() { Stage("a"), Stage("b", onFail: "u", onRevise: "a"), Stage("u", undo: true) },
        }));
        var revised = Send(Pass(looping), WaitForDesktopStepActivity.OutcomeNeedsRevision, ReceiptStatus.NeedsRevision);
        revised.CurrentStageId.Should().Be("u");
        revised.FailedReasonCode.Should().Be("revise_cap_reached");
    }

    [Test]
    public void The_failure_survives_storing_the_state()
    {
        var state = Break(Start(TwoChanges));
        var restored = CatalogFlowPolicy.Deserialize(CatalogFlowPolicy.Serialize(state));
        Pass(restored).ReasonCode.Should().Be(CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    [Test]
    public void Spec_refuses_broken_failure_routes()
    {
        Problems(Stage("a", onFail: "nope")).Should().ContainSingle(e => e.Contains("does not match any stage_id"));
        Problems(Stage("a"), Stage("b", onFail: "a")).Should().ContainSingle(e => e.Contains("must name a later stage"));
        Problems(Stage("a", onFail: "b"), Stage("b")).Should().ContainSingle(e => e.Contains("a stage with only_on_fail"));
        Problems(Stage("a"), Stage("u", undo: true)).Should().ContainSingle(e => e.Contains("no on_fail leads to it"));
        Problems(Stage("a", onFail: "u"), Stage("u", onFail: "v", undo: true), Stage("v", undo: true))
            .Should().ContainSingle(e => e.Contains("cannot have on_fail"));
        Problems(Stage("a", onFail: "u"), Stage("u", undo: true, onRevise: "a"))
            .Should().ContainSingle(e => e.Contains("cannot cross"));
        Problems(Stage("a", onFail: "u"), Stage("u", undo: true), Stage("b", reads: "u"))
            .Should().ContainSingle(e => e.Contains("runs only after a failure"));
        Problems(Stage("a", onFail: "u"), Stage("u", undo: true), Stage("b", onFail: "v"), Stage("v", undo: true, reads: "u"))
            .Should().ContainSingle(e => e.Contains("belongs to another undo"));
        Problems(TwoChanges).Should().BeEmpty();
    }

    [Test]
    public void The_spec_needs_engine_4_and_uses_the_shared_format()
    {
        var spec = JsonSerializer.Serialize(new CatalogFlowSpec { Stages = TwoChanges.ToList() });
        spec.Should().Contain("\"on_fail\":{\"goto\":\"undo-first\"}").And.Contain("\"only_on_fail\":true");
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(4);
        JsonSerializer.Serialize(new CatalogFlowSpec { Stages = new() { Stage("a") } }).Should().NotContain("on_fail");
    }
}
