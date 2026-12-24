using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Flow <c>inputs</c> and conditional stages (<c>when</c>), engine 8.</summary>
[TestFixture]
public class BrainCellWhenTests
{
    private const string Mode = """ "inputs": {"mode": ["short", "full"]} """;
    private const string Full = """ "when": [{"input": "mode", "in": ["full"]}] """;
    private const string Writes = """ "allowed_tools": ["bash"] """;

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void Inputs_are_closed_lists_and_labels_map_to_them()
    {
        Accepted(Mode, S("a"));
        Accepted(""" "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"Size: large": "full", "*": "short"}}} """, S("a"));
        Refused("inputs: 1 to 16", """ "inputs": {} """, S("a"));
        Refused("a name is lower-case", """ "inputs": {"The Mode": ["x"]} """, S("a"));
        foreach (var values in new[] { "[]", "[\"Free text\"]", "[\"x\", \"x\"]", "[null]", "null" })
            Refused("1 to 16 different ids", $"\"inputs\": {{\"mode\": {values}}}", S("a"));
        foreach (var shape in new[] { "\"x\"", "3", "{\"from_labels\": {}}", "{\"values\": [\"x\"], \"default\": \"x\"}", "[3]" })
            Refused("JSON is invalid", $"\"inputs\": {{\"mode\": {shape}}}", S("a"));
        Refused("does not list", """ "inputs": {"mode": {"values": ["x"], "from_labels": {"big": "y", "*": "x"}}} """, S("a"));
        Refused("maps 1 to 32 labels", """ "inputs": {"mode": {"values": ["x"], "from_labels": {}}} """, S("a"));
        Refused("a label is one line", """ "inputs": {"mode": {"values": ["x"], "from_labels": {" ": "x", "*": "x"}}} """, S("a"));
    }

