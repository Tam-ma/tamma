using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A step repeated once per target (<c>for_each</c>, engine 7): what the checker takes, and where the run goes next.</summary>
[TestFixture]
public class BrainCellForEachTests
{
    private const string Writes = """ "allowed_tools": ["read", "bash"] """;
    private const string UndoFields = """ "only_on_fail": true, "allowed_tools": ["bash"] """;

    /// <summary>A stage that repeats once per target <paramref name="from"/> listed.</summary>
    internal static string Each(string id, string from, string fields = "", string more = "", string kind = "work")
        => S(id, $$""" "for_each": {"from_stage": "{{from}}"{{more}}}{{(fields.Length > 0 ? "," + fields : "")}} """, kind);

    private static IReadOnlyList<string> Problems(string top, params string[] stages) => CatalogFlowPolicy.ValidateSpec(Flow(top, stages));
    private static void Accepted(string top, params string[] stages) => Problems(top, stages).Should().BeEmpty();
    private static void Refused(string because, string top, params string[] stages) => Problems(top, stages).Should().Contain(e => e.Contains(because));

    // ── the checker: the field ──────────────────────────────────────────

    [TestCase("")]
    [TestCase(""", "max": 1""")]
    [TestCase(""", "max": 32, "mode": "sequential", "on_error": "stop" """)]
    public void The_field_names_an_earlier_stage(string more) => Accepted("", S("list"), Each("each", "list", Writes, more));

    [TestCase(""", "max": 0""", "max is 1 to 32")]
    [TestCase(""", "max": 33""", "max is 1 to 32")]
    [TestCase(""", "mode": "parallel" """, "mode is sequential")]
    [TestCase(""", "mode": null""", "mode is sequential")]
    [TestCase(""", "on_error": "continue" """, "on_error is stop")]
    [TestCase(""", "empty": "next" """, "JSON is invalid")]
    [TestCase(""", "max": "3" """, "JSON is invalid")]
    public void Other_values_are_refused(string more, string because) => Refused(because, "", S("list"), Each("each", "list", more: more));

    [Test]
    public void The_targets_come_from_an_earlier_stage_with_output()
    {
        Refused("does not match any stage_id", "", S("list"), Each("each", "other"));
        Refused("must be an earlier stage", "", Each("each", "each"));
        Refused("must be an earlier stage", "", Each("each", "list"), S("list"));
        Refused("is a gate, which has no output", "", S("a"), Gate("ok"), Each("each", "ok"));
        var problem = Problems("", S("Some text!"), Each("each", "Some text!")).Should().ContainSingle(e => e.Contains("is not a stage id")).Subject;
        problem.Should().NotContain("Some text");
    }

    [Test]
    public void Only_a_work_stage_with_a_step_of_its_own_repeats()
    {
        foreach (var kind in new[] { "gate", "review_vote", "bookkeeping" })
            Refused("for_each is only allowed on a work stage", "", S("list"), Each("each", "list", kind: kind));
        Refused("for_each cannot be used with sub_flow", "", S("list"), Sub("each", "sample-child", """ "for_each": {"from_stage": "list"} """));
        Refused("a finally stage cannot have for_each", "", S("list"), Each("each", "list", """ "finally": true """));
    }

    [Test]
    public void The_list_must_be_there_on_every_way()
    {
        const string skip = """ "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "each"}} """;
        Refused("can be skipped on the way here", "", S("a", skip), S("list"), Each("each", "list"));
        Accepted("", S("list"), S("a", skip), S("b"), Each("each", "list"));
        // Its own approval can be declined, and then it never ran.
        Refused("can be skipped on the way here", "", S("list", """ "human_approval_action": "sample.read", "routes": {"denied": {"goto": "each"}} """), Each("each", "list"));
        // A forward revision skips the stages in between, also without routes.
        Refused("can be skipped on the way here", "", S("a", """ "on_revise_stage": "each" """), S("list"), Each("each", "list"));
    }

    // ── the checker: undo and revision ──────────────────────────────────

