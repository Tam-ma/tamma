using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A choice that goes on or finishes while something found is still open (<c>accepts_open_findings</c>), engine 23.</summary>
[TestFixture]
public class BrainCellAcceptsOpenFindingsTests
{
    private const string Top = """ "loops": {"again": {"max": 1}, "open": {}}, "outcomes": {"kept": "complete", "left": "escalate"} """;
    private const string OnlyAChoice = "only a person's choice may accept open findings; put an ask before it";
    private const string GoOn = """{"goto": "report", "accepts_open_findings": true}""";
    private const string Finish = """{"end": "completed", "accepts_open_findings": true}""";
    private const string Orchestrator = """ "answers": "orchestrator", """;

    private static string Check(string routes, string more = "") => S("check", $$""" "max_retries": 0, {{more}} "routes": {{{routes}}} """);

    /// <summary>The check fails and asks; <paramref name="more"/> is for the ask.</summary>
    private static string Asks(string choices, string more = Orchestrator)
        => Check(""" "failed": {"ask": {""" + more + """ "timeout": "none", "choices": {""" + choices + "}}}");

    private static CatalogFlowState AnswerBy(CatalogFlowState s, string choice, string by) => Stored(CatalogFlowPolicy.ApplyHumanResponse(s, false, choice, by));

    private static List<DesktopWaitOption> OptionsOf(CatalogFlowState s)
        => JsonSerializer.Deserialize<List<DesktopWaitOption>>(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson, DesktopStepMailbox.Json)!;

    private static string[] Marked(CatalogFlowState s) => OptionsOf(s).Where(o => o.Orchestrator).Select(o => o.Id).ToArray();

    // ── the field ───────────────────────────────────────────────────────

