using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>What the checker accepts and refuses in a version that uses routes.</summary>
[TestFixture]
public class BrainCellRoutesCheckerTests
{
    private const string Loops = """ "loops": {"l": {"max": 2}, "m": {"max": 1}, "n": {"max": 1}, "o": {"max": 1}} """;
    private const string Undo = """ "only_on_fail": true """;

    private static IReadOnlyList<string> Problems(string top, params string[] stages) => CatalogFlowPolicy.ValidateSpec(Flow(top, stages));

    private static void Accepted(string top, params string[] stages) => Problems(top, stages).Should().BeEmpty();

    private static void Refused(string because, string top, params string[] stages)
        => Problems(top, stages).Should().Contain(e => e.Contains(because));

    /// <summary>A stage with these routes, and results for the keys that need one.</summary>
    private static string R(string id, string routes, string more = "") => S(id, $"\"routes\": {{{routes}}}{(more.Length > 0 ? "," + more : "")}");

    [Test]
    public void Keys_are_closed()
    {
        Accepted("", R("a", """ "pass": "next", "revise": "escalate", "failed": "halt", "blocked": "escalate", "denied": "escalate", "needs_approval": "ask" """));
        Accepted("", R("a", """ "timed_out": "escalate" """, """ "human_approval_action": "sample.apply" """));
        Accepted("", Gate("g", """ "routes": {"pass": "next", "denied": "escalate", "timed_out": "halt"} """));

        Refused("not a reserved key", "", R("a", """ "passed": "next" """));
        Refused("routes.timed_out cannot fire", "", R("a", """ "timed_out": "escalate" """));
        Refused("routes.blocked cannot fire", "", Gate("g", """ "routes": {"blocked": "ask"} """));
        Refused("routes.pass cannot fire", "", S("a", """ "result": ["x"], "routes": {"x": "next", "pass": "next"} """));
        Refused("routes.pass cannot fire", "", Gate("g", """ "choices": {"x": "X"}, "routes": {"x": "next", "pass": "next"} """));
        Refused("routes.hash_changed cannot fire", "", R("a", """ "hash_changed": "ask" """));
        Refused("routes.depth_limit cannot fire", "", R("a", """ "depth_limit": "halt" """));
    }

    [Test]
    public void Every_declared_value_needs_a_route()
    {
        Accepted("", S("a", """ "result": ["x", "y"], "routes": {"x": "next", "y": "halt"} """));
        Refused("no route for 'y'", "", S("a", """ "result": ["x", "y"], "routes": {"x": "next"} """));
        Refused("no route for 'y'", "", Gate("g", """ "choices": {"x": "X", "y": "Y"}, "routes": {"x": "next"} """));
        Refused("no route for 'x'", "", S("a", """ "result": ["x"] """));
    }

    [Test]
    public void Results_choices_and_names_are_ids()
    {
        Refused("an id is lower-case", "", S("a", """ "result": ["Not ok"], "routes": {"Not ok": "next"} """));
        Refused("'failed' is a reserved key", "", S("a", """ "result": ["failed"], "routes": {"failed": "next"} """));
        Refused("repeats a value", "", S("a", """ "result": ["x", "x"], "routes": {"x": "next"} """));
        Refused("a gate has choices", "", Gate("g", """ "result": ["x"], "routes": {"x": "next"} """));
        Refused("only allowed on a gate", "", S("a", """ "choices": {"x": "X"}, "routes": {"x": "next"} """));
        Refused("a name is lower-case", """ "loops": {"A b": {"max": 1}} """, S("a"));
        Refused("a name is lower-case", """ "outcomes": {"A b": "complete"} """, S("a"));
        Refused("complete or escalate", """ "outcomes": {"x": "halt"} """, S("a"));
        Refused("always complete", """ "outcomes": {"completed": "escalate"} """, S("a"));
        Refused("wait_expired is the cell's own ending", """ "outcomes": {"wait_expired": "escalate"} """, S("a"));
        Refused("run_expired is the cell's own ending", """ "outcomes": {"run_expired": "complete"} """, S("a"));
        Refused("ask reason is not an id", "", R("a", """ "failed": {"ask": {"reason": "Some text"}} """));
        Refused("ask reason wait_expired is the cell's own ending", "", R("a", """ "failed": {"ask": {"reason": "wait_expired"}} """));
        Refused("ask reason run_expired is the cell's own ending", "", R("a", """ "failed": {"ask": {"reason": "run_expired"}} """));
        Refused("a choice is not an id", "", R("a", """ "failed": {"ask": {"choices": {"Some text": "retry"}}} """));
    }

