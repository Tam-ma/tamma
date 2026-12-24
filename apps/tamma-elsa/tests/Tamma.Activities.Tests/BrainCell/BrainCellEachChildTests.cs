using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellForEachTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A stage that runs one child flow per target (<c>for_each</c> with <c>sub_flow</c>, engine 11): the checker and the policy.</summary>
[TestFixture]
public class BrainCellEachChildTests
{
    internal const string Asks = """ "routes": {"completed": "next", "escalated": "ask", "halted": "ask"} """;
    internal const string Undo = """ "only_on_fail": true, "allowed_tools": ["bash"] """;

    /// <summary>A stage that starts <c>sample-child</c> once per target of <c>list</c>.</summary>
    internal static string EachChild(string id = "parts", string fields = "", string each = """ "max": 8 """, string inputs = "{}", string from = "list", string child = "sample-child")
        => Sub(id, child, $$""" "for_each": {"from_stage": "{{from}}"{{(each.Trim().Length > 0 ? "," + each : "")}}}{{(fields.Length > 0 ? "," + fields : "")}} """, inputs: inputs);

    private const string Parallel = """ "max": 8, "mode": "parallel" """;
    private const string GoOn = """ "max": 8, "on_error": "continue" """;

    // ── the checker ─────────────────────────────────────────────────────

    [TestCase(""" "max": 1 """)]
    [TestCase(""" "max": 8, "mode": "sequential", "on_error": "stop" """)]
    [TestCase(""" "max": 8, "mode": "parallel", "on_error": "continue" """)]
    public void A_work_stage_may_run_a_flow_per_target(string each)
    {
        Accepted("", S("list"), EachChild(each: each));
        Accepted("", S("list"), EachChild(each: each, fields: Asks));
    }

    [TestCase("", "max is 1 to 8")]
    [TestCase(""" "max": 9 """, "max is 1 to 8")]
    [TestCase(""" "max": 0 """, "max is 1 to 8")]
    [TestCase(""" "max": 2, "mode": "random" """, "mode is sequential or parallel")]
    [TestCase(""" "max": 2, "mode": null """, "mode is sequential or parallel")]
    [TestCase(""" "max": 2, "on_error": "ignore" """, "on_error is stop or continue")]
    public void Other_values_are_refused(string each, string because) => Refused(because, "", S("list"), EachChild(each: each));

    [Test]
    public void Without_a_flow_the_old_rules_stay()
    {
        Refused("mode is sequential;", "", S("list"), Each("each", "list", more: """, "mode": "parallel" """));
        Refused("on_error is stop;", "", S("list"), Each("each", "list", more: """, "on_error": "continue" """));
        Accepted("", S("list"), Each("each", "list", more: """, "max": 32 """));
    }

    [Test]
    public void Only_a_work_stage_runs_a_flow_per_target()
        => Refused("only allowed on a work stage", "", S("list"), EachChild(fields: """ "kind": "bookkeeping" """));

    [Test]
    public void The_output_has_a_local_part_only()
    {
        string Output(string output) => Asks + $$""", "output": {{output}} """;
        const string local = """ "local": {"notes": {"max_items": 5}} """;
        Accepted("", S("list"), EachChild(fields: Output($$"""{ {{local}} }""")));
        foreach (var more in new[] { """ "report": {"n": {"count": true}} """, """ "rules": [] """, """ "result_from": "n" """ })
            Refused("output has only local", "", S("list"), EachChild(fields: Output($$"""{ {{local}}, {{more}} }""")));
        Refused("output has only local", "", S("list"), EachChild(fields: Output("""{"report": {"n": {"count": true}}}""")));
        Refused("output cannot be used with sub_flow", "", S("list"), Sub("run", "sample-child", Output($$"""{ {{local}} }""")));
    }

    [Test]
    public void The_cell_gives_index_and_count_itself()
    {
        foreach (var name in new[] { "index", "count" })
            Refused($"sub_flow.inputs: the cell gives '{name}'", "", S("list"), EachChild(inputs: $$"""{"{{name}}": "x"}"""));
        Accepted("", Sub("run", "sample-child", inputs: """{"index": "x"}"""));
    }

