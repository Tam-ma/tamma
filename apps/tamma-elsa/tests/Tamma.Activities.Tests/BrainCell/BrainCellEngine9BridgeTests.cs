using System.Text.Json;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Calls, text to fill and questions from local output, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellEngine9BridgeTests
{
    private const CellPool Pool = CellPool.Saas;
    private const string Commit = """{"type": "git_action", "key": "commit"}""";
    private const string Push = """{"type": "git_action", "key": "push"}""";
    private const string Reads = """ "reads_stages": ["draft"] """;
    private static readonly string Draft = S("draft", """
        "output": {"report": {"files": {"count": true}}, "local": {"questions": {"max_items": 5}}}
        """);
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(Pool, flows);
    private Task PlanAsync(params string[] stages) => CellAsync(SampleSubFlows.File("plan", Flow("", stages)));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(bool declare = true, string? runId = null)
    {
        var r = StartRequest("plan", Pool);
        if (declare) r.Capabilities!.Add("calls_and_fill");
        return _cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
    }

    private async Task<InternalCellDirectiveResponse> StartAsync()
    {
        var res = await TryStartAsync();
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(InternalCellDirectiveResponse at, string stage, StepReceipt receipt)
        => _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt,
        }, default));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(InternalCellDirectiveResponse at, string? choice = null, string? reason = null, string? answer = null)
        => _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = WaitOf(at).WaitId, Choice = choice, ReasonCode = reason, Answer = answer, AnsweredBy = AnsweredBy.User,
        }, default));

    private static StepReceipt Receipt(string[]? calls = null, string? report = null, ReceiptStatus status = ReceiptStatus.Succeeded, string? reason = null) => new()
    {
        Status = status, ExecutedRole = BrainRole.Developer, ReasonCode = reason,
        Calls = calls?.Select((c, i) => new StepReceiptCall { Id = $"call-{i}", Status = c }).ToList(),
        Report = report is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(report),
    };

    private static readonly StepReceipt Drafted = Receipt(report: """{"files": 3}""");

    private static InternalStep StepOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private static void Refused(BrainCellResult<InternalCellDirectiveResponse> res, int status, string code) => (res.StatusCode, res.Error).Should().Be((status, code));

    private async Task<int> RunsAsync()
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Count();
    }

    // ── an older client ─────────────────────────────────────────────────

    private static IEnumerable<string> NewFields()
    {
        yield return Git("b", "commit");
        yield return After("b", Commit);
        yield return S("b", """ "brief": {"fill": "Tidy {draft.files} files"}, "reads_stages": ["draft"] """);
        yield return Gate("b", """ "questions_from": {"stage": "draft", "field": "questions"}, "reads_stages": ["draft"] """);
    }

    [TestCaseSource(nameof(NewFields))]
    public async Task A_client_that_does_not_know_a_field_starts_no_run(string stage)
    {
        await PlanAsync(Draft, stage, S("c"));
        Refused(await TryStartAsync(declare: false), 422, "client_update_required");
        (await RunsAsync()).Should().Be(0);
        (await TryStartAsync(runId: "run-1")).Ok.Should().BeTrue();
        Refused(await TryStartAsync(declare: false, "run-1"), 422, "client_update_required");
        (await TryStartAsync(runId: "run-1")).Ok.Should().BeTrue();
        (await RunsAsync()).Should().Be(1);
    }

    [Test]
    public async Task A_field_in_a_child_or_its_child_counts_too()
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("a"), Git("b", "commit"))));
        Refused(await TryStartAsync(declare: false), 422, "client_update_required");
        (await RunsAsync()).Should().Be(0);
        (await TryStartAsync()).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_flow_without_the_fields_asks_nothing_new_of_a_client()
    {
        await PlanAsync(S("a"), Gate("g"), S("b"));
        var at = await TryStartAsync(declare: false);
        at.Ok.Should().BeTrue();
        BrainCellWire.Serialize(StepOf(at.Value!)).Should().NotContain("after_calls").And.NotContain("fill");
        var gate = await _cell.NextAsync(at.Value!, "a", Receipt());
        BrainCellWire.Serialize(WaitOf(gate)).Should().NotContain("question_fill").And.NotContain("questions_from").And.NotContain("reads_stages");
        Refused(await RespondAsync(gate, reason: "fill_too_long"), 400, "unexpected_reason_code");
    }

    // ── calls ───────────────────────────────────────────────────────────

    [Test]
    public async Task Unasked_or_malformed_calls_leave_the_run_where_it_was()
    {
        await PlanAsync(S("a"), After("b", $"{Commit}, {Push}"));
        var at = await StartAsync();
        Refused(await SendAsync(at, "a", Receipt(new[] { "done" })), 400, "unexpected_calls");

        at = await _cell.NextAsync(at, "a", Receipt());
        (StepOf(at).AfterCalls, StepOf(at).ExactCalls.Count, StepOf(at).MaxRetries).Should().Be((2, 3, 0), "the model's turn comes first");
        foreach (var calls in new[] { new[] { "done" }, new[] { "done", "done", "done" }, new[] { "done", "Some free text" }, Array.Empty<string>() })
            Refused(await SendAsync(at, "b", Receipt(calls)), 400, "invalid_calls");
        (await _cell.NextAsync(at, "b", Receipt(new[] { "done", "done" }))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_refused_push_ends_the_run_as_not_delivered()
    {
        await PlanAsync(After("b", $"{Commit}, {Push}"), S("c"));
        (await _cell.NextAsync(await StartAsync(), "b", Receipt(new[] { "done", "denied" }))).Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
    }

    [Test]
    public async Task A_partial_list_ends_the_run_and_is_not_handed_out_again()
    {
        await PlanAsync(After("b", $"{Commit}, {Push}", """ "max_retries": 0 """), S("c"));
        var end = await _cell.NextAsync(await StartAsync(), "b", Receipt(new[] { "done", "unknown" }));
        end.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        BrainCellWire.Serialize<InternalCellDecision>(end.Decision).Should().Contain("calls_incomplete");
    }

    // ── text the client fills ───────────────────────────────────────────

    [Test]
    public async Task The_question_goes_out_unfilled_and_a_reason_answers_it_when_it_cannot_be_shown()
    {
        await PlanAsync(Draft, Gate("g", """ "human_approval_question": {"fill": "Tidy {draft.files} files?"}, """ + Reads), S("c"));
        var gate = await _cell.NextAsync(await StartAsync(), "draft", Drafted);
        var wait = WaitOf(gate);
        (wait.QuestionFill!.Fill, wait.QuestionsFrom).Should().Be(("Tidy {draft.files} files?", null));
        wait.ReadsStages.Should().Equal("draft");
        wait.Question.Should().NotContain("{").And.NotContain("3");

        Refused(await RespondAsync(gate, reason: "Some free text"), 400, "invalid_reason_code");
        Refused(await RespondAsync(gate, "approve", "fill_too_long"), 400, "invalid_response");
        Refused(await RespondAsync(gate, reason: "fill_too_long", answer: "Some free text"), 400, "invalid_response");
        Refused(await RespondAsync(gate, "fill_too_long"), 400, "invalid_choice");

        var end = await RespondAsync(gate, reason: "fill_too_long");
        end.Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        BrainCellWire.Serialize<InternalCellDecision>(end.Value!.Decision).Should().Contain("fill_too_long");
    }

    [Test]
    public async Task Answers_to_local_questions_never_reach_the_state()
    {
        await PlanAsync(Draft, Gate("g", """ "questions_from": {"stage": "draft", "field": "questions", "dedupe": true}, """ + Reads), S("c"));
        var gate = await _cell.NextAsync(await StartAsync(), "draft", Drafted);
        var wait = WaitOf(gate);
        wait.QuestionsFrom.Should().Be(new CatalogQuestionsFrom { Stage = "draft", Field = "questions", Dedupe = true });
        wait.AnswerStaysLocal.Should().BeTrue();

        var next = await RespondAsync(gate, "approve", answer: "My private answer");
        StepOf(next.Value!).StageId.Should().Be("c");
        JsonSerializer.Serialize((await _cell.ExportStateAsync(gate.ElsaInstanceId)).Properties).Should().NotContain("private answer");
        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = gate.ElsaInstanceId }, default));
        BrainCellWire.Serialize(events.Value!).Should().NotContain("private answer");
    }

    [Test]
    public async Task A_brief_goes_out_unfilled_and_a_step_that_cannot_be_filled_ends_with_the_reason()
    {
        await PlanAsync(Draft, S("b", """ "brief": {"fill": "Tidy {draft.files} files"}, "max_retries": 2, """ + Reads));
        var at = await _cell.NextAsync(await StartAsync(), "draft", Drafted);
        StepOf(at).BriefFill!.Fill.Should().Be("Tidy {draft.files} files");
        StepOf(at).Brief.Should().NotContain("{");
        var end = await _cell.NextAsync(at, "b", Receipt(status: ReceiptStatus.Failed, reason: "missing_stage_output"));
        BrainCellWire.Serialize<InternalCellDecision>(end.Decision).Should().Contain("missing_stage_output");
    }

    // ── a refusal inside a child ────────────────────────────────────────

    private async Task<InternalCellDirectiveResponse> JoinAsync(InternalCellDirectiveResponse parent, string childId, ChildOutcome outcome = ChildOutcome.Escalated)
    {
        var res = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken,
            StepSeq = 2, StageId = "run", Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = childId, Outcome = outcome } },
        }, default));
        res.Ok.Should().BeTrue($"join failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static InternalCellDirectiveResponse ChildOf(InternalCellDirectiveResponse parent)
    {
        var c = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        return new() { ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step) };
    }

    private static string Onward(string escalated, string halted) => $"\"routes\": {{\"completed\": \"next\", \"escalated\": {escalated}, \"halted\": {halted}}}";
    private const string ToLocal = """{"goto": "local"}""";
    private static readonly StepReceipt No = new() { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Denied };

    /// <summary>Three levels; the middle one halts when the lowest gives up, and then the root goes on to a merge.</summary>
    private async Task<(InternalCellDirectiveResponse Root, InternalCellDirectiveResponse Mid, InternalCellDirectiveResponse Low)> TreeAsync(string[] low, params string[] rootMore)
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", new[] { S("first"), SampleSubFlows.Sub("run", "sample-mid", Onward("\"escalate\"", ToLocal)), Git("local", "merge") }.Concat(rootMore).ToArray())),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("run", "sample-child", Onward("\"halt\"", "\"halt\"")))),
            SampleSubFlows.File("sample-child", Flow("", low)));
        var root = await _cell.NextAsync(await StartAsync(), "first", Receipt());
        var mid = await _cell.NextAsync(ChildOf(root), "look", Receipt());
        return (root, mid, await _cell.NextAsync(ChildOf(mid), "look", Receipt()));
    }

    private static string Wire(InternalCellDirectiveResponse at) => BrainCellWire.Serialize<InternalCellDecision>(at.Decision);
    private const string NotDelivered = """{"kind":"not_delivered"}""";
    private const string NotDeliveredNorUndone = """{"kind":"not_delivered","body":{"reason_code":"undo_failed"}}""";

    [Test]
    public async Task A_refused_push_ends_every_flow_above_it_as_not_delivered()
    {
        var (root, mid, low) = await TreeAsync(new[] { S("look"), Git("send", "push") });
        Wire(await _cell.NextAsync(low, "send", No)).Should().Be(NotDelivered);
        Wire(await JoinAsync(mid, low.ElsaInstanceId)).Should().Be(NotDelivered);
        Wire(await JoinAsync(root, mid.ElsaInstanceId)).Should().Be(NotDelivered);
    }

    [Test]
    public async Task A_refusal_does_not_take_the_escalated_route_of_the_caller()
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child", Onward(ToLocal, "\"halt\"")), Git("local", "merge"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"), Git("send", "push"))));
        var root = await _cell.NextAsync(await StartAsync(), "first", Receipt());
        var child = await _cell.NextAsync(ChildOf(root), "look", Receipt());
        await _cell.NextAsync(child, "send", No);
        Wire(await JoinAsync(root, child.ElsaInstanceId)).Should().Be(NotDelivered);
    }

    [Test]
    public async Task A_refused_gate_in_a_flow_that_delivers_goes_up_too()
    {
        var (root, mid, gate) = await TreeAsync(new[] { S("look"), Gate("ok"), Git("send", "push") });
        await _cell.RespondAsync(gate, WaitOf(gate).WaitId, "decline");
        Wire(await JoinAsync(mid, gate.ElsaInstanceId)).Should().Be(NotDelivered);
        Wire(await JoinAsync(root, mid.ElsaInstanceId)).Should().Be(NotDelivered);
    }

    [TestCase("failed")]
    [TestCase("cancelled")]
    public async Task An_undo_that_failed_after_the_refusal_is_reported_all_the_way_up(string how)
    {
        var (root, mid, low) = await TreeAsync(
            new[] { S("look"), Git("send", "push", """ "routes": {"denied": {"goto": "u"}} """), S("u", """ "only_on_fail": true """) },
            S("tidy", """ "finally": true """));
        var undo = await _cell.NextAsync(low, "send", No);
        StepOf(undo).StageId.Should().Be("u");
        if (how == "failed") Wire(await _cell.NextAsync(undo, "u", Receipt(status: ReceiptStatus.Failed))).Should().Be(NotDeliveredNorUndone);
        else (await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = low.ElsaInstanceId }, default))).Ok.Should().BeTrue();

        Wire(await JoinAsync(mid, low.ElsaInstanceId, how == "failed" ? ChildOutcome.Escalated : ChildOutcome.Halted)).Should().Be(NotDeliveredNorUndone);
        var tidy = await JoinAsync(root, mid.ElsaInstanceId);
        StepOf(tidy).StageId.Should().Be("tidy", "finally stages still run");
        Wire(await _cell.NextAsync(tidy, "tidy", Receipt())).Should().Be(NotDeliveredNorUndone);
        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId }, default));
        (events.Value!.Events.Last().Outcome, events.Value.Events.Last().ReasonCode).Should().Be(("not_delivered", "undo_failed"));
    }

    /// <summary>The same kind of ending, once from a receipt and once because no client came back.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_ending_says_whether_the_cell_made_it(bool expires)
    {
        await PlanAsync(S("look"), Git("send", "push", """ "routes": {"denied": {"goto": "u"}} """), S("u", """ "only_on_fail": true """));
        var undo = await _cell.NextAsync(await _cell.NextAsync(await StartAsync(), "look", Receipt()), "send", No);
        Task<BrainCellResult<InternalCellDirectiveResponse>> Resume(bool expired) => _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = undo.ElsaInstanceId, BookmarkToken = undo.BookmarkToken,
            ResumeState = ResumeState.Suspended, Expired = expired,
        }, default));

        var ended = expires ? (await Resume(true)).Value! : await _cell.NextAsync(undo, "u", Receipt(status: ReceiptStatus.Failed));
        foreach (var at in new[] { ended, (await Resume(false)).Value! })
        {
            at.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
            at.EndedByCell.Should().Be(expires ? true : null);
        }
    }

    [Test]
    public async Task A_child_that_gave_up_without_a_refusal_still_takes_its_route()
    {
        var (root, mid, low) = await TreeAsync(new[] { S("look"), Git("send", "push") });
        await _cell.NextAsync(low, "send", new StepReceipt { Status = ReceiptStatus.Failed });
        await JoinAsync(mid, low.ElsaInstanceId);
        StepOf(await JoinAsync(root, mid.ElsaInstanceId, ChildOutcome.Halted)).StageId.Should().Be("local");
    }

    [Test]
    public async Task A_reason_on_a_receipt_is_a_closed_code()
    {
        await PlanAsync(S("a"));
        var at = await StartAsync();
        Refused(await SendAsync(at, "a", Receipt(reason: "Some free text")), 400, "invalid_reason_code");
        (await _cell.ExportStateAsync(at.ElsaInstanceId)).Bookmarks.Should().ContainSingle();
    }
}
