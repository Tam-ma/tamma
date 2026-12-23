using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>routes</c>, <c>result</c>, <c>loops</c>, <c>outcomes</c>, gate <c>choices</c> and <c>finally</c>: how a run moves.</summary>
[TestFixture]
public class BrainCellRoutesTests
{
    // ── Small made-up flows, written the way a flow file is ─────────────

    /// <summary>A stage: <c>a</c> plus the JSON fields to add. No retries unless the fields say so.</summary>
    internal static string S(string id, string fields = "", string kind = "work")
    {
        var stage = new JsonObject { ["stage_id"] = id, ["title"] = id, ["role"] = "developer", ["kind"] = kind, ["max_retries"] = 0 };
        foreach (var (key, value) in JsonNode.Parse("{" + fields + "}")!.AsObject()) stage[key] = value?.DeepClone();
        return stage.ToJsonString();
    }

    internal static string Gate(string id, string fields = "") => S(id, fields, "gate");
    internal static string Flow(string top, params string[] stages) => $"{{{top}{(top.Length > 0 ? "," : "")}\"stages\":[{string.Join(",", stages)}]}}";

    private static CatalogFlowState Start(string top, params string[] stages) => CatalogFlowPolicy.Initial("sample", Flow(top, stages));

    /// <summary>Every state is saved and read back between steps, as a restart would.</summary>
    private static CatalogFlowState Stored(CatalogFlowState s)
    {
        var json = CatalogFlowPolicy.Serialize(s);
        var read = CatalogFlowPolicy.Deserialize(json);
        CatalogFlowPolicy.Serialize(read).Should().Be(json);
        return read;
    }

    internal static CatalogFlowState Send(CatalogFlowState s, string outcome, ReceiptStatus status, string? result = null, ActionOutcome? action = null)
        => Stored(CatalogFlowPolicy.Advance(s, outcome, BrainCellWire.Serialize(new StepReceipt
        {
            Status = status, ExecutedRole = BrainRole.Developer, Result = result, ActionOutcome = action,
        })));

    private static CatalogFlowState Pass(CatalogFlowState s, string? result = null) => Send(s, WaitForDesktopStepActivity.OutcomeSucceeded, ReceiptStatus.Succeeded, result);
    private static CatalogFlowState Break(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeFailed, ReceiptStatus.Failed);
    private static CatalogFlowState Block(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeBlocked, ReceiptStatus.Blocked);
    private static CatalogFlowState Deny(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeDenied, ReceiptStatus.Failed, action: ActionOutcome.Denied);
    private static CatalogFlowState Pending(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeNeedsApproval, ReceiptStatus.Succeeded, action: ActionOutcome.NeedsApproval);
    private static CatalogFlowState Revise(CatalogFlowState s) => Send(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, ReceiptStatus.NeedsRevision);
    private static CatalogFlowState Answer(CatalogFlowState s, string choice) => Stored(CatalogFlowPolicy.ApplyHumanResponse(s, false, choice, DesktopLoopSettle.ByPerson));
    private static CatalogFlowState Expire(CatalogFlowState s) => Stored(CatalogFlowPolicy.ApplyHumanResponse(s, true, null, DesktopLoopSettle.ByUnknown));

    private static void Ended(CatalogFlowState s, string kind, string? reason)
    {
        s.IsTerminal.Should().BeTrue($"the run is at '{s.CurrentStageId}'");
        s.TerminalKind.Should().Be(kind);
        s.ReasonCode.Should().Be(reason);
    }

    private static string[] Offered(CatalogFlowState s)
        => JsonNode.Parse(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson)!.AsArray().Select(o => o!["id"]!.GetValue<string>()).ToArray();

    // ── Results and simple routes ───────────────────────────────────────

    private static readonly string Sort = S("sort", """
        "result": ["ready", "unclear", "nothing", "stop", "no"],
        "routes": { "ready": "next", "unclear": {"goto": "ask"}, "nothing": {"end": "empty"}, "stop": "halt", "no": "escalate" }
        """);
    private const string Outcomes = """ "outcomes": {"empty": "complete", "declined": "escalate"} """;

    private static CatalogFlowState Sorting() => Start(Outcomes, Sort, S("work"), S("ask", """ "routes": {"pass": {"end": "declined"}} """));