    [Test]
    public void Only_the_three_endings_have_a_route()
    {
        Refused("not a reserved key, a declared result or a choice", "", S("list"),
            EachChild(fields: """ "routes": {"found": "next", "completed": "next", "escalated": "ask", "halted": "ask"} """));
        Refused("no route for 'halted'", "", S("list"), EachChild(fields: """ "routes": {"completed": "next", "escalated": "ask"} """));
    }

    [Test]
    public void Only_a_person_starts_the_parts_again()
    {
        const string loops = """ "loops": {"l": {"max": 2}} """;
        string Routes(string back) => $$""" "routes": {"completed": "next", "escalated": {{back}}, "halted": "halt"} """;
        Refused("only a person's choice may run", loops, S("list"), EachChild(fields: Routes("""{"goto": "list", "loop": "l"}""")));
        Accepted(loops, S("list"), EachChild(fields: Routes("""{"ask": {"choices": {"again": {"goto": "list", "loop": "l"}, "stop": "halt"}}}""")));
    }

    [Test]
    public void A_stage_that_never_started_left_nothing_to_read()
        => Refused("can be skipped on the way here", "", S("list"),
            EachChild(fields: """ "routes": {"completed": "next", "escalated": "ask", "halted": "ask", "failed": {"goto": "more"}} """), S("mid"),
            S("more", """ "allowed_tools": ["bash"], "reads_stages": ["parts"] """));

