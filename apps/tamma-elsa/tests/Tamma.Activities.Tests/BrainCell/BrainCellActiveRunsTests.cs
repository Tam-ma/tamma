using System.Text;
using System.Text.Json.Nodes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Parameters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using System.Text.Json;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A client that restarted gets from <c>active</c> what it had: the same wait, and its child runs. Only its own.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellActiveRunsTests
{
    private const CellPool Pool = CellPool.Saas;
    private static readonly string Sha = new('a', 64);
    private static readonly string Draft = S("draft", """
        "hash": {"lock": "plan"}, "output": {"report": {"files": {"count": true}}, "local": {"questions": {"max_items": 5}}}
        """);
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private async Task<InternalCellDirectiveResponse> StartAsync(params BrainFlowFile[] flows)
    {
        _cell = await BuildCellAsync(Pool, flows);
        var r = StartRequest("plan", Pool);
        r.Capabilities!.Add("calls_and_fill");
        var res = await _cell.Bridge(b => b.StartAsync(r, default));
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private async Task<List<ActiveRunDto>> ActiveAsync(InternalCaller? caller = null)
    {
        var res = await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = caller ?? Caller(Pool) }, default));
        res.Ok.Should().BeTrue(res.Error);
        return res.Value!.Runs;
    }

    private static StepReceipt Done(string? result = null) => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = result };

    private static StepReceipt Drafted() => new()
    {
        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Hashes = new() { ["plan"] = Sha },
        Report = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"files": 3}"""),
    };

    private static string Wire(InternalCellDecision? decision) => BrainCellWire.Serialize(decision!);

    private static InternalCellDirectiveResponse ChildOf(InternalCellDirectiveResponse parent)
    {
        var c = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        return new() { ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step) };
    }

    private static IEnumerable<TestCaseData> Gates()
    {
        yield return new TestCaseData(""" "routes": {"pass": "next"} """, new[] { "expires_at_ms", "options" }).SetArgDisplayNames("with a deadline");
        yield return new TestCaseData(""" "timeout": "none", "binds": "plan" """, new[] { "\"expires_at_ms\":0", "\"binds\"" }).SetArgDisplayNames("no deadline, for a locked plan");
        yield return new TestCaseData(""" "human_approval_question": {"fill": "Tidy {draft.files} files?"}, "reads_stages": ["draft"] """,
            new[] { "question_fill", "reads_stages" }).SetArgDisplayNames("a question to fill");
        yield return new TestCaseData(""" "questions_from": {"stage": "draft", "field": "questions", "dedupe": true}, "reads_stages": ["draft"] """,
            new[] { "questions_from", "reads_stages", "\"answer_stays_local\":true" }).SetArgDisplayNames("questions from local output");
    }

    [TestCaseSource(nameof(Gates))]
    public async Task The_listed_wait_is_the_one_next_step_answered(string gate, string[] has)
    {
        var start = await StartAsync(SampleSubFlows.File("plan", Flow(""" "hashes": ["plan"] """, Draft, Gate("g", gate), S("c"))));
        var next = await _cell.NextAsync(start, "draft", Drafted());

        next.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        foreach (var field in has) Wire(next.Decision).Should().Contain(field);
        var run = (await ActiveAsync()).Should().ContainSingle().Subject;
        Wire(run.Decision).Should().Be(Wire(next.Decision));
        (run.WaitingFor, run.BookmarkToken).Should().Be(("human", next.BookmarkToken));
    }

    [Test]
    public async Task A_waiting_grandchild_is_listed_with_its_wait_and_to_its_own_seat_only()
    {
        var root = await StartAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("deep", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok", """ "timeout": "none" """))));
        root = await _cell.NextAsync(root, "first", Done());
        var mid = await _cell.NextAsync(ChildOf(root), "look", Done());
        var wait = await _cell.NextAsync(ChildOf(mid), "look", Done());

        var run = (await ActiveAsync()).Should().ContainSingle("children are listed under their root").Subject;
        run.ElsaInstanceId.Should().Be(root.ElsaInstanceId);
        var listedMid = run.Children.Should().ContainSingle().Subject;
        listedMid.ElsaInstanceId.Should().Be(mid.ElsaInstanceId);
        var leaf = listedMid.Children.Should().ContainSingle().Subject;
        (leaf.ElsaInstanceId, leaf.BookmarkToken).Should().Be((wait.ElsaInstanceId, wait.BookmarkToken));
        Wire(leaf.Decision).Should().Be(Wire(wait.Decision));
        foreach (var states in new[] { run.ChildStates, listedMid.ChildStates })
            states.Should().ContainSingle().Which.State.Should().Be(ChildRunState.WaitingForPerson);

        foreach (var (tenant, seat) in new[] { ("tenant-d15", "seat-other"), ("tenant-other", "seat-d15") })
            (await ActiveAsync(new InternalCaller { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = Pool }))
                .Should().BeEmpty($"{tenant}/{seat} owns neither the run nor its children");
    }

    // ── a run whose stored step this engine cannot read (a rollback, or a corrupt row) ──

    private const string Payload = "PRIVATE-PAYLOAD-7d1e";

    private static readonly string TwoSteps = Flow("", S("first"), S("second"));

    private async Task<(InternalCellDirectiveResponse Bad, InternalCellDirectiveResponse Good, CapturingLogs Logs)> TwoRunsOneUnreadableAsync()
    {
        var logs = new CapturingLogs();
        _cell = await BuildCellAsync(Pool, new[] { SampleSubFlows.File("plan", TwoSteps) }, change: s => s.AddSingleton<ILoggerProvider>(logs));
        var bad = await StartOneAsync(Caller(Pool));
        var good = await StartOneAsync(Caller(Pool));
        // As a newer engine stored it: a call type this engine does not know, with private params.
        await ChangeStepAsync(bad.ElsaInstanceId, step => step["exact_calls"] = new JsonArray(
            new JsonObject { ["type"] = "forge_action_v2", ["params"] = new JsonObject { ["token"] = Payload } }));
        return (bad, good, logs);
    }

    private async Task<InternalCellDirectiveResponse> StartOneAsync(InternalCaller caller)
    {
        var template = StartRequest("plan", Pool);
        var r = new InternalCellStartRequest
        {
            RunId = template.RunId, Caller = caller, WorkflowId = template.WorkflowId, Issue = template.Issue,
            ProtocolVersion = template.ProtocolVersion, RunContext = template.RunContext,
            Capabilities = new() { BrainCellCapabilities.FullV3, "calls_and_fill" },
        };
        var res = await _cell.Bridge(b => b.StartAsync(r, default));
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        res.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        return res.Value!;
    }

    private async Task ChangeStepAsync(string instanceId, Action<JsonObject> change)
    {
        using var scope = _cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        var directive = DesktopStepMailbox.Read(instance.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
        var step = JsonNode.Parse(directive.StepJson!)!.AsObject();
        change(step);
        instance.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(directive with { StepJson = step.ToJsonString() });
        await store.SaveAsync(instance);
    }

    [Test]
    public async Task A_run_whose_step_cannot_be_read_is_listed_and_marked_and_the_others_are_whole()
    {
        var (bad, good, _) = await TwoRunsOneUnreadableAsync();

        var runs = await ActiveAsync();

        runs.Should().HaveCount(2, "one unreadable step must not hide the run or the seat's other runs");
        var listedBad = runs.Single(r => r.ElsaInstanceId == bad.ElsaInstanceId);
        (listedBad.WaitingFor, listedBad.StageId, listedBad.BookmarkToken).Should().Be(("step", "first", bad.BookmarkToken));
        listedBad.RunId.Should().NotBeEmpty();
        listedBad.Decision.Should().BeNull("the step that cannot be read is left out");
        listedBad.DecisionUnreadable.Should().BeTrue();
        listedBad.DecisionUnreadableReason.Should().Be(UnreadableReason.NotDecodable);
        BrainCellWire.Serialize(listedBad).Should().Contain("\"decision_unreadable\":true")
            .And.Contain("\"decision_unreadable_reason\":\"not_decodable\"").And.NotContain(Payload);

        var listedGood = runs.Single(r => r.ElsaInstanceId == good.ElsaInstanceId);
        Wire(listedGood.Decision).Should().Be(Wire(good.Decision));
        listedGood.DecisionUnreadable.Should().BeNull();
        BrainCellWire.Serialize(listedGood).Should().NotContain("unreadable", "a readable run's answer is as before");
    }

    [Test]
    public async Task Another_seat_is_not_affected_by_an_unreadable_run()
    {
        var (_, _, _) = await TwoRunsOneUnreadableAsync();
        var other = new InternalCaller { TenantId = "tenant-d15", SeatId = "seat-other", SeatTier = SeatTier.Pro, Pool = Pool };
        var theirs = await StartOneAsync(other);

        var run = (await ActiveAsync(other)).Should().ContainSingle().Subject;
        run.ElsaInstanceId.Should().Be(theirs.ElsaInstanceId);
        Wire(run.Decision).Should().Be(Wire(theirs.Decision));
        run.DecisionUnreadable.Should().BeNull();
    }

    [Test]
    public async Task The_warning_names_the_run_and_the_error_type_and_never_the_payload()
    {
        var (bad, _, logs) = await TwoRunsOneUnreadableAsync();

        await ActiveAsync();

        var lines = logs.Lines.Where(l => l.Contains(bad.ElsaInstanceId)).ToList();
        lines.Should().ContainSingle().Which.Should().StartWith("Warning").And.Contain("JsonException");
        logs.Text.Should().NotContain(Payload).And.NotContain("forge_action_v2");
    }

    // ── next-step, respond and cancel on such a run ──

    /// <summary>What a request must leave as it was: the run's stored properties, its status and when it last changed.</summary>
    private async Task<string> SnapshotAsync(string instanceId)
    {
        using var scope = _cell.Services.CreateScope();
        var instance = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        return $"{instance.Status}/{instance.SubStatus}/{instance.UpdatedAt:O}/{JsonSerializer.Serialize(instance.WorkflowState.Properties)}";
    }

    private static void ShouldBeUnreadable<T>(BrainCellResult<T> res, string reason = "not_decodable")
    {
        res.Ok.Should().BeFalse();
        (res.StatusCode, res.Error, res.Reason).Should().Be((409, "run_unreadable", reason));
    }

    [Test]
    public async Task Next_step_on_a_run_whose_step_cannot_be_read_is_409_run_unreadable_and_leaves_the_run()
    {
        var (bad, _, logs) = await TwoRunsOneUnreadableAsync();
        var before = await SnapshotAsync(bad.ElsaInstanceId);

        // With a plain receipt too, which never asked to read the step before.
        var res = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = bad.ElsaInstanceId,
            BookmarkToken = bad.BookmarkToken, StepSeq = 1, StageId = "first", Receipt = Done(),
        }, default));

        ShouldBeUnreadable(res);
        (await SnapshotAsync(bad.ElsaInstanceId)).Should().Be(before, "the run stays as it was, for a cell that can read it");
        logs.Text.Should().Contain(bad.ElsaInstanceId).And.Contain("JsonException").And.NotContain(Payload);
    }

    [Test]
    public async Task A_resume_of_a_run_whose_step_cannot_be_read_is_409_run_unreadable_and_leaves_the_run()
    {
        var (bad, _, _) = await TwoRunsOneUnreadableAsync();
        var before = await SnapshotAsync(bad.ElsaInstanceId);

        var res = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = bad.ElsaInstanceId,
            BookmarkToken = bad.BookmarkToken, ResumeState = ResumeState.Interrupted,
        }, default));

        ShouldBeUnreadable(res);
        (await SnapshotAsync(bad.ElsaInstanceId)).Should().Be(before);
    }

    [Test]
    public async Task Respond_to_a_wait_that_cannot_be_read_is_409_run_unreadable_and_leaves_the_run()
    {
        var logs = new CapturingLogs();
        _cell = await BuildCellAsync(Pool, new[] { SampleSubFlows.File("plan", Flow("", S("first"), Gate("g", """ "timeout": "none" """), S("c"))) },
            change: s => s.AddSingleton<ILoggerProvider>(logs));
        var at = await _cell.NextAsync(await StartOneAsync(Caller(Pool)), "first", Done());
        var wait = at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        using (var scope = _cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = at.ElsaInstanceId }))!;
            instance.WorkflowState.Properties[CatalogAnswerRules.Property] = "{\"wait_id\": [\"" + Payload + "\"";
            await store.SaveAsync(instance);
        }
        var before = await SnapshotAsync(at.ElsaInstanceId);

        var res = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = wait.WaitId, Choice = wait.Options[0].Id, AnsweredBy = AnsweredBy.User,
        }, default));

        ShouldBeUnreadable(res);
        (await SnapshotAsync(at.ElsaInstanceId)).Should().Be(before);
        logs.Text.Should().Contain(at.ElsaInstanceId).And.NotContain(Payload);
        var listed = (await ActiveAsync()).Should().ContainSingle().Subject;
        (listed.WaitingFor, listed.DecisionUnreadable).Should().Be(("human", true));
    }

    [Test]
    public async Task A_run_whose_step_cannot_be_read_can_still_be_cancelled()
    {
        var (bad, good, _) = await TwoRunsOneUnreadableAsync();

        var res = await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = bad.ElsaInstanceId,
        }, default));

        res.Ok.Should().BeTrue($"cancel failed: {res.StatusCode} {res.Error}");
        res.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>();
        (await ActiveAsync()).Should().ContainSingle().Which.ElsaInstanceId.Should().Be(good.ElsaInstanceId);
    }

    // ── a run an earlier engine started ─────────────────────────────────

    [Test]
    public async Task An_open_run_of_an_earlier_engine_is_refused_and_stays_as_it_is_until_it_is_cancelled()
    {
        var logs = new CapturingLogs();
        _cell = await BuildCellAsync(Pool, new[] { SampleSubFlows.File("plan", Flow("", S("first"), Gate("g"), S("c"))) }, change: s => s.AddSingleton<ILoggerProvider>(logs));
        var at = await _cell.NextAsync(await StartOneAsync(Caller(Pool)), "first", Done());
        var wait = at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var finished = await StartOneAsync(Caller(Pool));
        (await CancelAsync(finished.ElsaInstanceId)).Ok.Should().BeTrue();
        string[] timers = Array.Empty<string>();
        foreach (var id in new[] { at.ElsaInstanceId, finished.ElsaInstanceId })
        {
            using var scope = _cell.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = id }))!;
            instance.WorkflowState.Properties.Remove(ElsaBrainCellBridgeService.PropRunFormat).Should().BeTrue("a new run has it");
            await store.SaveAsync(instance);
            if (id == at.ElsaInstanceId) timers = instance.WorkflowState.Bookmarks.Select(b => b.Id).ToArray();
        }
        var before = await SnapshotAsync(at.ElsaInstanceId);

        ShouldBeUnreadable(await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 2, StageId = "g", Receipt = Done(),
        }, default)), "not_readable");
        foreach (var by in new[] { AnsweredBy.User, AnsweredBy.Auto })
            ShouldBeUnreadable(await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                WaitId = wait.WaitId, Choice = wait.Options[0].Id, AnsweredBy = by,
            }, default)), "not_readable");
        ShouldBeUnreadable(await _cell.Bridge(b => b.InterveneAsync(new InternalCellInterveneRequest
        {
            RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, Kind = InterventionKind.Steer, Instruction = "Go on.",
        }, default)), "not_readable");

        // No timer moves it either, nor a resume that names none.
        timers.Should().NotBeEmpty();
        foreach (var id in timers.Append(null))
        {
            using var scope = _cell.Services.CreateScope();
            var runtime = new DistributedLockingWorkflowRuntime(scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>(), new BrainCellLockCheckTests.BusyLockProvider());
            await (await runtime.CreateClientAsync(at.ElsaInstanceId)).RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = id });
            await runtime.ResumeWorkflowAsync(at.ElsaInstanceId, id is null ? null : new ResumeWorkflowRuntimeParams { BookmarkId = id });
        }

        (await SnapshotAsync(at.ElsaInstanceId)).Should().Be(before);
        var listed = (await ActiveAsync()).Should().ContainSingle().Subject;
        (listed.ElsaInstanceId, listed.WaitingFor, listed.DecisionUnreadable, listed.DecisionUnreadableReason).Should().Be((at.ElsaInstanceId, "human", true, UnreadableReason.NotReadable));
        listed.Decision.Should().BeNull();
        logs.Text.Should().Contain("an earlier engine started it");

        var cancelled = await CancelAsync(at.ElsaInstanceId);
        cancelled.Ok.Should().BeTrue($"the person can still end it: {cancelled.StatusCode} {cancelled.Error}");
        (await ActiveAsync()).Should().BeEmpty();
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(string instanceId)
        => _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-catalog", Caller = Caller(Pool), ElsaInstanceId = instanceId }, default));

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        private readonly List<string> _lines = new();
        public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToList(); } }
        public string Text => string.Join("\n", Lines);
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = new StringBuilder($"{logLevel} {formatter(state, exception)}");
            if (exception is not null) line.Append(' ').Append(exception);
            lock (_lines) _lines.Add(line.ToString());
        }
        public void Dispose() { }
    }
}
