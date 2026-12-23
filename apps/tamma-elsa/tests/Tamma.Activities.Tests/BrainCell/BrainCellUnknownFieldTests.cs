using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>From engine 17 on, a version with a field the engine does not know is refused.</summary>
[TestFixture]
public class BrainCellUnknownFieldTests
{
    /// <summary>What the checker says about a version with exactly this spec text.</summary>
    /// <param name="onActivity">The spec is written on the init activity instead of the workflow.</param>
    private static string[] ProblemsAt(int engine, string spec, bool onActivity = false)
    {
        var file = SampleSubFlows.File("sample", Flow("", S("a")), change: d =>
        {
            d["requires"]!["engine"] = $">={engine}";
            if (spec.Contains("sample-child", StringComparison.Ordinal)) d["requires"]!["flows"] = new JsonObject { ["sample-child"] = "1.0.0" };
            if (!onActivity)
            {
                d["customProperties"]!["tamma:catalogSpec"] = JsonNode.Parse(spec);
                return;
            }
            var init = d["root"]!["activities"]!.AsArray().Single(a => (string?)a!["type"] == CatalogFlowActivities.InitTypeName)!;
            init["specJson"] = new JsonObject { ["typeName"] = "String", ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = spec } };
        });
        return BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Select(p => p.Detail).ToArray();
    }

    [Test]
    public void A_misspelled_field_is_refused_by_name_from_engine_17_on([Values] bool onActivity)
    {
        var spec = Flow("", S("a"), S("look", """ "readonly": true, "allowed_tools": ["read", "bash"] """));
        ProblemsAt(17, spec, onActivity).Should().Equal("stage 'look': there is no field 'readonly'");
        ProblemsAt(16, spec, onActivity).Should().BeEmpty("a published version stays as it is");
    }

    [Test]
    public void The_spec_itself_and_on_fail_are_checked_too()
    {
        var spec = Flow(""" "max_step": 5 """, S("a", """ "Kind": "work", "on_fail": {"goto": "undo", "loop": "l"} """), S("undo", """ "only_on_fail": true """));
        ProblemsAt(17, spec).Should().BeEquivalentTo("catalog spec: there is no field 'max_step'", "stage 'a': there is no field 'Kind'",
            "stage 'a': on_fail: there is no field 'loop'");
        ProblemsAt(16, spec).Should().BeEmpty();
    }

    /// <summary>These were always refused. None of them may start to let a field through.</summary>
    [TestCase(""" "for_each": {"from_stage": "a", "extra": 1} """)]
    [TestCase(""" "output": {"report": {"n": {"count": true, "extra": 1}}} """)]
    [TestCase(""" "output": {"extra": 1} """)]
    [TestCase(""" "hash": {"lock": "plan", "extra": 1} """)]
    [TestCase(""" "when": [{"input": "mode", "in": ["x"], "extra": 1}] """)]
    [TestCase(""" "brief": {"fill": "x", "extra": 1} """)]
    [TestCase(""" "prompt": {"role": "r", "action": "a", "extra": 1} """)]
    [TestCase(""" "after": [{"type": "git_action", "key": "push", "extra": 1}] """)]
    [TestCase(""" "sub_flow": {"workflow_id": "x", "version": "1.0.0", "extra": 1} """)]
    [TestCase(""" "questions_from": {"stage": "a", "field": "q", "extra": 1} """)]
    [TestCase(""" "routes": {"failed": {"goto": "a", "extra": 1}} """)]
    [TestCase(""" "routes": {"failed": {"ask": {"extra": 1}}} """)]
    public void The_other_objects_of_a_stage_refuse_it_in_every_version(string field)
    {
        foreach (var engine in new[] { 16, 17 })
            ProblemsAt(engine, Flow("", S("a"), S("b", field))).Should().Contain(p => p.Contains("stage 'b'") && p.Contains("'extra'"));
    }

    [Test]
    public void Every_known_field_loads_at_engine_17()
    {
        var specs = new[]
        {
            // Without routes: the older way to go back and to undo.
            Flow(""" "workflow_id": "sample", "max_steps": 20, "max_revise_rounds": 2 """,
                S("a", """
                    "skill": "tidy", "allowed_tools": ["read", "bash"], "read_only": true, "recommended_tier": "fast", "max_retries": 1,
                    "brief": "Look.", "prompt": {"role": "devops", "action": "look"}, "acceptance_checks": ["It is clear."], "output_schema": "notes"
                    """),
                S("check", """ "on_revise_stage": "a", "reads_stages": ["a"], "proof_kind": "review_approved" """, "review_vote"),
                Gate("ask", """ "human_approval_action": "prod.deploy", "human_approval_question": "Go on?", "timeout_seconds": 600 """),
                S("b", """ "on_fail": {"goto": "undo"} """),
                S("undo", """ "only_on_fail": true """)),
            Flow("""
                "loops": {"l": {"max": 1}}, "outcomes": {"tidied": "complete"}, "hashes": ["plan"],
                "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"big": "full", "*": "short"}}}
                """,
                S("plan", """
                    "hash": {"lock": "plan"}, "result": ["ok", "more"], "routes": {"ok": "next", "more": {"goto": "plan", "loop": "l", "else": "escalate"}},
                    "output": {"local": {"questions": {"max_items": 5}}}
                    """),
                Gate("answers", """ "questions_from": {"stage": "plan", "field": "questions"}, "reads_stages": ["plan"], "choices": {"go": "Go on", "stop": "Stop"}, "routes": {"go": "next", "stop": "escalate"} """),
                Gate("approve", """ "binds": "plan", "timeout": "none" """),
                S("each", """ "for_each": {"from_stage": "plan"}, "when": [{"input": "mode", "in": ["full"]}] """),
                S("vote", """ "seats": ["tester", "devops"], "pass": "all" """, "review_vote"),
                S("send", """ "after": [{"type": "git_action", "key": "push"}] """),
                S("open", """ "call": {"type": "git_action", "key": "open_pull_request"} """, "bookkeeping"),
                S("run", """ "sub_flow": {"workflow_id": "sample-child", "version": "1.0.0", "inputs": {}}, "routes": {"completed": {"end": "tidied"}, "escalated": "escalate", "halted": "halt"} """),
                S("last", """ "finally": true """)),
        };
        foreach (var spec in specs) ProblemsAt(17, spec).Should().BeEmpty();

        // action_key is known, and refused from engine 14 on with its own words.
        var all = specs.Select(s => JsonNode.Parse(s)!.AsObject()).ToList();
        all.SelectMany(s => s.Select(f => f.Key)).Distinct().Should().BeEquivalentTo(Known(typeof(CatalogFlowSpec)), "each field needs a place in the flows above");
        all.SelectMany(s => s["stages"]!.AsArray()).SelectMany(s => s!.AsObject().Select(f => f.Key)).Distinct().Append("action_key")
            .Should().BeEquivalentTo(Known(typeof(CatalogStageSpec)), "each field needs a place in the flows above");

        static IEnumerable<string> Known(Type type)
            => type.GetProperties().Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name).OfType<string>();
    }

    [Test]
    public void A_spec_that_cannot_be_read_is_left_to_the_other_checks()
    {
        foreach (var spec in new[] { "{", "[]", "3", """{"stages": 1}""", """{"stages": [1, {"on_fail": 2}]}""" })
            CatalogFlowPolicy.UnknownFieldProblems(spec, 17).Should().BeEmpty(spec);
    }
}