    [Test]
    public void Targets_exist()
    {
        const string outcomes = """ "outcomes": {"done": "complete"} """;
        Accepted(outcomes, R("a", """ "pass": {"end": "done"} """));
        Refused("does not name a declared outcome", outcomes, R("a", """ "pass": {"end": "dome"} """));
        Refused("goto does not match", "", R("a", """ "failed": {"goto": "x"} """));
        Refused("loop is not declared", "", R("a", """ "failed": {"goto": "b", "loop": "x"} """), S("b"));
        Refused("reset names a loop that is not declared", "", R("a", """ "failed": {"ask": {"choices": {"x": {"goto": "b", "reset": ["x"]}}}} """), S("b"));
    }

    [TestCase(""" {"goto": "b", "next": 1} """, "may be used together")]
    [TestCase(""" {"end": "completed", "next_flow": 1} """, "next_flow is a string")]
    [TestCase(""" {"goto": "b", "next_flow": "other"} """, "may be used together")]
    [TestCase(""" {"retry": {"attempts": 2}} """, "retry takes only")]
    [TestCase(""" {} """, "holds goto, end, ask or retry")]
    [TestCase(""" "later" """, "not a route word")]
    [TestCase(" 1 ", "a word or an object")]
    [TestCase(" null ", "a word or an object")]
    public void A_route_that_cannot_be_read_is_named(string route, string because)
    {
        Refused(because, "", R("a", $"\"failed\": {route}"), S("b"));
        Problems("", R("a", $"\"failed\": {route}"), S("b")).Should().ContainSingle(e => e.StartsWith("stage 'a': routes.failed:"));
    }

    [Test]
    public void Going_back_needs_a_loop()
    {
        Accepted(Loops, S("a"), R("b", """ "failed": {"goto": "a", "loop": "l"} """));
        Accepted("", R("a", """ "failed": {"goto": "b"} """), S("b"));
        Refused("going back needs a loop", Loops, S("a"), R("b", """ "failed": {"goto": "a"} """));
        Refused("going back needs a loop", Loops, R("a", """ "failed": {"goto": "a"} """));
        Refused("going back needs a loop", Loops, S("a"), R("b", """ "failed": {"ask": {"choices": {"back": {"goto": "a", "reset": ["l"]}}}} """));
        Refused("going back needs a loop", Loops, S("a"), R("b", """ "failed": {"goto": "a", "loop": "l", "else": {"goto": "b"}} """));
    }

    [Test]
    public void Else_chains_are_short_and_change_the_loop()
    {
        static string Chain(params string[] loops)
            => loops.AsEnumerable().Reverse().Aggregate("\"ask\"", (rest, loop) => $"{{\"goto\": \"a\", \"loop\": \"{loop}\", \"else\": {rest}}}");
        Accepted(Loops, R("a", $"\"failed\": {Chain("l", "m", "n")}"));
        Refused("at most 3 elses", Loops, R("a", $"\"failed\": {Chain("l", "m", "n", "o")}"));
        Refused("must not use the same loop", Loops, R("a", $"\"failed\": {Chain("l", "l")}"));
        Refused("else needs a loop", Loops, R("a", """ "failed": {"goto": "b", "else": "ask"} """), S("b"));
    }

