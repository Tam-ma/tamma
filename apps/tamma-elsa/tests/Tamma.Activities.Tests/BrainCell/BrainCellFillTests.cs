using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Text the client fills (<c>{"fill": "…"}</c>) and questions from a step's local output (<c>questions_from</c>), engine 9.</summary>
[TestFixture]
public class BrainCellFillTests
{
    private const string Mode = """ "inputs": {"mode": ["short", "full"]} """;

    /// <summary>Reports an enum and a count, and keeps a list and a text on the computer.</summary>
    private static readonly string Draft = S("draft", """
        "output": {"report": {"kind": {"enum": ["split", "error"]}, "files": {"count": true}}, "local": {"questions": {"max_items": 5}, "summary": {"max_chars": 500}}}
        """);
    private const string Report = """{"kind": "split", "files": 3}""";
    private const string Reads = """ "reads_stages": ["draft"] """;

    private static string Text(string template) => $$"""{"fill": {{JsonSerializer.Serialize(template)}}}""";
    private static string Brief(string template, string fields = Reads) => S("b", $"\"brief\": {Text(template)}{(fields.Length > 0 ? "," + fields : "")}");
    private static string Asking(string template, string fields = Reads) => Gate("g", $"\"human_approval_question\": {Text(template)}{(fields.Length > 0 ? "," + fields : "")}");
    private static string Labels(string labels, string fields = Reads)
        => Call("l", $"\"type\": \"tracker_action\", \"key\": \"labels.write\", \"params\": {{\"labels\": {labels}}}", fields);

    private static CatalogFlowState Drafted(params string[] stages)
        => Send(Begin(Map(("mode", "full")), Mode, stages.Prepend(Draft).ToArray()), report: Report);

    // ── where, and what a placeholder may name ──────────────────────────

    [Test]
    public void A_brief_a_question_and_a_param_can_be_filled()
    {
        Accepted(Mode, Draft, Brief("Tidy {draft.files} files as {input.mode}: {draft.summary}"));
        Accepted(Mode, Draft, Asking("Tidy {draft.files} files?"), S("c"));
        Accepted("", Draft, Labels("""["tamma:auto", {"fill": "tamma:{draft.kind}"}]"""));
        Accepted("", Draft, Labels("""{"fill": "tamma:{draft.kind}"}"""));
        Accepted("", Draft, S("b", $"\"human_approval_action\": \"ship\", \"human_approval_question\": {Text("Ship {draft.files} files?")}, {Reads}"));
        Refused("needs human_approval_action", "", Draft, S("b", $"\"human_approval_question\": {Text("Ship {draft.files} files?")}, {Reads}"));
        Refused("JSON is invalid", "", Draft, S("b", """ "title": {"fill": "x"} """));
        Refused("JSON is invalid", "", Draft, S("b", """ "brief": {"fill": "{draft.files}", "max": 5}, "reads_stages": ["draft"] """));
        Refused("JSON is invalid", "", Draft, S("b", """ "brief": ["x"] """));
        Refused("use human_approval_question", "", Draft, Gate("g", $"\"question\": {Text("Tidy {draft.files} files?")}"));
    }

    [TestCase("{other.files}", "names a stage that is not in reads_stages")]
    [TestCase("{draft.other}", "names a field that the stage does not declare")]
    [TestCase("{draft.result}", "names a field that the stage does not declare")]
    [TestCase("{input.other}", "names an input the flow does not declare")]
    [TestCase("no placeholder", "has no placeholder")]
    [TestCase("", "has no placeholder")]
    // Injection through braces: nothing but whole placeholders may hold one.
    [TestCase("{", "a brace is only for")]
    [TestCase("{}", "a brace is only for")]
    [TestCase("{draft.files", "a brace is only for")]
    [TestCase("draft.files}", "a brace is only for")]
    [TestCase("{{draft.files}}", "a brace is only for")]
    [TestCase("{draft.{input.mode}}", "a brace is only for")]
    [TestCase("{ draft.files }", "a brace is only for")]
    [TestCase("{draft}", "a brace is only for")]
    [TestCase("{.files}", "a brace is only for")]
    [TestCase("{draft.files|upper}", "a brace is only for")]
    [TestCase("{draft.files} }", "a brace is only for")]
    [TestCase("${draft.files:x}", "a brace is only for")]
    public void A_wrong_placeholder_is_refused_when_the_flow_loads(string template, string because)
    {
        Refused(because, Mode, Draft, S("other"), Brief(template));
        Refused(because, Mode, Draft, S("other"), Asking(template), S("c"));
    }