    [TestCase(GoOn, CatalogRouteKind.Goto)]
    [TestCase(Finish, CatalogRouteKind.End)]
    [TestCase("""{"goto": "check", "loop": "again", "else": {"end": "kept", "accepts_open_findings": true}}""", CatalogRouteKind.Goto)]
    [TestCase("""{"end": "completed", "next_flow": "sample-next", "accepts_open_findings": true}""", CatalogRouteKind.End)]
    public void It_is_read_and_written_back(string json, CatalogRouteKind kind)
    {
        var route = JsonSerializer.Deserialize<CatalogRoute>(json)!;
        route.Kind.Should().Be(kind);
        (route.Else ?? route).AcceptsOpenFindings.Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(JsonSerializer.Serialize(route)), JsonNode.Parse(json)).Should().BeTrue();
    }

    [Test]
    public void Without_it_a_route_looks_as_before()
    {
        var route = JsonSerializer.Deserialize<CatalogRoute>("""{"goto": "report"}""")!;
        route.AcceptsOpenFindings.Should().BeFalse();
        JsonSerializer.Serialize(route).Should().Be("""{"goto":"report"}""");
        CatalogFlowPolicy.Serialize(Begin(null, Top, Asks(""" "x": "retry" """), S("report"))).Should().NotContainEquivalentOf("accept");
    }

    [TestCase("""{"goto": "report", "accepts_open_findings": false}""", "accepts_open_findings is true, or left out")]
    [TestCase("""{"goto": "report", "accepts_open_findings": "true"}""", "accepts_open_findings is true, or left out")]
    [TestCase("""{"end": "completed", "accepts_open_findings": null}""", "accepts_open_findings is true, or left out")]
    [TestCase("""{"retry": {"attempts": 1}, "accepts_open_findings": true}""", "may be used together")]
    [TestCase("""{"ask": {"choices": {"y": "retry"}}, "accepts_open_findings": true}""", "may be used together")]
    [TestCase("""{"ask": {"choices": {"y": "retry"}, "accepts_open_findings": true}}""", "may be used together")]
    [TestCase("""{"accepts_open_findings": true}""", "holds goto, end, ask or retry")]
    public void Any_other_form_is_refused(string route, string because) => Refused(because, Top, Asks($"\"x\": {route}"), S("report"));

    // ── only on a choice ────────────────────────────────────────────────

    [TestCase("pass", GoOn)]
    [TestCase("pass", Finish)]
    [TestCase("failed", GoOn)]
    [TestCase("revise", """{"end": "left", "accepts_open_findings": true}""")]
    [TestCase("blocked", GoOn)]
    [TestCase("pass", """{"goto": "check", "loop": "again", "else": {"goto": "report", "accepts_open_findings": true}}""")]
    public void An_automatic_route_is_refused(string key, string route)
        => Problems(Top, Check($"\"{key}\": {route}"), S("report")).Should().Contain($"stage 'check': routes.{key}: {OnlyAChoice}");

    [Test]
    public void A_result_of_a_step_is_refused()
        => Problems(Top, Check($"\"clean\": \"next\", \"open\": {GoOn}", """ "result": ["clean", "open"], """), S("report"))
            .Should().Equal($"stage 'check': routes.open: {OnlyAChoice}");

    [TestCase("pass")]
    [TestCase("denied")]
    [TestCase("timed_out")]
    public void A_gate_without_choices_of_its_own_is_refused(string key)
        => Refused(OnlyAChoice, Top, S("check"), Gate("g", $"\"routes\": {{\"{key}\": {GoOn}}}"), S("report"));

    [TestCase("timed_out")]
    [TestCase("failed")]
    public void What_happens_to_a_gate_without_an_answer_is_refused(string key)
        => Problems(Top, S("check"), Gate("g", $$""" "timeout": "1h", "choices": {"x": "Leave it"}, "routes": {"x": "next", "{{key}}": {{GoOn}}} """), S("report"))
            .Should().Contain($"stage 'g': routes.{key}: {OnlyAChoice}");

    [TestCase("completed")]
    [TestCase("escalated")]
    [TestCase("depth_limit")]
    public void How_a_child_flow_ends_is_refused(string key)
        => Problems(Top, SampleSubFlows.Sub("check", "sample-child", $"\"routes\": {{\"{key}\": {GoOn}}}"), S("report"))
            .Should().Contain($"stage 'check': routes.{key}: {OnlyAChoice}");

    /// <summary>It runs by itself, with and without routes elsewhere in the flow.</summary>
    [TestCase("work", "true", false)]
    [TestCase("work", "true", true)]
    [TestCase("gate", "true", false)]
    [TestCase("gate", "true", true)]
    [TestCase("work", "false", false)]
    public void An_on_fail_is_refused(string kind, string value, bool routes)
    {
        string[] Stages(string more) => new[]
        {
            S("check", $$""" "on_fail": {"goto": "undo"{{more}}} """, kind), S("report", routes ? """ "routes": {"pass": "next"} """ : ""), S("undo", """ "only_on_fail": true """),
        };
        Accepted("", Stages(""));
        Problems("", Stages($", \"accepts_open_findings\": {value}")).Should().Equal($"stage 'check': on_fail: {OnlyAChoice}");
    }

    [TestCase(GoOn)]
    [TestCase(Finish)]
    [TestCase("""{"end": "left", "accepts_open_findings": true}""")]
    [TestCase("""{"goto": "check", "loop": "again", "else": {"goto": "report", "accepts_open_findings": true}}""")]
    [TestCase("""{"ask": {"choices": {"sure": {"goto": "report", "accepts_open_findings": true}, "back": "retry"}}}""")]
    public void A_choice_of_an_ask_and_of_a_gate_may_have_it(string route)
    {
        Accepted(Top, Asks($"\"x\": {route}", ""), S("report"));
        Accepted(Top, Asks($"\"x\": {route}"), S("report"));
        if (!route.Contains("retry")) Accepted(Top, S("check"), Gate("g", $$""" "choices": {"x": "Leave it", "y": "Go on"}, "routes": {"x": {{route}}, "y": "next"} """), S("report"));
    }

    // ── the person's ────────────────────────────────────────────────────

    [Test]
    public void Only_the_other_choice_is_the_Orchestrators()
    {
        var stages = new[] { Asks($"\"leave\": {GoOn}, \"skip\": {{\"goto\": \"report\"}}"), S("report") };
        Accepted(Top, stages);
        var s = Fail(Begin(null, Top, stages));
        CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson.Should().Be("""[{"id":"leave","label":"Leave"},{"id":"skip","label":"Skip","orchestrator":true}]""");

        foreach (var by in new[] { DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
        {
            var same = AnswerBy(s, "leave", by);
            same.CurrentStageId.Should().Be("check");
            CatalogFlowPolicy.PendingApprovalOf(same).Should().NotBeNull();
            same.AcceptedOpenFindings.Should().BeNull();
        }

        var skipped = AnswerBy(s, "skip", DesktopLoopSettle.ByOrchestrator);
        skipped.CurrentStageId.Should().Be("report");
        skipped.AcceptedOpenFindings.Should().BeNull();
        var left = Answer(s, "leave");
        left.CurrentStageId.Should().Be("report");
        left.AcceptedOpenFindings.Should().Equal("check");
    }

    [Test]
    public void In_the_ask_of_a_declined_gate_it_is_the_persons_too()
    {
        var stages = new[] { S("check"), Gate("g", """ "routes": {"denied": {"ask": {""" + Orchestrator + """ "timeout": "none", "choices": {"leave": """ + GoOn + """, "stop": "halt"}}}} """), S("report") };
        Accepted(Top, stages);
        var s = Answer(Send(Begin(null, Top, stages)), "decline");
        OptionsOf(s).Select(o => o.Id).Should().Contain("leave");
        Marked(s).Should().NotContain("leave");
        var same = AnswerBy(s, "leave", DesktopLoopSettle.ByOrchestrator);
        same.CurrentStageId.Should().Be("g");
        CatalogFlowPolicy.PendingApprovalOf(same).Should().NotBeNull();
        same.AcceptedOpenFindings.Should().BeNull();
        var left = Answer(same, "leave");
        left.CurrentStageId.Should().Be("report");
        left.AcceptedOpenFindings.Should().Equal("g");
    }

    [Test]
    public void An_ask_with_only_the_persons_choices_is_valid_and_marks_none()
    {
        var stages = new[] { Asks($"\"leave\": {GoOn}, \"done\": {Finish}"), S("report") };
        Accepted(Top, stages);
        Marked(Fail(Begin(null, Top, stages))).Should().BeEmpty();
    }

    /// <summary>While the loop has a round left the choice only goes round. Then it is the person's, and only then is it noted.</summary>
    [Test]
    public void As_an_else_it_counts_once_the_loop_is_at_its_max()
    {
        var stages = new[] { Asks($"\"x\": {{\"goto\": \"check\", \"loop\": \"again\", \"else\": {GoOn}}}"), S("report") };
        Accepted(Top, stages);
        var s = Fail(Begin(null, Top, stages));
        Marked(s).Should().Equal("x");
        s = AnswerBy(s, "x", DesktopLoopSettle.ByOrchestrator);
        s.AcceptedOpenFindings.Should().BeNull();

        s = Fail(s);
        Marked(s).Should().BeEmpty();
        AnswerBy(s, "x", DesktopLoopSettle.ByOrchestrator).CurrentStageId.Should().Be("check");
        s = Answer(s, "x");
        s.CurrentStageId.Should().Be("report");
        s.AcceptedOpenFindings.Should().Equal("check");
    }

    [Test]
    public void A_flagged_goto_whose_loop_ran_out_is_not_the_one_that_was_taken()
    {
        var s = Fail(Begin(null, Top, Asks("""
            "x": {"goto": "check", "loop": "again", "accepts_open_findings": true, "else": "ask"}
            """), S("report"))) with { LoopCounts = new() { ["again"] = 1 } };
        Marked(s).Should().BeEmpty();
        Answer(s, "x").AcceptedOpenFindings.Should().BeNull();
    }

    [Test]
    public void A_flagged_goto_that_starts_its_own_loop_over_is_taken_and_noted()
    {
        var s = Fail(Begin(null, Top, Asks("""
            "x": {"goto": "check", "loop": "again", "reset": ["again"], "accepts_open_findings": true}
            """), S("report"))) with { LoopCounts = new() { ["again"] = 1 } };
        Answer(s, "x").AcceptedOpenFindings.Should().Equal("check");
    }

    // ── the record ──────────────────────────────────────────────────────

    [Test]
    public void The_run_notes_each_stage_once_and_in_order()
    {
        var gate = Gate("g", $$""" "choices": {"back": "Again", "leave": "Leave it"}, "routes": {"back": {"goto": "check", "loop": "open"}, "leave": {{Finish}}} """);
        var stages = new[] { Asks($"\"leave\": {GoOn}"), S("report"), gate };
        Accepted(Top, stages);
        var s = Begin(null, Top, stages);
        for (var round = 0; round < 2; round++)
        {
            s = Send(Answer(Fail(s), "leave"));
            s.AcceptedOpenFindings.Should().Equal("check");
            if (round == 0) s = Answer(s, "back");
        }
        s = Answer(s, "leave");
        Ended(s, DesktopDirectiveKinds.Complete, null);
        s.AcceptedOpenFindings.Should().Equal("check", "g");
    }

    [Test]
    public void An_expired_question_later_on_keeps_what_was_accepted_before()
    {
        var stages = new[] { Asks($"\"leave\": {GoOn}"), S("report", """ "max_retries": 0, "routes": {"failed": {"ask": {"choices": {"on": "next"}}}} """) };
        Accepted(Top, stages);
        var s = Fail(Answer(Fail(Begin(null, Top, stages)), "leave"));
        CatalogFlowPolicy.PendingApprovalOf(s).Should().NotBeNull();
        s = Stored(CatalogFlowPolicy.ApplyHumanResponse(s, true, null, DesktopLoopSettle.ByUnknown));
        Ended(s, DesktopDirectiveKinds.Halt, "wait_expired");
        s.AcceptedOpenFindings.Should().Equal("check");
    }

    [Test]
    public void The_run_before_its_finally_stages_already_has_it()
    {
        var s = Answer(Fail(Begin(null, Top, Asks($"\"done\": {Finish}, \"no\": \"escalate\""), S("tidy", """ "finally": true """))), "done");
        s.IsTerminal.Should().BeFalse();
        Send(s).AcceptedOpenFindings.Should().Equal("check");
    }

    // ── the engine ──────────────────────────────────────────────────────

    [Test]
    public void Only_a_version_with_the_field_needs_engine_23()
    {
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(23);
        foreach (var route in new[] { GoOn, Finish, $$"""{"goto": "check", "loop": "again", "else": {{GoOn}}}""", """{"ask": {"choices": {"y": """ + GoOn + "}}}" })
            CatalogFlowPolicy.RequiredEngine(Flow(Top, Asks($"\"x\": {route}"), S("report"))).Should().Be(23, route);
        CatalogFlowPolicy.RequiredEngine(Flow(Top, Asks(""" "x": {"goto": "report"} """), S("report"))).Should().BeLessThan(23);
    }

    [Test]
    public void A_version_that_declares_engine_22_is_refused()
    {
        var file = SampleSubFlows.File("sample", Flow(Top, Asks($"\"x\": {GoOn}, \"stop\": \"escalate\""), S("report")));
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        var older = file.Json.Replace("\\u003E=23", ">=22").Replace(">=23", ">=22");
        BrainFlowValidator.Read(older, file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }
}