    [Test]
    public void Only_a_person_resets_a_loop_or_retries()
    {
        const string back = """ {"goto": "a", "loop": "l", "reset": ["m"]} """;
        Accepted(Loops, R("a", $"\"failed\": {{\"ask\": {{\"choices\": {{\"x\": {back}, \"y\": \"retry\"}}}}}}"));
        Accepted(Loops, S("a"), Gate("g", $"\"choices\": {{\"x\": \"X\", \"y\": \"Y\", \"z\": \"Z\"}}, \"routes\": {{\"x\": {back}, \"y\": \"retry\", \"z\": \"next\"}}"));
        Refused("only a person's choice may reset", Loops, R("a", $"\"failed\": {back}"));
        Refused("only a person's choice may reset", Loops, S("a"), Gate("g", $"\"routes\": {{\"timed_out\": {back}}}"));
        Refused("retry is only for a person's choice", "", R("a", """ "failed": "retry" """));
        Refused("retry is only for a person's choice", "", S("a", """ "result": ["x"], "routes": {"x": {"retry": {"attempts": 1}}} """));
    }

    [Test]
    public void Undo_stages_are_reached_only_by_a_failure_and_only_go_on()
    {
        Accepted("", R("a", """ "failed": {"goto": "u"}, "denied": {"goto": "v"} """), S("u", Undo), S("v", Undo));
        Accepted("", Gate("g", """ "routes": {"timed_out": {"goto": "u"}} """), S("u", Undo));
        Accepted("", R("a", """ "failed": {"ask": {"choices": {"retry": "retry", "undo": {"goto": "u"}}}} """), S("u", Undo));
        Accepted("", R("a", """ "failed": {"goto": "u"} """), R("u", """ "pass": "next", "failed": "next", "blocked": "halt", "denied": "escalate" """, Undo));

        Refused("only failed, denied and timed_out", "", R("a", """ "pass": {"goto": "u"} """), S("u", Undo));
        Refused("only failed, denied and timed_out", "", R("a", """ "blocked": {"goto": "u"} """), S("u", Undo));
        Refused("must come later", Loops, R("a", """ "failed": {"goto": "u"} """), S("u", Undo), R("b", """ "failed": {"goto": "u", "loop": "l"} """));
        Refused("only goes to next, escalate or halt", "", R("a", """ "failed": {"goto": "u"} """), R("u", """ "failed": "ask" """, Undo));
        Refused("only goes to next, escalate or halt", "", R("a", """ "failed": {"goto": "u"} """), R("u", """ "pass": {"goto": "b"} """, Undo), S("b"));
    }

    [Test]
    public void Every_stage_can_be_reached()
    {
        Accepted("", S("a", """ "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "c"}} """), R("b", """ "pass": "complete" """), S("c"));
        Refused("stage 'b': no route leads to it", "", R("a", """ "pass": {"goto": "c"} """), S("b"), S("c"));
        Refused("only_on_fail, but no failed", "", R("a", """ "pass": "next" """), S("u", Undo));
        Refused("only_on_fail, but no failed", "", R("a", """ "failed": {"goto": "u"} """), R("u", """ "pass": "halt" """, Undo), S("v", Undo));
        Refused("at least one stage without", "", S("t", """ "finally": true """));
    }

    [Test]
    public void Every_stage_can_end_the_run()
    {
        const string wait = """ {"ask": {"choices": {"again": "retry"}}} """;
        string Stuck(string failed) => R("a", $"\"pass\": {wait}, \"failed\": {failed}, \"blocked\": {wait}, \"denied\": {wait}");
        Accepted("", Stuck("\"escalate\""));
        Refused("none of its routes ever ends the run", "", Stuck(wait));
    }

    [Test]
    public void A_stage_that_changes_something_reads_only_what_always_ran()
    {
        const string edits = """, "allowed_tools": ["read", "edit"] """;
        string Branch() => S("a", """ "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "c"}} """);
        Accepted("", Branch(), S("b"), S("c", """ "reads_stages": ["b"] """));
        Accepted("", Branch(), S("b"), S("c", """ "reads_stages": ["a"] """ + edits));
        Refused("reads_stages 'b' can be skipped", "", Branch(), S("b"), S("c", """ "reads_stages": ["b"] """ + edits));
        // A later stage that sends the run back here is left out until it has run.
        Accepted(Loops, S("a"), S("b", """ "reads_stages": ["c"] """ + edits), R("c", """ "revise": {"goto": "b", "loop": "l"} """));
        Refused("'b' always runs later", "", R("a", """ "pass": "next" """, """ "reads_stages": ["b"] """), S("b"));
        Refused("'t' runs only at the end", "", S("t", """ "finally": true """), S("a", """ "reads_stages": ["t"] """));
        Accepted("", R("a", """ "failed": {"goto": "u"} """), S("u", Undo + """, "reads_stages": ["a"] """ + edits), S("t", """ "finally": true, "reads_stages": ["a"] """ + edits));
    }