    [Test]
    public void The_text_of_a_wrong_placeholder_is_not_repeated()
        => Problems(Mode, Draft, Brief("{draft.files} {Some private text}")).Should().NotContain(e => e.Contains("private"));

    [Test]
    public void The_stage_must_always_have_run()
    {
        const string some = """ "when": [{"input": "mode", "in": ["full"]}] """;
        var maybe = S("maybe", some + """, "output": {"report": {"files": {"count": true}}} """);
        Refused("can be skipped on the way here", Mode, S("a"), maybe, S("b", $"\"brief\": {Text("{maybe.files}")}, \"reads_stages\": [\"maybe\"]"));
        Refused("can be skipped on the way here", Mode, S("a"), maybe, Gate("b", $"\"human_approval_question\": {Text("{maybe.files}")}, \"reads_stages\": [\"maybe\"]"));
        Accepted(Mode, S("a"), maybe, Draft, S("b", $"\"brief\": {Text("{draft.files}")}, \"reads_stages\": [\"maybe\", \"draft\"]"));
    }

    [Test]
    public void A_stage_id_with_a_dot_and_a_stage_called_input()
    {
        Accepted("", S("plan.first", """ "output": {"report": {"files": {"count": true}}} """), S("b", $"\"brief\": {Text("{plan.first.files}")}, \"reads_stages\": [\"plan.first\"]"));
        Refused("a stage cannot be called 'input'", Mode, S("input", """ "output": {"report": {"mode": {"count": true}}} """), S("b", $"\"brief\": {Text("{input.mode}")}, \"reads_stages\": [\"input\"]"));
    }

    [Test]
    public void A_template_has_a_cap_of_its_own()
    {
        Accepted("", Draft, Asking("{draft.files}" + new string('x', 987)), S("c"));
        Refused("at most 1000 characters", "", Draft, Asking("{draft.files}" + new string('x', 988)), S("c"));
        Refused("at most 4000 characters", "", Draft, Brief("{draft.files}" + new string('x', 3988)));
    }

    [Test]
    public void A_param_with_fixed_values_takes_only_closed_ones()
    {
        foreach (var field in new[] { "files", "summary", "questions" })
            Refused("only an enum or an input", "", Draft, Labels($$"""[{"fill": "tamma:{draft.{{field}}}"}]"""));
        Accepted(Mode, Draft, Labels("""[{"fill": "tamma:{input.mode}"}]"""));
        Refused("param 'labels'", "", Draft, Labels("""[{"fill": "tamma:{draft.kind}", "x": 1}]"""));
    }

    [Test]
    public void Reads_stages_on_a_gate_or_a_bookkeeping_stage_is_only_for_these_texts()
    {
        Refused("reads_stages is only allowed on", "", Draft, Gate("g", Reads));
        Refused("reads_stages is only allowed on", "", Draft, S("k", Reads + """, "action_key": "close" """, "bookkeeping"));
        Accepted("", Draft, Call("k", """ "type": "tracker_action", "key": "split.create" """, Reads));
    }

    // ── plain text ──────────────────────────────────────────────────────