    [Test]
    public void An_undo_repeats_over_the_stage_it_undoes_or_the_one_that_listed_the_targets()
    {
        const string fail = Writes + """, "on_fail": {"goto": "undo"} """;
        Accepted("", S("list"), Each("each", "list", fail), Each("undo", "each", UndoFields));
        Accepted("", S("list"), Each("each", "list", fail), Each("undo", "list", UndoFields));
        Refused("must name the for_each stage it undoes", "", S("other"), S("list"), Each("each", "list", fail), Each("undo", "other", UndoFields));
        Refused("must name the for_each stage it undoes", "", S("list"), Each("each", "list", fail), S("mark", UndoFields), Each("undo", "mark", UndoFields));
        // An earlier failure leads to the same undo, and then nothing was listed for it.
        Refused("can be skipped on the way here", "", S("list", """ "on_fail": {"goto": "undo"} """), S("mid", """ "on_fail": {"goto": "undo"} """),
            Each("each", "list", fail), Each("undo", "each", UndoFields));
        Refused("runs only after a failure", "", S("a", """ "on_fail": {"goto": "undo"} """), S("undo", UndoFields), Each("each", "undo"));
    }

    [Test]
    public void A_revision_never_repeats_targets_that_were_changed()
    {
        const string because = "cannot go back over a stage with for_each that changes something";
        Refused(because, "", S("list"), Each("each", "list", Writes), S("check", """ "on_revise_stage": "list" """));
        Refused(because, "", S("list"), Each("each", "list", Writes), S("check", """ "on_revise_stage": "each" """));
        Refused(because, "", S("list"), Each("each", "list", Writes + """, "on_revise_stage": "list" """));
        Refused(because, "", S("list"), Each("each", "list", Writes + """, "on_revise_stage": "each" """));
        Accepted("", S("list"), Each("each", "list", Writes), S("a"), S("check", """ "on_revise_stage": "a" """));
        Accepted("", S("list"), Each("each", "list"), S("check", """ "on_revise_stage": "list" """));
    }

    [Test]
    public void Its_own_failure_goes_back_only_when_a_person_says_so()
    {
        const string loops = """ "loops": {"l": {"max": 2}} """;
        string Routes(string key, string route) => $"{Writes}, \"routes\": {{\"{key}\": {route}}}";
        const string back = """ {"goto": "list", "loop": "l"} """;
        foreach (var key in new[] { "failed", "revise", "blocked", "denied" })
            Refused("only a person's choice may run a for_each stage that changes something again", loops, S("list"), Each("each", "list", Routes(key, back)));
        Accepted(loops, S("list"), Each("each", "list", Routes("failed", $"{{\"ask\": {{\"choices\": {{\"again\": {back}, \"once\": \"retry\"}}}}}}")));
        Accepted(loops, S("list"), Each("each", "list", $"\"routes\": {{\"failed\": {back}}}"));
    }

    // ── the engine ──────────────────────────────────────────────────────