    private const string Edits = """, "allowed_tools": ["read", "edit"] """;
    private const string Asks = """ "human_approval_action": "sample.apply" """;

    [TestCase(""" "denied": "next" """)]
    [TestCase(""" "timed_out": "next" """)]
    [TestCase(""" "denied": {"ask": {"choices": {"skip": "next"}}} """)]
    [TestCase(""" "failed": "next", "denied": {"goto": "b", "loop": "l"} """)]
    public void A_refused_or_unanswered_approval_leaves_no_output(string routes)
    {
        Refused("reads_stages 'b' can be skipped", Loops, S("a"), R("b", routes, Asks), S("c", """ "reads_stages": ["b"] """ + Edits));
        Refused("reads_stages 'b' can be skipped", Loops, R("b", routes, Asks), S("c", """ "reads_stages": ["b"] """ + Edits));
        Accepted(Loops, S("a"), R("b", routes, Asks), S("c", """ "reads_stages": ["b"] """));
    }

    [Test]
    public void An_approved_step_that_always_ran_can_be_read()
        => Accepted("", S("a"), R("b", """ "failed": "next" """, Asks), S("c", """ "reads_stages": ["b"] """ + Edits));

    [Test]
    public void An_undo_that_changes_something_reads_only_what_always_ran()
    {
        string Reads(string id) => Undo + $", \"reads_stages\": [\"{id}\"]";
        const string undo = """ "failed": {"goto": "u"} """;
        Accepted("", S("a"), R("b", undo), S("u", Reads("b") + Edits));
        Accepted("", S("a"), R("b", undo, Asks), S("u", Reads("b") + Edits));
        Accepted("", R("a", undo), R("b", undo), S("u", Reads("a") + Edits));
        Accepted("", R("a", undo), R("b", undo), S("u", Reads("b")));
        Refused("reads_stages 'b' can be skipped", "", R("a", undo), R("b", undo), S("u", Reads("b") + Edits));
        Refused("reads_stages 'b' can be skipped", "", S("a"), R("b", undo + """, "denied": {"goto": "u"} """, Asks), S("u", Reads("b") + Edits));
        Refused("reads_stages 'u' can be skipped", "", R("a", undo), R("b", """ "failed": {"goto": "v"} """), S("u", Undo), S("v", Reads("u") + Edits));
    }

    [Test]
    public void A_finally_stage_that_changes_something_reads_only_what_always_ran()
    {
        string Reads(string id) => $"\"finally\": true, \"reads_stages\": [\"{id}\"]";
        Accepted("", S("a"), S("b"), S("t", Reads("a") + Edits));
        Accepted("", S("a"), S("b"), S("t", Reads("b")));
        Accepted("", S("a"), S("s", """ "finally": true """), S("t", Reads("s") + Edits));
        Refused("reads_stages 'b' can be skipped", "", S("a"), S("b"), S("t", Reads("b") + Edits));
        Refused("reads_stages 'a' can be skipped", "", S("a", Asks), S("t", Reads("a") + Edits));
        Refused("reads_stages 'u' can be skipped", "", R("a", """ "failed": {"goto": "u"} """), S("u", Undo), S("t", Reads("u") + Edits));
        Refused("reads_stages 's' can be skipped", "", S("a"), S("s", """ "finally": true, "human_approval_action": "sample.apply" """), S("t", Reads("s") + Edits));
    }

