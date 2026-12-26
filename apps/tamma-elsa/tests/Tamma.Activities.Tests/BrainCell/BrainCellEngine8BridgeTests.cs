using System.Text.Json;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Inputs, reports, hashes and waits without a deadline, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellEngine8BridgeTests
{
    private readonly ShiftedClock _clock = new();
    private CellPool _pool;
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown()
    {
        _clock.Shift = TimeSpan.Zero;
        await _cell.DisposeAsync();
    }

    private async Task CellAsync(CellPool pool, params BrainFlowFile[] flows) => _cell = await BuildCellAsync(_pool = pool, flows, _clock);

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(string flow, Dictionary<string, string>? inputs = null)
    {
        var r = StartRequest(flow, _pool);
        return _cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = r.RunId, Caller = r.Caller, WorkflowId = flow, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext, Inputs = inputs,
        }, default));
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string flow, Dictionary<string, string>? inputs = null)
    {
        var res = await TryStartAsync(flow, inputs);
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(InternalCellDirectiveResponse at, string stage, StepReceipt receipt)
        => _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt,
        }, default));

    private static StepReceipt Receipt(Dictionary<string, string>? hashes = null, string? report = null) => new()
    {
        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Hashes = hashes,
        Report = report is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(report),
    };

    private static InternalStep StepOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    [Test]
    public async Task A_start_gives_every_input_as_a_declared_value()
    {
        const string mode = """ "inputs": {"mode": {"values": ["short", "full"], "from_labels": {"Size: large": "full", "*": "short"}}} """;
        await CellAsync(CellPool.Saas,
            SampleSubFlows.File("plan", Flow(mode, S("a", """ "when": [{"input": "mode", "in": ["full"]}] """), S("b"))),
            SampleSubFlows.File("release", Flow("", S("a"))));

        async Task RefusedAsync(string code, string flow, Dictionary<string, string>? inputs)
        {
            var res = await TryStartAsync(flow, inputs);
            (res.StatusCode, res.Error).Should().Be((400, code));
        }
        await RefusedAsync("missing_inputs", "plan", null);
        await RefusedAsync("invalid_inputs", "plan", Map(("mode", "other")));
        await RefusedAsync("invalid_inputs", "plan", Map(("mode", "Size: large")));
        await RefusedAsync("unexpected_inputs", "release", Map(("mode", "full")));

        StepOf(await StartAsync("plan", Map(("mode", "full")))).StageId.Should().Be("a");
        var skipped = await StartAsync("plan", Map(("mode", "short")));
        StepOf(skipped).StageId.Should().Be("b");
        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(_pool), ElsaInstanceId = skipped.ElsaInstanceId }, default));
        events.Value!.Events.Should().NotContain(e => e.StageId == "a", "a skipped stage never shows as one that had its turn");
        JsonSerializer.Serialize((await _cell.ExportStateAsync(skipped.ElsaInstanceId)).Properties).Should().NotContain("large");
    }

    [Test]
    public async Task A_child_gets_its_fixed_inputs()
    {
        const string contract = """
            { "inputs": [ { "name": "mode", "meaning": "How much.", "required": true }, { "name": "note", "meaning": "A remark.", "required": false } ],
              "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }
            """;
        await CellAsync(CellPool.Saas,
            SampleSubFlows.File("sample-child", Flow(""" "inputs": {"mode": ["short", "full"]} """, S("a", """ "when": [{"input": "mode", "in": ["full"]}] """), S("b")), contract),
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", Plain, inputs: """{"mode": "short", "note": "Look closely"}"""))));
        var child = (await _cell.NextAsync(await StartAsync("plan"), "first", Receipt())).Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        child.Step.StageId.Should().Be("b");
    }

    [Test]
    public async Task A_malformed_or_unasked_report_or_hash_leaves_the_run_where_it_was()
    {
        await CellAsync(CellPool.Saas, SampleSubFlows.File("plan", Flow(""" "hashes": ["plan"] """, S("a"),
            S("b", """ "output": {"report": {"met": {"count": true}}}, "hash": {"lock": "plan"} """))));
        var at = await StartAsync("plan");
        async Task RefusedAsync(string code, string stage, StepReceipt receipt)
        {
            var res = await SendAsync(at, stage, receipt);
            (res.StatusCode, res.Error).Should().Be((400, code));
        }
        await RefusedAsync("unexpected_report", "a", Receipt(report: """{"met": 1}"""));
        await RefusedAsync("unexpected_hashes", "a", Receipt(Map(("plan", HashA))));
        await RefusedAsync("invalid_report", "a", Receipt(report: """{"met": "Some free text"}"""));

        at = await _cell.NextAsync(at, "a", Receipt());
        await RefusedAsync("invalid_report", "b", Receipt(Map(("plan", HashA)), """{"met": -1}"""));
        await RefusedAsync("invalid_hashes", "b", Receipt(Map(("plan", "abc")), """{"met": 1}"""));
        await RefusedAsync("invalid_hashes", "b", Receipt(Map(("plan", HashA.ToUpperInvariant())), """{"met": 1}"""));
        await RefusedAsync("invalid_hashes", "b", Receipt(Map(("a", HashA), ("b", HashA), ("c", HashA), ("d", HashA), ("e", HashA)), """{"met": 1}"""));
        (await _cell.NextAsync(at, "b", Receipt(Map(("plan", HashA)), """{"met": 1}"""))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    // ── a wait without a deadline ───────────────────────────────────────

    private const string OpenGate = """ "timeout": "none", "binds": "plan" """;
    private static readonly string[] Guarded =
    {
        S("draft", """ "hash": {"lock": "plan"} """), Gate("confirm", OpenGate), S("do", """ "hash": {"match": "plan"} """),
    };

    private async Task<long> RetainAsync(int max = DesktopCellRetentionService.MaxCandidatesPerSweep)
    {
        using var metrics = new DesktopCellRetentionMetrics();
        return await new DesktopCellRetentionService(_cell.Services.GetRequiredService<IServiceScopeFactory>(), _cell.Services.GetRequiredService<BrainCellOptions>(),
            _clock, metrics, NullLogger<DesktopCellRetentionService>.Instance) { MaxPerSweep = max }.SweepOnceAsync(default);
    }

    private Task<int> CloseParkedAsync() => new BrainCellParkedRunService(_cell.Services.GetRequiredService<IServiceScopeFactory>(),
        _cell.Services.GetRequiredService<BrainCellOptions>(), _clock, NullLogger<BrainCellParkedRunService>.Instance).SweepOnceAsync(default);

    private async Task<bool> ExistsAsync(string id)
    {
        using var scope = _cell.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }) is not null;
    }

    [Test]
    public async Task The_run_stays_parked_through_every_sweep_until_the_person_answers()
    {
        await CellAsync(CellPool.Desktop, SampleSubFlows.File("desktop-triage", Flow(""" "hashes": ["plan"] """, Guarded)));
        var gate = await _cell.NextAsync(await StartAsync("desktop-triage"), "draft", Receipt(Map(("plan", HashA))));
        var wait = WaitOf(gate);
        (wait.ExpiresAtMs, wait.Binds).Should().Be((0, new HashBinding { Name = "plan", Sha256 = HashA }));

        _clock.Shift = TimeSpan.FromDays(60);
        (await RetainAsync(), await CloseParkedAsync()).Should().Be((0, 0));
        var active = await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(_pool) }, default));
        BrainCellWire.Serialize(active.Value!).Should().Contain($"\"binds\":{{\"name\":\"plan\",\"sha256\":\"{HashA}\"}}");

        var step = await _cell.RespondAsync(gate, wait.WaitId, "approve");
        StepOf(step).Hash!.Sha256.Should().Be(HashA);
        (await RetainAsync()).Should().Be(0);

        _clock.Shift += TimeSpan.FromDays(3);
        (await RetainAsync()).Should().Be(0, "running runs are never deleted by retention");
        (await ExistsAsync(gate.ElsaInstanceId)).Should().BeTrue();
    }

    [Test]
    public async Task A_running_wait_with_a_deadline_is_not_deleted_by_retention_until_finished()
    {
        await CellAsync(CellPool.Desktop, SampleSubFlows.File("desktop-triage", Flow("", Gate("confirm", """ "routes": {"pass": "next"} """), S("do"))));
        var gate = await StartAsync("desktop-triage");
        WaitOf(gate).ExpiresAtMs.Should().BeGreaterThan(0);
        _clock.Shift = TimeSpan.FromDays(60);
        (await RetainAsync()).Should().Be(0, "unfinished runs are never deleted by retention");
        (await ExistsAsync(gate.ElsaInstanceId)).Should().BeTrue();
    }

    [Test]
    public async Task A_client_that_expires_the_parent_does_not_end_the_childs_wait()
    {
        await CellAsync(CellPool.Desktop,
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok", """ "timeout": "none" """)), NoInputs),
            SampleSubFlows.File("desktop-triage", Flow("", S("first"), Sub("run", "sample-child", Plain))));
        var parent = await _cell.NextAsync(await StartAsync("desktop-triage"), "first", Receipt());
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var waiting = await SendAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "", PackVersion = "", Decision = parent.Decision,
        }, "look", Receipt());
        WaitOf(waiting.Value!).ExpiresAtMs.Should().Be(0);

        _clock.Shift = TimeSpan.FromDays(60);
        var expired = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken,
            ResumeState = ResumeState.Suspended, Expired = true,
        }, default));
        (expired.StatusCode, expired.Error).Should().Be((409, "awaiting_human"));
        (await RetainAsync(), await CloseParkedAsync()).Should().Be((0, 0));

        (await _cell.RespondAsync(waiting.Value!, WaitOf(waiting.Value!).WaitId, "approve")).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Cancelling_ends_a_wait_without_a_deadline()
    {
        await CellAsync(CellPool.Saas, SampleSubFlows.File("plan", Flow("", Gate("confirm", """ "timeout": "none" """), S("do"))));
        var gate = await StartAsync("plan");
        var cancelled = await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(_pool), ElsaInstanceId = gate.ElsaInstanceId }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        (await _cell.ExportStateAsync(gate.ElsaInstanceId)).Status.Should().Be(Elsa.Workflows.WorkflowStatus.Finished);
    }

    [Test]
    public async Task A_wait_that_opens_while_the_parent_expires_is_kept()
    {
        await CellAsync(CellPool.Desktop,
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok", """ "timeout": "none" """)), NoInputs),
            SampleSubFlows.File("desktop-triage", Flow("", S("first"), Sub("run", "sample-child", Plain))));
        var parent = await _cell.NextAsync(await StartAsync("desktop-triage"), "first", Receipt());
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        BrainCellResult<InternalCellDirectiveResponse>? opened = null;

        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.BeforeChildLocksForTesting = async () =>
        {
            bridge.BeforeChildLocksForTesting = null;
            opened = await SendAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "", PackVersion = "", Decision = parent.Decision,
            }, "look", Receipt());
        };
        var expired = await bridge.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken,
            ResumeState = ResumeState.Suspended, Expired = true,
        }, default);

        var wait = WaitOf(opened!.Value!);
        (expired.StatusCode, expired.Error).Should().Be((409, "awaiting_human"));
        (await _cell.RespondAsync(opened.Value!, wait.WaitId, "approve")).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Waiting_runs_do_not_keep_retention_from_the_finished_runs_behind_them()
    {
        await CellAsync(CellPool.Desktop, SampleSubFlows.File("desktop-triage", Flow("", S("look"), Gate("ok", """ "timeout": "none" """))));
        for (var i = 0; i < 3; i++) WaitOf(await _cell.NextAsync(await StartAsync("desktop-triage"), "look", Receipt()));
        _clock.Shift = TimeSpan.FromHours(1);
        var idle = new[] { await StartAsync("desktop-triage"), await StartAsync("desktop-triage"), await StartAsync("desktop-triage") };
        foreach (var run in idle)
            (await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = "run", Caller = Caller(_pool), ElsaInstanceId = run.ElsaInstanceId,
            }, default))).Ok.Should().BeTrue();

        _clock.Shift = TimeSpan.FromDays(60);
        (await RetainAsync(2)).Should().Be(2, "a sweep deletes no more than its limit");
        (await RetainAsync(2)).Should().Be(1);
        foreach (var run in idle) (await ExistsAsync(run.ElsaInstanceId)).Should().BeFalse();
    }
}