    [Test]
    public void A_plain_text_with_a_brace_is_refused_from_engine_9_on()
    {
        const string because = "text with { or } must be written as";
        foreach (var brief in new[] { "Look at {draft.files}", "{", "}" })
        {
            var plain = S("p", $"\"brief\": {JsonSerializer.Serialize(brief)}");
            Accepted("", Draft, plain);
            Refused(because, "", Draft, plain, Git("c", "commit"));
            CatalogFlowPolicy.HasPlainBraces(Flow("", plain)).Should().BeTrue();
        }
        Refused(because, "", Draft, Git("c", "commit", """ "title": "Save {it}" """));
        Refused(because, "", Draft, S("p", """ "acceptance_checks": ["{x}"] """), Git("c", "commit"));
        Refused(because, "", Draft, Gate("g", """ "choices": {"yes": "Do {it}"}, "routes": {"yes": "next"} """), Git("c", "commit"));
        Refused(because, "", Draft, S("p", """ "note": {"fill": "x {y}", "other": "{z}"} """), Git("c", "commit"));
        CatalogFlowPolicy.HasPlainBraces(Flow(Mode, Draft, Brief("{draft.files}"))).Should().BeFalse();
    }

    [Test]
    public void The_new_texts_need_engine_9()
    {
        int Needs(params string[] stages) => CatalogFlowPolicy.RequiredEngine(Flow("", stages));
        Needs(Draft).Should().Be(8);
        Needs(Draft, Brief("{draft.files}")).Should().Be(9);
        Needs(Draft, Asking("{draft.files}")).Should().Be(9);
        Needs(Draft, Questions("draft", "questions")).Should().Be(9);
        Needs(S("a", $"\"routes\": {{\"failed\": {{\"ask\": {{{From("a", "questions")}}}}}}}")).Should().Be(9);
    }

    // ── the template goes out as it is ──────────────────────────────────

    [Test]
    public void The_step_carries_the_template_unfilled()
    {
        const string template = "Tidy {draft.files} files as {input.mode}";
        var step = CatalogFlowPolicy.StepFor(Drafted(Brief(template)));
        (step.Brief, step.BriefFill, step.ReadsStages!.Single()).Should().Be(("b", new CatalogFill { Fill = template }, "draft"));
        BrainCellWire.Serialize(step).Should().Contain("\"brief\":\"b\"").And.Contain("\"brief_fill\":{\"fill\":\"Tidy {draft.files} files as {input.mode}\"}");

        var labels = CatalogFlowPolicy.StepFor(Drafted(Labels("""["tamma:auto", {"fill": "tamma:{draft.kind}"}]""")));
        BrainCellWire.Serialize(labels).Should().Contain("""{"labels":["tamma:auto",{"fill":"tamma:{draft.kind}"}]}""").And.Contain("\"reads_stages\":[\"draft\"]");
    }

    [Test]
    public void The_wait_carries_the_template_unfilled_next_to_a_fixed_question()
    {
        var wait = CatalogFlowPolicy.PendingApprovalOf(Drafted(Asking("Tidy {draft.files} files?"), S("c")))!;
        wait.Question.Should().Be("Approve 'g' (g)?");
        wait.Text!.Question!.Fill.Should().Be("Tidy {draft.files} files?");
        wait.Text.ReadsStages.Should().Equal("draft");
        CatalogFlowPolicy.PendingApprovalOf(Begin(null, "", Gate("g")))!.Text.Should().BeNull();
    }

    [Test]
    public void Nothing_that_was_reported_ends_up_in_a_text()
    {
        var state = Drafted(Brief("As {draft.kind}"), S("c"));
        CatalogFlowPolicy.StepJsonFor(state).Should().NotContain("split");
        CatalogFlowPolicy.Serialize(state).Should().Contain("As {draft.kind}").And.NotContain("As split");
    }

    // ── the client could not fill it ────────────────────────────────────