    [Test]
    public void A_gate_fails_only_where_something_falls_back_on_failed()
    {
        const string one = """ "choices": {"x": "X"}, "routes": {"x": "complete", "failed": {"goto": "b"} """;
        Refused("stage 'b': no route leads to it", "", Gate("g", one + """, "timed_out": "halt"} """), S("b"));
        Accepted("", Gate("g", one + "}"), S("b"));
        Accepted(Loops, S("a"), Gate("g", """ "choices": {"x": "X", "y": "Y"}, "routes": {"x": "complete", "y": {"goto": "a", "loop": "l"}, "failed": {"goto": "b"}, "timed_out": "halt"} """), S("b"));

        const string plain = """ "routes": {"pass": "complete", "failed": {"goto": "b"}, "timed_out": "halt" """;
        Accepted("", Gate("g", plain + "}"), S("b"));
        Refused("stage 'b': no route leads to it", "", Gate("g", plain + """, "denied": "halt"} """), S("b"));
        Accepted("", Gate("g", """ "routes": {"denied": "ask", "timed_out": "halt", "failed": {"goto": "u"}} """), S("u", Undo));
        Refused("only_on_fail, but no failed", "", Gate("g", """ "routes": {"denied": "halt", "timed_out": "halt", "failed": {"goto": "u"}} """), S("u", Undo));
    }

    [Test]
    public void An_undo_gate_has_no_choices_of_its_own()
    {
        Accepted("", R("a", """ "failed": {"goto": "u"} """), Gate("u", Undo));
        Refused("an only_on_fail gate has no choices", "", R("a", """ "failed": {"goto": "u"} """),
            Gate("u", Undo + """, "choices": {"x": "X"}, "routes": {"x": "next"} """));
    }