    [Test]
    public void A_clause_reads_an_input_or_the_result_of_an_earlier_stage()
    {
        const string sort = """ "result": ["x", "y"], "routes": {"x": "next", "y": "next"} """;
        Accepted(Mode, S("a", sort), S("b", """ "when": [{"input": "mode", "in": ["full"]}, {"stage": "a", "in": ["x"]}] """), S("c"));
        Accepted("", Sub("run", "sample-child", Plain), S("b", """ "when": [{"stage": "run", "in": ["completed"]}] """), S("c"));

        void Wrong(string because, string when) => Refused(because, Mode, S("a", sort), S("b", $"\"when\": {when}"), S("c", sort), Gate("g"));
        Wrong("1 to 4 clauses", "[]");
        Wrong("1 to 4 clauses", $"[{string.Join(",", Enumerable.Repeat("""{"input": "mode", "in": ["full"]}""", 5))}]");
        Wrong("one input or one stage", """[{"in": ["x"]}]""");
        Wrong("one input or one stage", """[{"input": "mode", "stage": "a", "in": ["x"]}]""");
        Wrong("input the flow does not declare", """[{"input": "other", "in": ["x"]}]""");
        foreach (var stage in new[] { "b", "c", "g", "other" })
            Wrong("not an earlier one with a result", $"[{{\"stage\": \"{stage}\", \"in\": [\"x\"]}}]");
        foreach (var values in new[] { "[]", "[\"z\"]", "[\"x\", \"x\"]", "null" })
            Wrong("one or more different values", $"[{{\"stage\": \"a\", \"in\": {values}}}]");
        Wrong("JSON is invalid", """[{"stage": "a", "in": ["x"], "not": true}]""");
        Refused("not an earlier one with a result", "", S("a"), S("b", """ "when": [{"stage": "a", "in": ["x"]}] """), S("c"));
    }

    [Test]
    public void Only_normal_stages_are_conditional_and_one_always_runs()
    {
        Refused("when is not allowed", Mode, S("a", """ "on_fail": {"goto": "u"} """), S("u", Full + """, "only_on_fail": true """));
        Refused("when is not allowed", Mode, S("a"), S("t", Full + """, "finally": true """));
        Refused("at least one normal stage without when", Mode, S("a", Full), S("b", Full));
    }

    [Test]
    public void A_stage_that_changes_something_may_not_read_one_that_can_be_skipped()
    {
        Refused("reads_stages 'a' can be skipped", Mode, S("a", Full), S("b", Writes + """, "reads_stages": ["a"] """));
        Accepted(Mode, S("a", Full), S("b", """ "reads_stages": ["a"] """));
        Refused("for_each.from_stage 'a' can be skipped", Mode, S("a", Full), BrainCellForEachTests.Each("b", "a"));
    }

    [Test]
    public void What_only_a_skip_leads_to_is_reachable_and_a_failure_cannot_complete_by_skipping()
    {
        Accepted(Mode, S("a", Full + """, "routes": {"pass": "complete"} """), S("b"));
        Refused("only a pass, a result or a person's choice may complete the run", Mode, S("a", """ "routes": {"failed": "next"} """), S("b", Full));
        Refused("only a pass, a result or a person's choice may complete the run", Mode, S("a", """ "routes": {"failed": {"goto": "c"}} """), S("b"), S("c", Full));
        Accepted(Mode, S("a", """ "routes": {"failed": "next"} """), S("b", Full), S("c"));
    }

    [Test]
    public void A_child_gets_its_conditions_from_fixed_inputs_and_starts_with_a_step_whichever_stages_are_skipped()
    {
        const string contract = """
            { "inputs": [ { "name": "mode", "meaning": "How much.", "required": true } ],
              "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }
            """;
        IEnumerable<string> Check(string inputs, params string[] childStages)
        {
            var child = SampleSubFlows.File("sample-child", Flow(Mode, childStages), contract);
            var parent = SampleSubFlows.File("sample", Flow("", S("first"), Sub("run", "sample-child", Plain, inputs: inputs)));
            return BrainFlowSubflows.Check(SampleSubFlows.WithEngines(new[] { child, parent })).Refused.SelectMany(r => r.Problems).Select(p => p.Detail);
        }

        Check("""{"mode": "full"}""", S("a", Full), S("b")).Should().BeEmpty();
        Check("""{"mode": "Some text"}""", S("a", Full), S("b")).Should().ContainSingle(p => p.Contains("needs one of the declared values for input 'mode'"));
        Check("""{"mode": "full"}""", S("a", Full), Gate("b")).Should().ContainSingle(p => p.Contains("must start with a step of its own"));
        Check("""{"mode": "full"}""", Gate("a", Full), S("b")).Should().ContainSingle(p => p.Contains("must start with a step of its own"));
        Check("""{"mode": "full"}""", S("a"), Gate("b")).Should().BeEmpty();
    }

    // ── a run ───────────────────────────────────────────────────────────

    private static readonly string[] Stages = { S("a"), S("b", Full), S("c", """ "reads_stages": ["b"] """) };

    [Test]
    public void A_stage_runs_only_when_its_condition_holds()
    {
        Send(Begin(Map(("mode", "full")), Mode, Stages)).CurrentStageId.Should().Be("b");

        var skipped = Send(Begin(Map(("mode", "short")), Mode, Stages));
        skipped.CurrentStageId.Should().Be("c");
        skipped.JustSkipped.Should().Equal("b");
        skipped.StagesWithResult.Should().Equal("a");
        skipped.Steps.Should().Be(1);
        CatalogFlowPolicy.StepFor(skipped).ReadsStages.Should().Equal(new[] { "b" }, "the client then says that the output is missing");
        Ended(Send(skipped), DesktopDirectiveKinds.Complete, null);
    }

    [Test]
    public void The_first_and_the_last_stage_can_be_skipped()
    {
        var first = CatalogFlowPolicy.Initial("sample", Flow(Mode, S("a", Full), S("b")), inputs: Map(("mode", "short")));
        (first.CurrentStageId, first.JustSkipped.Single()).Should().Be(("b", "a"));
        Ended(Send(Begin(Map(("mode", "short")), Mode, S("a"), S("b", Full))), DesktopDirectiveKinds.Complete, null);
        Send(Begin(Map(("mode", "short")), Mode, S("a"), S("b", Full), S("t", """ "finally": true """))).CurrentStageId.Should().Be("t");
    }

    [Test]
    public void Every_input_is_needed_and_must_be_a_declared_value()
    {
        var spec = CatalogFlowPolicy.ParseSpec(Flow(Mode, Stages));
        CatalogFlowPolicy.InputsProblem(spec, null).Should().Be("missing_inputs");
        CatalogFlowPolicy.InputsProblem(spec, Map(("mode", "other"))).Should().Be("invalid_inputs");
        CatalogFlowPolicy.InputsProblem(spec, Map(("mode", "full"), ("size", "x"))).Should().Be("invalid_inputs");
        CatalogFlowPolicy.InputsProblem(spec, Map(("mode", "full"))).Should().BeNull();
        CatalogFlowPolicy.InputsProblem(CatalogFlowPolicy.ParseSpec(Flow("", S("a"))), Map(("mode", "full"))).Should().Be("unexpected_inputs");
        FluentActions.Invoking(() => Begin(null, Mode, Stages)).Should().Throw<FormatException>().WithMessage("*missing_inputs*");
        CatalogFlowPolicy.AreWellFormedInputs(Map(("mode", "Some text"))).Should().BeFalse();
        CatalogFlowPolicy.ClosedInputsJson(Map(("mode", "full"), ("note", "Some text"))).Should().Be("""{"mode":"full"}""");
    }

    [Test]
    public void Labels_never_reach_the_state()
    {
        var state = Begin(Map(("mode", "full")), """ "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"Size: large": "full", "*": "short"}}} """, Stages);
        CatalogFlowPolicy.Serialize(state).Should().NotContainAny("large", "from_labels").And.Contain("\"inputs\":{\"mode\":\"full\"}");
        state.Spec.UsesRoutes.Should().BeTrue();
    }

    private const string Loop = """ "loops": {"again": {"max": 2}} """;

    [Test]
    public void The_latest_result_counts_and_a_stage_that_never_ran_fails_the_clause()
    {
        var stages = new[]
        {
            S("sort", """ "result": ["x", "y", "skip"], "routes": {"x": "next", "y": "next", "skip": {"goto": "check"}} """),
            S("only-x", """ "when": [{"stage": "sort", "in": ["x"]}], "result": ["ok"], "routes": {"ok": "next"} """),
            S("after-x", """ "when": [{"stage": "only-x", "in": ["ok"]}] """),
            S("check", """ "result": ["good", "back"], "routes": {"good": "next", "back": {"goto": "sort", "loop": "again"}}, "reads_stages": ["only-x"] """),
        };
        var second = Send(Begin(null, Loop, stages), result: "x");
        second.CurrentStageId.Should().Be("only-x");
        var check = Send(Send(second, result: "ok"));
        check.CurrentStageId.Should().Be("check");

        // Second time round: neither runs, and the result of the first time is gone.
        var again = Send(Send(check, result: "back"), result: "y");
        again.CurrentStageId.Should().Be("check");
        again.JustSkipped.Should().Equal("only-x", "after-x");
        CatalogFlowPolicy.StepFor(again).ReadsStages.Should().BeNull("its output is from an earlier turn");

        Send(Send(Begin(null, Loop, stages), result: "skip"), result: "good").IsTerminal.Should().BeTrue();
    }

    [Test]
    public void A_stage_that_failed_has_no_result()
    {
        var state = Begin(null, Loop,
            S("sort", """ "result": ["x", "back"], "routes": {"x": "next", "back": {"goto": "sort", "loop": "again"}, "failed": {"goto": "end"}} """),
            S("end"), S("b", """ "when": [{"stage": "sort", "in": ["back"]}] """), S("c"));
        state = Fail(Send(state, result: "back"));
        state.CurrentStageId.Should().Be("end");
        Send(state).CurrentStageId.Should().Be("c", "the result of the turn before does not count");
    }

    [Test]
    public void The_result_of_a_child_counts_too()
    {
        var state = Begin(null, "", Sub("run", "sample-child", """ "routes": {"completed": "next", "escalated": "next2", "halted": "halt"} """.Replace("\"next2\"", """{"goto": "c"}""")),
            S("b", """ "when": [{"stage": "run", "in": ["completed"]}] """), S("c"), S("d", """ "when": [{"stage": "run", "in": ["escalated"]}] """), S("e"));
        CatalogFlowState End(string how) => Stored(CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, Result = how })));
        End("completed").CurrentStageId.Should().Be("b");
        Send(Send(End("completed"))).CurrentStageId.Should().Be("e");
        Send(End("escalated")).CurrentStageId.Should().Be("d");
    }

    [Test]
    public void The_budget_still_stops_a_run_with_conditional_stages()
    {
        var state = Send(Begin(Map(("mode", "short")), Mode + """, "max_steps": 1 """, S("a", """ "on_fail": {"goto": "u"} """), S("b", Full), S("c"),
            S("u", """ "only_on_fail": true """), S("t", """ "finally": true """)));
        state.CurrentStageId.Should().Be("u");
        Send(state).CurrentStageId.Should().Be("t");
        Ended(Send(Send(state)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    // ── the engine ──────────────────────────────────────────────────────

    [Test]
    public void Every_new_field_needs_engine_8()
    {
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(8);
        const string loops = """ "loops": {"l": {}} """;
        var lone = new[]
        {
            Flow(Mode, S("a")),
            Flow(""" "hashes": ["plan"] """, S("a")),
            Flow(loops, S("a")),
            Flow("", S("a", """ "when": [] """)),
            Flow("", S("a", """ "output": {"local": {"sections": ["cause"]}} """)),
            Flow("", S("a", """ "hash": {"lock": "plan"} """)),
            Flow("", Gate("g", """ "binds": "plan" """)),
            Flow("", Gate("g", """ "timeout": "none" """)),
            Flow("", S("a", """ "routes": {"failed": {"ask": {"timeout": "none"}}} """)),
            Flow(""" "loops": {"l": {"max": 1}} """, S("a", """ "routes": {"failed": {"goto": "a", "loop": "l", "else": {"ask": {"choices": {"x": {"ask": {"timeout": "none"}}}}}}} """)),
        };
        foreach (var spec in lone) CatalogFlowPolicy.RequiredEngine(spec).Should().Be(8, spec);
        CatalogFlowPolicy.RequiredEngine(Flow(""" "loops": {"l": {"max": 1}} """, S("a", """ "routes": {"failed": "ask"} """))).Should().Be(5);

        var file = SampleSubFlows.File("sample", Flow(Mode, Stages));
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=8", ">=7").Replace(">=8", ">=7"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow, "an engine 7 cell would drop the fields without saying so");
    }

    [Test]
    public void State_saved_by_engine_7_goes_on_as_before()
    {
        const string saved = """
            {"workflowId":"sample","spec":{"workflow_id":"sample","max_steps":60,"loops":{"l":{"max":1}},"stages":[
              {"stage_id":"a","title":"a","role":"developer","kind":"work","result":["x"],"routes":{"x":"next"},"max_retries":0},
              {"stage_id":"b","title":"b","role":"developer","kind":"work","routes":{"failed":{"ask":{"choices":{"back":{"goto":"a","loop":"l"}}}}},"max_retries":0}]},
             "protocolVersion":"v3","depth":1,"stageIndex":0,"steps":0,"reviseRounds":0,"waitSeq":0,"currentStageApproved":false,"stagesWithResult":[],"attempts":{}}
            """;
        var state = Stored(CatalogFlowPolicy.Deserialize(saved));
        CatalogFlowPolicy.Serialize(state).Should().NotContainAny("inputs", "results", "skipped", "hashes", "bound", "timeout", "noTimeout");
        var ask = Fail(Send(state, result: "x"));
        CatalogFlowPolicy.PendingApprovalOf(ask)!.TimeoutSeconds.Should().Be(3600);
        CatalogFlowPolicy.Serialize(ask).Should().NotContain("noTimeout");
        Answer(ask, "back").CurrentStageId.Should().Be("a");
    }

    [Test]
    public void The_example_in_the_readme_is_valid()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "flows/brain/README.md"))) dir = dir.Parent;
        var text = System.IO.File.ReadAllText(Path.Combine(dir!.FullName, "flows/brain/README.md"));
        var section = text[text.IndexOf("(engine 8)", StringComparison.Ordinal)..];
        var json = section.Split("```json")[1].Split("```")[0];
        CatalogFlowPolicy.ValidateSpec(json).Should().BeEmpty();
        CatalogFlowPolicy.RequiredEngine(json).Should().Be(8);
    }

    [Test]
    public void A_new_attempt_forgets_the_result_before_its_approval_is_asked()
    {
        var state = Begin(null, """ "loops": {"l": {"max": 2}} """,
            S("a", """ "human_approval_action": "sample.apply", "result": ["ready"], "routes": {"ready": "next", "denied": "next"} """),
            S("check", """ "result": ["again", "done"], "routes": {"again": {"goto": "a", "loop": "l"}, "done": "next"} """),
            S("b", """ "when": [{"stage": "a", "in": ["ready"]}] """), S("c"));
        state = Send(Send(Answer(state, "approve"), result: "ready"), result: "again");
        state.CurrentStageId.Should().Be("a");
        state.Results.Should().NotContainKey("a", "it is asked again");
        state = Send(Answer(state, "decline"), result: "done");
        state.CurrentStageId.Should().Be("c", "the person said no this time, so 'a' has no result");
    }

    [Test]
    public void A_label_table_says_what_to_use_when_no_label_matches()
    {
        Accepted(""" "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"*": "short"}}} """, S("a"));
        Refused("needs a \"*\" entry", """ "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"Size: large": "full"}}} """, S("a"));
        Refused("does not list", """ "inputs": {"mode": {"values": ["short"], "from_labels": {"*": "full"}}} """, S("a"));
    }
}