    [Test]
    public void The_two_together_need_engine_11()
    {
        var spec = Flow("", S("list"), EachChild());
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(11);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("list"), Each("each", "list"), Sub("run", "sample-child"))).Should().Be(7);
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(11);

        var file = SampleSubFlows.File("sample", spec);
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=11", ">=10"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    // ── the checker: across flows ───────────────────────────────────────

    private static string Takes(params string[] required) => $$"""
        { "inputs": [ {{string.Join(",", required.Select(r => $$"""{"name": "{{r}}", "meaning": "x", "required": true}"""))}} ],
          "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }
        """;

    private static IEnumerable<string> Across(params BrainFlowFile[] files)
        => BrainFlowSubflows.Check(SampleSubFlows.WithEngines(files)).Refused.SelectMany(r => r.Problems).Select(p => p.Detail);

    [Test]
    public void A_child_may_need_index_and_count_only_there()
    {
        var child = SampleSubFlows.File("sample-child", Flow("", S("look")), Takes("index", "count"));
        Across(SampleSubFlows.File("plan", Flow("", S("list"), EachChild())), child).Should().BeEmpty();
        Across(SampleSubFlows.File("plan", Flow("", S("list"), Sub("run", "sample-child"))), child).Should().Contain(p => p.Contains("needs input 'index'"));
        Across(SampleSubFlows.File("plan", Flow("", S("list"), EachChild())), SampleSubFlows.File("sample-child", Flow("", S("look")), Takes("target")))
            .Should().Contain(p => p.Contains("needs input 'target'"));
    }

    [Test]
    public void A_child_with_outcomes_of_its_own_needs_no_route_for_them()
        => Across(SampleSubFlows.File("plan", Flow("", S("list"), EachChild(fields: Asks))),
            SampleSubFlows.File("sample-child", Flow(""" "outcomes": {"found": "complete"} """, S("look", """ "routes": {"pass": {"end": "found"}} """)))).Should().BeEmpty();

    [Test]
    public void An_undo_over_the_parts_needs_no_output_of_the_child()
        => Across(SampleSubFlows.File("plan", Flow("", S("list"), EachChild(fields: """ "on_fail": {"goto": "undo"} """), Each("undo", "parts", Undo))), Leaf())
            .Should().BeEmpty();

    [Test]
    public void A_child_of_such_a_stage_has_no_such_stage_itself()
    {
        var mid = SampleSubFlows.File("sample-mid", Flow("", S("list"), EachChild()));
        Across(SampleSubFlows.File("plan", Flow("", S("list"), EachChild(child: "sample-mid"))), mid, Leaf())
            .Should().Contain(p => p.Contains("runs a flow per target itself"));
        Across(SampleSubFlows.File("plan", Flow("", S("list"), Sub("run", "sample-mid"))), mid, Leaf()).Should().BeEmpty();
    }

    // ── the policy ──────────────────────────────────────────────────────

    /// <summary>A run at the stage <c>parts</c>, or past it when it cannot start.</summary>
    internal static CatalogFlowState Listed(int? count, string stage, params string[] rest) => List(CatalogFlowPolicy.Initial("sample", Flow("", rest.Prepend(stage).Prepend(S("list")).ToArray())), count);

    private static CatalogFlowState List(CatalogFlowState s, int? count)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = count });
        return Stored(CatalogFlowPolicy.Advance(s, "Succeeded", receipt));
    }

    /// <summary>The numbers of the targets whose flows are to be started now.</summary>
    private static int[] Starts(CatalogFlowState s)
        => JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(s)!)!["sub_flows"]!.AsArray().Select(c => c!["target"]!.GetValue<int>()).ToArray();

    /// <summary>These children ended, as the cell's record has it: <c>ok</c>, <c>conflict</c>, <c>escalated</c> or <c>halted</c>.</summary>
    private static CatalogFlowState Join(CatalogFlowState s, string? refusal, params (int Target, string How)[] ended)
        => Stored(CatalogFlowPolicy.Advance(s, "Failed", BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Failed, ReasonCode = refusal,
            Items = ended.Select(e => new StepReceiptItem
            {
                Id = $"target-{e.Target}", Status = e.How switch { "ok" => "succeeded", "halted" => "unknown", _ => "failed" },
                ReasonCode = e.How switch { "ok" => null, "halted" => "interrupted", "conflict" => "merge_conflict", _ => "failed" },
            }).ToList(),
        })));

    private static CatalogFlowState Join(CatalogFlowState s, params (int Target, string How)[] ended) => Join(s, null, ended);

    [Test]
    public void The_listing_step_is_asked_for_the_number_only_then()
    {
        bool? Asked(string stage) => CatalogFlowPolicy.StepFor(CatalogFlowPolicy.Initial("sample", Flow("", S("list"), stage))).CountTargets;
        Asked(EachChild()).Should().BeTrue();
        Asked(Each("each", "list")).Should().BeNull();
        // Through another stage over the same list.
        CatalogFlowPolicy.StepFor(CatalogFlowPolicy.Initial("sample", Flow("", S("list"), Each("each", "list"), EachChild(from: "each")))).CountTargets.Should().BeTrue();
        // A child that lists them is asked the same way.
        JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(CatalogFlowPolicy.Initial("sample", Flow("", Sub("list", "sample-child"), EachChild())))!)!["count_targets"]!
            .GetValue<bool>().Should().BeTrue();
        CatalogFlowPolicy.StepJsonFor(CatalogFlowPolicy.Initial("sample", Flow("", Sub("list", "sample-child")))).Should().NotContain("count_targets");
    }

    [TestCase(null, "items_missing")]
    [TestCase(0, "no_targets")]
    [TestCase(4, "too_many_items")]
    public void Without_a_usable_number_nothing_starts(int? count, string reason)
    {
        const string three = """ "max": 3 """;
        Ended(Listed(count, EachChild(each: three)), DesktopDirectiveKinds.Escalate, reason);
        Ended(Listed(count, EachChild(each: three, fields: Asks)), DesktopDirectiveKinds.Escalate, reason);
        // Nothing was started, so there is nothing to undo.
        Ended(Listed(count, EachChild(each: three, fields: """ "on_fail": {"goto": "undo"} """), Each("undo", "parts", Undo)), DesktopDirectiveKinds.Escalate, reason);
    }

    [TestCase(null)]
    [TestCase(2)]
    public void Only_the_number_the_list_reported_starts_flows(int? reported)
    {
        var at = List(CatalogFlowPolicy.Initial("sample", Flow("", S("list"), Each("each", "list"), EachChild(each: Parallel))), reported);
        var items = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Items = Items("ok", "ok") });
        at = Stored(CatalogFlowPolicy.Advance(at, "Succeeded", items));
        if (reported is null) Ended(at, DesktopDirectiveKinds.Escalate, "items_missing");
        else Starts(at).Should().Equal(0, 1);
    }

    [TestCase(null, null, DesktopDirectiveKinds.Halt, "run_expired")]
    [TestCase("approval_declined", null, DesktopDirectiveKinds.NotDelivered, "approval_declined")]
    [TestCase("approval_declined", "undo_failed", DesktopDirectiveKinds.NotDelivered, "undo_failed")]
    public void An_expiry_ends_with_the_refusal_of_a_child(string? first, string? second, string kind, string reason)
    {
        var at = Listed(2, EachChild(each: Parallel));
        Ended(Stored(CatalogFlowPolicy.Advance(at, WaitForDesktopStepActivity.OutcomeExpired, CatalogFlowPolicy.RefusalReceiptJson(new[] { first, second }))), kind, reason);
    }

    [Test]
    public void Parallel_starts_all_at_once_and_costs_one_step()
    {
        var at = Listed(3, EachChild(each: Parallel), S("after"));
        Starts(at).Should().Equal(0, 1, 2);
        var after = Join(at, (2, "ok"), (0, "ok"), (1, "ok"));
        (after.CurrentStageId, after.Steps).Should().Be(("after", 2));
    }

    [Test]
    public void Sequential_starts_the_next_one_only_after_the_previous_ended()
    {
        var at = Listed(3, EachChild(), S("after"));
        foreach (var n in new[] { 0, 1, 2 })
        {
            Starts(at).Should().Equal(n);
            at = Join(at, (n, "ok"));
        }
        (at.CurrentStageId, at.Steps).Should().Be(("after", 2), "the stage costs one step");
    }

    [Test]
    public void Stop_starts_no_more_and_continue_does()
    {
        var stopped = Join(Listed(3, EachChild(fields: Asks)), (0, "escalated"));
        stopped.PendingAsk!.ReasonCode.Should().Be("child_escalated");

        var at = Join(Listed(3, EachChild(fields: Asks, each: GoOn)), (0, "escalated"));
        Starts(at).Should().Equal(1);
        at = Join(at, (1, "halted"));
        Starts(at).Should().Equal(2);
        Join(at, (2, "ok")).PendingAsk!.ReasonCode.Should().Be("child_escalated");
    }

    [TestCase("completed", "ok", "ok")]
    [TestCase("escalated", "ok", "conflict")]
    [TestCase("escalated", "halted", "escalated")]
    [TestCase("escalated", "conflict", "halted")]
    [TestCase("halted", "ok", "halted")]
    public void The_stage_has_one_result(string result, string first, string second)
    {
        const string routes = """ "routes": {"completed": {"goto": "s_completed"}, "escalated": {"goto": "s_escalated"}, "halted": {"goto": "s_halted"}} """;
        var at = Join(Listed(2, EachChild(each: Parallel, fields: routes), S("s_completed"), S("s_escalated"), S("s_halted")), (0, first), (1, second));
        at.CurrentStageId.Should().Be("s_" + result);
        at.Results!["parts"].Should().Be(result);
        // Without routes everything but completed is a failure.
        var plain = Join(Listed(2, EachChild(each: Parallel)), (0, first), (1, second));
        (plain.TerminalKind, plain.ReasonCode).Should().Be(result == "completed" ? ("complete", null) : ("escalate", "child_" + result));
    }

    [Test]
    public void A_refused_delivery_ends_the_run_before_any_route()
    {
        var parallel = Join(Listed(2, EachChild(each: Parallel, fields: Asks)), CatalogFlowPolicy.ReasonDeclined, (0, "escalated"), (1, "ok"));
        Ended(parallel, DesktopDirectiveKinds.NotDelivered, CatalogFlowPolicy.ReasonDeclined);
        // Also with continue nothing new starts after it.
        var next = Join(Listed(2, EachChild(each: GoOn, fields: Asks)), CatalogFlowPolicy.ReasonUndoFailed, (0, "escalated"));
        Ended(next, DesktopDirectiveKinds.NotDelivered, CatalogFlowPolicy.ReasonUndoFailed);
    }

    [Test]
    public void A_person_starts_only_what_is_not_done()
    {
        var at = Join(Listed(4, EachChild(each: Parallel, fields: Asks), S("after")), (0, "ok"), (1, "conflict"), (2, "halted"), (3, "ok"));
        at = Answer(at, "retry");
        Starts(at).Should().Equal(1, 2);
        at = Answer(Join(at, (1, "ok"), (2, "escalated")), "retry");
        Starts(at).Should().Equal(2);
        Join(at, (2, "ok")).CurrentStageId.Should().Be("after");

        // Of a stopped sequence, also the ones that never started.
        var stopped = Answer(Join(Join(Listed(3, EachChild(fields: Asks)), (0, "ok")), (1, "conflict")), "retry");
        Starts(stopped).Should().Equal(1);
        Starts(Join(stopped, (1, "ok"))).Should().Equal(2);
    }

    [Test]
    public void Coming_back_with_every_part_done_starts_nothing()
    {
        const string back = """ "routes": {"pass": "next", "failed": {"ask": {"choices": {"back": {"goto": "parts", "loop": "l"}, "stop": "halt"}}}} """;
        var at = List(CatalogFlowPolicy.Initial("sample", Flow(""" "loops": {"l": {"max": 2}} """, S("list"), EachChild(each: Parallel, fields: Asks), S("check", back))), 2);
        at = Join(at, (0, "ok"), (1, "ok"));
        var steps = at.Steps;
        at = Answer(Stored(CatalogFlowPolicy.Advance(at, "Failed", BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer }))), "back");
        (at.CurrentStageId, at.Steps).Should().Be(("check", steps + 2), "the check, and the stage it went past");
        at.Results!["parts"].Should().Be("completed");
    }

    [Test]
    public void A_new_list_starts_every_part_again()
    {
        const string back = """ "routes": {"completed": "next", "halted": "halt", "escalated": {"ask": {"choices": {"relist": {"goto": "list", "loop": "l"}}}}} """;
        var at = CatalogFlowPolicy.Initial("sample", Flow(""" "loops": {"l": {"max": 2}} """, S("list"), EachChild(each: Parallel, fields: back)));
        at = Join(List(at, 2), (0, "ok"), (1, "escalated"));
        Starts(List(Answer(at, "relist"), 3)).Should().Equal(0, 1, 2);
    }

    [Test]
    public void An_undo_covers_every_part_that_was_started()
    {
        CatalogFlowState Undoing() => Join(Join(Listed(3, EachChild(fields: """ "on_fail": {"goto": "undo"} """), Each("undo", "parts", Undo)), (0, "ok")), (1, "halted"));
        CatalogFlowState Report(params string[] items)
        {
            var json = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Items = Items(items) });
            return CatalogFlowPolicy.Advance(Undoing(), "Succeeded", json);
        }
        Undoing().CurrentStageId.Should().Be("undo");
        Report("ok", "ok", "skipped").ReasonCode.Should().Be("failed_and_undone", "the third was never started");
        Report("ok", "skipped", "skipped").ReasonCode.Should().Be("undo_failed");
        Report("ok", "ok").ReasonCode.Should().Be("undo_failed", "the list has three");
    }

    [Test]
    public void A_lost_client_halts_the_run()
        => Ended(Stored(CatalogFlowPolicy.Advance(Listed(2, EachChild()), WaitForDesktopStepActivity.OutcomeExpired, null)), DesktopDirectiveKinds.Halt, "run_expired");

    [Test]
    public void Saved_state_without_such_a_stage_has_nothing_new()
    {
        var at = CatalogFlowPolicy.Initial("sample", Flow("", S("list"), Each("each", "list"), S("b")));
        at = CatalogRun.Send(at);
        var json = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Items = Items("ok") });
        CatalogFlowPolicy.Serialize(CatalogFlowPolicy.Advance(at, "Succeeded", json)).Should().Contain("\"targets\":{\"counts\":{\"list\":1},\"changed\":{\"each\":")
            .And.NotContain("\"parts\"");
    }

    [Test]
    public void A_step_of_its_own_never_reports_a_merge_conflict()
        => CatalogTargets.AreValid(new[] { new StepReceiptItem { Id = "target-0", Status = "failed", ReasonCode = "merge_conflict" } }, 8).Should().BeFalse();
}
