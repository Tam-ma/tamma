using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Asks the client's Orchestrator may answer (<c>"answers": "orchestrator"</c>), engine 15.</summary>
[TestFixture]
public class BrainCellOrchestratorAskTests
{
    private const string Loops = """ "loops": {"again": {"max": 1}, "asked": {"max": 1}, "open": {}}, "outcomes": {"kept": "complete"} """;

    private static string Asks(string choices, string more = """ "answers": "orchestrator", """)
        => S("work", """ "max_retries": 0, "routes": {"failed": {"ask": {""" + more + """ "timeout": "none", "choices": {""" + choices + "}}}}");

    /// <summary>The options of the ask after the stage failed, and those marked for the Orchestrator.</summary>
    private static (string Rule, string[] Marked) AskOf(params string[] stages)
    {
        var wait = CatalogFlowPolicy.PendingApprovalOf(Fail(Begin(null, Loops, stages)))!;
        var options = JsonSerializer.Deserialize<List<DesktopWaitOption>>(wait.OptionsJson, DesktopStepMailbox.Json)!;
        return (wait.Answers, options.Where(o => o.Orchestrator).Select(o => o.Id).ToArray());
    }

    [TestCase(""" "retry" """, true)]
    [TestCase(""" {"retry": {"attempts": 1}} """, false)]
    [TestCase(""" "next" """, true)]
    [TestCase(""" "ask" """, true)]
    [TestCase(""" {"goto": "last"} """, true)]
    [TestCase(""" {"goto": "work", "loop": "open"} """, false)]
    [TestCase(""" {"goto": "work", "loop": "again", "else": "ask"} """, true)]
    [TestCase(""" "escalate" """, false)]
    [TestCase(""" "halt" """, false)]
    [TestCase(""" {"end": "completed"} """, false)]
    [TestCase(""" {"end": "kept"} """, false)]
    [TestCase(""" {"goto": "undo"} """, false)]
    [TestCase(""" {"goto": "last", "reset": ["again"]} """, false)]
    [TestCase(""" {"goto": "work", "loop": "again", "reset": ["asked"], "else": "ask"} """, false)]
    public void The_Orchestrator_may_only_pick_what_keeps_the_run_going(string route, bool marked)
    {
        var stages = new[] { Asks($"\"x\": {route}, \"stop\": \"escalate\", \"undo\": {{\"goto\": \"undo\"}}"), S("undo", """ "only_on_fail": true """), S("last") };
        Accepted(Loops, stages);
        var (rule, options) = AskOf(stages);
        rule.Should().Be(CatalogAnswerRules.Orchestrator);
        options.Should().Equal(marked ? new[] { "x" } : Array.Empty<string>());
    }

    /// <summary>While the loop has a round left the run goes round, and only then does what comes after it count.</summary>
    [TestCase(""" "ask" """, true)]
    [TestCase(""" "retry" """, true)]
    [TestCase(""" "next" """, true)]
    [TestCase(""" {"retry": {"attempts": 1}} """, false)]
    [TestCase(""" "escalate" """, false)]
    [TestCase(""" {"goto": "last", "reset": ["again"]} """, false)]
    [TestCase(""" {"goto": "work", "loop": "open"} """, false)]
    [TestCase(""" {"goto": "work", "loop": "asked", "else": "halt"} """, true)]
    [TestCase(null, false)]
    public void The_else_decides_only_when_the_loop_is_at_its_max(string? other, bool marked)
    {
        var x = """{"goto": "work", "loop": "again" """ + (other is null ? "}" : $", \"else\": {other}}}");
        var stages = new[] { Asks($"\"x\": {x}, \"stop\": \"escalate\""), S("last") };
        Accepted(Loops, stages);
        var s = Fail(Begin(null, Loops, stages));
        Marked(s).Should().Equal("x");
        s = AnswerBy(s, "x", Auto);
        s.LoopCounts.Should().Equal(new Dictionary<string, int> { ["again"] = 1 });

        s = Fail(s);
        Marked(s).Should().Equal(marked ? new[] { "x" } : Array.Empty<string>());
        // What is not marked is not taken either.
        CatalogFlowPolicy.Serialize(AnswerBy(s, "x", Auto) with { WaitSeq = s.WaitSeq }).Equals(CatalogFlowPolicy.Serialize(s)).Should().Be(!marked);
    }