    [Test]
    public void A_result_picks_the_route()
    {
        Pass(Sorting(), "ready").CurrentStageId.Should().Be("work");
        var ask = Pass(Sorting(), "unclear");
        ask.CurrentStageId.Should().Be("ask");
        Ended(Pass(ask), DesktopDirectiveKinds.Escalate, "declined");
        Ended(Pass(Sorting(), "nothing"), DesktopDirectiveKinds.Complete, "empty");
        Ended(Pass(Sorting(), "stop"), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonHalted);
        Ended(Pass(Sorting(), "no"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonEscalated);
    }

    [Test]
    public void Going_past_the_last_stage_and_complete_both_end_as_completed()
    {
        Ended(Pass(Start("", S("a", """ "routes": {"pass": "next"} """))), DesktopDirectiveKinds.Complete, null);
        Ended(Pass(Start("", S("a", """ "result": ["x", "y"], "routes": {"x": "complete", "y": "next"} """), S("b")), "x"), DesktopDirectiveKinds.Complete, null);
    }

    [TestCase("other")]
    [TestCase(null)]
    public void A_result_the_stage_did_not_declare_is_a_failed_attempt(string? result)
    {
        var state = Start("", S("a", """ "result": ["x"], "max_retries": 1, "routes": {"x": "next"} """));
        state = Pass(state, result);
        state.CurrentStageId.Should().Be("a");
        state.IsTerminal.Should().BeFalse("one retry is left");
        var end = Pass(state, result);
        Ended(end, DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
        end.Message.Should().NotContain("other");

        Ended(Pass(Start("", S("a", """ "routes": {"pass": "next"} """)), "x"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
    }

    [Test]
    public void Results_do_not_hide_a_revision_or_a_failure()
    {
        var state = Start("", S("a", """ "result": ["x"], "routes": {"x": "next"} """));
        Ended(Send(state, WaitForDesktopStepActivity.OutcomeFailed, ReceiptStatus.Failed, "x"), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Send(state, WaitForDesktopStepActivity.OutcomeNeedsRevision, ReceiptStatus.NeedsRevision, "x"), DesktopDirectiveKinds.Escalate, "needs_revision");
    }

    [Test]
    public void The_receipt_keeps_a_well_formed_result_only()
    {
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Result = "ready" }).Should().Contain("\"result\":\"ready\"");
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Result = "Some private text" }).Should().NotContain("private");
    }

    [TestCase("a", true)]
    [TestCase("a-b_9", true)]
    [TestCase("abcdefghijklmnopqrstuvwxyz012345", true)]
    [TestCase("abcdefghijklmnopqrstuvwxyz0123456", false)]
    [TestCase("A", false)]
    [TestCase("9a", false)]
    [TestCase("a b", false)]
    [TestCase("a\n", false)]
    [TestCase("", false)]
    public void Ids_are_closed(string id, bool valid) => CatalogIds.IsValid(id).Should().Be(valid);

    // ── Failure keys ────────────────────────────────────────────────────

    [Test]
    public void Failed_can_recover_on_a_normal_stage_after_the_retries()
    {
        var state = Start("", S("a", """ "max_retries": 1, "routes": {"failed": {"goto": "fix"}} """), S("b"), S("fix"));
        state = Break(state);
        state.CurrentStageId.Should().Be("a");
        state = Break(state);
        state.CurrentStageId.Should().Be("fix");
        Ended(Pass(state), DesktopDirectiveKinds.Complete, null);
    }