    [Test]
    public void Limits()
    {
        static string Ids(int n, Func<int, string> each) => string.Join(",", Enumerable.Range(0, n).Select(each));
        string Results(int n) => S("a", $"\"result\": [{Ids(n, i => $"\"r{i}\"")}], \"routes\": {{{Ids(n, i => $"\"r{i}\": \"next\"")}}}");
        string Choices(int n, string label = "Yes") => Gate("g", $"\"choices\": {{{Ids(n, i => $"\"c{i}\": \"{label}\"")}}}, \"routes\": {{{Ids(n, i => $"\"c{i}\": \"next\"")}}}");
        string LoopSet(int n, int max = 1) => $"\"loops\": {{{Ids(n, i => $"\"l{i}\": {{\"max\": {max}}}")}}}";
        string EndSet(int n) => $"\"outcomes\": {{{Ids(n, i => $"\"o{i}\": \"complete\"")}}}";
        string Finals(int n) => string.Join(",", Enumerable.Range(0, n).Select(i => S($"t{i}", """ "finally": true """)));

        Accepted("", Results(16));
        Refused("1 to 16 values", "", Results(17));
        Refused("routes holds at most 16", "", Results(17));
        Accepted("", Choices(6, new string('x', 40)));
        Refused("1 to 6 choices", "", Choices(7));
        Refused("1 to 40 characters", "", Choices(1, new string('x', 41)));
        Refused("1 to 6 choices", "", R("a", $"\"failed\": {{\"ask\": {{\"choices\": {{{Ids(7, i => $"\"c{i}\": \"retry\"")}}}}}}}"));
        Accepted(LoopSet(8, 10), S("a"));
        Refused("at most 8", LoopSet(9), S("a"));
        Refused("max is 1 to 10", LoopSet(1, 11), S("a"));
        Refused("max is 1 to 10", LoopSet(1, 0), S("a"));
        Accepted(EndSet(16), S("a"));
        Refused("at most 16", EndSet(17), S("a"));
        Accepted("", S("a"), Finals(2));
        Refused("at most 2 stages may be finally", "", S("a"), Finals(3));
    }

    [Test]
    public void Finally_stages_only_go_on()
    {
        Accepted("", S("a"), R("t", """ "pass": "next", "failed": "next", "needs_approval": "next" """, """ "finally": true """));
        Refused("only goes to next", "", S("a"), R("t", """ "failed": "escalate" """, """ "finally": true """));
        Refused("cannot be a gate", "", S("a"), Gate("t", """ "finally": true """));
        Refused("either finally or only_on_fail", "", S("a"), S("t", """ "finally": true, "only_on_fail": true """));
        Refused("goto must not name it", "", R("a", """ "failed": {"goto": "t"} """), S("t", """ "finally": true """));
    }

    [Test]
    public void Only_a_pass_a_result_or_a_person_completes_a_run()
    {
        Accepted("", R("a", """ "failed": "next" """), S("b"));
        Accepted("", R("a", """ "failed": {"ask": {"choices": {"finish": "complete", "stop": "escalate"}}} """));
        Refused("may complete the run", "", R("a", """ "failed": "next" """));
        Refused("may complete the run", "", R("a", """ "blocked": "complete" """));
        Refused("may complete the run", "", Gate("g", """ "routes": {"timed_out": "complete"} """));
        Refused("not done", "", R("a", """ "needs_approval": "next" """), S("b"));
    }

    [Test]
    public void Old_fields_do_not_mix_with_routes()
    {
        const string routes = """ "routes": {"pass": "next"} """;
        Accepted("", S("a", routes + """, "on_fail": {"goto": "u"} """), S("u", Undo));
        Refused("either on_fail or routes.failed", "", S("a", """ "on_fail": {"goto": "u"} """), R("b", """ "failed": {"goto": "u"} """), S("u", Undo));
        Refused("on_revise_stage cannot be used", "", S("a", routes), S("b", """ "on_revise_stage": "a" """));
        Refused("max_revise_rounds cannot be used", """ "max_revise_rounds": 3 """, S("a", routes));
        foreach (var field in new[] { "on_pass", "on_revise", "on_exhausted", "on_denied", "on_depth_limit" })
            Refused($"{field} cannot be used", "", S("a", $"{routes}, \"{field}\": \"retry\""));
    }

    [Test]
    public void On_fail_goes_at_once_so_a_new_version_may_not_also_retry()
    {
        const string onFail = """ "on_fail": {"goto": "u"}, "max_retries": 1 """;
        Accepted("", S("a", onFail), S("u", Undo));
        Refused("max_retries must be 0", "", S("a", onFail), S("u", Undo), S("t", """ "finally": true """));
        Accepted("", R("a", """ "failed": {"goto": "u"} """, """ "max_retries": 1 """), S("u", Undo));
    }

    [Test]
    public void The_example_in_the_readme_is_valid()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "flows", "brain", "README.md"))) dir = dir.Parent;
        var section = File.ReadAllText(Path.Combine(dir.FullName, "flows", "brain", "README.md")).Split("## Routing (")[1];
        CatalogFlowPolicy.ValidateSpec(section.Split("```json")[1].Split("```")[0]).Should().BeEmpty();
    }

    // ── The engine a version needs ──────────────────────────────────────

    [TestCase(""" "loops": {"l": {"max": 1}} """, "")]
    [TestCase(""" "outcomes": {"x": "complete"} """, "")]
    [TestCase("", """ "routes": {"pass": "next"} """)]
    [TestCase("", """ "result": ["x"], "routes": {"x": "next"} """)]
    [TestCase("", """ "choices": {"x": "X"} """)]
    [TestCase("", """ "finally": true """)]
    public void Every_new_field_needs_engine_5(string top, string stage)
        => CatalogFlowPolicy.RequiredEngine(Flow(top, S("a", stage))).Should().Be(5);

    [Test]
    public void A_version_that_claims_engine_4_is_refused()
    {
        var spec = JsonSerializer.Deserialize<CatalogFlowSpec>(Flow("", R("a", """ "pass": "next" """)))!;
        var json = CatalogFlowPolicy.BuildFlowDefinitionJson("sample", "Sample", new[] { "saas" }, spec);
        json.Should().Contain("\"engine\": \">=5\"").And.NotContain("max_revise_rounds");

        BrainFlowValidator.Read(json, "sample/1.0.0.json", BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(json.Replace(">=5", ">=4"), "sample/1.0.0.json", BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }
}