    [Test]
    public void An_else_that_is_a_loop_is_judged_by_its_own_rounds()
    {
        var s = Fail(Begin(null, Loops, Asks(""" "x": {"goto": "work", "loop": "again", "else": {"goto": "work", "loop": "asked", "else": "halt"}} """), S("last")));
        s = Fail(AnswerBy(Fail(AnswerBy(s, "x", Auto)), "x", Auto));
        s.LoopCounts.Should().Equal(new Dictionary<string, int> { ["again"] = 1, ["asked"] = 1 });
        Marked(s).Should().BeEmpty();
    }

    // ── an automatic answer starts no limit over ────────────────────────

    private const string Auto = DesktopLoopSettle.ByOrchestrator;
    private const string OrchestratorAsk = """{"ask": {"answers": "orchestrator", "timeout": "none"}}""";

    private static string Work(int retries, string routes, string more = "") => S("work", $$""" "max_retries": {{retries}}, {{more}} "routes": {{{routes}}} """);

    private static CatalogFlowState AnswerBy(CatalogFlowState s, string choice, string by) => Stored(CatalogFlowPolicy.ApplyHumanResponse(s, false, choice, by));

    private static string[] Marked(CatalogFlowState s)
        => JsonSerializer.Deserialize<List<DesktopWaitOption>>(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson, DesktopStepMailbox.Json)!
            .Where(o => o.Orchestrator).Select(o => o.Id).ToArray();

    /// <summary>Every step gives the same reply and every question the first option marked for the Orchestrator, until there is none or the run ends.</summary>
    private static CatalogFlowState AnswerAllItself(CatalogFlowState s, Func<CatalogFlowState, CatalogFlowState> step)
    {
        for (var turn = 0; turn < 50; turn++)
        {
            if (s.IsTerminal) return s;
            if (CatalogFlowPolicy.PendingApprovalOf(s) is null) s = step(s);
            else if (Marked(s) is [var first, ..]) s = AnswerBy(s, first, Auto);
            else return s;
        }
        throw new AssertionException($"the run goes on for ever at '{s.CurrentStageId}'");
    }

    [Test]
    public void Automatic_answers_always_come_to_the_person_or_an_end(
        [Values(0, 2)] int retries, [Values("failed", "blocked", "unsure", "revise")] string reply,
        [Values("\"retry\"", """{"goto": "work", "loop": "l", "else": "ask"}""", """{"goto": "work", "loop": "open"}""", """{"goto": "last", "reset": ["l"]}""",
            """{"retry": {"attempts": 1}}""", """{"goto": "work", "loop": "l", "else": "retry"}""", """{"goto": "work", "loop": "l", "else": "escalate"}""",
            """{"goto": "work", "loop": "l", "else": {"ask": {"answers": "orchestrator", "choices": {"y": "retry"}}}}""")] string route)
    {
        const string top = """ "max_steps": 60, "loops": {"l": {"max": 2}, "open": {}} """;
        var ask = """{"ask": {"answers": "orchestrator", "timeout": "none", "choices": {"x": """ + route + """, "stop": "escalate"}}}""";
        var stages = new[] { Work(retries, $"\"failed\": {ask}, \"blocked\": {ask}, \"unsure\": {ask}, \"revise\": {ask}, \"ok\": \"next\"", """ "result": ["ok", "unsure"], """), S("last") };
        Accepted(top, stages);

        var s = AnswerAllItself(Begin(null, top, stages), at => reply switch
        {
            "failed" => Fail(at),
            "blocked" => Send(at, ReceiptStatus.Blocked),
            "revise" => Send(at, ReceiptStatus.NeedsRevision),
            _ => Send(at, result: "unsure"),
        });

        s.IsTerminal.Should().BeFalse("the flow chose no end here");
        Marked(s).Should().BeEmpty();
        // The person's answer still starts the limits over.
        if (route == "\"retry\"") AnswerBy(s, "x", DesktopLoopSettle.ByPerson).Attempts.Should().NotContainKey("work");
    }

