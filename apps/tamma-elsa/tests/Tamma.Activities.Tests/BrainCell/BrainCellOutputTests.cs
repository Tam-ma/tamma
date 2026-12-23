using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Output contracts (<c>output</c>) and the receipt's <c>report</c>, engine 8.</summary>
[TestFixture]
public class BrainCellOutputTests
{
    private const string Report = """ "report": {"verdict": {"enum": ["ready", "unclear"]}, "met": {"count": true}, "all": {"count": true}, "masks": {"bool": true}, "doc": {"sha256": true}} """;
    private const string Results = """ "result": ["ready", "unclear"], "routes": {"ready": "next", "unclear": {"goto": "c"}} """;

    /// <summary>Rules on <see cref="Report"/>, in order.</summary>
    private static string Check(string output, string more = Results) => S("a", $"\"output\": {{{output}}}{(more.Length > 0 ? "," + more : "")}");

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void A_field_has_one_closed_type()
    {
        Accepted("", Check(Report), S("c"));
        Accepted("", Check(""" "local": {"questions": {"max_items": 5, "max_chars": 500}, "sections": ["cause"], "documents": ["test_report"]} """, ""));
        void Wrong(string because, string report) => Refused(because, "", Check($"\"report\": {report}", ""));
        Wrong("1 to 16 fields", "{}");
        Wrong("1 to 16 fields", $"{{{string.Join(",", Enumerable.Range(0, 17).Select(i => $"\"f{i}\": {{\"bool\": true}}"))}}}");
        Wrong("a name is lower-case", """{"Some text": {"bool": true}}""");
        foreach (var type in new[] { "{}", "{\"bool\": false}", "{\"bool\": true, \"count\": true}", "null" }) Wrong("one of enum, count, bool or sha256", $"{{\"x\": {type}}}");
        foreach (var values in new[] { "[]", "[\"x\", \"x\"]", "[\"Free text\"]" }) Wrong("different ids", $"{{\"x\": {{\"enum\": {values}}}}}");
        Wrong("JSON is invalid", """{"x": {"string": true}}""");
        Refused("a report, a local part or both", "", Check("", ""));
        Refused("JSON is invalid", "", Check(""" "schema": {} """, ""));
    }

    [Test]
    public void The_local_part_has_bounded_caps()
    {
        void Wrong(string because, string local) => Refused(because, "", Check($"\"local\": {local}", ""));
        Wrong("1 to 16 fields", "{}");
        Wrong("a name is lower-case", """{"Some text": {"max_items": 1}}""");
        foreach (var cap in new[] { "{}", "{\"max_items\": 0}", "{\"max_items\": 101}", "{\"max_chars\": 10001}", "{\"min\": 1}", "\"text\"", "{\"max_chars\": \"5\"}" })
            Wrong("max_items (1 to 100)", $"{{\"questions\": {cap}}}");
        foreach (var list in new[] { "[]", "[\"Free text\"]", "{\"max_items\": 1}" }) Wrong("output.local.sections lists", $"{{\"sections\": {list}}}");
    }

    [Test]
    public void Only_a_stage_with_a_step_has_an_output()
    {
        Refused("a gate has no output", "", Gate("g", $"\"output\": {{{Report}}}"));
        Refused("output cannot be used with sub_flow", "", SampleSubFlows.Sub("a", "sample-child", $"\"output\": {{{Report}}}, {SampleSubFlows.Plain}"));
        Refused("which may have nothing to do", "", S("l"), BrainCellForEachTests.Each("e", "l", """ "on_fail": {"goto": "u"} """),
            BrainCellForEachTests.Each("u", "e", $"\"only_on_fail\": true, \"output\": {{{Report}}}"));
    }

    [Test]
    public void The_result_can_come_from_an_enum_with_the_same_values()
    {
        Accepted("", Check(Report + """, "result_from": "verdict" """), S("c"));
        foreach (var from in new[] { "met", "other" }) Refused("output.result_from", "", Check(Report + $", \"result_from\": \"{from}\""), S("c"));
        Refused("output.result_from", "", Check(Report + """, "result_from": "verdict" """, ""));
        Refused("output.result_from", "", Check(Report + """, "result_from": "verdict" """, """ "result": ["ready"], "routes": {"ready": "next"} """), S("c"));
    }

    [TestCase("""{"eq": ["met", "all"]}""")]
    [TestCase("""{"ne": ["met", 0]}""")]
    [TestCase("""{"gt": ["met", 1000000]}""")]
    [TestCase("""{"lte": ["met", "all"]}""")]
    [TestCase("""{"is": ["masks", false]}""")]
    [TestCase("""{"in": ["verdict", ["ready"]]}""")]
    public void A_rule_compares_values_of_its_type(string condition)
        => Accepted("", Check(Report + $", \"rules\": [{{\"if\": {condition}, \"result\": \"unclear\"}}, {{\"if\": {condition}, \"result\": \"failed\"}}]"), S("c"));

    [TestCase("""{}""")]
    [TestCase("""{"eq": ["met", 0], "ne": ["met", 1]}""")]
    [TestCase("""{"eq": ["met"]}""")]
    [TestCase("""{"eq": ["met", 1000001]}""")]
    [TestCase("""{"eq": ["met", -1]}""")]
    [TestCase("""{"eq": ["met", "other"]}""")]
    [TestCase("""{"eq": ["verdict", "met"]}""")]
    [TestCase("""{"eq": [0, "met"]}""")]
    [TestCase("""{"lt": ["met", 1]}""")]
    [TestCase("""{"is": ["met", true]}""")]
    [TestCase("""{"is": ["masks", "yes"]}""")]
    [TestCase("""{"in": ["verdict", []]}""")]
    [TestCase("""{"in": ["verdict", ["other"]]}""")]
    [TestCase("""{"in": ["met", [1]]}""")]
    public void Any_other_condition_is_refused(string condition)
        => Refused("output.rules: if is one of", "", Check(Report + $", \"rules\": [{{\"if\": {condition}, \"result\": \"unclear\"}}]"), S("c"));

    [Test]
    public void Rules_are_few_and_give_a_declared_result()
    {
        const string rule = """{"if": {"is": ["masks", true]}, "result": "unclear"}""";
        Refused("1 to 8 rules", "", Check(Report + $", \"rules\": [{string.Join(",", Enumerable.Repeat(rule, 9))}]"), S("c"));
        Refused("a result is one the stage declares", "", Check(Report + $", \"rules\": [{rule.Replace("unclear", "other")}]"), S("c"));
        Refused("a result is one the stage declares", "", Check(Report + $", \"rules\": [{rule}]", ""), S("c"));
        Accepted("", Check(Report + $", \"rules\": [{rule.Replace("unclear", "failed")}]", ""), S("c"));
    }

    // ── a run ───────────────────────────────────────────────────────────

    private static readonly string Doc = new('d', 64);
    private static string Values(string verdict = "ready", int met = 2, int all = 2, bool masks = false)
        => $$"""{"verdict": "{{verdict}}", "met": {{met}}, "all": {{all}}, "masks": {{(masks ? "true" : "false")}}, "doc": "{{Doc}}"}""";

    private static CatalogFlowState Judged(string more = "", int retries = 0) => Begin(null, "", S("a", $"\"max_retries\": {retries}, \"output\": {{{Report}, " + """
        "result_from": "verdict", "rules": [
          {"if": {"is": ["masks", true]}, "result": "failed"},
          {"if": {"eq": ["all", 0]}, "result": "unclear"},
          {"if": {"ne": ["met", "all"]}, "result": "unclear"}]},
        """ + Results + more), S("b"), S("c"));

    [Test]
    public void The_report_gives_the_result_and_the_first_rule_that_matches_overrides_it()
    {
        Send(Judged(), report: Values()).CurrentStageId.Should().Be("b");
        Send(Judged(), result: "ready", report: Values()).CurrentStageId.Should().Be("b");
        Send(Judged(), report: Values("unclear")).CurrentStageId.Should().Be("c");
        Send(Judged(), report: Values(met: 0, all: 0)).CurrentStageId.Should().Be("c", "no criteria is not a pass");
        Send(Judged(), report: Values(met: 1)).CurrentStageId.Should().Be("c");
        Ended(Send(Judged(), report: Values(met: 0, all: 0, masks: true)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonOutputInvalid);
    }

    [TestCase(null, TestName = "nothing reported")]
    [TestCase("""{}""", TestName = "an empty report")]
    [TestCase("""{"verdict": "ready", "met": 2, "all": 2, "masks": false}""", TestName = "a value left out")]
    [TestCase("""{"verdict": "ready", "met": 2, "all": 2, "masks": false, "doc": "DOC", "extra": 1}""", TestName = "a value nobody declared")]
    [TestCase("""{"verdict": "other", "met": 2, "all": 2, "masks": false, "doc": "DOC"}""", TestName = "an enum value nobody declared")]
    [TestCase("""{"verdict": "ready", "met": true, "all": 2, "masks": false, "doc": "DOC"}""", TestName = "a count that is a bool")]
    [TestCase("""{"verdict": "ready", "met": 2, "all": 2, "masks": 1, "doc": "DOC"}""", TestName = "a bool that is a count")]
    [TestCase("""{"verdict": "ready", "met": 2, "all": 2, "masks": false, "doc": "ready"}""", TestName = "a sha256 that is an id")]
    public void A_report_that_does_not_fit_is_a_failed_attempt(string? report)
    {
        var state = Send(Judged(retries: 1), report: report?.Replace("DOC", Doc));
        (state.CurrentStageId, state.IsTerminal).Should().Be(("a", false), "one retry is left");
        Ended(Send(state, report: report?.Replace("DOC", Doc)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonOutputInvalid);
    }

    [Test]
    public void A_receipt_that_contradicts_itself_is_a_failed_attempt()
        => Ended(Send(Judged(), result: "unclear", report: Values()), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonOutputInvalid);

    [Test]
    public void A_rule_does_not_stand_in_for_a_missing_result()
    {
        var state = Begin(null, "", S("a", """ "output": {"report": {"met": {"count": true}}, "rules": [{"if": {"eq": ["met", 0]}, "result": "unclear"}]}, """ + Results), S("b"), S("c"));
        Ended(Send(state, report: """{"met": 0}"""), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
        Send(state, result: "ready", report: """{"met": 0}""").CurrentStageId.Should().Be("c");
        Send(state, result: "ready", report: """{"met": 1}""").CurrentStageId.Should().Be("b");
    }

    [Test]
    public void A_done_action_is_not_repeated_for_a_bad_report()
        => Ended(Send(Judged(retries: 3), report: "{}", action: ActionOutcome.Done), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonOutputInvalid);

    [Test]
    public void A_report_never_hides_a_failure_a_refusal_or_a_pending_approval()
    {
        Ended(Send(Judged(), ReceiptStatus.Failed, report: Values()), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Send(Judged(), report: Values(), action: ActionOutcome.Denied), DesktopDirectiveKinds.Escalate, "blocked");
        Send(Judged(), report: Values(), action: ActionOutcome.NeedsApproval).PendingAsk!.Approval.Should().BeTrue();
    }

    [Test]
    public void The_step_carries_the_contract_and_the_state_keeps_no_report()
    {
        var state = Judged();
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(state)).Should().Contain("\"output\":{\"report\":{\"verdict\":{\"enum\":[\"ready\",\"unclear\"]},\"met\":{\"count\":true}");
        CatalogFlowPolicy.Serialize(Send(state, report: Values(met: 1))).Should().NotContain(Doc);
    }

    [TestCase("""{"x": "Some free text"}""")]
    [TestCase("""{"x": null}""")]
    [TestCase("""{"x": ["a"]}""")]
    [TestCase("""{"x": {"a": 1}}""")]
    [TestCase("""{"x": 1.5}""")]
    [TestCase("""{"x": -1}""")]
    [TestCase("""{"x": 1000001}""")]
    [TestCase("""{"Some free text": 1}""")]
    public void A_report_with_anything_else_is_malformed(string report)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(report)!;
        CatalogReport.IsWellFormed(values).Should().BeFalse();
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Report = values }).Should().NotContain("report");
    }

    // ── one name, one value ─────────────────────────────────────────────

    [TestCase("""{"status":"succeeded","report":{"met":-1,"met":1}}""")]
    [TestCase("""{"status":"succeeded","report":{"met":-1,"m\u0065t":1}}""")]
    [TestCase("""{"status":"succeeded","hashes":{"plan":"x","plan":"y"}}""")]
    [TestCase("""{"status":"succeeded","status":"failed"}""")]
    [TestCase("""{"status":"succeeded","items":[{"id":"target-0","status":"failed","status":"succeeded"}]}""")]
    [TestCase("""{"status":"succeeded","something_new":[{"a":1,"a":2}]}""")]
    public void A_receipt_with_a_name_twice_is_refused(string receipt)
        => FluentActions.Invoking(() => BrainCellWire.Deserialize<StepReceipt>(System.Text.Encoding.UTF8.GetBytes(receipt).AsSpan()))
            .Should().Throw<JsonException>();

    [Test]
    public void The_same_name_in_two_objects_is_fine()
        => BrainCellWire.Deserialize<StepReceipt>("""{"status":"succeeded","items":[{"id":"target-0","status":"succeeded"},{"id":"target-1","status":"succeeded"}],"report":{"status":true}}"""u8)
            .Items.Should().HaveCount(2);

    [Test]
    public void A_spec_with_a_name_twice_is_refused()
    {
        CatalogFlowPolicy.ValidateSpec("""{"stages": [{"stage_id": "a", "title": "A", "role": "developer", "kind": "work", "kind": "gate"}]}""")
            .Should().ContainSingle(e => e.Contains("more than once"));
        Refused("more than once", """ "loops": {"l": {"max": 1, "max": 9}} """, S("a"));
        Refused("more than once", """ "inputs": {"mode": {"values": ["x", "y"], "from_labels": {"*": "x", "*": "y"}}} """, S("a"));
    }

    // ── repair_turns (engine 20) ────────────────────────────────────────

    private static string Repair(string turns, string rest = """ "local": {"notes": {"max_items": 3}}, """)
        => S("a", $$""" "output": { {{rest}} "repair_turns": {{turns}} } """);

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(3)]
    public void The_step_says_how_often_a_result_may_be_corrected(int? turns)
    {
        var stage = turns is { } n ? Repair($"{n}") : S("a", """ "output": {"local": {"notes": {"max_items": 3}}} """);
        Accepted("", stage);
        CatalogFlowPolicy.RequiredEngine(Flow("", stage)).Should().Be(turns is null ? 8 : 20);
        var output = JsonDocument.Parse(BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(Begin(null, "", stage)))).RootElement.GetProperty("output");
        output.TryGetProperty("repair_turns", out var sent).Should().Be(turns is not null);
        if (turns is not null) sent.GetInt32().Should().Be(turns);
    }

    [TestCase("4")]
    [TestCase("-1")]
    [TestCase("1.5")]
    [TestCase("\"two\"")]
    [TestCase("true")]
    public void Any_other_value_is_refused(string turns) => Problems("", Repair(turns)).Should().NotBeEmpty();

    [Test]
    public void Repair_turns_need_an_output()
    {
        Refused("output has a report, a local part or both", "", Repair("2", rest: ""));
        CatalogFlowPolicy.UnknownFieldProblems(Flow("", S("a", """ "repair_turns": 2 """)), 20).Should().ContainSingle(p => p.Contains("there is no field 'repair_turns'"));
    }
}