    private static CatalogFlowState NotFilled(CatalogFlowState s, string reason, BrainRole? role = BrainRole.Developer, string[]? calls = null)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Failed, ReasonCode = reason, ExecutedRole = role,
            Calls = calls?.Select((c, i) => new StepReceiptCall { Id = $"call-{i}", Status = c }).ToList(),
        });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
    }

    [TestCase("fill_too_long")]
    [TestCase("missing_stage_output")]
    public void A_step_that_could_not_be_filled_fails_at_once_with_its_reason(string reason)
    {
        const string retry = Reads + """, "max_retries": 2 """;
        Ended(NotFilled(Drafted(Brief("{draft.files}", retry)), reason, role: null), DesktopDirectiveKinds.Escalate, reason);
        Ended(NotFilled(Drafted(Labels("""{"fill": "tamma:{draft.kind}"}""")), reason, role: null), DesktopDirectiveKinds.Escalate, reason);

        var after = Drafted(BrainCellCallTests.After("b", """{"type": "git_action", "key": "commit"}""", $"\"brief\": {Text("{draft.files}")}, {retry}"));
        var end = NotFilled(after, reason, role: null);
        Ended(end, DesktopDirectiveKinds.Escalate, reason);
        end.CalledStages.Should().BeNull("nothing ran");

        // It contradicts itself: a call is done, so the reason is not believed and nothing is tried again.
        var contradiction = NotFilled(after, reason, calls: new[] { "done" });
        Ended(contradiction, DesktopDirectiveKinds.Escalate, "stage_failed");
        contradiction.CalledStages.Should().Equal("b");
    }

    [Test]
    public void The_reason_means_nothing_on_a_step_without_a_text_to_fill()
        => Ended(NotFilled(Drafted(S("b")), "fill_too_long"), DesktopDirectiveKinds.Escalate, "stage_failed");

    [TestCase("fill_too_long")]
    [TestCase("missing_stage_output")]
    public void A_question_that_could_not_be_filled_fails_the_gate_and_approves_nothing(string reason)
    {
        Ended(Answer(Drafted(Asking("{draft.files}"), S("c")), reason), DesktopDirectiveKinds.Escalate, reason);
        Answer(Drafted(Asking("{draft.files}", Reads + """, "routes": {"failed": {"goto": "u"}} """), S("c"), S("u", """ "only_on_fail": true """)), reason).FailedReasonCode.Should().Be(reason);

        // Before a step: the step never started, so there is nothing to undo.
        var guarded = Drafted(S("b", $"\"human_approval_action\": \"ship\", \"human_approval_question\": {Text("{draft.files}")}, {Reads}, \"routes\": {{\"failed\": {{\"goto\": \"u\"}}}}"), S("u", """ "only_on_fail": true """));
        Ended(Answer(guarded, reason), DesktopDirectiveKinds.Escalate, reason);

        // A plain gate has no such answer: anything but "approve" is a no.
        Ended(Answer(Begin(null, "", Gate("g", """ "routes": {"pass": "next"} """), S("c")), reason), DesktopDirectiveKinds.NotDelivered, "approval_declined");
    }

    [Test]
    public void A_choice_is_not_called_like_such_a_reason()
        => Refused("is a reason, not a choice", "", Draft, Asking("{draft.files}", Reads + """, "choices": {"fill_too_long": "Shorter"}, "routes": {"fill_too_long": "next"} """), Git("c", "commit"));

    // ── questions_from ──────────────────────────────────────────────────

    private static string From(string stage, string field, string more = "") => $"\"questions_from\": {{\"stage\": \"{stage}\", \"field\": \"{field}\"{more}}}";
    private static string Questions(string stage, string field, string fields = Reads) => Gate("g", $"{From(stage, field, ", \"dedupe\": true")}{(fields.Length > 0 ? "," + fields : "")}");
    private const string Choices = Reads + """, "choices": {"answer": "Answer", "skip": "Skip"}, "routes": {"answer": "next", "skip": {"goto": "d"}} """;

    [Test]
    public void The_questions_are_a_list_the_named_stage_keeps_on_the_computer()
    {
        Accepted("", Draft, Questions("draft", "questions", Choices), S("c"), S("d"));
        Refused("questions_from.stage is not in reads_stages", "", Draft, S("other"), Questions("other", "questions"));
        Refused("questions_from.stage is not in reads_stages", "", Draft, Questions("draft", "questions", ""));
        foreach (var field in new[] { "files", "summary", "other" }) Refused("questions_from.field", "", Draft, Questions("draft", field));
        Refused("only allowed on a gate", "", Draft, S("b", $"{From("draft", "questions")}, {Reads}"));
        Refused("JSON is invalid", "", Draft, Questions("draft", "questions").Replace("dedupe", "Dedupe"));
    }

    [Test]
    public void The_wait_names_where_the_questions_are_and_takes_only_a_choice()
    {
        var gate = Drafted(Questions("draft", "questions", Choices), S("c"), S("d"));
        var wait = CatalogFlowPolicy.PendingApprovalOf(gate)!;
        wait.Text!.QuestionsFrom.Should().Be(new CatalogQuestionsFrom { Stage = "draft", Field = "questions", Dedupe = true });
        wait.Text.ReadsStages.Should().Equal("draft");
        wait.Answers.Should().Be(CatalogAnswerRules.PersonOnly);
        Answer(gate, "answer").CurrentStageId.Should().Be("c");
        Answer(gate, "skip").CurrentStageId.Should().Be("d");
        Ended(Answer(gate, "missing_stage_output"), DesktopDirectiveKinds.Escalate, "missing_stage_output");
    }

    [Test]
    public void A_later_stage_can_read_the_answers()
    {
        var gate = Drafted(Questions("draft", "questions"), S("c", """ "reads_stages": ["g", "draft"] """));
        CatalogFlowPolicy.StepFor(Answer(gate, "approve")).ReadsStages.Should().Equal("g", "draft");
        Refused("is a gate, which has no output", "", Draft, Gate("g"), S("c", """ "reads_stages": ["g"] """));

        const string loops = """ "loops": {"again": {"max": 2}} """;
        const string back = Reads + """, "choices": {"answer": "Answer", "go": "Go"}, "routes": {"answer": {"goto": "draft", "loop": "again"}, "go": "next"} """;
        var draft = Draft.Replace("\"max_retries\":0", "\"max_retries\":0,\"reads_stages\":[\"g\"]");
        var first = Begin(null, loops, draft, Questions("draft", "questions", back));
        CatalogFlowPolicy.StepFor(first).ReadsStages.Should().BeNull("nobody has answered yet");
        CatalogFlowPolicy.StepFor(Answer(Send(first, report: Report), "answer")).ReadsStages.Should().Equal("g");
    }

    [Test]
    public void An_ask_can_show_the_questions_of_its_own_stage()
    {
        string Clarify(string stage, string field) => S("a", $$"""
            "output": {"local": {"questions": {"max_items": 5} } }, "result": ["clear", "unclear"],
            "routes": {"clear": "next", "unclear": {"ask": { {{From(stage, field)}}, "choices": {"answer": "retry", "skip": "next"} } }, "failed": {"goto": "u"} }
            """);
        var undo = S("u", """ "only_on_fail": true """);
        Accepted("", Clarify("a", "questions"), S("b"), undo);
        Refused("questions_from.field", "", Clarify("a", "other"), S("b"), undo);
        Refused("questions_from.stage", "", Clarify("b", "questions"), S("b"), undo);

        var asked = Send(Begin(null, "", Clarify("a", "questions"), S("b"), undo), result: "unclear");
        var wait = CatalogFlowPolicy.PendingApprovalOf(asked)!;
        wait.Text!.QuestionsFrom!.Stage.Should().Be("a");
        wait.Text.ReadsStages.Should().Equal("a");
        Answer(asked, "answer").CurrentStageId.Should().Be("a");
        Answer(asked, "skip").CurrentStageId.Should().Be("b");
        var missing = Answer(asked, "missing_stage_output");
        (missing.CurrentStageId, missing.FailedReasonCode).Should().Be(("u", "missing_stage_output"));

        // Reads and writes the same JSON.
        var spec = JsonSerializer.Deserialize<CatalogFlowSpec>(Flow("", Clarify("a", "questions")))!;
        JsonNode.Parse(JsonSerializer.Serialize(spec))!["stages"]![0]!["routes"]!["unclear"]!.ToJsonString()
            .Should().Be("""{"ask":{"choices":{"answer":"retry","skip":"next"},"questions_from":{"stage":"a","field":"questions"}}}""");
    }

    [Test]
    public void The_readme_example_is_a_valid_flow()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "flows", "brain", "README.md"))) dir = dir.Parent;
        var section = File.ReadAllText(Path.Combine(dir.FullName, "flows", "brain", "README.md")).Split("## Calls, filled text")[1];
        var spec = section.Split("```json")[1].Split("```")[0];
        CatalogFlowPolicy.ValidateSpec(spec).Should().BeEmpty();
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(9);
    }

    [Test]
    public void No_choice_or_fallback_goes_on_from_a_question_that_was_never_shown()
    {
        const string because = "routes.failed must not go on";
        const string loops = """ "loops": {"l": {"max": 1}, "m": {"max": 1}} """;
        string Failed(string route) => Asking("{draft.files}", Reads + $", \"routes\": {{\"failed\": {route}}}");
        void No(string route) => Refused(because, loops, Draft, Failed(route), Git("c", "commit"));
        No("""{"ask": {"choices": {"go": "next", "stop": "escalate"}}}""");
        No("""{"ask": {"choices": {"go": {"goto": "c"}, "stop": "escalate"}}}""");
        No("""{"ask": {"choices": {"more": {"ask": {"choices": {"go": "next", "stop": "halt"}}}, "stop": "halt"}}}""");
        No("""{"ask": {"choices": {"again": {"goto": "draft", "loop": "l", "else": "next"}, "stop": "halt"}}}""");
        No("""{"goto": "draft", "loop": "l", "else": {"ask": {"choices": {"go": "next", "stop": "halt"}}}}""");
        Accepted(loops, Draft, Failed("""{"ask": {"choices": {"again": {"goto": "draft", "loop": "l"}, "show": "retry", "stop": "halt"}}}"""), Git("c", "commit"));
    }

    [TestCase(""" "on_fail": {"goto": "ub"} """)]
    [TestCase(""" "routes": {"failed": {"goto": "ub"}} """)]
    public void A_step_that_never_started_is_not_undone(string failed)
    {
        var routed = failed.Contains("routes");
        string FailedTo(string undo) => routed ? $"\"routes\": {{\"failed\": {{\"goto\": \"{undo}\"}}}}" : $"\"on_fail\": {{\"goto\": \"{undo}\"}}";
        const string undo = """ "only_on_fail": true """;
        var b = S("b", $"\"brief\": {Text("{draft.files}")}, {Reads}, {failed}");
        CatalogFlowState End(params string[] stages) => NotFilled(Drafted(stages), "fill_too_long", role: null);

        Ended(End(b, S("ub", undo)), DesktopDirectiveKinds.Escalate, "fill_too_long");
        // A finally stage still runs.
        var last = End(b, S("ub", undo), S("f", """ "finally": true """));
        last.CurrentStageId.Should().Be("f");
        Ended(Send(last), DesktopDirectiveKinds.Escalate, "fill_too_long");

        // Earlier work has an undo of its own on the same way: only that one runs.
        var s = Send(Drafted(S("a", FailedTo("ua")), b, S("ub", undo), S("ua", undo)));
        s = NotFilled(s, "fill_too_long", role: null);
        (s.CurrentStageId, s.FailedStageId, s.FailedReasonCode).Should().Be(("ua", "b", "fill_too_long"));
        Ended(Send(s), DesktopDirectiveKinds.Escalate, "failed_and_undone");

        // One undo for both.
        s = NotFilled(Send(Drafted(S("a", FailedTo("ub")), b, S("ub", undo))), "fill_too_long", role: null);
        s.CurrentStageId.Should().Be("ub");
    }

    [Test]
    public void A_persons_choice_does_not_undo_a_step_that_never_started_either()
    {
        var b = S("b", $"\"brief\": {Text("{draft.files}")}, {Reads}, \"routes\": {{\"failed\": {{\"ask\": {{\"choices\": {{\"undo\": {{\"goto\": \"u\"}}, \"stop\": \"halt\"}} }} }} }}");
        var asked = NotFilled(Drafted(b, S("u", """ "only_on_fail": true """)), "fill_too_long", role: null);
        Ended(Answer(asked, "undo"), DesktopDirectiveKinds.Escalate, "fill_too_long");
        // After a real failure the same choice does undo.
        Answer(CatalogRun.Fail(Drafted(b, S("u", """ "only_on_fail": true """))), "undo").CurrentStageId.Should().Be("u");
    }
}