    private const string RoundThenRetry = """{"ask": {"answers": "orchestrator", "timeout": "none", "choices": {"x": {"goto": "@", "loop": "l", "else": "retry"}, "stop": "escalate"}}}""";

    [TestCase("failed")]
    [TestCase("blocked")]
    [TestCase("unsure")]
    public void A_retry_behind_an_else_is_the_one_try_of_a_stage_without_retries(string reply)
    {
        const string top = """ "loops": {"l": {"max": 2}} """;
        var ask = $"\"{reply}\": {RoundThenRetry.Replace("@", "work")}";
        var stages = new[] { reply == "unsure" ? Work(0, ask + ", \"ok\": \"next\"", """ "result": ["ok", "unsure"], """) : Work(0, ask), S("last") };
        Accepted(top, stages);

        var s = AnswerAllItself(Begin(null, top, stages), at => reply switch
        {
            "failed" => Fail(at),
            "blocked" => Send(at, ReceiptStatus.Blocked),
            _ => Send(at, result: "unsure"),
        });

        s.Steps.Should().Be(4, "the first run, two rounds and one retry");
        s.AutomaticRetries.Should().Equal($"work:{reply}");
        CatalogFlowPolicy.PendingApprovalOf(s)!.StageId.Should().Be("work");
        Marked(s).Should().BeEmpty();
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(s, "x", Auto)).Should().NotBeNull("it is the person's now");
        // The person still gets another try the same way, and that starts the limit over.
        s = AnswerBy(s, "x", DesktopLoopSettle.ByPerson);
        CatalogFlowPolicy.PendingApprovalOf(s).Should().BeNull();
        s.AutomaticRetries.Should().BeNull();
    }

    [Test]
    public void A_retry_behind_an_else_runs_out_also_when_the_rounds_go_over_another_stage()
    {
        const string top = """ "loops": {"l": {"max": 2}} """;
        var stages = new[]
        {
            S("a"), S("b", """ "max_retries": 0, "result": ["good", "bad"], "routes": {"good": "next", "bad": """ + RoundThenRetry.Replace("@", "a") + "}"), S("c"),
        };
        Accepted(top, stages);

        var s = AnswerAllItself(Begin(null, top, stages), at => at.CurrentStageId == "a" ? Send(at) : Send(at, result: "bad"));

        s.Steps.Should().Be(7, "a and b three times, and one retry of b");
        s.AutomaticRetries.Should().Equal("b:bad");
        CatalogFlowPolicy.PendingApprovalOf(s)!.StageId.Should().Be("b");
        Marked(s).Should().BeEmpty();
    }

    [Test]
    public void A_retry_behind_an_else_spends_an_attempt()
    {
        var s = Begin(null, """ "loops": {"l": {"max": 1}} """, Work(1, $"\"blocked\": {RoundThenRetry.Replace("@", "work")}"), S("last"));
        s = AnswerBy(Send(s, ReceiptStatus.Blocked), "x", Auto);
        s.Attempts.Should().NotContainKey("work", "a round of the loop is not an attempt");
        s = AnswerBy(Send(s, ReceiptStatus.Blocked), "x", Auto);
        s.Attempts["work"].Should().Be(1);
        Marked(Send(s, ReceiptStatus.Blocked)).Should().BeEmpty();
    }

    [Test]
    public void Rounds_that_are_left_stay_the_Orchestrators_after_the_attempts_ran_out()
    {
        var s = Begin(null, """ "loops": {"l": {"max": 2}} """, Work(2, $"\"failed\": {RoundThenRetry.Replace("@", "work")}"), S("last"));
        s = Fail(Fail(Fail(s)));
        s.Attempts["work"].Should().BeGreaterThan(2, "all three tries failed");
        for (var round = 1; round <= 2; round++)
        {
            Marked(s).Should().Equal("x");
            s = AnswerBy(s, "x", Auto);
            s.LoopCounts!["l"].Should().Be(round);
            s = Fail(s);
        }
        Marked(s).Should().BeEmpty("now it would be a retry, and no attempt is left");
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(s, "x", Auto)).Should().NotBeNull();
    }

    [Test]
    public void A_retry_keeps_the_attempts_and_is_one_of_them()
    {
        var s = Send(Begin(null, "", Work(2, $"\"blocked\": {OrchestratorAsk}"), S("last")), ReceiptStatus.Blocked);
        s = AnswerBy(s, "retry", Auto);
        s.Attempts["work"].Should().Be(1);
        s = AnswerBy(Send(s, ReceiptStatus.Blocked), "retry", Auto);
        s = Send(s, ReceiptStatus.Blocked);
        Marked(s).Should().BeEmpty("no attempt is left");
        s = AnswerBy(s, "retry", DesktopLoopSettle.ByPerson);
        s.Attempts.Should().NotContainKey("work");
        Marked(Send(s, ReceiptStatus.Blocked)).Should().Equal("retry");
    }

    [Test]
    public void After_its_last_attempt_failed_only_the_person_starts_a_stage_again()
    {
        var s = Begin(null, "", Work(1, $"\"failed\": {OrchestratorAsk}"), S("last"));
        Marked(Fail(Fail(s))).Should().BeEmpty();
    }

    [Test]
    public void A_stage_without_retries_has_one_automatic_try_per_question_until_a_step_succeeds()
    {
        const string top = """ "loops": {"l": {"max": 3}} """;
        var s = Begin(null, top, Work(0, $"\"failed\": {OrchestratorAsk}, \"blocked\": {OrchestratorAsk}"),
            S("check", """ "result": ["good", "bad"], "routes": {"good": "next", "bad": {"goto": "work", "loop": "l"}} """));
        s = AnswerBy(Fail(s), "retry", Auto);
        s = Send(s, ReceiptStatus.Blocked);
        Marked(s).Should().Equal("retry");
        s = Fail(AnswerBy(s, "retry", Auto));
        Marked(s).Should().BeEmpty("this question had its try");
        s = AnswerBy(s, "retry", DesktopLoopSettle.ByPerson);
        s = Fail(AnswerBy(Fail(s), "retry", Auto));
        Marked(s).Should().BeEmpty();
        // A step succeeds, and the run comes back here later.
        s = Send(Send(AnswerBy(s, "retry", DesktopLoopSettle.ByPerson)), result: "bad");
        s = AnswerBy(Fail(s), "retry", Auto);
        s = Send(Send(s), result: "bad");
        Marked(Fail(s)).Should().Equal("retry");
    }

    [TestCase(DesktopLoopSettle.ByOrchestrator)]
    [TestCase(DesktopLoopSettle.ByUnknown)]
    public void Only_the_person_has_what_is_the_persons(string by)
    {
        // A choice that is not marked, a gate and an approval: asked again.
        var asked = Fail(Begin(null, Loops, Asks(""" "stop": "halt", "round": {"goto": "work", "loop": "open"} """), S("last")));
        foreach (var choice in new[] { "stop", "round" })
        {
            var s = AnswerBy(asked, choice, by);
            s.IsTerminal.Should().BeFalse();
            CatalogFlowPolicy.PendingApprovalOf(s).Should().NotBeNull();
        }
        var gate = Begin(null, "", Gate("g"), S("last"));
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(gate, "approve", by))!.StageId.Should().Be("g");
        var approval = Begin(null, "", S("work", """ "human_approval_action": "sample.apply" """), S("last"));
        AnswerBy(approval, "approve", by).CurrentStageApproved.Should().BeFalse();
        Ended(AnswerBy(asked, "stop", DesktopLoopSettle.ByPerson), DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
    }

    [Test]
    public void An_unknown_author_picks_nothing_not_even_what_is_marked()
    {
        var s = Fail(Begin(null, "", Work(0, $"\"failed\": {OrchestratorAsk}"), S("last")));
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(s, "retry", DesktopLoopSettle.ByUnknown)).Should().NotBeNull();
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(s, "retry", Auto)).Should().BeNull();
    }

    /// <summary>An earlier cell marked the option and saved the run without the new field.</summary>
    [Test]
    public void A_run_saved_before_the_change_asks_the_person_instead()
    {
        var s = Fail(Fail(Begin(null, "", Work(1, $"\"failed\": {OrchestratorAsk}"), S("last"))));
        CatalogFlowPolicy.Serialize(s).Should().NotContain("AutomaticRetries").And.NotContain("automatic_retries");
        s = AnswerBy(s, "retry", Auto);
        CatalogFlowPolicy.PendingApprovalOf(s)!.WaitId.Should().EndWith("-2", "it is a new question, with nothing marked");
        Marked(s).Should().BeEmpty();
        CatalogFlowPolicy.PendingApprovalOf(AnswerBy(s, "retry", DesktopLoopSettle.ByPerson)).Should().BeNull();
    }

    [Test]
    public void Next_after_the_last_stage_ends_the_run()
        => AskOf(Asks(""" "on": "next", "again": "retry" """)).Marked.Should().Equal("again");

    [Test]
    public void A_choice_after_which_nothing_may_run_is_for_a_person()
    {
        const string inputs = """ "inputs": {"size": ["small", "large"]} """;
        var stages = new[]
        {
            Asks(""" "on": "next", "over": {"goto": "last"}, "again": "retry" """),
            S("last", """ "when": [{"input": "size", "in": ["large"]}] """),
        };
        var wait = CatalogFlowPolicy.PendingApprovalOf(Fail(Begin(Map(("size", "small")), inputs, stages)))!;
        JsonSerializer.Deserialize<List<DesktopWaitOption>>(wait.OptionsJson, DesktopStepMailbox.Json)!
            .Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal("again");
    }

    [Test]
    public void Without_choices_only_retry_is_marked()
        => AskOf(S("work", """ "max_retries": 0, "routes": {"failed": {"ask": {"answers": "orchestrator"}}} """)).Marked.Should().Equal("retry");

    [Test]
    public void An_ask_without_the_field_is_for_a_person_and_looks_as_before()
    {
        var wait = CatalogFlowPolicy.PendingApprovalOf(Fail(Begin(null, Loops, Asks(""" "x": "retry" """, ""))))!;
        wait.Answers.Should().Be(CatalogAnswerRules.PersonOnly);
        wait.OptionsJson.Should().Be("""[{"id":"x","label":"X"}]""");
    }

    [TestCase("denied", true)]
    [TestCase("declined", false)]
    public void After_a_persons_no_only_a_person_answers(string how, bool orchestrator)
    {
        var s = Begin(null, "", S("work", """ "human_approval_action": "sample.apply", "routes": {"denied": {"ask": {"answers": "orchestrator"}}} """), S("last"));
        s = how == "declined" ? Answer(s, "decline") : Send(Answer(s, "approve"), action: ActionOutcome.Denied);
        var wait = CatalogFlowPolicy.PendingApprovalOf(s)!;
        wait.Answers.Should().Be(orchestrator ? CatalogAnswerRules.Orchestrator : CatalogAnswerRules.PersonOnly);
        wait.OptionsJson.Contains("orchestrator").Should().Be(orchestrator);
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void A_child_a_person_stopped_stops_the_run_and_any_other_halt_is_asked(bool byPerson, bool orchestrator)
    {
        var ask = orchestrator ? """{"ask": {"answers": "orchestrator"}}""" : "\"ask\"";
        var s = Begin(null, "", S("work", """ "max_retries": 0, "sub_flow": {"workflow_id": "other", "version": "1.0.0"}, "routes": {"completed": "next", "escalated": "ask", "halted": """ + ask + "}"), S("last"));
        var receipt = CatalogFlowPolicy.ChildReceiptJson(new StepReceipt { Status = ReceiptStatus.Failed },
            new DesktopChildResult("child", CatalogFlowPolicy.OutcomeHalted, Stopped: byPerson));
        s = Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));

        if (byPerson && orchestrator) Ended(s, DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
        else CatalogFlowPolicy.PendingApprovalOf(s)!.Answers.Should().Be(orchestrator ? CatalogAnswerRules.Orchestrator : CatalogAnswerRules.PersonOnly);
    }

    [Test]
    public void A_persons_no_still_counts_after_a_loop_ran_out()
    {
        const string ask = """{"ask": {"answers": "orchestrator"}}""";
        var s = Begin(null, """ "loops": {"l": {"max": 1}} """, S("work"),
            Gate("g", """ "routes": {"denied": {"goto": "work", "loop": "l"}, "failed": """ + ask + "}"), S("last"));
        s = Answer(Send(Answer(Send(s), "decline")), "decline");
        var wait = CatalogFlowPolicy.PendingApprovalOf(s)!;
        (wait.ReasonCode, wait.Answers).Should().Be((CatalogFlowPolicy.ReasonLoopCap, CatalogAnswerRules.PersonOnly));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_stopped_child_still_counts_after_a_loop_ran_out(bool byPerson)
    {
        var s = Begin(null, """ "loops": {"l": {"max": 1}} """, S("a"),
            S("work", """
                "max_retries": 0, "sub_flow": {"workflow_id": "other", "version": "1.0.0"}, "routes": {"completed": "next", "escalated": "ask",
                "halted": {"goto": "fix", "loop": "l", "else": {"ask": {"answers": "orchestrator"}}}}
                """), S("last"), S("fix", """ "routes": {"pass": {"goto": "work", "loop": "l", "else": "next"}} """));
        s = s with { LoopCounts = new() { ["l"] = 1 } };
        var receipt = CatalogFlowPolicy.ChildReceiptJson(new StepReceipt { Status = ReceiptStatus.Failed },
            new DesktopChildResult("child", CatalogFlowPolicy.OutcomeHalted, Stopped: byPerson));
        s = CatalogFlowPolicy.Advance(Send(s), WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt);

        if (byPerson) Ended(s, DesktopDirectiveKinds.Halt, CatalogFlowPolicy.ReasonCancelled);
        else CatalogFlowPolicy.PendingApprovalOf(s)!.Answers.Should().Be(CatalogAnswerRules.Orchestrator);
    }

    [Test]
    public void The_checker_keeps_approvals_and_questions_with_the_person()
    {
        Refused("answers is orchestrator, or left out", "", S("a", """ "routes": {"failed": {"ask": {"answers": "anyone"}}} """));
        Refused("only a person approves", "", S("a", """ "routes": {"needs_approval": {"ask": {"answers": "orchestrator"}}} """));
        Refused("questions_from asks the person", "",
            S("a", """ "output": {"local": {"questions": {"max_items": 5}}}, "routes": {"failed": {"ask": {"answers": "orchestrator", "questions_from": {"stage": "a", "field": "questions"}}}} """));
        // Also deeper down.
        Refused("only a person approves", "", S("a", """ "routes": {"needs_approval": {"ask": {"choices": {"x": {"ask": {"answers": "orchestrator"}}}}}} """));
    }

    [Test]
    public void Only_a_flow_with_the_field_needs_engine_15()
    {
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(15);
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, Asks(""" "x": "retry" """))).Should().Be(15);
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, Asks(""" "x": {"ask": {"answers": "orchestrator"}} """, ""))).Should().Be(15);
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, Asks(""" "x": "retry" """, ""))).Should().BeLessThan(15);
    }

    [TestCase(AnsweredBy.User, false, true)]
    [TestCase(AnsweredBy.User, true, true)]
    [TestCase(AnsweredBy.Auto, true, true)]
    [TestCase(AnsweredBy.Auto, false, false)]
    [TestCase(null, true, false)]
    public void Who_may_answer(AnsweredBy? by, bool marked, bool allowed)
    {
        CatalogAnswerRules.Allows(CatalogAnswerRules.Orchestrator, by, "retry", marked).Should().Be(allowed);
        // A mark alone never opens another kind of wait.
        CatalogAnswerRules.Allows(CatalogAnswerRules.PersonOnly, by, "retry", marked).Should().Be(by == AnsweredBy.User);
    }
}