    [Test]
    public void The_field_needs_engine_7()
    {
        BrainEngine.ApiVersion.Should().Be(7);
        var spec = Flow("", S("list"), Each("each", "list"));
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(7);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("list"), S("b"))).Should().Be(1);

        var file = SampleSubFlows.File("sample", spec);
        file.RequiresEngine.Should().Be(7);
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=7", ">=6"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow, "an engine 6 cell would drop the field and run the step once");
    }

    [Test]
    public void A_child_gives_targets_only_when_it_declares_an_output_for_them()
    {
        var parent = SampleSubFlows.File("plan", Flow("", Sub("list", "sample-child"), Each("each", "list")));
        BrainFlowSubflows.Check(new[] { parent, Leaf() }).Refused.Single().Problems.Single().Detail.Should().Contain("declares no output");
        const string lists = """
            { "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] }, { "name": "targets", "meaning": "What it found." } ] }
            """;
        BrainFlowSubflows.Check(new[] { parent, SampleSubFlows.File("sample-child", Flow("", S("look")), lists) }).Refused.Should().BeEmpty();
    }

    // ── the step ────────────────────────────────────────────────────────

    private static CatalogFlowState Start(params string[] stages) => CatalogFlowPolicy.Initial("sample", Flow("", stages));
    private static CatalogFlowState Stored(CatalogFlowState s) => CatalogFlowPolicy.Deserialize(CatalogFlowPolicy.Serialize(s));

    /// <summary><c>ok</c>, <c>failed</c>, <c>skipped</c>, <c>unknown</c>, or <c>status:reason_code</c>.</summary>
    internal static List<StepReceiptItem> Items(params string[] targets) => targets.Select((t, i) =>
    {
        var parts = t.Split(':');
        return t == "ok"
            ? new StepReceiptItem { Id = $"target-{i}", Status = "succeeded" }
            : new StepReceiptItem
            {
                Id = $"target-{i}", Status = parts[0],
                ReasonCode = parts.Length > 1 ? parts[1] : parts[0] switch { "skipped" => "skipped_after_failure", "unknown" => "interrupted", _ => "failed" },
            };
    }).ToList();

    private static CatalogFlowState Send(CatalogFlowState s, List<StepReceiptItem>? items, ReceiptStatus status = ReceiptStatus.Succeeded,
        ActionOutcome? action = null, BrainRole role = BrainRole.Developer, bool? tests = null)
    {
        var json = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = status, ExecutedRole = role, Items = items, ActionOutcome = action, TestsPassed = tests });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(json), json));
    }

    /// <summary>A run at the repeated stage.</summary>
    private static CatalogFlowState At(string fields = "", params string[] rest)
        => Send(Start(new[] { S("list"), Each("each", "list", fields) }.Concat(rest).ToArray()), null);

    private static void Ended(CatalogFlowState s, string? reason, string kind = DesktopDirectiveKinds.Escalate)
    {
        s.IsTerminal.Should().BeTrue($"the run is at '{s.CurrentStageId}'");
        (s.TerminalKind, s.ReasonCode).Should().Be((kind, reason));
    }

    [Test]
    public void The_step_carries_the_same_object_and_stays_one_step()
    {
        var state = At("", S("after"));
        var step = JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(state)!)!;
        step["for_each"]!.ToJsonString().Should().Be("""{"from_stage":"list","max":32,"mode":"sequential","on_error":"stop"}""");
        var after = Send(state, Items("ok", "ok", "ok"));
        (after.CurrentStageId, after.Steps).Should().Be(("after", 2));
        JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(after)!)!.AsObject().ContainsKey("for_each").Should().BeFalse();
    }

    // ── a receipt is judged by its items ────────────────────────────────

    [TestCase("targets_failed", "ok", "failed", "skipped")]
    [TestCase("targets_failed", "ok", "skipped")]
    [TestCase("targets_unknown", "ok", "unknown")]
    [TestCase("targets_unknown", "failed:interrupted")]
    [TestCase("targets_unknown", "failed", "unknown:cancelled")]
    [TestCase("no_targets")]
    public void A_succeeded_receipt_never_beats_its_items(string reason, params string[] targets)
    {
        Ended(Send(At(), Items(targets)), reason);
        Ended(Send(At(""" "routes": {"pass": "next"} """), Items(targets)), reason);
    }

    [Test]
    public void No_items_is_not_success_and_the_step_is_not_repeated()
    {
        Ended(Send(At(""" "max_retries": 3 """), null), "items_missing");
        Ended(Send(At(""" "max_retries": 3 """), null, ReceiptStatus.Failed), "items_missing");
    }

    [Test]
    public void The_message_holds_counts_only()
        => Send(At(), Items("ok", "failed:unreachable", "skipped")).Message.Should().Contain("1 succeeded, 0 failed, 1 skipped, 1 unknown");

    [Test]
    public void Nothing_is_repeated_once_a_target_was_changed_or_may_have_been()
    {
        const string retries = """ "max_retries": 3 """;
        foreach (var routes in new[] { "", """, "routes": {"pass": "next"} """ })
        {
            foreach (var targets in new[] { Items("ok", "failed"), Items("unknown"), Items("failed:timed_out"), Items("failed:cancelled") })
                Send(At(retries + routes), targets).IsTerminal.Should().BeTrue();
            // Everything else about the receipt that would mean another attempt.
            Ended(Send(At(retries + routes), Items("ok"), ReceiptStatus.Failed), "stage_failed");
            Ended(Send(At(retries + routes), Items("ok"), role: BrainRole.Tester), "role_mismatch");
            Ended(Send(At(retries + routes), Items("ok"), ReceiptStatus.NeedsRevision), "needs_revision");
            Ended(Send(At(retries + routes + """, "proof_kind": "tests_passed" """), Items("ok")), "missing_tests_passed");
            Ended(Send(At(retries + routes + """, "proof_kind": "tests_passed" """), Items("ok"), tests: false), "needs_revision");

            // Nothing was changed: an ordinary failed attempt.
            var again = Send(At(retries + routes), Items("failed", "skipped"));
            (again.IsTerminal, again.CurrentStageId).Should().Be((false, "each"));
            Send(At(retries + routes), Items(), ReceiptStatus.Failed).IsTerminal.Should().BeFalse();
        }
    }

    // ── where a partial failure goes ────────────────────────────────────

    [Test]
    public void A_partial_failure_takes_the_failed_route()
    {
        const string routes = """ "max_retries": 2, "routes": {"failed": {"goto": "mend"}} """;
        Send(At(routes, S("mend")), Items("ok", "failed")).CurrentStageId.Should().Be("mend");
        Send(At(routes, S("mend")), Items("ok", "unknown")).CurrentStageId.Should().Be("mend");
    }

    [Test]
    public void A_person_may_still_run_it_again()
    {
        var asked = Send(At(""" "routes": {"failed": "ask"} """), Items("ok", "failed"));
        asked.PendingAsk!.ReasonCode.Should().Be("targets_failed");
        var again = Stored(CatalogFlowPolicy.ApplyHumanResponse(asked, false, "retry"));
        (again.CurrentStageId, again.PendingAsk).Should().Be(("each", (CatalogPendingAsk?)null));
        Ended(Send(again, Items("ok", "ok")), null, DesktopDirectiveKinds.Complete);
    }

    [TestCase(ActionOutcome.NeedsApproval)]
    [TestCase(ActionOutcome.Denied)]
    public void A_refusal_halfway_is_a_failure_with_something_to_undo(ActionOutcome action)
    {
        foreach (var fail in new[] { """ "on_fail": {"goto": "undo"} """, """ "routes": {"failed": {"goto": "undo"}} """ })
        {
            var undo = Each("undo", "each", UndoFields);
            Send(At(fail, undo), Items("ok", "failed:approval_denied"), action: action).CurrentStageId.Should().Be("undo");
            // Before the first target nothing happened, as for any other stage.
            var none = Send(At(fail, undo), Items(), action: action);
            none.CurrentStageId.Should().NotBe("undo");
            none.TerminalKind.Should().NotBe(DesktopDirectiveKinds.Complete);
        }
    }

    // ── undo ────────────────────────────────────────────────────────────

    private static CatalogFlowState Undoing(string from, params string[] targets)
    {
        var state = Send(At(""" "on_fail": {"goto": "undo"} """, Each("undo", from, UndoFields)), Items(targets));
        state.CurrentStageId.Should().Be("undo");
        CatalogFlowPolicy.StepFor(state).ForEach!.FromStage.Should().Be(from);
        return state;
    }

    [TestCase("each")]
    [TestCase("list")]
    public void An_undo_counts_only_when_every_target_was_undone(string from)
    {
        Ended(Send(Undoing(from, "ok", "ok", "failed"), Items("ok", "ok")), "failed_and_undone");
        Ended(Send(Undoing(from, "ok", "unknown"), Items("ok", "failed")), "undo_failed");
        Ended(Send(Undoing(from, "ok", "unknown"), Items("ok", "unknown")), "undo_failed");
        Ended(Send(Undoing(from, "ok", "failed"), null), "undo_failed");
    }

    [TestCase("each")]
    [TestCase("list")]
    public void An_undo_of_nothing_is_done_only_when_nothing_was_changed(string from)
    {
        Ended(Send(Undoing(from, "failed", "skipped"), Items()), "failed_and_undone");
        Ended(Send(Undoing(from, "ok", "failed"), Items()), "undo_failed");
        Ended(Send(Undoing(from, "unknown"), Items()), "undo_failed");
    }

    // ── saved state and old flows ───────────────────────────────────────

    [Test]
    public void State_saved_by_engine_6_goes_on_as_before()
    {
        var state = Start(S("a"), S("b"));
        var json = CatalogFlowPolicy.Serialize(state);
        json.Should().NotContain("for_each").And.NotContain("changedStages");
        var next = Send(CatalogFlowPolicy.Deserialize(json), null);
        next.CurrentStageId.Should().Be("b");
        CatalogFlowPolicy.Serialize(next).Should().NotContain("changedStages");
    }

    [Test]
    public void The_saved_receipt_and_state_hold_closed_values_only()
    {
        var json = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Failed, Notes = "secret-name", Items = Items("ok", "failed") });
        JsonNode.Parse(json)!["items"]!.ToJsonString().Should().Be(
            """[{"id":"target-0","status":"succeeded"},{"id":"target-1","status":"failed","reason_code":"failed"}]""");
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Failed, Items = new() { new() { Id = "secret-name", Status = "failed", ReasonCode = "failed" } } })
            .Should().NotContain("secret-name").And.NotContain("items");
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded }).Should().NotContain("items");
        CatalogFlowPolicy.Serialize(Undoing("each", "ok", "failed")).Should().NotContain("target-");
    }

    // ── the list itself ─────────────────────────────────────────────────

    private static bool Valid(string items, int max = 32)
        => CatalogTargets.AreValid(JsonSerializer.Deserialize<List<StepReceiptItem>>(items, BrainCellWire.Options)!, max);

    [Test]
    public void A_list_is_numbered_from_zero_without_gaps()
    {
        Valid("[]").Should().BeTrue();
        Valid(BrainCellWire.Serialize(Items("ok", "failed:unreachable", "skipped", "unknown:unknown_state"))).Should().BeTrue();
        Valid(BrainCellWire.Serialize(Items(Enumerable.Repeat("ok", 32).ToArray()))).Should().BeTrue();
        Valid(BrainCellWire.Serialize(Items("ok", "ok", "ok")), max: 2).Should().BeFalse("over max");
    }

    [TestCase("""[null]""")]
    [TestCase("""[{"id": "target-1", "status": "succeeded"}]""")]
    [TestCase("""[{"id": "target-0", "status": "succeeded"}, {"id": "target-0", "status": "succeeded"}]""")]
    [TestCase("""[{"id": "target-0", "status": "succeeded"}, {"id": "target-2", "status": "succeeded"}]""")]
    [TestCase("""[{"id": "target-00", "status": "succeeded"}]""")]
    [TestCase("""[{"id": "db-primary", "status": "succeeded"}]""")]
    [TestCase("""[{"status": "succeeded"}]""")]
    [TestCase("""[{"id": "target-0"}]""")]
    [TestCase("""[{"id": "target-0", "status": "done"}]""")]
    [TestCase("""[{"id": "target-0", "status": "needs_approval", "reason_code": "failed"}]""")]
    [TestCase("""[{"id": "target-0", "status": "succeeded", "reason_code": "failed"}]""")]
    [TestCase("""[{"id": "target-0", "status": "failed"}]""")]
    [TestCase("""[{"id": "target-0", "status": "failed", "reason_code": "the disk was full"}]""")]
    public void A_malformed_list_is_not_valid(string items) => Valid(items).Should().BeFalse();

    [Test]
    public void Every_agreed_reason_code_is_known()
    {
        foreach (var code in new[] { "failed", "skipped_after_failure", "approval_denied", "plan_changed", "missing_stage_output", "truncated_stage_output",
                     "cancelled", "interrupted", "timed_out", "unreachable", "governance_denied", "unknown_state", "too_many_items" })
            Valid($$"""[{"id": "target-0", "status": "failed", "reason_code": "{{code}}"}]""").Should().BeTrue(code);
    }

    [Test]
    public void An_item_with_any_other_field_cannot_be_read()
        => FluentActions.Invoking(() => Valid("""[{"id": "target-0", "status": "failed", "reason_code": "failed", "note": "text"}]""")).Should().Throw<JsonException>();
}