    [Test]
    public void Failed_can_go_to_an_undo_stage_in_either_spelling()
    {
        foreach (var fields in new[] { """ "routes": {"failed": {"goto": "u"}} """, """ "on_fail": {"goto": "u"}, "routes": {"pass": "next"} """ })
        {
            var state = Start("", S("a", fields), S("b"), S("u", """ "only_on_fail": true """));
            Ended(Pass(Pass(state)), DesktopDirectiveKinds.Complete, null);
            state = Break(state);
            state.CurrentStageId.Should().Be("u");
            Ended(Pass(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
            Ended(Break(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonUndoFailed);
        }
    }

    [Test]
    public void An_undo_that_goes_on_after_a_failure_still_ends_as_undo_failed()
    {
        var state = Break(Start("", S("a", """ "routes": {"failed": {"goto": "u"}} """),
            S("u", """ "only_on_fail": true, "routes": {"failed": "next", "blocked": "halt"} """), S("v", """ "only_on_fail": true """)));
        Ended(Block(state), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonUndoFailed);
        state = Break(state);
        state.CurrentStageId.Should().Be("v");
        Ended(Pass(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonUndoFailed);
    }

    [Test]
    public void Revise_uses_a_retry_then_failed_unless_it_has_its_own_route()
    {
        var plain = Start("", S("a", """ "max_retries": 1, "routes": {"pass": "next"} """));
        Ended(Revise(Revise(plain)), DesktopDirectiveKinds.Escalate, "needs_revision");

        var routed = Start(""" "loops": {"redo": {"max": 1}} """, S("a"),
            S("b", """ "max_retries": 5, "routes": {"revise": {"goto": "a", "loop": "redo"}} """));
        var again = Revise(Pass(routed));
        again.CurrentStageId.Should().Be("a");
        Ended(Revise(Pass(again)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonLoopCap);
    }

    /// <summary>A step that edits is sent back by the checks or by the review, and reads both.</summary>
    private static string[] SentBack(string fix = "") => new[]
    {
        S("fix", """ "allowed_tools": ["read", "bash"], "reads_stages": ["checks", "review"] """ + fix),
        S("checks", """ "routes": {"revise": {"goto": "fix", "loop": "redo"}} """),
        S("review", """ "output": {"report": {"issues": {"count": true}}}, "routes": {"revise": {"goto": "fix", "loop": "redo"}} """),
    };
    private const string Redo = """ "loops": {"redo": {"max": 3}} """;

    [Test]
    public void A_step_that_edits_reads_why_it_was_sent_back()
    {
        var state = Start(Redo, SentBack());
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().BeNull("nothing has sent it back yet");

        state = Revise(Pass(state));
        state.CurrentStageId.Should().Be("fix");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal(new[] { "checks" }, "the review has not run");

        state = Revise(Pass(Pass(state)));
        state.CurrentStageId.Should().Be("fix");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("checks", "review");
    }

    [Test]
    public void A_failed_check_that_sends_the_run_back_can_be_read()
    {
        var state = Break(Pass(Start(Redo,
            S("fix", """ "allowed_tools": ["read", "bash"], "reads_stages": ["checks"] """),
            S("checks", """ "routes": {"failed": {"goto": "fix", "loop": "redo"}} """))));
        state.CurrentStageId.Should().Be("fix");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("checks");
    }

    [Test]
    public void What_a_step_cannot_do_without_must_still_always_be_there()
    {
        const string because = "can be skipped on the way here";
        CatalogFlowPolicy.ValidateSpec(Flow(Redo, SentBack())).Should().BeEmpty();
        CatalogFlowPolicy.ValidateSpec(Flow(Redo, SentBack(""", "brief": {"fill": "Fix {review.issues} issues"} """)))
            .Should().ContainSingle(e => e.Contains(because)).Which.Should().Contain("'review'");
        CatalogFlowPolicy.ValidateSpec(Flow(Redo,
                S("fix", """ "allowed_tools": ["read", "bash"], "reads_stages": ["review"], "routes": {"pass": {"ask": {"questions_from": {"stage": "review", "field": "questions"}, "choices": {"go": "next"}}}} """),
                S("review", """ "output": {"local": {"questions": {"max_items": 5}}}, "routes": {"revise": {"goto": "fix", "loop": "redo"}} """)))
            .Should().ContainSingle().Which.Should().Contain(because);
        // The end of a run may come before the later stage.
        CatalogFlowPolicy.ValidateSpec(Flow("",
                S("cleanup", """ "finally": true, "allowed_tools": ["read", "bash"], "reads_stages": ["review"] """), S("work"), S("review")))
            .Should().ContainSingle().Which.Should().Contain(because);
        CatalogFlowPolicy.ValidateSpec(Flow(Redo, SentBack(""", "after": [{"type": "git_action", "key": "push"}] """)))
            .Should().Contain(e => e.Contains(because));
    }

    [Test]
    public void A_refused_action_ends_without_undo_unless_the_flow_routes_it()
    {
        const string undo = """ "only_on_fail": true """;
        Ended(Deny(Start("", S("a", """ "routes": {"failed": {"goto": "u"}} """), S("u", undo))), DesktopDirectiveKinds.Escalate, "blocked");
        Deny(Pass(Start("", S("a"), S("b", """ "routes": {"denied": {"goto": "u"}} """), S("u", undo)))).CurrentStageId.Should().Be("u");
    }

    // ── Loops ───────────────────────────────────────────────────────────

    private static CatalogFlowState Mending() => Pass(Start(""" "loops": {"check": {"max": 2}, "rethink": {"max": 1}} """,
        S("guess"), S("mend"), S("test", """
            "result": ["green", "red", "flaky"],
            "routes": { "green": "next", "flaky": {"goto": "mend", "loop": "check"},
                        "red": {"goto": "mend", "loop": "check", "else": {"goto": "guess", "loop": "rethink", "else": "ask"}} }
            """)));

    [Test]
    public void Two_routes_share_one_loop_and_the_else_chain_takes_over_at_its_cap()
    {
        var state = Pass(Mending());
        state = Pass(Pass(state, "flaky"));
        state = Pass(Pass(state, "red"));
        state.LoopCounts.Should().Equal(new Dictionary<string, int> { ["check"] = 2 });

        state = Pass(state, "red");
        state.CurrentStageId.Should().Be("guess");
        state = Pass(Pass(state));
        state.CurrentStageId.Should().Be("test");

        state = Pass(state, "red");
        state.PendingAsk.Should().NotBeNull("both loops are used up");
        Offered(state).Should().Equal("retry", "abort");
    }

    [Test]
    public void A_cap_without_an_else_fails_the_stage_for_good()
    {
        var state = Pass(Mending());
        for (var i = 0; i < 2; i++) state = Pass(Pass(state, "flaky"));
        Ended(Pass(state, "flaky"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonLoopCap);

        var undone = Start(""" "loops": {"l": {"max": 1}} """, S("a", """ "result": ["again"], "routes": {"again": {"goto": "a", "loop": "l"}, "failed": {"goto": "u"}} """),
            S("u", """ "only_on_fail": true """));
        undone = Pass(Pass(undone, "again"), "again");
        undone.CurrentStageId.Should().Be("u");
        undone.FailedReasonCode.Should().Be(CatalogFlowPolicy.ReasonLoopCap);
    }

    [Test]
    public void A_failed_route_at_its_own_cap_ends_the_run()
    {
        var state = Start(""" "loops": {"l": {"max": 1}} """, S("a", """ "routes": {"failed": {"goto": "a", "loop": "l"}} """));
        state = Break(state);
        state.IsTerminal.Should().BeFalse();
        Ended(Break(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonLoopCap);
    }

    [Test]
    public void The_step_budget_caps_a_run_whatever_its_loops_allow()
    {
        var state = Start(""" "max_steps": 3, "loops": {"l": {"max": 10}} """, S("a", """ "result": ["again"], "routes": {"again": {"goto": "a", "loop": "l"}} """));
        for (var i = 0; i < 2; i++) state = Pass(state, "again");
        Ended(Pass(state, "again"), DesktopDirectiveKinds.Halt, "step_budget_exhausted");
    }

    [TestCase(""" {"goto": "u"} """)]
    [TestCase(""" {"ask": {"choices": {"retry": "retry", "undo": {"goto": "u"}}}} """)]
    public void The_step_budget_leads_to_the_undo_and_does_not_cut_it_short(string failed)
    {
        var state = Start(""" "max_steps": 1 """, S("a", $$""" "routes": {"failed": {{failed}} } """), S("b"),
            S("u", """ "only_on_fail": true """), S("v", """ "only_on_fail": true """));
        state = Pass(state);
        state.CurrentStageId.Should().Be("u");
        state.StagesWithResult.Should().Equal(new[] { "a" }, "b never ran");
        Ended(Pass(Pass(state)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    // ── Asking a person ─────────────────────────────────────────────────

    private static CatalogFlowState Asking(string failed = "\"ask\"") => Start(""" "loops": {"check": {"max": 1}} """,
        S("plan"), S("a", $$""" "max_retries": 1, "routes": {"failed": {{failed}} } """), S("b"));

    [Test]
    public void Ask_pauses_with_a_closed_reason_and_retry_gives_every_attempt_back()
    {
        var state = Break(Break(Pass(Asking())));
        CatalogFlowPolicy.IsAwaitingApproval(state).Should().BeTrue();
        CatalogFlowPolicy.StepJsonFor(state).Should().BeNull();
        var wait = CatalogFlowPolicy.PendingApprovalOf(state)!;
        (wait.WaitKind, wait.ReasonCode, wait.StageId).Should().Be(("escalation", "stage_failed", "a"));

        state = Answer(state, "retry");
        state.CurrentStageId.Should().Be("a");
        CatalogFlowPolicy.StepJsonFor(state).Should().NotBeNull();
        state = Break(state);
        state.PendingAsk.Should().BeNull("a full retry is left");
        state = Break(state);
        CatalogFlowPolicy.PendingApprovalOf(state)!.WaitId.Should().NotBe(wait.WaitId);

        Ended(Answer(state, "abort"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonAborted);
    }

    [Test]
    public void One_attempt_asks_again_at_the_next_failure()
    {
        var state = Break(Break(Pass(Asking(""" {"ask": {"reason": "stuck", "choices": {"retry": {"retry": {"attempts": 1}}, "abort": "escalate"}}} """))));
        CatalogFlowPolicy.PendingApprovalOf(state)!.ReasonCode.Should().Be("stuck");
        state = Answer(state, "retry");
        state.PendingAsk.Should().BeNull();
        Break(state).PendingAsk.Should().NotBeNull();
        Pass(state).CurrentStageId.Should().Be("b");
    }

    [Test]
    public void A_custom_choice_can_go_back_and_reset_a_loop()
    {
        const string ask = """ {"ask": {"choices": {"replan": {"goto": "plan", "loop": "check", "reset": ["check"]}, "go-on": "next", "undo": "halt"}}} """;
        var state = Pass(Asking(ask));
        for (var i = 0; i < 3; i++)
        {
            state = Break(state);
            if (state.PendingAsk is null) state = Break(state);
            state = Answer(state, "REPLAN");
            state.CurrentStageId.Should().Be("plan");
            state.LoopCounts.Should().Equal(new Dictionary<string, int> { ["check"] = 1 });
            state = Pass(state);
        }
        state = Break(state);
        Answer(state, "go-on").CurrentStageId.Should().Be("b");
        Ended(Answer(state, "undo"), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
    }

    [Test]
    public void A_run_a_person_stops_is_cancelled_and_one_the_flow_stops_is_halted()
    {
        const string loops = """ "loops": {"l": {"max": 1}} """;
        var asked = Break(Start(loops, S("a", """
            "max_retries": 0, "routes": {"failed": {"ask": {"choices": {"stop": "halt", "again": {"goto": "a", "loop": "l", "else": "halt"}}}}}
            """), S("f", """ "finally": true """)));
        Ended(Pass(Answer(asked, "stop")), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
        // The person asked for another try. That there is none left is the flow's rule.
        var capped = Answer(Break(Answer(asked, "again")), "again");
        Ended(Pass(capped), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonHalted);
        Ended(Pass(Stored(CatalogFlowPolicy.ApplyHumanResponse(asked, true, null, DesktopLoopSettle.ByUnknown))), DesktopDirectiveKinds.Halt, "wait_expired");

        var gate = Start("", Gate("g", """ "choices": {"go": "Go", "stop": "Stop"}, "routes": {"go": "next", "stop": "halt"} """), S("b"));
        Ended(Answer(gate, "stop"), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
        // A plain "no" is a declined approval, wherever the flow sends it.
        Ended(Answer(Start("", Gate("g", """ "routes": {"denied": "halt"} """), S("b")), "decline"), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonHalted);
    }

    [Test]
    public void A_reset_does_not_happen_when_the_route_is_not_taken()
    {
        var state = Start(""" "loops": {"x": {"max": 1}, "y": {"max": 1}} """, S("a", """ "result": ["again", "on"], "routes": {"again": {"goto": "a", "loop": "y"}, "on": "next"} """),
            Gate("g", """ "choices": {"back": "Back"}, "routes": {"back": {"goto": "a", "loop": "x", "reset": ["y"], "else": "retry"}} """))
            with { StageIndex = 1, LoopCounts = new() { ["x"] = 1, ["y"] = 1 } };
        Answer(state, "back").LoopCounts.Should().Equal(new Dictionary<string, int> { ["x"] = 1, ["y"] = 1 });
    }

    [Test]
    public void An_answer_that_was_not_offered_asks_again()
    {
        var state = Break(Break(Pass(Asking())));
        var same = Answer(state, "approve");
        same.PendingAsk.Should().Be(state.PendingAsk);
        CatalogFlowPolicy.PendingApprovalOf(same)!.WaitId.Should().NotBe(CatalogFlowPolicy.PendingApprovalOf(state)!.WaitId);
    }

    [Test]
    public void An_expired_ask_stops_the_run_after_the_undo_the_stage_has()
    {
        Ended(Expire(Break(Break(Pass(Asking())))), DesktopDirectiveKinds.Halt, "wait_expired");

        var state = Expire(Block(Start("", S("a", """ "routes": {"failed": {"goto": "u"}} """), S("u", """ "only_on_fail": true """))));
        state.CurrentStageId.Should().Be("u");
        Ended(Pass(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    [Test]
    public void Blocked_asks_by_default()
    {
        var state = Block(Start("", S("a", """ "routes": {"pass": "next"} """)));
        CatalogFlowPolicy.PendingApprovalOf(state)!.ReasonCode.Should().Be("blocked");
        Ended(Pass(Answer(state, "retry")), DesktopDirectiveKinds.Complete, null);
    }

    [Test]
    public void An_action_that_needs_approval_asks_for_it_and_never_counts_as_done()
    {
        var state = Pending(Start("", S("a", """ "routes": {"failed": {"goto": "u"}} """), S("u", """ "only_on_fail": true """)));
        CatalogFlowPolicy.PendingApprovalOf(state)!.WaitKind.Should().Be("action_approval");
        Offered(state).Should().Equal("approve", "deny");
        Ended(Answer(state, "deny"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Expire(state), DesktopDirectiveKinds.Halt, "wait_expired");

        var again = Answer(state, "approve");
        again.CurrentStageId.Should().Be("a");
        Pending(again).PendingAsk.Should().NotBeNull();
        Ended(Pass(again), DesktopDirectiveKinds.Complete, null);

        Ended(Answer(Pending(Start(Outcomes, S("a", """ "routes": {"denied": {"end": "declined"}} """))), "deny"), DesktopDirectiveKinds.Escalate, "declined");

        var blocked = Send(again, WaitForDesktopStepActivity.OutcomeBlocked, ReceiptStatus.Blocked, action: ActionOutcome.NeedsApproval);
        Offered(blocked).Should().Equal("approve", "deny");
    }

    // ── Gates ───────────────────────────────────────────────────────────

    [Test]
    public void A_gate_offers_its_own_choices_with_fixed_labels()
    {
        var gate = Pass(Start(Outcomes + """, "loops": {"redo": {"max": 1}} """, S("plan"), Gate("confirm", """
            "choices": {"yes": "Go ahead", "edit": "Change the plan", "stop": "Stop", "again": "Ask me again"},
            "routes": {"yes": "next", "edit": {"goto": "plan", "loop": "redo"}, "stop": {"end": "declined"}, "again": "retry", "timed_out": {"end": "declined"}}
            """), S("do")));
        var wait = CatalogFlowPolicy.PendingApprovalOf(gate)!;
        wait.OptionsJson.Should().Contain("\"yes\"").And.Contain("Go ahead");
        Offered(gate).Should().Equal("yes", "edit", "stop", "again");

        Answer(gate, "yes").CurrentStageId.Should().Be("do");
        Ended(Answer(gate, "stop"), DesktopDirectiveKinds.Escalate, "declined");
        Ended(Expire(gate), DesktopDirectiveKinds.Escalate, "declined");
        CatalogFlowPolicy.PendingApprovalOf(Answer(gate, "again"))!.WaitId.Should().NotBe(wait.WaitId);
        Answer(gate, "approve").CurrentStageId.Should().Be("confirm", "approve was not offered");

        var edited = Pass(Answer(gate, "edit"));
        edited.CurrentStageId.Should().Be("confirm");
        Ended(Answer(edited, "edit"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonLoopCap);
    }

    [Test]
    public void A_plain_gate_keeps_approve_and_decline()
    {
        var gate = Start("", Gate("g", """ "routes": {"pass": "next"} """), S("b"));
        Offered(gate).Should().Equal("approve", "decline");
        Answer(gate, "approve").CurrentStageId.Should().Be("b");
        Ended(Answer(gate, "decline"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Expire(gate), DesktopDirectiveKinds.Escalate, "wait_expired");
    }

    [Test]
    public void A_gate_after_a_change_can_lead_to_undo()
    {
        var gate = Pass(Start("", S("a"), Gate("keep", """ "routes": {"failed": {"goto": "u"}} """), S("u", """ "only_on_fail": true """)));
        Answer(gate, "decline").FailedReasonCode.Should().Be("approval_declined");
        Expire(gate).FailedReasonCode.Should().Be("wait_expired");
    }

    [Test]
    public void An_unanswered_or_refused_approval_before_a_step_has_nothing_to_undo()
    {
        var state = Start("", S("a", """ "human_approval_action": "sample.apply", "routes": {"failed": {"goto": "u"}} """), S("u", """ "only_on_fail": true """));
        Ended(Expire(state), DesktopDirectiveKinds.Halt, "wait_expired");
        Ended(Answer(state, "decline"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Pass(Answer(state, "approve")), DesktopDirectiveKinds.Complete, null);
    }

    // ── finally ─────────────────────────────────────────────────────────

    private static CatalogFlowState Tidying(string top = "") => Start(top, S("a", """ "routes": {"failed": {"goto": "u"}} """),
        S("b"), S("tidy", """ "finally": true, "max_retries": 1, "reads_stages": ["b", "u"] """), S("u", """ "only_on_fail": true """), S("report", """ "finally": true """));

    [Test]
    public void Finally_runs_after_success_and_never_changes_the_ending()
    {
        var state = Pass(Tidying());
        state.CurrentStageId.Should().Be("b", "finally stages are not part of the list the run goes down");
        state = Pass(state);
        state.CurrentStageId.Should().Be("tidy");
        state.IsTerminal.Should().BeFalse();
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("b");
        Ended(Pass(Pass(state)), DesktopDirectiveKinds.Complete, null);

        state = Break(state);
        state.CurrentStageId.Should().Be("tidy", "it has a retry");
        foreach (var bad in new Func<CatalogFlowState, CatalogFlowState>[] { Break, Block, Deny, Pending })
        {
            var next = bad(state);
            next.CurrentStageId.Should().Be("report");
            var end = bad(next);
            Ended(end, DesktopDirectiveKinds.Complete, null);
            end.TerminalStageId.Should().Be("b");
        }
    }

    [Test]
    public void Finally_runs_after_a_failure_an_undo_and_the_budget()
    {
        var failed = Break(Pass(Tidying()));
        failed.CurrentStageId.Should().Be("tidy");
        Ended(Pass(Pass(failed)), DesktopDirectiveKinds.Escalate, "stage_failed");

        var undoing = Break(Tidying());
        undoing.CurrentStageId.Should().Be("u");
        Ended(Pass(Pass(Pass(undoing))), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
        Ended(Pass(Pass(Break(undoing))), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonUndoFailed);

        var spent = Pass(Start(""" "max_steps": 1 """, S("a"), S("b"), S("tidy", """ "finally": true """)));
        spent.CurrentStageId.Should().Be("tidy");
        Ended(Break(spent), DesktopDirectiveKinds.Halt, "step_budget_exhausted");

        Ended(Pass(Pass(Expire(Block(Pass(Tidying()))))), DesktopDirectiveKinds.Halt, "wait_expired");
    }

    [Test]
    public void A_client_that_never_comes_back_ends_the_run_at_once()
    {
        CatalogFlowState Gone(CatalogFlowState s) => CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeExpired, null);
        Ended(Gone(Tidying()), DesktopDirectiveKinds.Halt, "run_expired");
        Ended(Gone(Pass(Pass(Tidying()))), DesktopDirectiveKinds.Complete, null);
    }

    // ── Central rules no handler may skip ───────────────────────────────

    /// <summary>The checker refuses choices on an undo gate, so they are added to a run that is already there.</summary>
    [TestCase("\"next\"", CatalogFlowPolicy.ReasonFailedAndUndone)]
    [TestCase("\"complete\"", CatalogFlowPolicy.ReasonUndoFailed)]
    public void A_choice_inside_an_undo_never_completes_a_failed_run(string route, string reason)
    {
        var state = Break(Start("", S("a", """ "routes": {"failed": {"goto": "u"}} """), Gate("u", """ "only_on_fail": true """)));
        var gate = state.CurrentStage! with { Choices = new() { ["done"] = "Done" }, Routes = new() { ["done"] = JsonSerializer.Deserialize<CatalogRoute>(route)! } };
        state = Stored(state with { Spec = state.Spec with { Stages = new() { state.Spec.Stages[0], gate } } });
        Ended(Answer(state, "done"), DesktopDirectiveKinds.Escalate, reason);
    }

    [Test]
    public void A_run_with_a_failed_stage_cannot_finish_as_complete()
    {
        var state = Pass(Start("", S("a"), S("t", """ "finally": true """)));
        state.PendingEnd!.Kind.Should().Be(DesktopDirectiveKinds.Complete);
        Ended(Pass(state with { FailedStageId = "a", FailedReasonCode = "stage_failed" }), DesktopDirectiveKinds.Escalate, "stage_failed");
    }

    private static CatalogFlowState Acting(string fields = "") => Start("",
        S("act", """ "action_key": "sample.apply", "max_retries": 3, "result": ["ok"], "routes": {"ok": "next", "failed": {"goto": "fix"}} """ + fields, "bookkeeping"), S("fix"));

    /// <summary>Sends a succeeded receipt with the action done and result "ok", changed by the given JSON fields.</summary>
    private static CatalogFlowState Report(CatalogFlowState s, string fields, string outcome = WaitForDesktopStepActivity.OutcomeSucceeded)
    {
        var receipt = JsonNode.Parse(BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Result = "ok" }))!.AsObject();
        foreach (var (key, value) in JsonNode.Parse("{" + fields + "}")!.AsObject()) receipt[key] = value?.DeepClone();
        return Stored(CatalogFlowPolicy.Advance(s, outcome, receipt.ToJsonString()));
    }

    [TestCase("", WaitForDesktopStepActivity.OutcomeSucceeded, """ "result": "other" """)]
    [TestCase("", WaitForDesktopStepActivity.OutcomeSucceeded, """ "result": null """)]
    [TestCase("", WaitForDesktopStepActivity.OutcomeSucceeded, """ "executed_role": "developer" """)]
    [TestCase("", WaitForDesktopStepActivity.OutcomeFailed, """ "status": "failed" """)]
    [TestCase("", WaitForDesktopStepActivity.OutcomeNeedsRevision, """ "status": "needs_revision" """)]
    [TestCase(""", "proof_kind": "document" """, WaitForDesktopStepActivity.OutcomeSucceeded, "")]
    [TestCase(""", "proof_kind": "tests_passed" """, WaitForDesktopStepActivity.OutcomeSucceeded, """ "tests_passed": false """)]
    public void A_confirmed_action_is_never_sent_again_by_the_engine(string stage, string outcome, string receipt)
    {
        Report(Acting(stage), receipt, outcome).CurrentStageId.Should().Be("fix", "the action was done, so no retry may repeat it");
        var unconfirmed = receipt + (receipt.Length > 0 ? "," : "") + """ "action_outcome": null """;
        Report(Acting(stage), unconfirmed, outcome).CurrentStageId.Should().Be("act", "nothing says the action was done, so a retry is left");
    }

    [Test]
    public void An_undeclared_result_after_a_confirmed_action_says_so()
    {
        var end = Report(Start("", S("act", """ "action_key": "sample.apply", "max_retries": 3, "result": ["ok"], "routes": {"ok": "next"} """, "bookkeeping")), """ "result": "other" """);
        Ended(end, DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
    }

    [Test]
    public void An_ask_after_an_unanswered_approval_has_nothing_to_undo()
    {
        var state = Expire(Start("", S("a", """ "human_approval_action": "sample.apply", "routes": {"failed": {"goto": "u"}, "timed_out": "ask"} """),
            S("u", """ "only_on_fail": true """)));
        state.PendingAsk.Should().NotBeNull();
        Ended(Expire(state), DesktopDirectiveKinds.Halt, "wait_expired");
    }

    [Test]
    public void The_budget_does_not_undo_a_step_whose_action_was_refused()
    {
        CatalogFlowState Refused(string denied) => Deny(Start(""" "max_steps": 1 """, S("a", $$""" "routes": {"failed": {"goto": "u"}, "denied": {{denied}} } """), S("b"),
            S("u", """ "only_on_fail": true """)));
        Ended(Refused("\"next\""), DesktopDirectiveKinds.Halt, "step_budget_exhausted");
        Ended(Answer(Refused(""" {"ask": {"choices": {"go-on": "next"}}} """), "go-on"), DesktopDirectiveKinds.Halt, "step_budget_exhausted");
    }

    // ── Wire, state and dry runs ────────────────────────────────────────

    [Test]
    public void Endings_can_be_replayed_and_carry_closed_reasons()
    {
        var end = CatalogFlowPolicy.TerminalDirective(Pass(Sorting(), "nothing"));
        (end.Kind, end.ReasonCode, end.ReplayEnding).Should().Be((DesktopDirectiveKinds.Complete, "empty", true));
        var old = CatalogFlowPolicy.TerminalDirective(Pass(CatalogFlowPolicy.Initial("sample", Flow("", S("a")))));
        old.ReplayEnding.Should().BeFalse();
        DesktopStepMailbox.Serialize(old).Should().NotContainEquivalentOf("replay");
    }

    [Test]
    public void State_saved_by_engine_4_goes_on_as_before()
    {
        // As engine 4 wrote it: no routing fields, and the revise budget always there.
        const string saved = """
            {"workflowId":"sample","spec":{"workflow_id":"sample","max_steps":60,"max_revise_rounds":1,"stages":[
              {"stage_id":"a","title":"a","role":"developer","kind":"work","max_retries":0},
              {"stage_id":"b","title":"b","role":"developer","kind":"work","on_revise_stage":"a","on_fail":{"goto":"u"},"max_retries":0},
              {"stage_id":"u","title":"u","role":"developer","kind":"work","only_on_fail":true,"max_retries":0}]},
             "protocolVersion":"v3","stageIndex":1,"steps":1,"reviseRounds":0,"waitSeq":0,"currentStageApproved":false,"stagesWithResult":["a"],"attempts":{}}
            """;
        var state = Stored(CatalogFlowPolicy.Deserialize(saved));
        CatalogFlowPolicy.Serialize(state).Should().NotContainAny("loop", "pending", "undoFailed", "routes", "finally");

        var again = Revise(state);
        (again.CurrentStageId, again.ReviseRounds).Should().Be(("a", 1));
        Revise(Pass(again)).FailedReasonCode.Should().Be("revise_cap_reached");
        Block(state).CurrentStageId.Should().Be("u", "an old flow still undoes when blocked");
    }

    [Test]
    public void Routes_are_written_back_in_the_form_they_were_read()
    {
        const string route = """{"goto":"a","loop":"l","else":{"ask":{"choices":{"x":{"retry":{"attempts":1}},"y":{"goto":"a","loop":"l","reset":["m"]},"z":"retry"},"reason":"stuck"}}}""";
        foreach (var json in new[] { route, "\"next\"", "\"escalate\"", "\"halt\"", "\"ask\"", "{\"end\":\"done\"}", "{\"nonsense\":[1]}" })
            JsonSerializer.Serialize(JsonSerializer.Deserialize<CatalogRoute>(json, CatalogFlowPolicy.StateJson), CatalogFlowPolicy.StateJson).Should().Be(json);
        JsonSerializer.Serialize(JsonSerializer.Deserialize<CatalogRoute>("\"complete\"")).Should().Be("{\"end\":\"completed\"}");
    }
}
