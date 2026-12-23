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
    [TestCase(""" {"retry": {"attempts": 1}} """, true)]
    [TestCase(""" "next" """, true)]
    [TestCase(""" "ask" """, true)]
    [TestCase(""" {"goto": "last"} """, true)]
    [TestCase(""" {"goto": "work", "loop": "open"} """, true)]
    [TestCase(""" {"goto": "work", "loop": "again", "else": "ask"} """, true)]
    [TestCase(""" "escalate" """, false)]
    [TestCase(""" "halt" """, false)]
    [TestCase(""" {"end": "completed"} """, false)]
    [TestCase(""" {"end": "kept"} """, false)]
    [TestCase(""" {"goto": "undo"} """, false)]
    [TestCase(""" {"goto": "work", "loop": "again"} """, false)]
    [TestCase(""" {"goto": "work", "loop": "again", "else": "escalate"} """, false)]
    [TestCase(""" {"goto": "work", "loop": "again", "else": {"goto": "work", "loop": "asked", "else": "halt"}} """, false)]
    public void The_Orchestrator_may_only_pick_what_keeps_the_run_going(string route, bool marked)
    {
        var stages = new[] { Asks($"\"x\": {route}, \"stop\": \"escalate\", \"undo\": {{\"goto\": \"undo\"}}"), S("undo", """ "only_on_fail": true """), S("last") };
        Accepted(Loops, stages);
        var (rule, options) = AskOf(stages);
        rule.Should().Be(CatalogAnswerRules.Orchestrator);
        options.Should().Equal(marked ? new[] { "x" } : Array.Empty<string>());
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
