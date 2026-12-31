using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.FlowStore;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>Runs in the form <c>blocks.v1</c> through the real bridge, against what the form's example server answers.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BlockRunBridgeTests
{
    private const string Id = "sample-flow";
    private const string RunId = "3f0c8a52-1b7e-4a53-9f0e-2f6f5d0a7c11";
    private const string Computer = "7d1e4c90-52ab-4f6e-8a37-0c9b1f2d3e44";
    private static readonly Clock Time = new();
    private readonly Everything _said = new();
    private TestCell _cell = null!;
    private MemoryBlockTables _tables = null!;

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Later;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Later;
    }

    /// <summary>Every line of the log at every level, and every event that is sent.</summary>
    private sealed class Everything : HttpMessageHandler, ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public readonly ConcurrentQueue<string> Events = new();
        public ILogger CreateLogger(string name) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull { Lines.Enqueue(state.ToString()!); return null; }
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? ex, Func<T, Exception?, string> format) => Lines.Enqueue($"{format(state, ex)} {ex}");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Events.Enqueue($"{request.RequestUri} {(request.Content is { } body ? await body.ReadAsStringAsync(ct) : "")}");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    // ── Flows and cells ─────────────────────────────────────────────────────

    /// <summary>A version of a flow in the new form.</summary>
    internal static BrainFlowFile Blocks(string version = "2.0.0", string flow = "sample-flow.json", string id = Id, Action<JsonObject>? spec = null, Action<JsonObject>? change = null)
        => SampleSubFlows.File(id, Flow("", S("old_step")), contract: null, version: version, change: json =>
        {
            var props = json["customProperties"]!.AsObject();
            props.Remove(BrainFlowKeys.CatalogSpec);
            props[BrainFlowKeys.Pools] = new JsonArray("desktop");
            var blocks = JsonNode.Parse(BlockContract.Text(flow))!.AsObject();
            blocks["workflow_id"] = id;
            spec?.Invoke(blocks);
            props[BrainFlowKeys.Blocks] = blocks;
            json["requires"]!["engine"] = ">=30";
            json["variables"] = new JsonArray();
            json["root"]!["activities"] = new JsonArray();
            json["root"]!["connections"] = new JsonArray();
            change?.Invoke(json);
        });

    private static BrainFlowFile Old(string version = "1.0.0") => SampleSubFlows.File(Id, Flow("", S("old_step"), S("old_last")), contract: null, version: version);
    private static BrainFlowFile Another() => Blocks(flow: "other-flow.json", id: "other-flow");

    /// <summary>The clock all cells share, as the database has one.</summary>
    private DateTimeOffset _clock = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _seq;

    /// <summary>A cell whose flows are through their pause.</summary>
    private async Task<TestCell> CellAsync(int piece, params BrainFlowFile[] flows)
    {
        var cell = await CellOnAsync(new MemoryBlockTables { Clock = () => _clock }, piece, flows);
        _clock += BlockServer.Pause;
        return cell;
    }

    private Task<TestCell> CellOnAsync(MemoryBlockTables tables, int piece, params BrainFlowFile[] flows) => CellOnAsync(tables, piece, null, flows);
    private Task<TestCell> CellOnAsync(MemoryBlockTables tables, int piece, Action<IServiceCollection>? change, params BrainFlowFile[] flows) => LockedAsync(tables, BuildCellAsync(CellPool.Desktop, flows, Time, _said, services =>
    {
        services.Single(d => d.ServiceType == typeof(BrainCellOptions)).ImplementationInstance.As<BrainCellOptions>().BlocksPiece = piece;
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_said));
        services.AddScoped<BrainCellSeatEraser>();
        services.AddSingleton<IBlockTables>(_tables = tables);
        change?.Invoke(services);
    }));

    /// <summary>A start in blocks takes its locks where the other form's start takes them.</summary>
    private static async Task<TestCell> LockedAsync(MemoryBlockTables tables, Task<TestCell> building)
    {
        var cell = await building;
        var locks = cell.Services.GetRequiredService<Medallion.Threading.IDistributedLockProvider>();
        WorkflowInstanceLock.IsEffectiveDistributedLock(locks).Should().BeTrue("otherwise the other form's start takes them elsewhere");
        tables.Take = async (names, ct) =>
        {
            var held = new Stack<IAsyncDisposable>();
            foreach (var name in names) held.Push(await locks.CreateLock(name).AcquireAsync(TimeSpan.FromSeconds(30), ct));
            return new Given(held);
        };
        return cell;
    }

    private sealed class Given(Stack<IAsyncDisposable> held) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { while (held.TryPop(out var one)) await one.DisposeAsync(); }
    }

    private BrainFlowStoreState Store => _cell.Services.GetRequiredService<BrainFlowStoreState>();
    private Tamma.ElsaServer.WorkflowSeeder Seeder() => new(_cell.Services.GetRequiredService<IServiceScopeFactory>(), _cell.Services.GetRequiredService<IConfiguration>(),
        _cell.Services.GetRequiredService<ILogger<Tamma.ElsaServer.WorkflowSeeder>>(), _cell.Services.GetRequiredService<BrainCellOptions>(), _cell.Services.GetRequiredService<Tamma.ElsaServer.WorkflowSeedReadiness>());

    /// <summary>What a new index brings: other versions, and which of them are withdrawn or switched off.</summary>
    private async Task StoreHasAsync(BrainFlowFile[] flows, string[]? withdrawn = null, string[]? off = null)
    {
        await IndexAsync(flows, withdrawn, off);
        _clock += BlockServer.Pause;
    }

    /// <summary>The same, and the pause of what is startable now begins.</summary>
    private async Task IndexAsync(BrainFlowFile[] flows, string[]? withdrawn = null, string[]? off = null)
    {
        await Seeder().SeedLocalFlowsAsync(flows, Store);
        Store.Activate(Store.Active! with
        {
            Index = Store.Active!.Index with { Seq = ++_seq, Withdrawn = (withdrawn ?? []).Select(v => (Id, FlowSemVer.Parse(v))).ToList(), Disabled = (off ?? []).ToHashSet() },
        });
        await LookAsync();
    }

    /// <summary>What every look at the signed store does.</summary>
    private Task LookAsync() => Seeder().LookAtBlocksAsync(Store.Active!, Store, default);

    private async Task CheckAsync()
    {
        await LookAsync();
        _clock += BlockServer.Pause;
    }

    [SetUp]
    public async Task SetUp()
    {
        Time.Later = TimeSpan.Zero;
        _said.Lines.Clear();
        _said.Events.Clear();
        _cell = await CellAsync(1, Old(), Blocks(), Another());
    }

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    // ── Sending ─────────────────────────────────────────────────────────────

    private static readonly InternalCaller Me = Caller(CellPool.Desktop);
    private static InternalCaller Other(string? tenant = null, string? seat = null)
        => new() { TenantId = tenant ?? Me.TenantId, SeatId = seat ?? Me.SeatId, SeatTier = Me.SeatTier, Pool = Me.Pool };

    /// <summary>One message as it comes from the gateway: read from its JSON, and the answer as its JSON.</summary>
    private Task<(int Status, string? Code, JsonObject? Answer)> SendAsync(string what, JsonNode send, InternalCaller? caller = null, bool paid = true)
    {
        var message = send.DeepClone().AsObject();
        message["caller"] = JsonSerializer.SerializeToNode(caller ?? Me);
        if (what is "start" or "report") message["paid"] = paid;
        if (what is "start") message.TryAdd("may_begin", true);
        T Read<T>() => BrainCellWire.Deserialize<T>(Encoding.UTF8.GetBytes(message.ToJsonString()));
        return what switch
        {
            "start" => Answered(b => b.StartRunAsync(Read<BlockStartRequest>(), default)),
            "report" => Answered(b => b.ReportAsync(Read<BlockReportRequest>(), default)),
            "where" => Answered(b => b.WhereAsync(Read<BlockRunRequest>(), default)),
            "end" => Answered(b => b.EndAsync(Read<BlockRunRequest>(), default)),
            "active" => Answered(b => b.ActiveAsync(Read<InternalCellActiveRequest>(), default)),
            "catalog" => Answered(b => b.CatalogAsync(Read<InternalCellCatalogRequest>(), default)),
            _ => throw new ArgumentException(what),
        };
    }

    private async Task<(int, string?, JsonObject?)> Answered<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> send)
    {
        var res = await _cell.Bridge(send);
        return (res.StatusCode, res.Error, res.Ok ? JsonNode.Parse(BrainCellWire.Serialize(res.Value))!.AsObject() : null);
    }

    private static JsonObject Start(string? run = null) => new() { ["run_id"] = run ?? RunId, ["computer"] = Computer, ["flow"] = Id, ["inputs"] = new JsonObject { ["mode"] = "file_and_link" } };
    private static JsonObject Report(string block, int number, string result, string state, string? run = null)
        => new() { ["run_id"] = run ?? RunId, ["computer"] = Computer, ["flow"] = Id, ["version"] = "2.0.0", ["block"] = block, ["number"] = number, ["result"] = result, ["state"] = JsonNode.Parse(state) };
    private static JsonObject Looked(string? run = null) => Report("look", 1, "ready", """{"tracker":"there"}""", run);
    private static JsonObject Filed(string? run = null) => Report("file_issue", 2, "filed", """{"filed":true,"file_tries":1}""", run);
    private static JsonObject Linked(string? run = null) => Report("link", 3, "done", "{}", run);
    private static JsonObject Only(string? run = null) => new() { ["run_id"] = run ?? RunId };
    private static JsonObject With(JsonObject send, string field, JsonNode? value) { send[field] = value; return send; }
    private static JsonObject List() => new() { ["blocks_v1"] = true, ["computer"] = Computer };

    private async Task<JsonObject> Good(string what, JsonObject send, InternalCaller? caller = null)
    {
        var (status, code, answer) = await SendAsync(what, send, caller);
        (status, code).Should().Be((200, null), $"{what} {send.ToJsonString()}");
        return answer!;
    }

    private async Task No(string what, JsonObject send, int status, string? code, InternalCaller? caller = null, bool paid = true)
    {
        var got = await SendAsync(what, send, caller, paid);
        (got.Status, got.Code).Should().Be((status, code), $"{what} {send.ToJsonString()}");
    }

    private async Task AtFileIssueAsync(string? run = null)
    {
        await Good("start", Start(run));
        await Good("report", Looked(run));
    }

    private async Task<List<string>> ListedAsync(InternalCaller? caller = null) => (await Good("active", List(), caller))["blocks_v1_runs"]!.AsArray().Select(r => (string)r!["run_id"]!).ToList();

    private async Task<T> In<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = _cell.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private Task<List<WorkflowInstance>> InstancesAsync() => In(async s => (await s.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).ToList());
    private BlockRunRow RowOf(string run = RunId) => _tables.Now.Runs.Single(r => r.Id == run).Run;

    /// <summary>Something in the tables is changed behind the engine's back.</summary>
    private void Change(string run, Func<BlockRunRow, BlockRunRow> change)
        => _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.Select(r => r.Id == run ? (r.Id, change(r.Run)) : r).ToImmutableList() };

    // ── What the example server answers ─────────────────────────────────────

    private static readonly string[] Plays = BlockContract.Text("plays.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Every conversation that the example server had, with the shared messages in it: each answer is the same, field for field.</summary>
    [Test]
    public async Task Every_conversation_gets_the_answers_of_the_example_server()
    {
        Plays.Should().HaveCountGreaterThan(100);
        var plain = new[] { Old(), Blocks(), Another() };
        var wrong = new List<string>();
        foreach (var line in Plays)
        {
            // The same cell for all of them, so each gets run ids of its own.
            var play = JsonNode.Parse(line.Replace(RunId, Guid.NewGuid().ToString()).Replace("9b2d7f10-6c3e-4f58-8a41-1e5a7c0d2b33", Guid.NewGuid().ToString()))!;
            var changed = false;
            foreach (var step in play["steps"]!.AsArray())
            {
                if ((string?)step!["store"] is { } store)
                {
                    changed = true;
                    var more = store switch
                    {
                        "newer" => new[] { Blocks("2.1.0") },
                        "another version of the form" => [Blocks("2.2.0", spec: f => f["form_version"] = "3.9.2")],
                        "a later piece" => [Blocks("2.3.0", "sample-flow-of-piece-2.json")],
                        "withdrawn" => [],
                        _ => throw new ArgumentException(store),
                    };
                    await StoreHasAsync([.. plain, .. more], withdrawn: store == "withdrawn" ? ["2.0.0"] : null);
                    continue;
                }
                var (status, code, answer) = await SendAsync((string)step["message"]!, step["send"]!, Other(seat: (string)step["person"]!), (bool)step["paid"]!);
                var wanted = step["answer"]!.AsObject();
                if (status != (int)step["status"]! || code != (string?)wanted["code"] || answer is not null && !JsonNode.DeepEquals(answer, wanted))
                    wrong.Add($"{play["name"]}: {step["message"]} {step["send"]!.ToJsonString()}\n  {status} {code} {answer?.ToJsonString()}\n  {step["status"]} {wanted.ToJsonString()}");
            }
            if (!changed) continue;
            _tables.Now = new BlockContents();
            await StoreHasAsync(plain);
        }
        wrong.Should().BeEmpty($"{wrong.Count} differ");
    }

    // ── The switch ──────────────────────────────────────────────────────────

    [Test]
    public async Task While_no_piece_is_switched_on_nothing_starts_and_the_other_way_is_as_before()
    {
        await _cell.DisposeAsync();
        new BrainCellOptions().BlocksPiece.Should().Be(0);
        var good = BlockContract.Rows("valid.jsonl").Select((r, i) => (Id: $"flow-{i}", Spec: BlockJson.Said(r["flow"]))).ToList();
        _cell = await CellAsync(0, [Old(), Blocks(), .. good.Select(g => Blocks(id: g.Id, spec: f =>
        {
            f.Clear();
            foreach (var (name, value) in JsonNode.Parse(g.Spec)!.AsObject()) f[name] = value?.DeepClone();
            f["workflow_id"] = g.Id;
        }))]);

        await No("start", Start(), 409, "not_built_yet");
        foreach (var (id, _) in good) await No("start", With(Start(Guid.NewGuid().ToString()), "flow", id), 409, "not_built_yet");
        await No("start", With(Start(), "flow", "no-such-flow"), 404, "no_block_version");
        (await InstancesAsync()).Should().BeEmpty();
        _tables.Now.Should().BeEquivalentTo(new BlockContents(), "there is nothing to start from");
        (await In(async s => (await s.GetRequiredService<IWorkflowDefinitionStore>().FindManyAsync(new WorkflowDefinitionFilter())).ToList()))
            .Should().NotBeEmpty().And.OnlyContain(d => !d.CustomProperties.ContainsKey(BrainFlowKeys.Blocks), "Elsa hears nothing of these flows");
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]!.AsArray().Should().BeEmpty();

        var old = await _cell.Bridge(b => b.StartAsync(StartRequest(Id, CellPool.Desktop), default));
        old.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("old_step");
    }

    [Test]
    public async Task Turned_down_again_the_runs_stay_as_they_are_and_can_be_ended()
    {
        await AtFileIssueAsync();
        var (kept, before) = (_tables.Now, (await Good("where", Only())).ToJsonString());
        var options = _cell.Services.GetRequiredService<BrainCellOptions>();
        options.BlocksPiece = 0;
        await CheckAsync();
        await No("where", Only(), 409, "not_built_yet");
        await No("report", Filed(), 409, "not_built_yet");
        await No("start", Start(), 409, "not_built_yet");
        await No("start", Start(Guid.NewGuid().ToString()), 409, "not_built_yet");
        _tables.Now.Should().BeSameAs(kept);
        (await ListedAsync()).Should().Equal(RunId);

        options.BlocksPiece = 1;
        await CheckAsync();
        _tables.Now.Should().BeSameAs(kept);
        foreach (var (what, send) in new[] { ("where", Only()), ("start", Start()), ("report", Looked()) }) (await Good(what, send)).ToJsonString().Should().Be(before);
        ((int)(await Good("report", Filed()))["number"]!).Should().Be(3);
        options.BlocksPiece = 0;
        ((string)(await Good("end", Only()))["ended"]!).Should().Be("cancelled");
    }

    // ── A flow that opens ───────────────────────────────────────────────────

    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);
    private Task Waits(string? run = null) => No("start", Start(run ?? Guid.NewGuid().ToString()), 503, "instance_unavailable");
    private Task<JsonObject> Begins() => Good("start", Start(Guid.NewGuid().ToString()));

    /// <summary>Until a flow has its first version in this form a start hears that there is none. The same start may still be on its way when there is one.</summary>
    [Test]
    public async Task A_first_version_is_listed_at_once_and_started_after_the_pause()
    {
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Old(), Another());
        await No("start", Start(), 404, "no_block_version");
        _said.Lines.Clear();
        await IndexAsync([Old(), Blocks(), Another()]);
        foreach (var step in new[] { TimeSpan.Zero, BlockServer.Pause / 2, BlockServer.Pause / 2 - Moment })
        {
            _clock += step;
            await Waits(RunId);
            await No("start", Start(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
            await No("start", With(Start(), "may_begin", false), 404, "unknown_run");
            (await OfferedAsync()).Should().Contain($"{Id}@2.0.0");
            await Good("start", With(With(Start(Guid.NewGuid().ToString()), "flow", "other-flow"), "inputs", new JsonObject()));
        }
        _tables.Now.Runs.Should().NotContain(r => r.Id == RunId);
        _said.Lines.Should().Contain(l => l.Contains(BlockServer.Opening)).And.Contain(l => l.Contains("sample-flow in blocks is startable"));
        _clock += Moment;
        (await OfferedAsync()).Should().Contain($"{Id}@2.0.0 now");
        await Good("start", Start());
    }

    [Test]
    public async Task A_next_version_has_no_pause()
    {
        await IndexAsync([Old(), Blocks(), Blocks("2.1.0"), Another()]);
        ((string)(await Begins())["version"]!).Should().Be("2.1.0");
        // Nor after all that were there are withdrawn: that is no word that there is none.
        await IndexAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.0.0", "2.1.0"]);
        await No("start", Start(), 409, "withdrawn");
        await IndexAsync([Old(), Blocks(), Blocks("2.1.0"), Blocks("2.2.0"), Another()], withdrawn: ["2.0.0", "2.1.0"]);
        ((string)(await Begins())["version"]!).Should().Be("2.2.0");
    }

    [Test]
    public async Task Switched_off_and_on_again_a_flow_has_its_pause_and_its_runs_go_on()
    {
        await AtFileIssueAsync();
        BrainFlowFile[] all = [Old(), Blocks(), Another()];
        await IndexAsync(all, off: [Id]);
        // A run that is there is always answered, and "there is none" is only for an id that nobody has.
        async Task GoesOn(int number)
        {
            foreach (var (what, send) in new[] { ("start", Start()), ("where", Only()), ("start", With(Start(), "may_begin", false)) }) ((int)(await Good(what, send))["number"]!).Should().Be(number);
            (await ListedAsync()).Should().Equal(RunId);
        }
        await GoesOn(2);
        ((int)(await Good("report", Filed()))["number"]!).Should().Be(3);
        await No("start", Start(Guid.NewGuid().ToString()), 404, "no_block_version");
        (await OfferedAsync()).Should().Contain($"{Id}@2.0.0");
        _clock += TimeSpan.FromDays(1);
        await IndexAsync(all);
        await Waits();
        await GoesOn(3);
        ((string)(await Good("end", Only()))["ended"]!).Should().Be("cancelled");
        _clock += BlockServer.Pause - Moment;
        await Waits();
        _clock += Moment;
        await Begins();
    }

    /// <summary>One moment for all cells. Neither a second cell nor a start of either begins it again, and an index that is read later never contradicts a newer one.</summary>
    [Test]
    public async Task Two_cells_and_a_restart_have_one_pause()
    {
        await _cell.DisposeAsync();
        BrainFlowFile[] before = [Old(), Another()], after = [Old(), Blocks(), Another()];
        var first = _cell = await CellAsync(1, before);
        var second = await CellOnAsync(_tables, 1, before);
        try
        {
            async Task<BrainFlowSet> Reads(TestCell cell, BrainFlowFile[] flows, string[]? off = null) { _cell = cell; await IndexAsync(flows, off: off); return Store.Active!; }
            async Task Again(TestCell cell, BrainFlowSet set) { _cell = cell; Store.Activate(set); await LookAsync(); }
            foreach (var cell in new[] { first, second }) { _cell = cell; await No("start", Start(), 404, "no_block_version"); }

            // Only the first one has read the index. From now on the other one never says again that there is none.
            var with = await Reads(first, after);
            _cell = second;
            await Waits();
            _clock += BlockServer.Pause / 2;
            await Again(second, with);
            var restarted = await CellOnAsync(_tables, 1, after);
            try
            {
                await Again(restarted, with);
                _clock += BlockServer.Pause / 2 - Moment;
                foreach (var cell in new[] { first, second, restarted }) { _cell = cell; await Waits(); }
                _clock += Moment;
                foreach (var cell in new[] { first, second, restarted }) { _cell = cell; await Begins(); }
            }
            finally { await restarted.DisposeAsync(); }

            // The first one hears that it is switched off. The other one still has the older index: it begins none, and it doesn't open it again.
            var without = await Reads(first, after, off: [Id]);
            await No("start", Start(), 404, "no_block_version");
            _cell = second;
            await Waits();
            await LookAsync();
            _clock += BlockServer.Pause;
            await Waits();
            _cell = first;
            await No("start", Start(), 404, "no_block_version");
            await Again(second, without);
            await No("start", Start(), 404, "no_block_version");
        }
        finally
        {
            await second.DisposeAsync();
            _cell = first;
        }
    }

    /// <summary>An older engine reads the same index and knows no version it can start. That closes nothing.</summary>
    [Test]
    public async Task The_same_index_never_closes_what_it_opened()
    {
        var set = Store.Active!;
        Store.Activate(set with { Blocks = set.Blocks.Where(b => b.FlowId != Id).ToList() });
        await LookAsync();
        await Waits();
        Store.Activate(set with { Index = set.Index with { Seq = 9 }, Blocks = set.Blocks.Where(b => b.FlowId != Id).ToList(), NeedNewerEngine = [new BrainFlowIndexEntry(Id, FlowSemVer.Parse("2.0.0"), "p", "h", 1, new Dictionary<string, string?> { ["engine"] = ">=99" })] });
        await LookAsync();
        await Waits();
        Store.Activate(set with { Index = set.Index with { Seq = 9 } });
        await Begins();
    }

    /// <summary>A moment that isn't there, or lies in the future, says nothing; the next look writes one that isn't there.</summary>
    [Test]
    public async Task Without_a_clear_moment_nothing_starts()
    {
        var whole = _tables.Now;
        _tables.Now = whole with { Openings = whole.Openings.Clear() };
        await Waits();
        await LookAsync();
        await Waits();
        _clock += BlockServer.Pause;
        await Begins();
        _tables.Now = _tables.Now with { Openings = _tables.Now.Openings.SetItem(Id, (true, _clock + TimeSpan.FromDays(1), 0)) };
        await Waits();

        // If it can't be written, the flow stays shut until a later look.
        _tables.Now = whole with { Openings = whole.Openings.Clear() };
        _tables.BeforeSave = _ => throw new IOException("MARKER");
        await LookAsync();
        _tables.BeforeSave = null;
        _clock += BlockServer.Pause;
        await Waits();
        _said.Lines.Should().Contain(l => l.Contains("which can be started could not be written")).And.NotContain(l => l.Contains("MARKER"));
        await CheckAsync();
        await Begins();
    }

    /// <summary>The pause is longer than a start can be under way: two minutes at the gateway, a signature that is taken early or late, and the time in the cell.</summary>
    [Test]
    public async Task A_start_that_takes_too_long_begins_nothing()
    {
        var options = _cell.Services.GetRequiredService<BrainCellOptions>();
        (TimeSpan.FromMinutes(2) + 2 * TimeSpan.FromSeconds(BrainCellOptions.MostSkewSecondsWithBlocks) + options.BlockStartWithin).Should().BeLessThanOrEqualTo(BlockServer.Pause - TimeSpan.FromMinutes(1));
        options.BlockStartWithin = TimeSpan.FromMilliseconds(100);
        _tables.BeforeSave = _ => Task.Delay(400);
        await Waits(RunId);
        _tables.Now.Runs.Should().BeEmpty();
        _tables.BeforeSave = null;

        // It may give up while the write is already done. That is no clear answer either, and the same start finds the run.
        _tables.AfterSave = async _ => { await Task.Delay(400); throw new OperationCanceledException(); };
        await Waits(RunId);
        _tables.AfterSave = null;
        options.BlockStartWithin = TimeSpan.FromSeconds(60);
        var kept = _tables.Now;
        kept.Runs.Should().ContainSingle();
        ((int)(await Good("start", Start()))["number"]!).Should().Be(1);
        _tables.Now.Should().BeSameAs(kept);
    }

    [TestCase("1", "30", true), TestCase("1", "31", false), TestCase("0", "300", true)]
    public void The_form_is_only_switched_on_with_a_short_freshness_window(string piece, string skew, bool good)
    {
        var read = () => BrainCellOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BrainCell:BlocksPiece"] = piece, ["BrainCell:MaxSkewSeconds"] = skew, ["CELL_POOL"] = "desktop", ["CELL_ID"] = "c1", ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('/', '_').Replace('+', '-'),
        }).Build()).MaxSkewSeconds;
        if (good) read().Should().Be(int.Parse(skew));
        else read.Should().Throw<InvalidOperationException>();
    }

    [TestCase(null, 0), TestCase("0", 0), TestCase("1", 1), TestCase("2", null), TestCase("-1", null), TestCase("yes", null), TestCase("1.0", null)]
    public void The_setting_takes_a_piece_that_this_engine_has(string? value, int? piece)
    {
        var read = () => BrainCellOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BrainCell:BlocksPiece"] = value, ["CELL_POOL"] = "desktop", ["CELL_ID"] = "c1", ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('/', '_').Replace('+', '-'),
        }).Build()).BlocksPiece;
        if (piece is { } p) read().Should().Be(p);
        else read.Should().Throw<InvalidOperationException>().WithMessage("*BLOCKS_PIECE*");
    }

    [Test]
    public void No_place_in_the_repository_switches_it_on()
    {
        var root = BlockContract.Repository;
        new[] { Path.Combine(root, "apps", "tamma-elsa"), Path.Combine(root, ".github") }
            .SelectMany(d => Directory.EnumerateFiles(d, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/") && !f.Contains("/node_modules/") && !f.EndsWith(".cs", StringComparison.Ordinal) && new FileInfo(f).Length < 1_000_000)
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("BLOCKS_PIECE", StringComparison.Ordinal) || text.Contains("BlocksPiece", StringComparison.Ordinal)))
            .Should().BeEmpty();
    }

    // ── Something in the tables is wrong ────────────────────────────────────

    /// <summary>What a damaged run is judged by is shown on thousands of stores in <see cref="BlockStoresTests"/>. This is what the bridge makes of it.</summary>
    [Test]
    public async Task From_a_damaged_run_nothing_is_worked_out_and_its_person_can_end_it()
    {
        foreach (var damage in new Action<string>[]
        {
            run => Change(run, r => r with { Number = 3 }), run => Change(run, r => r with { State = """{"MARKER": 1}""" }), run => Change(run, r => r with { Taken = "[" }), run => Change(run, r => r with { Hash = new string('0', 64) }),
            run => _tables.Now = _tables.Now with { Notes = _tables.Now.Notes.Remove(run) }, run => _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.RemoveAll(r => r.Id == run) },
        })
        {
            var run = Guid.NewGuid().ToString();
            await AtFileIssueAsync(run);
            damage(run);
            var (kept, other) = (_tables.Now, Other(seat: "somebody-else"));
            _said.Lines.Clear();
            foreach (var (what, send) in new[] { ("where", Only(run)), ("start", Start(run)), ("report", Filed(run)), ("report", Looked(run)) }) await No(what, send, 500, null);
            _said.Lines.Where(l => l.Contains(run) && l.Contains("refused with 500") && l.Contains("run_damaged")).Should().HaveCount(4);
            foreach (var what in new[] { "where", "end" }) await No(what, Only(run), 404, "unknown_run", other);
            (await ListedAsync(other)).Should().BeEmpty();
            _tables.Now.Should().BeSameAs(kept);
            (await Good("active", List()))["blocks_v1_runs"]!.ToJsonString().Should().Be($$"""[{"run_id":"{{run}}"}]""");
            (await In(s => new BrainCellUnreadableRunsService(s.GetRequiredService<IServiceScopeFactory>(), s.GetRequiredService<BrainCellOptions>(), Time, s.GetRequiredService<ILogger<BrainCellUnreadableRunsService>>()).CountAsync(default))).Should().BeGreaterThan(0);

            for (var again = 0; again < 2; again++) (await Good("end", Only(run))).ToJsonString().Should().Be($$"""{"run_id":"{{run}}","ended":"cancelled"}""");
            (await ListedAsync()).Should().BeEmpty();
            await No("start", Start(run), 500, null);
            _said.Lines.Should().NotContain(l => l.Contains("MARKER"));
        }
    }

    /// <summary>Two people are named at one run: nobody gets it, and neither of them gets a list without it.</summary>
    [Test]
    public async Task What_names_two_people_is_nobodys_run()
    {
        await AtFileIssueAsync();
        var (other, third) = (Other(seat: "somebody-else"), Other(seat: "a-third"));
        Change(RunId, r => r with { Person = ElsaBrainCellBridgeService.PersonOf(other) });
        var kept = _tables.Now;
        foreach (var who in new[] { Me, other, third })
            foreach (var (what, send) in new[] { ("where", Only()), ("start", Start()), ("report", Filed()), ("end", Only()) }) await No(what, send, 404, "unknown_run", who);
        foreach (var who in new[] { Me, other }) await No("active", List(), 500, null, who);
        (await ListedAsync(third)).Should().BeEmpty();
        _tables.Now.Should().BeSameAs(kept);
    }

    /// <summary>The same if the second one is named by an end that lies under the key of another run.</summary>
    [Test]
    public async Task An_end_names_its_person_wherever_it_lies()
    {
        await AtFileIssueAsync();
        var (other, elsewhere) = (Other(seat: "somebody-else"), Guid.NewGuid().ToString());
        await Good("start", Start(elsewhere));
        _tables.Now = _tables.Now with { Ends = [BlockStored.EndOf(RunId, ElsaBrainCellBridgeService.PersonOf(other)) with { Key = elsewhere }] };
        var kept = _tables.Now;
        foreach (var who in new[] { Me, other })
        {
            foreach (var (what, send) in new[] { ("where", Only()), ("start", Start()), ("report", Filed()), ("end", Only()) }) await No(what, send, 404, "unknown_run", who);
            await No("active", List(), 500, null, who);
        }
        _tables.Now.Should().BeSameAs(kept);
        (await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(other, default))).Error.Should().Be(BrainCellSeatEraser.NotCompleteError);
    }

    /// <summary>The definition of a version is gone, and its mark is still there.</summary>
    [Test]
    public async Task A_version_whose_flow_is_gone_still_counts_stays_taken_and_is_put_back_by_the_next_look_at_the_store()
    {
        var flows = new[] { Old(), Blocks(), Blocks("2.1.0"), Another() };
        await StoreHasAsync(flows);
        ((string)(await Good("start", Start()))["version"]!).Should().Be("2.1.0");
        _tables.Now = _tables.Now with { Flows = _tables.Now.Flows.Remove(new(Id, "2.1.0")) };
        async Task Refused()
        {
            await No("start", Start(Guid.NewGuid().ToString()), 500, null);
            foreach (var (what, send) in new[] { ("where", Only()), ("start", Start()), ("report", With(Looked(), "version", "2.1.0")) }) await No(what, send, 500, null);
            (await Good("active", List()))["blocks_v1_runs"]!.ToJsonString().Should().Be($$"""[{"run_id":"{{RunId}}"}]""");
            (await OfferedAsync()).Should().Equal(["other-flow@2.0.0", $"{Id}@2.0.0"], "the older one is whole and no start takes it");
        }
        await Refused();

        // Another flow under this version is no way back.
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0", spec: f => f["title"] = "Another title"), Another()]);
        await Refused();
        Store.UnclearBlocks.Should().Equal("sample-flow@2.1.0");

        // The same one is, and the run goes on where it was.
        await StoreHasAsync(flows);
        Store.UnclearBlocks.Should().BeEmpty();
        ((string)(await Good("start", Start(Guid.NewGuid().ToString())))["version"]!).Should().Be("2.1.0");
        ((int)(await Good("report", With(Looked(), "version", "2.1.0")))["number"]!).Should().Be(2);
    }

    /// <summary>The log says it in plain words, and the cell's health names the version. A flow whose newest version isn't stored has no new run; the others go on.</summary>
    [Test]
    public async Task A_version_too_many_is_named_and_the_other_flows_go_on()
    {
        await StoreHasAsync([Old(), Blocks(), Another()]);
        var (now, many) = (_tables.Now, BlockSends.Many(4_094));
        _tables.Now = now with { Flows = now.Flows.AddRange(many.Flows), Marks = now.Marks.AddRange(many.Marks), Withdrawn = now.Withdrawn.Union(many.Withdrawn) };
        await Good("start", Start());

        _said.Lines.Clear();
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()]);
        Store.UnclearBlocks.Should().Equal("sample-flow@2.1.0");
        _said.Lines.Where(l => l.Contains("sample-flow@2.1.0")).Select(l => l.Trim()).Distinct().Should()
            .Equal("Brain flows in blocks that are not published: sample-flow@2.1.0. At most 4096 versions of flows in this form may be stored, all flows together, and so many are there already");
        _tables.Now.Flows.Should().HaveCount(4_096).And.NotContainKey(new BlockKey(Id, "2.1.0"));
        await No("start", Start(Guid.NewGuid().ToString()), 503, "instance_unavailable");
        ((string)(await Good("start", With(With(Start(Guid.NewGuid().ToString()), "flow", "other-flow"), "inputs", new JsonObject())))["version"]!).Should().Be("2.0.0");
        ((int)(await Good("report", Looked()))["number"]!).Should().Be(2, "a run that is there goes on");

        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.0.0"]);
        _tables.Now.Withdrawn.Should().Contain(new BlockKey(Id, "2.0.0"), "a withdrawal is never refused");
    }

    /// <summary>A mark that is lost isn't written again by any look at the store, and an older version is never taken instead.</summary>
    [Test]
    public async Task A_lost_mark_stays_lost_until_whoever_runs_the_server_writes_it()
    {
        var flows = new[] { Old(), Blocks(), Blocks("2.1.0"), Another() };
        await StoreHasAsync(flows);
        foreach (var version in new[] { "2.0.0", "2.1.0" })
        {
            var whole = _tables.Now;
            _tables.Now = whole with { Marks = whole.Marks.Remove(new(Id, version)) };
            for (var look = 0; look < 2; look++)
            {
                await StoreHasAsync(flows);
                await No("start", Start(Guid.NewGuid().ToString()), 500, null);
                (await OfferedAsync()).Should().NotContain($"{Id}@2.1.0 now");
                Store.UnclearBlocks.Should().Contain($"{Id}@{version}");
                _tables.Now.Marks.Should().NotContainKey(new BlockKey(Id, version));
            }
            _tables.Now = whole;
        }
        ((string)(await Good("start", With(With(Start(), "flow", "other-flow"), "inputs", new JsonObject())))["flow"]!).Should().Be("other-flow", "the others stay usable");
    }

    /// <summary>Each version in the list; <c>now</c> stands behind the one a start takes.</summary>
    private async Task<IEnumerable<string>> OfferedAsync()
        => (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]!.AsArray().Select(f => $"{f!["flow"]}@{f["version"]}{((bool)f["available"]! ? " now" : "")}".Replace("other-flow@2.0.0 now", "other-flow@2.0.0"));

    // ── The signed store and the tables ─────────────────────────────────────

    /// <summary>The signed store says what is published. While the tables say something else, a start gets no version, and the next look at the store brings them together.</summary>
    [Test]
    public async Task While_store_and_tables_say_something_else_nothing_starts()
    {
        var all = new[] { Old(), Blocks(), Blocks("2.1.0"), Another() };
        await StoreHasAsync(all);
        var (whole, set) = (_tables.Now, Store.Active!);
        async Task Differs(string why)
        {
            _said.Lines.Clear();
            await No("start", Start(Guid.NewGuid().ToString()), 503, "instance_unavailable");
            _said.Lines.Should().Contain(l => l.Contains(why));
            (await OfferedAsync()).Should().NotContain(f => f.EndsWith(" now"));
            await CheckAsync();
            ((string)(await Good("start", Start(Guid.NewGuid().ToString())))["version"]!).Should().Be("2.1.0");
        }
        // Another cell has read a newer index and this one hasn't yet, or the other way round.
        _tables.Now = whole with { Flows = whole.Flows.Remove(new(Id, "2.1.0")), Marks = whole.Marks.Remove(new(Id, "2.1.0")) };
        await Differs("flow_differs");
        _tables.Now = new BlockContents();
        await Differs("flow_not_in_tables");
        // The other cell knows that it is withdrawn. That is never taken back, so here it waits for this cell to hear of it.
        _tables.Now = whole;
        await _tables.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Withdraw(t, Id, "2.1.0"), default);
        await No("start", Start(Guid.NewGuid().ToString()), 503, "instance_unavailable");
        await CheckAsync();
        await No("start", Start(Guid.NewGuid().ToString()), 503, "instance_unavailable");
        Store.Activate(set with { Index = set.Index with { Withdrawn = [(Id, FlowSemVer.Parse("2.1.0"))] } });
        ((string)(await Good("start", Start(Guid.NewGuid().ToString())))["version"]!).Should().Be("2.0.0");
    }

    [Test]
    public async Task A_version_that_is_there_takes_no_other_flow()
    {
        await AtFileIssueAsync();
        await StoreHasAsync([Old(), Blocks(spec: f => f["title"] = "Another title"), Another()]);
        Store.UnclearBlocks.Should().Equal("sample-flow@2.0.0");
        await No("start", Start(Guid.NewGuid().ToString()), 503, "instance_unavailable");
        ((int)(await Good("report", Filed()))["number"]!).Should().Be(3);
        await StoreHasAsync([Old(), Blocks(), Blocks("2.0.1"), Another()]);
        Store.UnclearBlocks.Should().BeEmpty();
        ((string)(await Good("start", Start(Guid.NewGuid().ToString())))["version"]!).Should().Be("2.0.1");
    }

    [Test]
    public async Task A_damaged_newest_version_is_refused_and_never_an_older_one_taken()
    {
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()]);
        var state = Store;
        var whole = state.Active!;
        async Task Is(int status, string? code, bool offered)
        {
            var (got, its, answer) = await SendAsync("start", Start(Guid.NewGuid().ToString()));
            (got, its).Should().Be((status, code));
            if (status == 200) ((string)answer!["version"]!).Should().Be("2.1.0");
            var list = await OfferedAsync();
            list.Should().Equal("other-flow@2.0.0", $"{Id}@2.0.0", $"{Id}@2.1.0{(offered ? " now" : "")}");
            await Good("start", With(With(Start(Guid.NewGuid().ToString()), "flow", "other-flow"), "inputs", new JsonObject()));
        }
        LostFlowVersion Lost(string version, bool missing = false) => new(Id, FlowSemVer.Parse(version), missing, IsBlocks: !missing);
        await Is(200, null, true);
        state.Activate(whole with { Lost = [Lost("2.2.0")] });
        await Is(500, null, false);
        state.Activate(whole with { Lost = [Lost("2.2.0", missing: true)] });
        await Is(503, "instance_unavailable", false);
        state.Activate(whole with { Lost = [Lost("2.0.5"), Lost("1.0.0", missing: true)] });
        await Is(200, null, true);
        state.Activate(whole with { Lost = [Lost("2.2.0")], Index = whole.Index with { Withdrawn = [(Id, FlowSemVer.Parse("2.2.0"))] } });
        await Is(200, null, true);
        state.Activate(whole with { Lost = [Lost("2.2.0")], Blocks = whole.Blocks.Where(b => b.FlowId != Id).ToList() });
        await Is(500, null, false);
        // Nobody can tell what it is: for a flow without another version in this form that is no reason.
        state.Activate(whole with { Lost = [Lost("2.2.0") with { IsBlocks = false }] });
        await Is(500, null, false);
        state.Activate(whole with { Lost = [Lost("2.2.0") with { IsBlocks = false }], Blocks = whole.Blocks.Where(b => b.FlowId != Id).ToList() });
        await Is(503, "instance_unavailable", false);

        state.Activate(whole with { Blocks = whole.Blocks.Select(b => b.Key == "sample-flow@2.1.0" ? b with { BlocksJson = "[]", Sha256 = "damaged" } : b).ToList() });
        await Is(500, null, false);
        state.Activate(whole);
        await Is(200, null, true);
    }

    /// <summary>The rules get stricter, and a flow that was published before goes on: its runs and a new start too.</summary>
    [Test]
    public async Task A_flow_that_was_published_under_older_rules_runs_on()
    {
        var file = Blocks("2.1.0", spec: f => f["title"] = "");
        BlockFlowCheck.Check(BlockJson.Read(file.BlocksJson!), default).Should().NotBeEmpty("today it would be refused");
        await StoreHasAsync([Old(), Blocks(), file, Another()]);
        ((string)(await Good("start", Start()))["version"]!).Should().Be("2.1.0");
        ((int)(await Good("report", With(Looked(), "version", "2.1.0")))["number"]!).Should().Be(2);
        ((string)(await Good("where", Only()))["block"]!).Should().Be("file_issue");
        (await ListedAsync()).Should().Equal(RunId);
    }

    /// <summary>The index names a file that isn't there: the set before stays, and it is seen each time in the log and in the health answer.</summary>
    [Test]
    public void A_file_that_is_missing_is_named_in_the_health_answer()
    {
        Store.Record(Time.GetUtcNow(), BrainFlowReasons.MissingDefinition, $"{Id}@2.1.0");
        (Store.Last!.Failure, Store.Last.Flow).Should().Be((BrainFlowReasons.MissingDefinition, $"{Id}@2.1.0"));
        Store.Record(Time.GetUtcNow(), null, null);
        Store.Last!.Flow.Should().BeNull();
    }

    [Test]
    public async Task A_run_goes_on_in_its_own_version_when_newer_ones_come_and_its_own_leaves_the_store()
    {
        await Good("start", Start());
        await StoreHasAsync([Old(), Blocks("3.0.0")]);
        ((string)(await Good("report", Looked()))["version"]!).Should().Be("2.0.0");
        ((string)(await Good("start", Start(Guid.NewGuid().ToString())))["version"]!).Should().Be("3.0.0");
        ((string)(await Good("report", Filed()))["block"]!).Should().Be("link");
        await StoreHasAsync([Old()]);
        await No("start", Start(Guid.NewGuid().ToString()), 404, "no_block_version");
        ((string)(await Good("report", Linked()))["ended"]!).Should().Be("completed");
    }

    [Test]
    public async Task Before_the_flows_are_there_nobody_says_that_there_is_none()
    {
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        var all = state.Active!;
        state.Activate(all with { Blocks = [], Complete = false });
        await No("start", Start(), 503, "instance_unavailable");
        // Another cell may start it, so nobody hears that there is none until the tables know it too.
        state.Activate(all with { Blocks = [], Complete = true });
        await No("start", Start(), 503, "instance_unavailable");
        state.Activate(all with { Blocks = [], Complete = true, Index = all.Index with { Seq = 1 } });
        await CheckAsync();
        await No("start", Start(), 404, "no_block_version");
        // The same tables, but this cell couldn't read every flow: it can't know, whatever the tables say.
        state.Activate(state.Active! with { Complete = false });
        await No("start", Start(), 503, "instance_unavailable");
    }

    // ── The list of open runs ───────────────────────────────────────────────

    [Test]
    public async Task The_list_has_the_open_runs_of_the_person_on_every_computer()
    {
        var second = Guid.NewGuid().ToString();
        await AtFileIssueAsync();
        await Good("start", With(Start(second), "computer", Guid.NewGuid().ToString()));
        await Good("start", Start(Guid.NewGuid().ToString()), Other(seat: "somebody-else"));
        var ended = Guid.NewGuid().ToString();
        await Good("start", Start(ended));
        await Good("end", Only(ended));

        var wanted = JsonNode.Parse(BlockContract.Text("messages/open-runs.json").Replace("9b2d7f10-6c3e-4f58-8a41-1e5a7c0d2b33", second))!;
        var got = await Good("active", wanted["send"]!.DeepClone().AsObject());
        JsonNode.DeepEquals(got["blocks_v1_runs"], wanted["answer"]!["blocks_v1_runs"]).Should().BeTrue(got.ToJsonString());
        ((bool)got["blocks_v1_more"]!).Should().BeFalse();
        got["runs"]!.AsArray().Should().BeEmpty("they are never among the runs of the other way");
    }

    [Test]
    public async Task An_older_app_hears_nothing_of_them_and_a_field_that_is_there_has_to_be_right()
    {
        await Good("start", Start());
        (await Good("active", new JsonObject())).ToJsonString().Should().Be("""{"protocol_version":"v1","runs":[],"more":false}""");
        foreach (var (known, computer) in new (string?, string?)[] { ("true", null), (null, $"\"{Computer}\""), ("null", null), (null, "null"), ("true", "null"), ("false", $"\"{Computer}\""), ("1", $"\"{Computer}\""), ("true", "\"my laptop\""), ("true", "7") })
        {
            var send = new JsonObject();
            if (known is not null) send["blocks_v1"] = JsonNode.Parse(known);
            if (computer is not null) send["computer"] = JsonNode.Parse(computer);
            await No("active", send, 400, "invalid_state");
        }
    }

    [Test]
    public async Task Of_more_runs_than_fit_the_list_says_that_there_are_more()
    {
        for (var i = 0; i < 50; i++) await Good("start", Start(Guid.NewGuid().ToString()));
        ((bool)(await Good("active", List()))["blocks_v1_more"]!).Should().BeFalse();
        await Good("start", Start());
        var all = await Good("active", List());
        (all["blocks_v1_runs"]!.AsArray().Count, (bool)all["blocks_v1_more"]!).Should().Be((50, true));

        // One without its record and one that was ended apart stand there once or not at all.
        var ids = _tables.Now.Runs.Select(r => r.Id).ToList();
        Change(ids[0], r => r with { Number = 7 });
        await Good("end", Only(ids[0]));
        _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.RemoveAll(r => r.Id == ids[1]) };
        var listed = await ListedAsync();
        listed.Should().OnlyHaveUniqueItems().And.HaveCount(50).And.NotContain(ids[0]).And.Contain(ids[1]);
    }

    // ── The list of flows ───────────────────────────────────────────────────

    [Test]
    public async Task The_list_of_flows_has_the_version_a_start_takes()
    {
        async Task<string> Listed(string field = "blocks_v1_workflows") => (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))[field]!.ToJsonString();
        const string other = """{"flow":"other-flow","version":"2.0.0","form_version":"4.0","piece":1,"title":"TITLE","delivers_changes":false,"roles":ROLES,"available":true}""";
        var spec = JsonNode.Parse(BlockContract.Text("other-flow.json"))!;
        var its = other.Replace("TITLE", (string?)spec["title"] ?? "other-flow").Replace("ROLES", (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]![0]!["roles"]!.ToJsonString());
        static string Sample(string version, string available = "true") => $$"""{"flow":"sample-flow","version":"{{version}}","form_version":"4.0","piece":1,"title":"Sample","delivers_changes":false,"roles":[],"available":{{available}}}""";
        (await Listed()).Should().Be($"[{its},{Sample("2.0.0")}]");
        (await Listed("withdrawn_versions")).Should().Be("[]");

        // Every version, and only the one a start takes is available.
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()]);
        (await Listed()).Should().Be($"[{its},{Sample("2.0.0", "false")},{Sample("2.1.0")}]");
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.1.0"]);
        (await Listed()).Should().Be($"[{its},{Sample("2.0.0")}]");
        (await Listed("withdrawn_versions")).Should().Be("""[{"flow":"sample-flow","version":"2.1.0"}]""");
        ((string)(await Good("start", Start()))["version"]!).Should().Be("2.0.0");

        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.1.0"], off: [Id]);
        (await Listed()).Should().Be($"[{its},{Sample("2.0.0", "false")}]");
        await No("start", Start(Guid.NewGuid().ToString()), 404, "no_block_version");

        await StoreHasAsync([Old(), Blocks(), Blocks("2.2.0", "sample-flow-of-piece-2.json"), Another()], withdrawn: ["2.1.0"]);
        (await Listed()).Should().Be($"[{its},{Sample("2.0.0", "false")}]", "nobody can start it here, and the version before is never taken instead");
        await No("start", Start(Guid.NewGuid().ToString()), 409, "not_built_yet");
    }

    private async Task<string> WithdrawnAsync() => (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["withdrawn_versions"]!.ToJsonString();

    /// <summary>No run of another version can exist here: one that isn't stored, or one in the other form. Inside the cell each of these marks still holds.</summary>
    [Test]
    public async Task The_list_of_withdrawn_versions_names_only_what_is_stored()
    {
        var later = Blocks("2.1.0", "sample-flow-of-piece-2.json");
        await StoreHasAsync([Old(), Blocks(), later, Another()]);
        await No("start", Start(), 409, "not_built_yet");

        // 1.0.0 is in the other form, 2.1.0 needs a later piece and isn't stored, and nobody has 7.0.0.
        await StoreHasAsync([Old(), Blocks(), later, Another()], withdrawn: ["1.0.0", "2.1.0", "7.0.0"]);
        (await WithdrawnAsync()).Should().Be("[]");
        ((string)(await Good("start", Start()))["version"]!).Should().Be("2.0.0", "the newer one is withdrawn, so it no longer stands before this one");

        await StoreHasAsync([Old(), Blocks(), later, Another()], withdrawn: ["1.0.0", "2.0.0", "2.1.0", "7.0.0"]);
        (await WithdrawnAsync()).Should().Be("""[{"flow":"sample-flow","version":"2.0.0"}]""");
        await No("start", Start(Guid.NewGuid().ToString()), 409, "withdrawn");

        // One whose definition is lost is still stored: there may be a run on it.
        _tables.Now = _tables.Now with { Flows = _tables.Now.Flows.Remove(new(Id, "2.0.0")) };
        (await WithdrawnAsync()).Should().Be("""[{"flow":"sample-flow","version":"2.0.0"}]""");
    }

    /// <summary>The store's word counts at once, before the tables have it.</summary>
    [Test]
    public async Task A_stored_version_is_in_the_list_as_soon_as_the_store_says_that_it_is_withdrawn()
    {
        Store.Activate(Store.Active! with { Index = Store.Active!.Index with { Withdrawn = [(Id, FlowSemVer.Parse("2.0.0")), (Id, FlowSemVer.Parse("7.0.0"))] } });
        _tables.Now.Withdrawn.Should().BeEmpty();
        (await WithdrawnAsync()).Should().Be("""[{"flow":"sample-flow","version":"2.0.0"}]""");
        _tables.Now = _tables.Now with { Flows = _tables.Now.Flows.Remove(new(Id, "2.0.0")) };
        (await WithdrawnAsync()).Should().Be("""[{"flow":"sample-flow","version":"2.0.0"}]""", "a version whose definition is lost is still stored");
    }

    /// <summary>"Nobody can tell" is never "there is none": an app of this form gets neither of the two lists, and never an empty one. The tables come back, and so do both.</summary>
    [TestCase("unclear"), TestCase("absent"), TestCase("a look that fails")]
    public async Task While_the_tables_cannot_be_read_both_lists_are_left_out(string how)
    {
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.1.0"]);
        var before = await Good("catalog", new JsonObject { ["blocks_v1"] = true });
        TablesAre(how);
        var now = await Good("catalog", new JsonObject { ["blocks_v1"] = true });
        now.Select(f => f.Key).Should().Contain("workflows").And.NotContain(["blocks_v1_workflows", "withdrawn_versions"]);
        TablesAre("ready");
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true })).ToJsonString().Should().Be(before.ToJsonString());
    }

    [TestCase("unclear"), TestCase("absent"), TestCase("a look that fails")]
    public async Task With_the_form_switched_off_the_list_is_the_same_as_ever_also_without_the_tables(string how)
    {
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.1.0"]);
        _cell.Services.GetRequiredService<BrainCellOptions>().BlocksPiece = 0;
        TablesAre(how);
        var now = await Good("catalog", new JsonObject { ["blocks_v1"] = true });
        now["blocks_v1_workflows"]!.ToJsonString().Should().Be("[]");
        now["withdrawn_versions"]!.ToJsonString().Should().Be("""[{"flow":"sample-flow","version":"2.1.0"}]""");
    }

    [TestCase(0), TestCase(1)]
    public async Task An_app_of_today_gets_its_list_whatever_the_tables_are(int piece)
    {
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0"), Another()], withdrawn: ["2.1.0"]);
        _cell.Services.GetRequiredService<BrainCellOptions>().BlocksPiece = piece;
        var today = (await Good("catalog", new JsonObject())).ToJsonString();
        foreach (var how in new[] { "unclear", "absent", "a look that fails" })
        {
            TablesAre(how);
            (await Good("catalog", new JsonObject())).ToJsonString().Should().Be(today, how);
        }
    }

    private void TablesAre(string how)
    {
        _tables.State = how switch { "unclear" => BlockTablesState.Unclear, "absent" => BlockTablesState.Absent, _ => BlockTablesState.Ready };
        _tables.Clock = how == "a look that fails" ? () => throw new TimeoutException() : () => _clock;
    }

    [Test]
    public async Task An_older_app_gets_the_list_of_flows_as_before()
    {
        var with = await Good("catalog", new JsonObject());
        with.Select(f => f.Key).Should().NotContain(f => f.StartsWith("blocks") || f.StartsWith("withdrawn"));
        await StoreHasAsync([Old()]);
        (await Good("catalog", new JsonObject())).ToJsonString().Should().Be(with.ToJsonString());
    }

    // ── Nothing but what a run needs is kept ────────────────────────────────

    [Test]
    public async Task Words_in_any_field_reach_neither_the_store_nor_the_log_nor_an_event()
    {
        const string marker = "MARKER-of-a-person";
        await AtFileIssueAsync();
        foreach (var (what, make) in new (string, Func<JsonObject>)[] { ("start", () => Start(Guid.NewGuid().ToString())), ("report", () => Filed()), ("where", () => Only()), ("end", () => Only()) })
            foreach (var field in make().Select(f => f.Key).Append("summary").ToList())
                foreach (var value in new[] { $"\"{marker}\"", $"[\"{marker}\"]", $$"""{"{{marker}}": 1}""", $$"""{"mode": "{{marker}}"}""", $$"""{"filed": "{{marker}}", "file_tries": 1}""", $$"""{"filed": true, "file_tries": 1, "words": "{{marker}}"}""" })
                {
                    var (status, code, answer) = await SendAsync(what, With(make(), field, JsonNode.Parse(value)));
                    status.Should().BeInRange(400, 409, $"{what}.{field} = {value}");
                    code.Should().NotContain(marker);
                    answer.Should().BeNull();
                }
        await Good("report", Filed());
        await Good("report", Linked());

        _said.Lines.Should().NotBeEmpty();
        _said.Lines.Where(l => l.Contains("MARKER")).Should().BeEmpty();
        _said.Events.Where(e => e.Contains("MARKER")).Should().BeEmpty();
        var stored = JsonSerializer.Serialize(_tables.Now.Runs.Select(r => new { r.Id, r.Run })) + JsonSerializer.Serialize(_tables.Now.Notes) + JsonSerializer.Serialize(_tables.Now.Ends);
        stored.Should().Contain(RunId).And.NotContain("MARKER");
        _tables.Now.Runs.Should().ContainSingle();
    }

    /// <summary>One line for each message: the run, the flow, where it is and the result. Never the state, and never the person.</summary>
    [Test]
    public async Task Each_message_leaves_one_line_and_the_state_is_never_in_it()
    {
        foreach (var (what, send, wanted) in new (string, JsonObject, string)[]
        {
            ("start", Start(), "start, number (null) result (null); sample-flow@2.0.0 is at block look number 1, ended (null)"),
            ("report", Looked(), "report, number 1 result ready; sample-flow@2.0.0 is at block file_issue number 2, ended (null)"),
            ("where", Only(), "where, number (null) result (null); sample-flow@2.0.0 is at block file_issue number 2, ended (null)"),
            ("report", Filed(), "report, number 2 result filed; sample-flow@2.0.0 is at block link number 3, ended (null)"),
            ("report", Linked(), "report, number 3 result done; sample-flow@2.0.0 is at block (null) number 3, ended completed"),
            ("end", Only(), "end, number (null) result (null); (null)@(null) is at block (null) number (null), ended completed"),
        })
        {
            _said.Lines.Clear();
            await Good(what, send);
            _said.Lines.Where(l => l.Contains(RunId)).Should().ContainSingle().Which.Should().Contain($"Brain cell run {RunId}: {wanted}").And.NotContainAny("file_tries", "tracker", "there", "file_and_link", Me.SeatId, Computer);
        }
        _said.Lines.Clear();
        await No("report", With(Looked(), "result", "nothing_like_this"), 409, "already_answered");
        _said.Lines.Where(l => l.Contains(RunId)).Should().ContainSingle().Which.Should().Contain("report refused with 409 already_answered").And.NotContain("nothing_like_this");
    }

    /// <summary>To a report about a run that is over the answer is only the end. Nobody looked whether there is such a result, so it isn't in the log.</summary>
    [Test]
    public async Task A_result_that_nobody_checked_is_not_in_the_log()
    {
        await Good("start", Start());
        await Good("end", Only());
        var kept = _tables.Now;
        ((string)(await Good("report", With(With(Looked(), "result", "MARKER"), "state", new JsonObject { ["MARKER"] = "MARKER" })))["ended"]!).Should().Be("cancelled");
        _tables.Now.Should().BeSameAs(kept);
        _said.Lines.Should().Contain(l => l.Contains("report, number 1 result (null)")).And.NotContain(l => l.Contains("MARKER"));
    }

    [Test]
    public async Task A_run_is_no_instance_of_a_workflow_and_nothing_of_what_stands_in_the_flow_is_an_event()
    {
        await AtFileIssueAsync();
        (await InstancesAsync()).Should().BeEmpty();
        RowOf().Taken.Should().Contain("ready").And.NotContain("why");
        _said.Events.Should().BeEmpty();
    }

    // ── Whose run it is ─────────────────────────────────────────────────────

    [Test]
    public async Task For_somebody_else_there_is_no_such_run_in_any_message()
    {
        await AtFileIssueAsync();
        foreach (var other in new[] { Other(seat: "somebody-else"), Other(tenant: "somebody-else") })
            foreach (var paid in new[] { true, false })
            {
                await No("start", Start(), 404, "unknown_run", other, paid);
                await No("report", Filed(), 404, "unknown_run", other, paid);
                await No("where", Only(), 404, "unknown_run", other);
                await No("end", Only(), 404, "unknown_run", other);
            }
        ((int)(await Good("where", Only()))["number"]!).Should().Be(2);
        _tables.Now.Runs.Should().ContainSingle();
    }

    /// <summary>Whether somebody pays is asked after whose run it is and on which computer, and before any look at the flow.</summary>
    [Test]
    public async Task Without_a_subscription_nothing_is_said_about_a_flow()
    {
        foreach (var flow in new[] { Id, "no-such-flow", "other-flow" }) await No("start", With(Start(), "flow", flow), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
        var whole = _tables.Now;
        _tables.Now = whole with { Marks = whole.Marks.Clear() };
        await No("start", Start(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
        _tables.Now = whole;

        await AtFileIssueAsync();
        await No("start", Start(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
        await No("start", With(Start(), "flow", "no-such-flow"), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
        await No("start", With(Start(), "computer", Guid.NewGuid().ToString()), 409, "other_computer", paid: false);
        await No("start", Start(), 404, "unknown_run", Other(seat: "somebody-else"), paid: false);
        // Two people are named there; then nobody is, and nobody can tell whose it is.
        var row = RowOf();
        Change(RunId, r => r with { Person = "somebody" });
        await No("start", Start(), 404, "unknown_run", paid: false);
        _tables.Now = _tables.Now with { Runs = [], Notes = _tables.Now.Notes.Clear(), Ends = [new BlockEndRow(RunId, RunId, "7", BlockStored.HashOfEnd(RunId, "8"))] };
        await No("start", Start(), 500, null, paid: false);
        _tables.Now = whole;
        await No("start", Start(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
    }

    /// <summary>Who asks belongs to the message: two persons at the same moment never get each other's run.</summary>
    [Test]
    public async Task Two_persons_at_once_each_see_their_own_run_only()
    {
        var people = Enumerable.Range(0, 6).Select(n => (Who: Other(seat: $"person-{n}"), Run: Guid.NewGuid().ToString())).ToList();
        await Task.WhenAll(people.Select(p => Good("start", Start(p.Run), p.Who)));
        await Task.WhenAll(people.SelectMany(p => people.Select(async q =>
        {
            if (p == q) ((string)(await Good("where", Only(p.Run), p.Who))["run_id"]!).Should().Be(p.Run);
            else await No("where", Only(q.Run), 404, "unknown_run", p.Who);
        })));
        await Task.WhenAll(people.Select(async p => (await ListedAsync(p.Who)).Should().Equal(p.Run)));
    }

    [Test]
    public async Task Two_persons_who_start_one_id_at_once_get_one_run_and_the_other_none()
    {
        var got = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => SendAsync("start", Start(), Other(seat: $"person-{n}"))));
        got.Count(g => g.Status == 200).Should().Be(1);
        got.Where(g => g.Status != 200).Should().OnlyContain(g => g.Status == 404 && g.Code == "unknown_run");
        _tables.Now.Runs.Should().ContainSingle();
    }

    [Test]
    public async Task A_run_id_in_the_state_names_a_run_of_the_same_person()
    {
        // The id of a run is a thing of a later piece, so no flow with one starts. The look at it is there already.
        var flow = BlockContract.Rows("valid.jsonl").Select(r => BlockFlow.Read(BlockJson.Said(r["flow"]))!).First(f => f.Piece > 1);
        flow.Unfit(BlockPieces.Built).Should().Be("not_built_yet");
        await No("start", With(Start(), "inputs", new JsonObject { ["mode"] = Guid.NewGuid().ToString() }), 400, "invalid_state");
    }

    // ── The other form ──────────────────────────────────────────────────────

    [Test]
    public async Task A_run_keeps_the_way_it_was_started()
    {
        // The other start takes the newest version of its own form, even if a higher one in the new form is there.
        var send = StartRequest(Id, CellPool.Desktop) with { RunId = Guid.NewGuid().ToString() };
        var old = (await _cell.Bridge(b => b.StartAsync(send, default))).Value!;
        old.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("old_step");
        foreach (var (what, message) in new[] { ("start", Start(send.RunId)), ("report", Looked(send.RunId)), ("where", Only(send.RunId)), ("end", Only(send.RunId)) })
        {
            await No(what, message, 409, "other_way");
            await No(what, message, 404, "unknown_run", Other(seat: "somebody-else"));
        }

        await Good("start", Start());
        var again = await _cell.Bridge(b => b.StartAsync(send with { RunId = RunId }, default));
        (again.StatusCode, again.Error).Should().Be((409, "other_way"));
        ((int)(await Good("where", Only()))["number"]!).Should().Be(1);

        (await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Me }, default))).Value!.Runs.Select(r => r.RunId).Should().Equal(send.RunId);
        (await _cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Me }, default))).Value!.Runs.Select(r => r.RunId).Should().Equal(send.RunId);
        (await ListedAsync()).Should().Equal(RunId);
    }

    /// <summary>An id begins one way only, whoever is first, also if both come at the same moment.</summary>
    [Test]
    public async Task Of_an_old_and_a_new_start_with_one_id_at_once_only_one_begins()
    {
        var firsts = new HashSet<bool>();
        for (var n = 0; n < 12; n++)
        {
            var run = Guid.NewGuid().ToString();
            var old = Task.Run(() => _cell.Bridge(b => b.StartAsync(StartRequest(Id, CellPool.Desktop) with { RunId = run }, default)));
            var @new = Task.Run(() => SendAsync("start", Start(run)));
            // The one that is through its look waits right before it writes, so the other one has all the time to begin.
            _tables.BeforeSave = n % 2 == 0 ? _ => Task.Delay(50) : null;
            var (a, b) = (await old, await @new);
            (a.Ok, b.Status == 200).Should().Match<(bool Old, bool New)>(r => r.Old != r.New);
            (a.Ok ? b.Code : a.Error).Should().Be("other_way");
            ((await InstancesAsync()).Count(i => i.CorrelationId == run) + _tables.Now.Runs.Count(r => r.Id == run)).Should().Be(1);
            firsts.Add(a.Ok);
        }
        TestContext.Out.WriteLine($"first were: {string.Join(", ", firsts.Select(f => f ? "the old one" : "the new one"))}");
    }

    /// <summary>
    /// Two tenants begin with one id at the same moment, each in another form. Then both runs are there. Each person reaches only their own,
    /// whatever they send, and each run is listed, counted and deleted once and by itself.
    /// </summary>
    [Test]
    public async Task Two_tenants_with_one_id_in_both_forms_each_have_their_own_run()
    {
        var theirs = Other(tenant: "another-tenant");
        var send = OldStart(RunId) with { Caller = theirs };
        BrainCellResult<InternalCellDirectiveResponse>? old = null;
        _tables.BeforeSave = async _ => { _tables.BeforeSave = null; old = await _cell.Bridge(b => b.StartAsync(send, default)); };
        await Good("start", Start());
        old!.Ok.Should().BeTrue();
        var instance = (await InstancesAsync()).Should().ContainSingle().Which.Id;

        async Task ListsAsync(string[] inOldForm)
        {
            (await ListedAsync()).Should().Equal(RunId);
            (await ListedAsync(theirs)).Should().BeEmpty();
            (await _tables.CountOpenAsync(default)).Should().Be(1);
            foreach (var (who, runs) in new[] { (Me, Array.Empty<string>()), (theirs, inOldForm) })
            {
                (await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = who }, default))).Value!.Runs.Select(r => r.RunId).Should().Equal(runs);
                (await _cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = who }, default))).Value!.Runs.Select(r => r.RunId).Should().Equal(runs);
            }
        }
        await ListsAsync([RunId]);

        // The other tenant's messages in blocks, and mine in the other form, are refused and change nothing.
        var before = _tables.Now;
        foreach (var (what, message) in new[] { ("start", Start()), ("report", Looked()), ("where", Only()), ("end", Only()) })
        {
            var (status, _, answer) = await SendAsync(what, message, theirs);
            (status is 404 or 409, answer).Should().Be((true, null), what);
        }
        _tables.Now.Should().BeSameAs(before);
        InternalCellCancelRequest Cancel(InternalCaller who, string? id) => new() { RunId = RunId, Caller = who, ElsaInstanceId = id };
        InternalCellEventsRequest Events(InternalCaller who) => new() { RunId = RunId, Caller = who, ElsaInstanceId = instance };
        (await _cell.Bridge(b => b.StartAsync(OldStart(RunId), default))).StatusCode.Should().Be(409);
        foreach (var id in new[] { null, instance }) (await _cell.Bridge(b => b.CancelAsync(Cancel(Me, id), default))).StatusCode.Should().BeOneOf(403, 404);
        (await _cell.Bridge(b => b.EventsAsync(Events(Me), default))).StatusCode.Should().BeOneOf(403, 404);
        await ListsAsync([RunId]);

        // Each goes on with their own.
        ((int)(await Good("where", Only()))["number"]!).Should().Be(1);
        ((int)(await Good("report", Looked()))["number"]!).Should().Be(2);
        (await _cell.Bridge(b => b.StartAsync(send, default))).Value!.ElsaInstanceId.Should().Be(instance);
        (await _cell.Bridge(b => b.EventsAsync(Events(theirs), default))).Ok.Should().BeTrue();
        (await _cell.Bridge(b => b.CancelAsync(Cancel(theirs, null), default))).Ok.Should().BeTrue();
        await ListsAsync([]);
        (await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(theirs, default))).Ok.Should().BeTrue();
        (await InstancesAsync()).Should().BeEmpty();
        ((int)(await Good("where", Only()))["number"]!).Should().Be(2);
    }

    /// <summary>Both locks are taken in one order before anything is looked for, and by whoever writes.</summary>
    [Test]
    public async Task A_start_takes_both_its_locks_always_in_the_same_order()
    {
        var (take, taken) = (_tables.Take!, new ConcurrentBag<string>());
        _tables.Take = (names, ct) => { taken.Add(string.Join(" then ", names.Select(n => n.Split(':')[2]))); return take(names, ct); };
        var got = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => SendAsync("start", Start(Guid.NewGuid().ToString())))));
        got.Count(g => g.Status == 200).Should().Be(24);
        taken.Should().HaveCount(24).And.OnlyContain(names => names == "run then start");
    }

    // ── Both forms on a real database ───────────────────────────────────────

    /// <summary>The tables and the locks of these cells are in a real database, with few connections; its flows are through their pause.</summary>
    private async Task<(string Conn, string Schema, PostgresBlockTables Tables)> OnPostgresAsync(int piece = 1)
    {
        if (Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar) is not { Length: > 0 } conn) Assert.Ignore($"{BrainCellPostgresTests.ConnEnvVar} is not set.");
        conn = Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar)!;
        await _cell.DisposeAsync();
        var few = new Npgsql.NpgsqlConnectionStringBuilder(conn) { Timeout = 5, MaxPoolSize = 4, ApplicationName = $"few-{Guid.NewGuid():N}"[..20] }.ConnectionString;
        var schema = $"blocks_{Guid.NewGuid():N}"[..20];
        PostgresBlockTables Of(int on) => new(few, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, schema, makes: on > 0, PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(few, 4));
        Action<IServiceCollection> With(PostgresBlockTables tables) => s => s.AddSingleton<IBlockTables>(tables).AddSingleton<Medallion.Threading.IDistributedLockProvider>(new PostgresAdvisoryDistributedLockProvider(few, 4));
        var tables = Of(1);
        _cell = await CellOnAsync(new MemoryBlockTables(), 1, With(tables), Old(), Blocks());
        await SqlAsync(conn, $"UPDATE \"{schema}\".tamma_brain_block_flow_openings SET since = since - interval '10 minutes'");
        if (piece > 0) return (conn, schema, tables);
        await _cell.DisposeAsync();
        tables = Of(0);
        _cell = await CellOnAsync(new MemoryBlockTables(), 0, With(tables), Old(), Blocks());
        return (conn, schema, tables);
    }

    private static async Task<long> SqlAsync(string conn, string sql)
    {
        await using var c = new Npgsql.NpgsqlConnection(conn);
        await c.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, c);
        return await command.ExecuteScalarAsync() is long n ? n : 0;
    }

    /// <summary>An id begins one way only, also where each form takes the locks in its own way: both are the same in the database.</summary>
    [Test, Category("Postgres")]
    public async Task Of_two_starts_with_one_id_in_both_forms_one_begins_also_in_a_real_database()
    {
        var (conn, schema, tables) = await OnPostgresAsync();
        try
        {
            for (var n = 0; n < 12; n++)
            {
                var run = Guid.NewGuid().ToString();
                // The start in blocks has written and waits before its commit, so the other one has all the time to begin.
                var written = new TaskCompletionSource();
                tables.BeforeCommit = n % 2 == 0 ? () => { written.TrySetResult(); return Task.Delay(300); } : null;
                var @new = Task.Run(() => SendAsync("start", Start(run)));
                if (n % 2 == 0) await Task.WhenAny(written.Task, @new);
                var a = await _cell.Bridge(b => b.StartAsync(OldStart(run), default));
                var b = await @new;
                (a.Ok, b.Status == 200).Should().Match<(bool Old, bool New)>(r => r.Old != r.New);
                (a.Ok ? b.Code : a.Error).Should().Be("other_way");
                ((await InstancesAsync()).Count(i => i.CorrelationId == run) + await SqlAsync(conn, $"SELECT count(*) FROM \"{schema}\".tamma_brain_block_runs WHERE run_id = '{run}'")).Should().Be(1);
            }
        }
        finally { await SqlAsync(conn, $"DROP SCHEMA \"{schema}\" CASCADE"); }
    }

    /// <summary>
    /// A start in blocks has looked for the other form's run and has written, but its connection ends before the commit. So its locks are
    /// free, the other form begins with this id, and no run in blocks is there.
    /// </summary>
    [Test, Category("Postgres")]
    public async Task A_start_whose_connection_ends_leaves_the_id_to_the_other_form()
    {
        var (conn, schema, tables) = await OnPostgresAsync();
        try
        {
            var run = Guid.NewGuid().ToString();
            BrainCellResult<InternalCellDirectiveResponse>? old = null;
            tables.BeforeCommit = async () =>
            {
                await PostgresBlockTablesTests.EndHolderAsync(conn, $"tamma:brain-cell:start:{Me.TenantId}:{run}");
                old = await _cell.Bridge(b => b.StartAsync(OldStart(run), default));
            };
            var (status, code, _) = await SendAsync("start", Start(run));
            tables.BeforeCommit = null;
            old!.Ok.Should().BeTrue();
            (status, code).Should().Be((503, "instance_unavailable"));
            (await SqlAsync(conn, $"SELECT count(*) FROM \"{schema}\".tamma_brain_block_runs")).Should().Be(0);
            (await InstancesAsync()).Should().ContainSingle(i => i.CorrelationId == run);
        }
        finally { await SqlAsync(conn, $"DROP SCHEMA \"{schema}\" CASCADE"); }
    }

    /// <summary>Four connections for locks and four for all else, and far more starts at once than that, of both forms. All of them end, and each one begins its run.</summary>
    [TestCase(0), TestCase(1), Category("Postgres")]
    public async Task More_starts_at_once_than_connections_all_begin(int piece)
    {
        var (conn, schema, _) = await OnPostgresAsync(piece);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var old = Enumerable.Range(0, 24).Select(_ => Task.Run(async () => (await _cell.Bridge(b => b.StartAsync(OldStart(), default))).Ok)).ToList();
            var @new = Enumerable.Range(0, piece == 0 ? 0 : 40).Select(_ => Task.Run(async () => (await SendAsync("start", Start(Guid.NewGuid().ToString()))).Status == 200)).ToList();
            (await Task.WhenAll(old.Concat(@new))).Should().OnlyContain(begun => begun);
            TestContext.Out.WriteLine($"{old.Count} starts of the other form and {@new.Count} in blocks, 4 connections for locks and 4 for all else | {watch.Elapsed.TotalMilliseconds:F0} ms");
            (await SqlAsync(conn, $"SELECT count(*) FROM \"{schema}\".tamma_brain_block_runs")).Should().Be(@new.Count);
        }
        finally { await SqlAsync(conn, $"DROP SCHEMA \"{schema}\" CASCADE"); }
    }

    /// <summary>Somebody holds a table for a long time. The other form's start says that nobody can tell now, before a gateway gives up; afterwards it begins.</summary>
    [TestCase(0), TestCase(1), Category("Postgres")]
    public async Task While_a_table_is_held_the_other_start_is_told_to_come_again_and_soon(int piece)
    {
        var (conn, schema, _) = await OnPostgresAsync(piece);
        try
        {
            await using (var c = new Npgsql.NpgsqlConnection(conn))
            {
                await c.OpenAsync();
                await using var tx = await c.BeginTransactionAsync();
                await using (var hold = new Npgsql.NpgsqlCommand($"LOCK TABLE \"{schema}\".tamma_brain_block_runs IN ACCESS EXCLUSIVE MODE", c)) await hold.ExecuteNonQueryAsync();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var no = await _cell.Bridge(b => b.StartAsync(OldStart(), default));
                (no.StatusCode, no.Error).Should().Be((503, "instance_unavailable"));
                watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.5)).And.BeLessThan(TimeSpan.FromSeconds(4));
                (await InstancesAsync()).Should().BeEmpty();
            }
            (await _cell.Bridge(b => b.StartAsync(OldStart(), default))).Ok.Should().BeTrue();
        }
        finally { await SqlAsync(conn, $"DROP SCHEMA \"{schema}\" CASCADE"); }
    }

    private static InternalCellStartRequest OldStart(string? run = null) => StartRequest(Id, CellPool.Desktop) with { RunId = run ?? Guid.NewGuid().ToString() };

    /// <summary>
    /// The form is switched off and nobody ever made its tables: the other form's start begins. What this cell's own look finds or found has
    /// no part in that, also if it fails or hangs.
    /// </summary>
    [TestCase("absent"), TestCase("fails"), TestCase("hangs")]
    public async Task With_the_form_switched_off_and_no_tables_the_other_start_begins(string look)
    {
        await _cell.DisposeAsync();
        var tables = new MemoryBlockTables { Clock = () => _clock, State = look == "fails" ? BlockTablesState.Unclear : BlockTablesState.Absent, Found = BlockTablesState.Absent };
        if (look == "fails") tables.BeforeLook = _ => throw new IOException("MARKER");
        _cell = await CellOnAsync(tables, 0, Old());
        if (look == "hangs") tables.BeforeLook = ct => Task.Delay(Timeout.Infinite, ct);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var begun = await _cell.Bridge(b => b.StartAsync(OldStart(), default));
        begun.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("old_step");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        tables.Now.Runs.Should().BeEmpty();
    }

    /// <summary>
    /// The tables are there or were, and nobody can look into them now: a run in blocks may have this id, so the other start begins nothing
    /// and is told to come again. An id that no such run can have isn't asked about.
    /// </summary>
    [TestCase(0), TestCase(1)]
    public async Task While_nobody_can_tell_whether_an_id_is_taken_the_other_start_waits(int piece)
    {
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Old(), Blocks());
        await Good("start", Start());
        var tables = _tables;
        await _cell.DisposeAsync();
        _cell = await CellOnAsync(tables, piece, Old());
        foreach (var how in new[] { "unclear", "breaks" })
        {
            if (how == "unclear") (tables.State, tables.Found) = (BlockTablesState.Unclear, BlockTablesState.Unclear); else (tables.State, tables.BeforeRead) = (BlockTablesState.Ready, () => throw new IOException("MARKER"));
            foreach (var id in new[] { RunId, Guid.NewGuid().ToString() })
            {
                var no = await _cell.Bridge(b => b.StartAsync(OldStart(id), default));
                (no.StatusCode, no.Error).Should().Be((503, "instance_unavailable"), "an app sends that again");
            }
            (await InstancesAsync()).Should().BeEmpty();
            (await _cell.Bridge(b => b.StartAsync(OldStart($"old-{how}"), default))).Ok.Should().BeTrue();
            foreach (var i in await InstancesAsync()) await In(s => s.GetRequiredService<IWorkflowInstanceStore>().DeleteAsync(new WorkflowInstanceFilter { Id = i.Id }).AsTask());
        }
        // The next look finds them again: the taken id is taken and the free one begins.
        (tables.State, tables.Found, tables.BeforeRead) = (BlockTablesState.Unclear, BlockTablesState.Ready, null);
        var taken = await _cell.Bridge(b => b.StartAsync(OldStart(RunId), default));
        (taken.StatusCode, taken.Error).Should().Be((409, "other_way"));
        (await _cell.Bridge(b => b.StartAsync(OldStart(), default))).Ok.Should().BeTrue();
    }

    /// <summary>Not even whether there are tables can be asked: the database isn't there. With the form switched off that is answered as always then; with it, the app is told to come again.</summary>
    [TestCase(0), TestCase(1)]
    public async Task If_the_database_cannot_be_asked_at_all_the_other_start_begins_nothing(int piece)
    {
        var tables = _tables;
        await _cell.DisposeAsync();
        _cell = await CellOnAsync(tables, piece, Old());
        var asked = 0;
        tables.BeforeAsk = _ => { asked++; throw new Npgsql.NpgsqlException("MARKER", new IOException("MARKER")); };
        Task<BrainCellResult<InternalCellDirectiveResponse>> Begin() => _cell.Bridge(b => b.StartAsync(OldStart(), default));
        if (piece == 0) await FluentActions.Awaiting(() => Begin()).Should().ThrowAsync<Npgsql.NpgsqlException>();
        else (await Begin()).StatusCode.Should().Be(503);
        (await InstancesAsync()).Should().BeEmpty();
        asked.Should().Be(2, "what can pass is asked once more");
    }

    /// <summary>The first question fails for a reason that can pass, for example because a kept connection has ended. The second one says that there are no tables, and the run begins.</summary>
    [TestCase(0), TestCase(1)]
    public async Task If_only_the_first_question_fails_the_other_start_begins(int piece)
    {
        await _cell.DisposeAsync();
        var tables = new MemoryBlockTables { Clock = () => _clock, State = BlockTablesState.Absent, Found = BlockTablesState.Absent };
        _cell = await CellOnAsync(tables, piece, Old());
        var asked = 0;
        tables.BeforeAsk = _ => asked++ == 0 ? throw new Npgsql.NpgsqlException("MARKER", new IOException("MARKER")) : Task.CompletedTask;
        (await _cell.Bridge(b => b.StartAsync(OldStart(), default))).Ok.Should().BeTrue();
        (asked, (await InstancesAsync()).Count).Should().Be((2, 1));
    }

    /// <summary>Another cell has made the tables and begun a run after this one had looked.</summary>
    [TestCase(0), TestCase(1)]
    public async Task Tables_that_came_later_are_seen_by_the_other_start(int piece)
    {
        await Good("start", Start());
        var tables = _tables;
        await _cell.DisposeAsync();
        (tables.State, tables.Found) = (BlockTablesState.Absent, BlockTablesState.Absent);
        _cell = await CellOnAsync(tables, piece, Old());
        tables.Found = BlockTablesState.Ready;
        var taken = await _cell.Bridge(b => b.StartAsync(OldStart(RunId), default));
        (taken.StatusCode, taken.Error).Should().Be((409, "other_way"));
    }

    /// <summary>
    /// The form is switched off here and this cell has never seen the tables. Another one has made them and begun a run, and this one's own
    /// look hangs. That the id is taken is still known, and one that is free begins.
    /// </summary>
    [Test]
    public async Task A_cell_that_never_saw_the_tables_knows_a_taken_id_also_while_its_own_look_hangs()
    {
        await Good("start", Start());
        var tables = new MemoryBlockTables { Clock = () => _clock, State = BlockTablesState.Absent, Found = BlockTablesState.Absent, Now = _tables.Now };
        await _cell.DisposeAsync();
        _cell = await CellOnAsync(tables, 0, Old());
        (tables.Found, tables.BeforeLook) = (BlockTablesState.Ready, ct => Task.Delay(Timeout.Infinite, ct));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var taken = await _cell.Bridge(b => b.StartAsync(OldStart(RunId), default)).WaitAsync(TimeSpan.FromSeconds(20));
        (taken.StatusCode, taken.Error).Should().Be((409, "other_way"));
        (await InstancesAsync()).Should().BeEmpty();
        (await _cell.Bridge(b => b.StartAsync(OldStart(), default)).WaitAsync(TimeSpan.FromSeconds(20))).Ok.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    /// <summary>Another cell has the form switched on and has made the tables. This one looks into them and writes nothing, whatever its index says; what is withdrawn there counts for it all the same.</summary>
    [Test]
    public async Task With_the_form_switched_off_a_new_index_writes_nothing()
    {
        var tables = _tables;
        await _cell.DisposeAsync();
        _cell = await CellOnAsync(tables, 0, Old(), Blocks(), Another());
        var before = tables.Now;
        await IndexAsync([Old(), Blocks(), Another()], withdrawn: ["2.0.0"], off: ["other-flow"]);
        tables.Now.Should().BeSameAs(before);
        Store.Active!.RunnableBlocks.Should().Be(0);
        Store.UnclearBlocks.Should().BeEmpty();

        // The same index in a cell that has the form writes both.
        _cell.Services.GetRequiredService<BrainCellOptions>().BlocksPiece = 1;
        await LookAsync();
        tables.Now.Withdrawn.Should().Contain(new BlockKey(Id, "2.0.0"));
        tables.Now.Openings["other-flow"].Open.Should().BeFalse();
    }

    /// <summary>With the form switched off nobody makes the tables, and the account of a person is only called deleted after a look that has just been made.</summary>
    [Test]
    public async Task With_the_form_switched_off_an_account_is_deleted_only_after_a_new_look()
    {
        await _cell.DisposeAsync();
        var tables = new MemoryBlockTables { Clock = () => _clock, State = BlockTablesState.Absent, Found = BlockTablesState.Absent };
        _cell = await CellOnAsync(tables, 0, Old());
        Task<BrainCellResult<EraseSeatResponse>> Erase() => In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default));
        (await Erase()).Ok.Should().BeTrue();
        tables.Found = BlockTablesState.Unclear;
        var no = await Erase();
        (no.StatusCode, no.Error).Should().Be((503, BrainCellSeatEraser.NotCompleteError));
        tables.Found = BlockTablesState.Absent;
        (await Erase()).Ok.Should().BeTrue();
    }

    /// <summary>If the tables can't be made, the other form goes on as before and this one gives no clear answer. Later they may come.</summary>
    [TestCase(false), TestCase(true)]
    public async Task Without_the_tables_the_other_form_goes_on_and_this_one_says_nothing_for_sure(bool surelyAbsent)
    {
        await Good("start", Start());
        _tables.State = surelyAbsent ? BlockTablesState.Absent : BlockTablesState.Unclear;
        _tables.Found = _tables.State;
        foreach (var (what, send) in new[] { ("start", Start()), ("report", Looked()), ("where", Only()), ("end", Only()) }) await No(what, send, 503, "instance_unavailable");
        // Whether there are open runs is only sure if there can't be any.
        if (surelyAbsent) (await ListedAsync()).Should().BeEmpty(); else await No("active", List(), 503, "instance_unavailable");
        (await Good("active", new JsonObject()))["runs"]!.AsArray().Should().BeEmpty();
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true })).Should().NotContainKey("blocks_v1_workflows");
        await StoreHasAsync([Old("1.1.0"), Blocks(), Another()]);
        var old = await _cell.Bridge(b => b.StartAsync(StartRequest(Id, CellPool.Desktop), default));
        old.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("old_step");
        var erased = await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Other(seat: "nobody"), default));
        erased.Ok.Should().Be(surelyAbsent);

        _tables.Found = BlockTablesState.Ready;
        ((int)(await Good("report", Looked()))["number"]!).Should().Be(2);
    }

    // ── A cell that only has flows in blocks ────────────────────────────────

    /// <summary>All its flows are in this form. It is ready and lists them, as long as one of them can run.</summary>
    [Test]
    public async Task A_cell_with_flows_in_blocks_only_is_ready()
    {
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Blocks());
        Store.Active!.Files.Should().BeEmpty();
        Store.Unavailable.Should().BeNull();
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]!.AsArray().Should().ContainSingle();
        await Good("start", Start());

        // A next look that can't get at the tables doesn't change what the cell can run; one that finds nothing that runs does.
        (_tables.State, _tables.Found) = (BlockTablesState.Unclear, BlockTablesState.Unclear);
        await LookAsync();
        Store.Unavailable.Should().BeNull();
        _tables.Found = BlockTablesState.Ready;
        Store.Activate(Store.Active! with { Index = Store.Active!.Index with { Withdrawn = [(Id, FlowSemVer.Parse("2.0.0"))] } });
        await LookAsync();
        Store.Unavailable.Should().Be("no_valid_version");
    }

    /// <summary>Another cell has read a newer index that withdraws the only version. The older index here doesn't make it startable.</summary>
    [TestCase(true), TestCase(false)]
    public async Task A_version_that_another_cell_has_withdrawn_makes_no_cell_ready(bool inBothPlaces)
    {
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Blocks());
        var key = new BlockKey(Id, "2.0.0");
        _tables.Now = _tables.Now with { Withdrawn = [key], Marks = inBothPlaces ? _tables.Now.Marks.SetItem(key, _tables.Now.Marks[key] with { Withdrawn = true }) : _tables.Now.Marks };
        await LookAsync();
        Store.Unavailable.Should().Be("no_valid_version");
        (await SendAsync("start", Start())).Status.Should().NotBe(200);
    }

    [Test]
    public async Task A_client_that_only_knows_the_other_way_is_told_to_update()
    {
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Blocks());
        var old = await _cell.Bridge(b => b.StartAsync(StartRequest(Id, CellPool.Desktop), default));
        (old.StatusCode, old.Error).Should().Be((422, "client_update_required"));
    }

    // ── The answer as it goes out ───────────────────────────────────────────

    private delegate Task<Microsoft.AspNetCore.Http.IResult> Endpoint(Microsoft.AspNetCore.Http.HttpContext http, IBrainCellBridgeService bridge, BrainCellOptions options, CancellationToken ct);
    private static readonly (Endpoint Endpoint, Func<JsonObject> Send, bool Paid)[] Endpoints =
        [(BrainCellEndpoints.StartRun, () => Start(), true), (BrainCellEndpoints.ReportRun, () => Filed(), true), (BrainCellEndpoints.WhereRun, () => Only(), false), (BrainCellEndpoints.EndRun, () => Only(), false)];

    private async Task<(int, string)> OutAsync(Endpoint endpoint, JsonObject send, bool paid, IBrainCellBridgeService? bridge = null)
    {
        send["caller"] = JsonSerializer.SerializeToNode(Me);
        if (paid) send["paid"] = true;
        if (send.ContainsKey("inputs")) send.TryAdd("may_begin", true);
        using var scope = _cell.Services.CreateScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        http.Response.Body = body;
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(send.ToJsonString());
        http.Items[BrainCellAuthFilter.TenantItem] = Me.TenantId;
        await (await endpoint(http, bridge ?? scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(), _cell.Services.GetRequiredService<BrainCellOptions>(), default)).ExecuteAsync(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>The gateway takes an empty object for "can't be read" and one with the field <c>error</c> alone for a refusal; any other body is no answer.</summary>
    [Test]
    public async Task A_refusal_has_one_field_a_damaged_run_none_and_whatever_breaks_off_is_no_damaged_run()
    {
        foreach (var (endpoint, send, paid) in Endpoints.Skip(1)) (await OutAsync(endpoint, send(), paid)).Should().Be((404, """{"error":"unknown_run"}"""));
        (await OutAsync(BrainCellEndpoints.StartRun, With(Start(), "MARKER", "MARKER"), true)).Should().Be((400, """{"error":"unknown_field"}"""));

        await AtFileIssueAsync();
        Change(RunId, r => r with { Number = 7 });
        foreach (var (endpoint, send, paid) in Endpoints.Take(3)) (await OutAsync(endpoint, send(), paid)).Should().Be((500, "{}"));

        _said.Lines.Clear();
        var broken = new Mock<IBrainCellBridgeService>(MockBehavior.Strict);
        broken.Setup(b => b.StartRunAsync(It.IsAny<BlockStartRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("MARKER"));
        broken.Setup(b => b.ReportAsync(It.IsAny<BlockReportRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("MARKER"));
        broken.Setup(b => b.WhereAsync(It.IsAny<BlockRunRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("MARKER"));
        broken.Setup(b => b.EndAsync(It.IsAny<BlockRunRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("MARKER"));
        foreach (var (endpoint, send, paid) in Endpoints) (await OutAsync(endpoint, send(), paid, broken.Object)).Should().Be((503, """{"error":"instance_unavailable"}"""));
        _said.Lines.Where(l => l.Contains("gave no answer") && l.Contains("InvalidOperationException")).Should().HaveCount(4);
        _said.Lines.Should().NotContain(l => l.Contains("MARKER"));
    }

    /// <summary>The gateway asks this before every start.</summary>
    [Test]
    public async Task To_ask_for_an_id_that_nobody_has_writes_nothing_and_leaves_it_free()
    {
        var (before, writes) = (_tables.Now, 0);
        _tables.BeforeSave = _ => { writes++; return Task.CompletedTask; };
        for (var n = 0; n < 3; n++) await No("where", Only(), 404, "unknown_run");
        (writes, (await InstancesAsync()).Count).Should().Be((0, 0));
        _tables.Now.Should().BeSameAs(before);
        await Good("start", Start());
        writes.Should().Be(1);
    }

    /// <summary>Without <c>may_begin</c> a start says where the run is, as always; if there is none it begins none, whatever else is right or wrong.</summary>
    [Test]
    public async Task A_start_that_may_not_begin_never_begins()
    {
        static JsonObject Ask(string? run = null) => With(Start(run), "may_begin", false);
        var (state, before, writes) = (_cell.Services.GetRequiredService<BrainFlowStoreState>(), _tables.Now, 0);
        _tables.BeforeSave = _ => { writes++; return Task.CompletedTask; };
        var flows = state.Active!;
        foreach (var there in new[] { flows, flows with { Blocks = [], Complete = false } })
        {
            state.Activate(there);
            foreach (var send in new Func<JsonObject>[] { () => Ask(), () => With(Ask(), "flow", "no-such-flow"), () => With(Ask(), "inputs", new JsonObject()) })
            {
                await No("start", send(), 404, "unknown_run");
                await No("start", send(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
            }
        }
        state.Activate(flows);
        (writes, ReferenceEquals(before, _tables.Now)).Should().Be((0, true));

        var began = await Good("start", Start());
        writes.Should().Be(1);
        (await Good("start", Ask())).ToJsonString().Should().Be(began.ToJsonString());
        await No("start", Ask(), 403, "ENTITLEMENT.TAMMA_AI_REQUIRED", paid: false);
        await No("start", With(Ask(), "computer", Guid.NewGuid().ToString()), 409, "other_computer");
        await No("start", With(Ask(), "flow", "other-flow"), 409, "run_id_taken");
        foreach (var paid in new[] { true, false }) await No("start", Ask(), 404, "unknown_run", Other(seat: "somebody-else"), paid);
        await Good("report", Looked());
        ((int)(await Good("start", Ask()))["number"]!).Should().Be(2);
        var kept = _tables.Now;
        Change(RunId, r => r with { Number = 7 });
        await No("start", Ask(), 500, null);
        _tables.Now = kept;
        await Good("end", Only());
        ((string)(await Good("start", Ask()))["ended"]!).Should().Be("cancelled");

        var old = StartRequest(Id, CellPool.Desktop) with { RunId = Guid.NewGuid().ToString() };
        (await _cell.Bridge(b => b.StartAsync(old, default))).Ok.Should().BeTrue();
        await No("start", Ask(old.RunId), 409, "other_way");
        (writes, _tables.Now.Runs.Count).Should().Be((3, 1));
    }

    [Test]
    public async Task Of_two_starts_at_once_the_one_that_may_begin_does_and_the_other_sees_the_run_or_none()
    {
        _tables.BeforeSave = _ => Task.Delay(5);
        for (var n = 0; n < 20; n++)
        {
            var run = Guid.NewGuid().ToString();
            var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => SendAsync("start", With(Start(run), "may_begin", (i + n) % 2 == 0)))));
            for (var i = 0; i < 6; i++)
                if ((i + n) % 2 == 0 || all[i].Status == 200) (all[i].Status, (int)all[i].Answer!["number"]!).Should().Be((200, 1));
                else (all[i].Status, all[i].Code).Should().Be((404, "unknown_run"));
            _tables.Now.Runs.Count(r => r.Id == run).Should().Be(1);
        }
    }

    /// <summary>What the gateway adds is no message of the app: without it nothing is looked at.</summary>
    [Test]
    public async Task Without_a_clear_word_whether_it_may_begin_a_start_is_not_read()
    {
        async Task<(int, string)> Out(Action<JsonObject> change)
        {
            using var scope = _cell.Services.CreateScope();
            var send = With(With(With(Start(), "caller", JsonSerializer.SerializeToNode(Me)), "paid", true), "may_begin", true);
            change(send);
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
            using var body = new MemoryStream();
            http.Response.Body = body;
            http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(send.ToJsonString());
            http.Items[BrainCellAuthFilter.TenantItem] = Me.TenantId;
            await (await BrainCellEndpoints.StartRun(http, scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(), _cell.Services.GetRequiredService<BrainCellOptions>(), default)).ExecuteAsync(http);
            return (http.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }
        var unpaid = await Out(s => s.Remove("paid"));
        unpaid.Item1.Should().Be(400);
        (await Out(s => s.Remove("may_begin"))).Should().Be(unpaid);
        foreach (var value in new[] { "null", "1", "\"true\"", "[]", "{}" }) (await Out(s => s["may_begin"] = JsonNode.Parse(value))).Should().Be(unpaid);
        _tables.Now.Runs.Should().BeEmpty();
        (await Out(_ => { })).Item1.Should().Be(200);
    }

    /// <summary>The gateway lays the answers for one number beside each other. They stay the same when newer versions come, the own one is withdrawn, and the flow is read from the tables anew.</summary>
    [Test]
    public async Task For_one_number_the_whole_answer_is_always_the_same()
    {
        foreach (var (send, number) in new[] { (("start", Start()), 0), (("report", Looked()), 1), (("report", Filed()), 2), (("report", Linked()), 3) })
        {
            await StoreHasAsync([Old(), Blocks(), Another()]);
            var first = (await Good(send.Item1, send.Item2)).ToJsonString();
            async Task Same()
            {
                (await Good(send.Item1, send.Item2)).ToJsonString().Should().Be(first);
                (await Good("where", Only())).ToJsonString().Should().Be(first);
                (await Good("start", With(Start(), "may_begin", false))).ToJsonString().Should().Be(first);
            }
            await Same();
            // Another text with the same content has never been read by this cell.
            _tables.Now = _tables.Now with { Flows = _tables.Now.Flows.ToImmutableDictionary(f => f.Key, f => f.Value + new string(' ', number + 1)) };
            await Same();
            await StoreHasAsync([Old(), Blocks(), Another(), Blocks($"2.{number + 1}.0", spec: f => f["title"] = "Newer")]);
            await Same();
        }
        await StoreHasAsync([Old(), Blocks(), Another()], withdrawn: ["2.0.0"]);
        ((string)(await Good("where", Only()))["ended"]!).Should().Be("completed");
    }

    /// <summary>A number is whole, not negative and fits in 32 bit. Another writing of nothing is none.</summary>
    [Test]
    public async Task A_number_in_another_writing_is_refused()
    {
        await AtFileIssueAsync();
        var kept = _tables.Now;
        foreach (var number in new[] { "-0.0", "-0e0", "0e-0", "1.0", "1e0", "-1", "2147483648" })
            await No("report", Report("file_issue", 2, "filed", $$"""{"filed":true,"file_tries":{{number}}}"""), 400, "invalid_state");
        foreach (var number in new[] { "-0.0", "-0e0", "0e-0", "2.0", "2147483648" }) await No("report", With(Filed(), "number", JsonNode.Parse(number)), 400, "invalid_state");
        foreach (var number in new[] { "0", "2147483647" }) await No("report", With(Filed(), "number", JsonNode.Parse(number)), 409, "not_this_step");
        _tables.Now.Should().BeSameAs(kept);
    }

    // ── Nothing is lost ─────────────────────────────────────────────────────

    /// <summary>The cell stops right before a message is written, or right after it and before anybody hears of it. The app sends it again: it counts once.</summary>
    [Test]
    public async Task Stopped_before_or_after_the_write_a_message_counts_once()
    {
        foreach (var after in new[] { false, true })
            foreach (var what in new[] { "start", "report", "last", "end", "end of a damaged run" })
            {
                var run = Guid.NewGuid().ToString();
                if (what != "start") await Good("start", Start(run));
                if (what == "last") { await Good("report", Looked(run)); await Good("report", Filed(run)); }
                if (what.EndsWith("damaged run")) Change(run, r => r with { Number = 7 });
                var (message, send) = what switch { "start" => ("start", Start(run)), "report" => ("report", Looked(run)), "last" => ("report", Linked(run)), _ => ("end", Only(run)) };
                var before = _tables.Now;
                Func<BlockChange, Task> stop = _ => throw new IOException("stopped, MARKER");
                if (after) _tables.AfterSave = stop; else _tables.BeforeSave = stop;
                await No(message, send, 503, "instance_unavailable");
                (_tables.AfterSave, _tables.BeforeSave) = (null, null);
                var there = _tables.Now;
                ReferenceEquals(there, before).Should().Be(!after);
                var first = await Good(message, send);
                if (after) _tables.Now.Should().BeSameAs(there);
                JsonNode.DeepEquals(await Good(message, send), first).Should().BeTrue();
                if (!what.EndsWith("damaged run")) _tables.Now.Notes[run].Should().Be(BlockStored.NoteOf(run, RowOf(run)));
            }
        _said.Lines.Should().NotContain(l => l.Contains("MARKER"));
    }

    [Test]
    public async Task Many_of_the_same_message_at_once_start_one_run_and_move_it_once()
    {
        foreach (var (what, send, number) in new[] { ("start", Start(), 1), ("report", Looked(), 2), ("report", Filed(), 3) })
        {
            var got = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Good(what, send)));
            got.Select(g => (int)g["number"]!).Should().AllBeEquivalentTo(number);
            _tables.Now.Runs.Should().ContainSingle();
        }
    }

    [Test]
    public async Task Of_two_different_reports_at_once_one_counts_and_the_other_is_told()
    {
        await AtFileIssueAsync();
        var got = await Task.WhenAll(SendAsync("report", Filed()), SendAsync("report", With(With(Filed(), "result", "stopped"), "state", new JsonObject())));
        got.Select(g => g.Code).Should().BeEquivalentTo(new[] { null, "already_answered" });
    }

    /// <summary>An ended run answers with its end only what was reported then, and, if it was cancelled, the number nobody had reported yet.</summary>
    [Test]
    public async Task After_the_end_another_report_for_a_number_that_was_taken_is_refused()
    {
        await AtFileIssueAsync();
        await Good("report", Filed());
        await Good("report", Linked());
        async Task Ends(JsonObject send, string how) => ((string)(await Good("report", send))["ended"]!).Should().Be(how);
        static JsonObject Stopped(JsonObject send) => With(With(send, "result", "stopped"), "state", new JsonObject());
        var kept = _tables.Now;
        foreach (var send in new[] { Looked(), Filed(), Linked() })
        {
            await Ends(send, "completed");
            await No("report", Stopped(send), 409, "already_answered");
        }
        await No("report", With(Filed(), "state", JsonNode.Parse("""{"filed":true,"file_tries":2}""")), 409, "already_answered");
        await No("report", Report("look", 3, "done", "{}"), 409, "not_this_step");
        foreach (var number in new[] { 0, 4 }) await No("report", With(Linked(), "number", number), 409, "not_this_step");
        _tables.Now.Should().BeSameAs(kept);

        var run = Guid.NewGuid().ToString();
        await AtFileIssueAsync(run);
        await Good("end", Only(run));
        kept = _tables.Now;
        await Ends(Looked(run), "cancelled");
        await No("report", Stopped(Looked(run)), 409, "already_answered");
        await Ends(Filed(run), "cancelled");
        await Ends(Stopped(Filed(run)), "cancelled");
        await No("report", Report("link", 2, "done", "{}", run), 409, "not_this_step");
        await No("report", Linked(run), 409, "not_this_step");
        _tables.Now.Should().BeSameAs(kept);
    }

    [Test]
    public async Task A_repeated_start_needs_the_same_inputs_before_and_after_the_end()
    {
        await AtFileIssueAsync();
        var kept = _tables.Now;
        async Task Look()
        {
            foreach (var mode in new JsonNode?[] { "MARKER", true, 1, null }) await No("start", With(Start(), "inputs", new JsonObject { ["mode"] = mode }), 409, "run_id_taken");
            await No("start", With(Start(), "inputs", new JsonObject()), 409, "run_id_taken");
            await No("start", With(Start(), "inputs", new JsonObject { ["mode"] = "file_and_link", ["more"] = 1 }), 409, "run_id_taken");
            await No("start", With(Start(), "flow", "other-flow"), 409, "run_id_taken");
            await Good("start", Start());
            _tables.Now.Should().BeSameAs(kept);
        }
        await Look();
        await Good("end", Only());
        kept = _tables.Now;
        await Look();
    }

    // ── How big a message may be ────────────────────────────────────────────

    /// <summary>The cell as a web server on this computer, so its own limits count too. The messages are signed.</summary>
    private async Task<(WebApplication Server, Func<string, string, Task<(int Status, JsonObject Answer)>> Post)> ServerAsync()
    {
        var options = new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "c1", Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), MaxSkewSeconds = 30 };
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(options).AddSingleton(Store).AddSingleton(TimeProvider.System).AddSingleton<BrainCellRequestVerifier>().AddScoped<BrainCellAuthFilter>()
            .AddSingleton(new Tamma.ElsaServer.WorkflowSeedReadiness()).AddSingleton(new Tamma.ElsaServer.Scheduling.RecurringTaskFailures(TimeProvider.System))
            .AddScoped(_ => _cell.Services.CreateScope().ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
        var server = builder.Build();
        server.MapBrainCellEndpoints(options);
        await server.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        return (server, async (path, json) =>
        {
            path = $"/internal/brain/v1/{path}";
            var (body, now) = (Encoding.UTF8.GetBytes(json), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var send = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
            foreach (var (name, value) in new[] { (BrainCellWire.HeaderPool, "desktop"), (BrainCellWire.HeaderCellId, "c1"), (BrainCellWire.HeaderTs, $"{now}"), (BrainCellWire.HeaderTenantId, Me.TenantId),
                (BrainCellWire.HeaderSig, BrainCellSignature.Sign(options.Key, "POST", path, (ulong)now, CellPool.Desktop, "c1", Me.TenantId, body)) }) send.Headers.Add(name, value);
            using var got = await client.SendAsync(send);
            return ((int)got.StatusCode, JsonNode.Parse(await got.Content.ReadAsStringAsync())!.AsObject());
        });
    }

    private static string FromTheGateway(JsonObject send, params string[] added)
    {
        var message = send.DeepClone().AsObject();
        message["caller"] = JsonSerializer.SerializeToNode(Me);
        foreach (var name in added) message[name] = true;
        return message.ToJsonString();
    }

    internal static BrainFlowFile Written(string json, string id = Id, string version = "2.0.0") => Blocks(version, id: id, spec: f =>
    {
        f.Clear();
        foreach (var (name, value) in JsonNode.Parse(json)!.AsObject()) f[name] = value?.DeepClone();
    });

    /// <summary>There is no limit on the number of fields and inputs. A version that is stored runs on, also if it would be too big to be published now.</summary>
    [TestCase(257, 257)]
    [TestCase(3500, 3500)]
    public async Task A_flow_with_very_many_fields_runs_to_its_end(int fields, int inputs)
    {
        var file = Written(BlockSends.Wide(fields, inputs));
        Encoding.UTF8.GetByteCount(file.BlocksJson!).Should().BeLessThan(BlockJson.MostBytes);
        BrainFlowValidator.CheckBlocks(file.BlocksJson!, TimeSpan.FromSeconds(60)).Should().BeEmpty();
        await _cell.DisposeAsync();
        _cell = await CellAsync(1, Old(), file);
        var (server, post) = await ServerAsync();
        await using var _ = server;

        var start = FromTheGateway(With(Start(), "inputs", BlockSends.WideInputs(inputs)), "paid", "may_begin");
        var report = FromTheGateway(With(Looked(), "state", BlockSends.WideState(fields)), "paid");
        Validated(file).Should().HaveCount(fields > 1000 ? 3 : 0, "of a new version the start, the report and the answer would be too big");
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]!.AsArray().Should().ContainSingle(f => (bool)f!["available"]!);
        async Task<JsonObject> Said(string path, string send) { var (status, answer) = await post(path, send); status.Should().Be(200, answer.ToJsonString()); return answer; }

        for (var n = 0; n < 2; n++) ((int)(await Said("runs/start", start))["number"]!).Should().Be(1);
        for (var n = 0; n < 2; n++)
        {
            var second = await Said("runs/report", report);
            ((int)second["number"]!, (string)second["block"]!, second["state"]!.AsObject().Count).Should().Be((2, "file_issue", fields + 3));
            if (fields > 0) ((int)second["state"]![BlockSends.Long("f", 7)]!).Should().Be(7);
        }
        (await Said("runs/start", start))["state"]!.AsObject().Count.Should().Be(fields + 3);
        ((string)(await Said("runs/report", FromTheGateway(Filed(), "paid")))["block"]!).Should().Be("link");
        ((string)(await Said("runs/report", FromTheGateway(Linked(), "paid")))["ended"]!).Should().Be("completed");
        (await Said("runs/where", FromTheGateway(Only())))["state"]!.AsObject().Count.Should().Be(fields + 3);
    }

    /// <summary>An app may send the gateway 262,144 bytes. What the gateway adds to a start or a report comes on top of that.</summary>
    [Test]
    public async Task A_start_and_a_report_may_have_what_the_gateway_adds_on_top_and_every_other_message_is_as_before()
    {
        var (server, post) = await ServerAsync();
        await using var _ = server;
        foreach (var (path, most) in new[] { ("runs/start", 263_168), ("runs/report", 263_168), ("runs/where", 262_144), ("runs/end", 262_144), ("workflows/start", 262_144), ("workflows/active", 262_144) })
        {
            (await post(path, "{}".PadRight(most))).Status.Should().Be(400, path);
            (await post(path, "{}".PadRight(most + 1))).Status.Should().Be(413, path);
        }
    }

    /// <summary>The biggest message an app may send, with the most the gateway adds, gets the answer of the table and not that it is too big.</summary>
    [TestCase("start", "inputs", "unknown_field")]
    [TestCase("report", "state", "unknown_field")]
    public async Task The_biggest_message_of_an_app_reaches_the_table_with_what_the_gateway_adds(string kind, string values, string code)
    {
        await StoreHasAsync([Old(), Blocks(), Another()]);
        var (server, post) = await ServerAsync();
        await using var _ = server;
        (await post("runs/start", LongestAdded(Start()))).Status.Should().Be(200);

        var send = kind == "start" ? With(Start(), "run_id", Guid.NewGuid().ToString()) : Looked();
        for (var n = 0; n < 20_000; n++) send[values]![$"n{n}"] = 0;
        send[values]!["n".PadRight(262_144 - Bytes(send) - 5, 'x')] = 0;
        Bytes(send).Should().Be(262_144);
        var message = LongestAdded(send);
        Encoding.UTF8.GetByteCount(message).Should().BeInRange(262_145, 263_168);
        var (status, answer) = await post($"runs/{kind}", message);
        (status, (string?)answer["error"]).Should().Be((400, code));
    }

    /// <summary>The message with all the gateway can add: an id of the person has at most 128 characters, each of one byte.</summary>
    private static string LongestAdded(JsonObject send)
    {
        var message = send.DeepClone().AsObject();
        message["caller"] = JsonSerializer.SerializeToNode(new InternalCaller { TenantId = Me.TenantId, SeatId = new string('s', 128), SeatTier = Me.SeatTier, Pool = CellPool.Desktop });
        message["paid"] = true;
        message["may_begin"] = true;
        return message.ToJsonString();
    }

    private const string LongVersion = "999999999.999999999.999999999";

    /// <summary>Names that take exactly so many bytes in an object, each with a value of so many bytes and the comma before it.</summary>
    private static List<string> Names(string kind, int bytes, int value)
    {
        var (names, one) = (new List<string>(), 64 + 4 + value);
        void Add(int size) => names.Add($"{kind}{names.Count}_".PadRight(size - 4 - value, 'x'));
        for (; bytes > 120; bytes -= one) Add(one);
        Add(bytes / 2);
        Add(bytes - bytes / 2);
        return names;
    }

    private static int Bytes(JsonNode json) => Encoding.UTF8.GetByteCount(json.ToJsonString());

    /// <summary>The sample, so big that its start and its first report have exactly so many bytes when every value is the longest.</summary>
    private static (BrainFlowFile File, JsonObject Start, JsonObject Report) AsBigAs(int start, int report)
    {
        JsonObject Begin() => With(Start(), "inputs", new JsonObject { ["mode"] = "file_and_link" });
        JsonObject First() => With(With(Report("look", int.MaxValue, "ready", """{"tracker":"not_known"}"""), "version", LongVersion), "computer", Computer);
        var (inputs, fields) = (Names("i", start - Bytes(Begin()), 5), Names("f", report - Bytes(First()), 1));
        var (begin, first) = (Begin(), First());
        foreach (var name in inputs) begin["inputs"]![name] = false;
        foreach (var name in fields) first["state"]![name] = 9;
        (Bytes(begin), Bytes(first)).Should().Be((start, report));
        return (Blocks(LongVersion, spec: f =>
        {
            var reads = f["stages"]![2]!["inside"]!["stages"]![0]!["reads_state"]!.AsArray();
            foreach (var name in inputs) f["inputs"]![name] = new JsonObject { ["type"] = "bool", ["used_by"] = new JsonArray("link"), ["why"] = "x" };
            foreach (var name in fields)
            {
                f["stages"]![0]!["state"]![name] = new JsonObject { ["type"] = "number", ["min"] = 0, ["max"] = 9, ["default"] = 0, ["used_by"] = new JsonArray("link"), ["why"] = "x" };
                foreach (var (_, way) in f["stages"]![0]!["inside"]!["stages"]![0]!["routes"]!.AsObject()) way!["set"]![name] = 1;
            }
            foreach (var name in inputs.Concat(fields)) reads.Add(name);
        }), begin, With(first, "number", 1));
    }

    /// <summary>At the limit a flow is published and runs to its end; with one byte more it isn't published.</summary>
    [Test]
    public async Task The_biggest_start_and_the_biggest_report_go_through_and_one_byte_more_is_refused_when_it_is_published()
    {
        const int most = 32_768;
        Validated(AsBigAs(most + 1, most).File).Select(p => p.Detail).Should().Equal("the biggest start of the flow sample-flow has 32769 bytes, and at most 32768 are allowed");
        Validated(AsBigAs(most, most + 1).File).Select(p => p.Detail).Should().Equal("the biggest report of the flow sample-flow, block look, has 32769 bytes, and at most 32768 are allowed");
        var (file, start, report) = AsBigAs(most, most);
        Validated(file).Should().BeEmpty();

        await StoreHasAsync([Old(), file, Another()]);
        var (server, post) = await ServerAsync();
        await using var _ = server;
        (await post("runs/start", FromTheGateway(start, "paid", "may_begin"))).Status.Should().Be(200);
        var (status, second) = await post("runs/report", FromTheGateway(report, "paid"));
        (status, (string)second["block"]!).Should().Be((200, "file_issue"));
        ((string)(await post("runs/report", FromTheGateway(With(Filed(), "version", LongVersion), "paid"))).Answer["ended"]!).Should().Be("completed");
    }

    /// <summary>The gateway's ids have at most 128 characters, each of one byte.</summary>
    [Test]
    public void What_the_gateway_adds_has_less_than_1024_bytes()
    {
        var id = new string('x', 128);
        foreach (var tier in Enum.GetValues<SeatTier>())
            Bytes(new JsonObject { ["caller"] = JsonSerializer.SerializeToNode(new InternalCaller { TenantId = id, SeatId = id, SeatTier = tier, Pool = CellPool.Desktop }), ["paid"] = false, ["may_begin"] = false }).Should().BeLessThan(1_024);
    }

    /// <summary>What the cell really sends has exactly the size that was worked out: only the number of the block is shorter here.</summary>
    [Test]
    public async Task The_biggest_answer_goes_through_and_one_byte_more_is_refused_when_it_is_published()
    {
        const int most = 786_432;
        BrainFlowFile Of(int more) => Blocks(LongVersion, spec: f => f["stages"]![0]!["inside"]!["stages"]![0]!["brief"] = new string('x', more));
        await StoreHasAsync([Old(), Of(1), Another()]);
        var shorter = $"{int.MaxValue}".Length - 1;
        var fill = 1 + most - shorter - Bytes(await Good("start", Start(Guid.NewGuid().ToString())));

        Validated(Of(fill + 1)).Select(p => p.Detail).Should().Equal("the biggest answer of the flow sample-flow with the block look has 786433 bytes, and at most 786432 are allowed");
        Validated(Of(fill)).Should().BeEmpty();
        _tables.Now = new BlockContents();
        await StoreHasAsync([Old(), Of(fill), Another()]);
        var (server, post) = await ServerAsync();
        await using var _ = server;
        for (var n = 0; n < 2; n++) Bytes((await post("runs/start", FromTheGateway(Start(), "paid", "may_begin"))).Answer).Should().Be(most - shorter);
        foreach (var send in new[] { Looked(), Filed(), Linked() }) (await post("runs/report", FromTheGateway(With(send, "version", LongVersion), "paid"))).Status.Should().Be(200);
        ((string)(await post("runs/where", FromTheGateway(Only()))).Answer["ended"]!).Should().Be("completed");
    }

    /// <summary>A flow for a later piece can't be published yet, but its sizes are told already. A file the form refuses only hears that.</summary>
    [Test]
    public void A_flow_of_a_later_piece_is_measured_too_and_a_wrong_one_is_not()
    {
        static void Big(JsonObject f) => f["stages"]![0]!["inside"]!["stages"]![0]!["brief"] = new string('x', 800_000);
        Validated(Blocks(flow: "sample-flow-of-piece-2.json", spec: Big)).Should().Contain(p => p.Rule == BrainFlowValidator.LaterBlocks).And.Contain(p => p.Detail.Contains("the biggest answer of the flow"));
        foreach (var wrong in new Action<JsonObject>[] { f => f["not_known"] = 1, f => f["stages"]![0]!["state"]!["tracker"]!.AsObject().Remove("values") })
        {
            var file = Blocks(spec: f => { Big(f); wrong(f); });
            BlockFlow.Read(file.BlocksJson!).Should().NotBeNull("it can be read, so its sizes could be looked at");
            Validated(file).Should().NotBeEmpty().And.NotContain(p => p.Detail.Contains("biggest"));
        }
    }

    /// <summary>40 ways inside one another are allowed. They go through the file, the tables and the answer.</summary>
    [Test]
    public async Task The_deepest_flow_there_may_be_is_handed_out_whole()
    {
        var file = Blocks("2.1.0", spec: f =>
        {
            var routes = f["stages"]![2]!["inside"]!["stages"]![0]!["routes"]!;
            JsonNode way = new JsonObject { ["end"] = "done", ["because"] = "it_is_the_same" };
            for (var n = 0; n < 40; n++) way = new JsonObject { ["if"] = new JsonObject { ["field"] = "tracker", ["is"] = "there" }, ["then"] = way, ["else"] = new JsonObject { ["goto"] = "write_it" } };
            routes["same"] = way;
        });
        BrainFlowValidator.CheckBlocks(file.BlocksJson!, TimeSpan.FromSeconds(60)).Should().NotContain(p => p.Code == "bad_way" || p.Code == "no flow file");
        await StoreHasAsync([Old(), file, Another()]);
        var (server, post) = await ServerAsync();
        await using var _ = server;
        (await post("runs/start", FromTheGateway(Start(), "paid", "may_begin"))).Status.Should().Be(200);
        (await post("runs/report", FromTheGateway(With(Looked(), "version", "2.1.0"), "paid"))).Status.Should().Be(200);
        var (status, answer) = await post("runs/report", FromTheGateway(With(Filed(), "version", "2.1.0"), "paid"));
        status.Should().Be(200);
        answer["definition"]!["inside"]!["stages"]![0]!["routes"]!["same"]!.ToJsonString().Split("\"then\"").Should().HaveCount(41);
    }

    /// <summary>The size is that of the file, whatever stands in it.</summary>
    [Test]
    public void A_big_flow_file_is_not_bigger_because_of_what_is_written_in_it()
    {
        static IEnumerable<string> Codes(string text, int times)
            => BrainFlowValidator.CheckBlocks(Blocks(spec: f => f["about"] = string.Concat(Enumerable.Repeat(text, times))).BlocksJson!, TimeSpan.FromSeconds(60)).Select(p => p.Code);
        Codes("\U0001F600", 480_000).Should().BeEmpty();
        Codes("\U0001F600", 500_001).Should().Equal("no flow file");
        // A backslash and the letters after it are what they look like: fourteen bytes in the file.
        Codes(@"\ud83d\ude00", 140_000).Should().BeEmpty();
        Codes(@"\ud83d\ude00", 150_000).Should().Equal("no flow file");
    }

    // ── A block that can only stop ──────────────────────────────────────────

    private static JsonObject OnlyStops() => JsonNode.Parse("""
        {"stage_id":"only","options":["stopped"],"routes":{"stopped":{"end":"stopped"}},"state":{},
         "inside":{"stages":[{"stage_id":"see","kind":"look","options":["read"],"routes":{"read":{"end":"stopped","because":"nothing_to_do"}}}]}}
        """)!.AsObject();

    /// <summary>
    /// Its one report ends the run where it is. As the first of several blocks it is refused today when it is published, because nothing after it is
    /// ever reached; a run on such a version is judged the same.
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task A_block_that_can_only_stop_ends_the_run_where_it_is(bool first, bool byItsPerson)
    {
        var file = Blocks("2.1.0", spec: f =>
        {
            if (first) f["stages"]!.AsArray().Insert(0, OnlyStops());
            else
            {
                f["stages"]!.AsArray().Add(OnlyStops());
                f["stages"]![1]!["routes"]!["filed"]!["else"]!["else"] = new JsonObject { ["goto"] = "only" };
            }
        });
        BrainFlowValidator.CheckBlocks(file.BlocksJson!, TimeSpan.FromSeconds(60)).Select(p => p.Code).Distinct().Should().Equal(first ? ["never_reached"] : []);
        await StoreHasAsync([Old(), file, Another()]);
        var number = first ? 1 : 3;
        JsonObject Of(JsonObject send) => With(send, "version", "2.1.0");
        await Good("start", Start());
        if (!first)
        {
            await Good("report", Of(Report("look", 1, "ready", """{"tracker":"none"}""")));
            await No("report", Of(Report("file_issue", 2, "stopped", """{"filed":true,"file_tries":1}""")), 400, "unknown_field");
            await No("report", Of(Report("file_issue", 2, "cancelled", "{}")), 400, "invalid_result");
            await Good("report", Of(Filed()));
        }
        var before = await Good("where", Only());
        ((string)before["block"]!, (int)before["number"]!, before["ends_as_done"]!.AsArray().Count).Should().Be(("only", number, 0));

        var kept = _tables.Now;
        foreach (var values in new[] { """{"filed":true}""", """{"tracker":"there"}""", """{"more":1}""" }) await No("report", Of(Report("only", number, "stopped", values)), 400, "unknown_field");
        foreach (var result in new[] { "cancelled", "completed", "done", "" }) await No("report", Of(Report("only", number, result, "{}")), 400, "invalid_result");
        _tables.Now.Should().BeSameAs(kept);

        var end = byItsPerson ? "cancelled" : "stopped";
        if (byItsPerson) (await Good("end", Only())).ToJsonString().Should().Be($$"""{"run_id":"{{RunId}}","ended":"cancelled"}""");
        for (var n = 0; n < 2; n++)
            foreach (var after in new[] { await Good("report", Of(Report("only", number, "stopped", "{}"))), await Good("where", Only()) })
            {
                ((string)after["ended"]!, (int)after["number"]!, after.ContainsKey("block")).Should().Be((end, number, false));
                JsonNode.DeepEquals(after["state"], before["state"]).Should().BeTrue();
            }
        // Once its person has ended the run, nobody looks at what a report says.
        if (byItsPerson) ((string)(await Good("report", Of(Report("only", number, "cancelled", "{}"))))["ended"]!).Should().Be("cancelled");
        else await No("report", Of(Report("only", number, "cancelled", "{}")), 409, "already_answered");
        RowOf().Ended.Should().Be(end);
        (await ListedAsync()).Should().BeEmpty();
    }

    [Test]
    public void No_flow_has_the_servers_own_word_as_a_result()
        => BrainFlowValidator.CheckBlocks(Blocks(spec: f => { f["stages"]![2]!["options"]!.AsArray().Add("cancelled"); f["stages"]![2]!["routes"]!["cancelled"] = new JsonObject { ["end"] = "completed" }; }).BlocksJson!, TimeSpan.FromSeconds(60))
            .Should().Contain(p => p.Code == "bad_name");

    // ── "There is none" ─────────────────────────────────────────────────────

    /// <summary>With this word the app begins the other way. So nobody hears it of an id that has a run, whatever became of the flow.</summary>
    [Test]
    public async Task Of_an_id_that_has_a_run_nobody_hears_that_there_is_no_such_flow()
    {
        var runs = new List<(string Id, string What)>();
        async Task<string> New(string what) { var id = Guid.NewGuid().ToString(); runs.Add((id, what)); await AtFileIssueAsync(id); return id; }
        await New("open");
        await Good("end", Only(await New("cancelled")));
        var done = await New("completed");
        await Good("report", Filed(done));
        await Good("report", Linked(done));
        var damaged = await New("damaged");
        var apart = await New("damaged and ended");
        foreach (var id in new[] { damaged, apart }) Change(id, r => r with { Number = 7 });
        await Good("end", Only(apart));
        var lost = await New("without a record");
        _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.RemoveAll(r => r.Id == lost) };

        var options = _cell.Services.GetRequiredService<BrainCellOptions>();
        BrainFlowFile[] all = [Old(), Blocks(), Another()];
        var stores = new (string Name, Func<Task> Is)[]
        {
            ("as before", () => IndexAsync(all)), ("switched off", () => IndexAsync(all, off: [Id])), ("withdrawn", () => IndexAsync(all, withdrawn: ["2.0.0"])), ("no such flow", () => IndexAsync([Old(), Another()])),
            ("not all of it read", async () => { await IndexAsync([Old(), Another()]); Store.Activate(Store.Active! with { Complete = false }); }),
        };
        foreach (var piece in new[] { 1, 0 })
            foreach (var (name, @is) in stores)
            {
                options.BlocksPiece = piece;
                await @is();
                foreach (var (id, what) in runs)
                    foreach (var (caller, may) in new[] { (Me, true), (Me, false), (Other(seat: "somebody-else"), true) })
                    {
                        var got = await SendAsync("start", With(Start(id), "may_begin", may), caller);
                        var wanted = caller != Me ? (404, "unknown_run") : what.StartsWith("damaged") || what.StartsWith("without") ? (500, null) : piece == 0 && what == "open" ? (409, "not_built_yet") : (200, (string?)null);
                        (got.Status, got.Code).Should().Be(wanted, $"{what}, piece {piece}, {name}");
                    }
            }
    }

    /// <summary>A start is about to be written when the flow is switched off. The same start again waits for it, and "there is none" means that surely none began.</summary>
    [Test]
    public async Task While_a_start_is_under_way_nobody_hears_that_there_is_no_such_flow()
    {
        foreach (var piece in new[] { 1, 0 })
        {
            var options = _cell.Services.GetRequiredService<BrainCellOptions>();
            options.BlocksPiece = 1;
            await StoreHasAsync([Old(), Blocks(), Another()]);
            var (run, waits, go) = (Guid.NewGuid().ToString(), new TaskCompletionSource(), new TaskCompletionSource());
            _tables.BeforeSave = async c => { if (c.Saved is not null) { waits.TrySetResult(); await go.Task; } };
            var first = Task.Run(() => SendAsync("start", Start(run)));
            await waits.Task;
            await IndexAsync([Old(), Blocks(), Another()], off: [Id]);
            options.BlocksPiece = piece;
            var again = Task.Run(() => SendAsync("start", Start(run)));
            await Task.WhenAny(again, Task.Delay(300));
            again.IsCompleted.Should().BeFalse("nobody knows yet whether the first one begins");
            go.SetResult();
            var (a, b) = (await first, await again);
            _tables.BeforeSave = null;
            var there = _tables.Now.Runs.Any(r => r.Id == run);
            a.Code.Should().NotBe("no_block_version", "it doesn't know what the newer index said");
            (b.Code == "no_block_version").Should().Be(!there);
        }
    }

    /// <summary>Neither the clean-up of old runs nor the look for parked ones ever touches these, however long nothing happened.</summary>
    [TestCase(60, false), TestCase(60, true), TestCase(400, false), TestCase(400, true)]
    public async Task Time_never_removes_a_run_whether_it_is_open_or_ended(int days, bool ended)
    {
        await AtFileIssueAsync();
        if (ended) await Good("end", Only());
        var kept = _tables.Now;
        Time.Later = TimeSpan.FromDays(days);
        var scopes = _cell.Services.GetRequiredService<IServiceScopeFactory>();
        var options = _cell.Services.GetRequiredService<BrainCellOptions>();
        using var metrics = new DesktopCellRetentionMetrics();
        (await new BrainCellParkedRunService(scopes, options, Time, NullLogger<BrainCellParkedRunService>.Instance).SweepOnceAsync(default)).Should().Be(0);
        (await new DesktopCellRetentionService(scopes, options, Time, metrics, NullLogger<DesktopCellRetentionService>.Instance).SweepOnceAsync(default)).Should().Be(0);
        await CheckAsync();
        _tables.Now.Should().BeSameAs(kept);
        (await _tables.CountOpenAsync(default)).Should().Be(ended ? 0 : 1);
        if (ended) ((string)(await Good("where", Only()))["ended"]!).Should().Be("cancelled");
        else ((string)(await Good("report", Filed()))["block"]!).Should().Be("link");
    }

    // ── Who counts the open runs ────────────────────────────────────────────

    /// <summary>A move or a deployment looks here. A number is only given if it is sure.</summary>
    [Test]
    public async Task The_health_answer_counts_the_open_runs_and_names_the_flows_nobody_can_start()
    {
        async Task<string> Health() => JsonSerializer.Serialize(await Tamma.ElsaServer.Endpoints.BrainCellEndpoints.BlocksIn(_cell.Services.GetRequiredService<BrainCellOptions>(), Store, _tables, new(), default));
        (await Health()).Should().Be("""{"piece":1,"tables":"ready","open_runs":0,"unclear_flows":[]}""");
        var (second, third) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await AtFileIssueAsync();
        await Good("start", Start(second));
        await Good("start", Start(third), Other(seat: "somebody-else"));
        await Good("end", Only(second));
        (await Health()).Should().Contain("\"open_runs\":2");
        // A damaged one counts until its person ends it, and then no more.
        Change(RunId, r => r with { Number = 9 });
        _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.RemoveAll(r => r.Id == third), Marks = _tables.Now.Marks.Remove(new(Id, "2.0.0")) };
        await CheckAsync();
        (await Health()).Should().Be("""{"piece":1,"tables":"ready","open_runs":2,"unclear_flows":["sample-flow@2.0.0"]}""");
        await Good("end", Only());
        (await Health()).Should().Contain("\"open_runs\":1");
        foreach (var state in new[] { BlockTablesState.Unclear, BlockTablesState.Absent })
        {
            _tables.State = state;
            (await Health()).Should().Contain(state == BlockTablesState.Absent ? """
                "tables":"absent","may_make_tables":true,"open_runs":0
                """.Trim() : """
                "tables":"unclear","may_make_tables":null,"open_runs":null
                """.Trim());
        }
    }

    private static IEnumerable<TestCaseData> EndedAndDamaged()
    {
        static TestCaseData Of(string name, bool completed, Func<BlockContents, BlockContents> change) => new TestCaseData(completed, change).SetName("It has an end and " + name);
        static BlockContents Row(BlockContents c, Func<BlockRunRow, BlockRunRow> change) => c with { Runs = c.Runs.Select(r => (r.Id, change(r.Run))).ToImmutableList() };
        static BlockContents Noted(BlockContents c) => c with { Notes = c.Runs.ToImmutableDictionary(r => r.Id, r => BlockStored.NoteOf(r.Id, r.Run)!) };
        foreach (var completed in new[] { true, false })
        {
            var how = completed ? "was completed, " : "was cancelled, ";
            yield return Of(how + "its record says something else than its note", completed, c => Row(c, r => r with { Number = 7 }));
            yield return Of(how + "its note is another one's", completed, c => c with { Notes = c.Notes.SetItem(RunId, c.Notes[RunId] with { Hash = new string('0', 64) }) });
        }
        yield return Of("its reports lead to another end", true, c => Noted(Row(c, r => r with { Ended = "stopped" })));
        yield return Of("its reports lead to no end", true, c => Noted(Row(c, r => r with { Taken = "[]" })));
        yield return Of("its definition is lost", true, c => c with { Flows = c.Flows.Clear() });
    }

    /// <summary>What the person still sees in the list is never "no open run" for whoever moves or stops the cell.</summary>
    [TestCaseSource(nameof(EndedAndDamaged))]
    public async Task A_damaged_run_that_has_an_end_counts_as_long_as_the_list_has_it(bool completed, object change)
    {
        async Task<long?> Health() => (long?)(await BrainCellEndpoints.BlocksIn(_cell.Services.GetRequiredService<BrainCellOptions>(), Store, _tables, new(), default))!["open_runs"];
        async Task<string> Check()
        {
            var said = new StringWriter { NewLine = "\n" };
            await BlockRepair.RunAsync(["check"], _tables, said, default);
            return said.ToString();
        }
        await AtFileIssueAsync();
        if (completed) { await Good("report", Filed()); await Good("report", Linked()); }
        else await Good("end", Only());
        (await Health()).Should().Be(0);
        (await ListedAsync()).Should().BeEmpty();
        (await Check()).Should().Contain("open runs: 0");

        var whole = _tables.Now;
        _tables.Now = ((Func<BlockContents, BlockContents>)change)(whole);
        _tables.Now.Runs.Single().Run.Ended.Should().NotBeNull();
        (await ListedAsync()).Should().Equal(RunId);
        (await Check()).Should().Contain($"run {RunId}").And.Contain("open runs: 1");
        (await Health()).Should().Be(1);

        // Its person ends it, or it is put right: then nobody counts it any more.
        var damaged = _tables.Now;
        await Good("end", Only());
        (await ListedAsync()).Should().BeEmpty();
        (await Health()).Should().Be(0);
        _tables.Now = damaged;
        (await Health()).Should().Be(1);
        _tables.Now = whole;
        (await Health()).Should().Be(0);
    }

    // ── Deleting an account ─────────────────────────────────────────────────

    [Test]
    public async Task Deleting_the_account_removes_open_and_ended_runs_of_that_person_only()
    {
        await AtFileIssueAsync();
        var (second, damaged, others) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await Good("start", Start(second));
        await Good("end", Only(second));
        await Good("start", Start(damaged));
        Change(damaged, r => r with { Number = 9 });
        await Good("end", Only(damaged));
        await Good("start", Start(others), Other(seat: "somebody-else"));
        var flows = _tables.Now.Flows;
        var erased = await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default));
        (erased.Ok, erased.Value?.Deleted).Should().Be((true, 3));
        (_tables.Now.Runs.Select(r => r.Id).Single(), _tables.Now.Notes.Keys.Single(), _tables.Now.Ends.Count, ReferenceEquals(_tables.Now.Flows, flows)).Should().Be((others, others, 0, true));
        JsonSerializer.Serialize(new { _tables.Now.Runs, _tables.Now.Notes }).Should().NotContain(Me.SeatId);
        await No("where", Only(), 404, "unknown_run");
        (await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default))).Value!.Deleted.Should().Be(0, "it can be asked again");
    }

    /// <summary>The start was signed in before the account was deleted and comes after it, for an hour at most. It is told to come again, and nothing of the person is there.</summary>
    [TestCase(true), TestCase(false)]
    public async Task A_start_that_comes_after_the_account_was_deleted_begins_nothing(bool hadRuns)
    {
        if (hadRuns) await AtFileIssueAsync();
        (await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default))).Ok.Should().BeTrue();
        await Waits();
        _clock += TimeSpan.FromMinutes(59);
        await Waits();
        (_tables.Now.Runs.Count, _tables.Now.Notes.Count, _tables.Now.Ends.Count).Should().Be((0, 0, 0));
        await Good("start", Start(), Other(seat: "somebody-else"));
        _clock += TimeSpan.FromMinutes(2);
        await Begins();
    }

    /// <summary>The same when the deletion comes between the start's look and its write.</summary>
    [Test]
    public async Task A_start_that_is_overtaken_by_the_deletion_of_its_account_begins_nothing()
    {
        var once = 0;
        _tables.BeforeSave = async change =>
        {
            if (change.Saved is null || Interlocked.Exchange(ref once, 1) == 1) return;
            (await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default))).Ok.Should().BeTrue();
        };
        await Waits();
        once.Should().Be(1);
        (_tables.Now.Runs.Count, _tables.Now.Notes.Count).Should().Be((0, 0));
    }

    private static IEnumerable<TestCaseData> HalfRuns()
    {
        static TestCaseData Of(string name, bool goes, Func<BlockContents, BlockContents> change) => new TestCaseData(goes, change).SetName("Deleting the account, a run " + name);
        static BlockContents Row(BlockContents c, Func<BlockRunRow, BlockRunRow> change) => c with { Runs = c.Runs.Select(r => r.Id == RunId ? (r.Id, change(r.Run)) : r).ToImmutableList() };
        static BlockContents With(BlockContents c, params BlockEndRow[] ends) => c with { Ends = [.. ends] };
        var (me, other) = (ElsaBrainCellBridgeService.PersonOf(Me), ElsaBrainCellBridgeService.PersonOf(Other(seat: "somebody-else")));
        yield return Of("without its note", true, c => c with { Notes = c.Notes.Remove(RunId) });
        yield return Of("without its record", true, c => c with { Runs = c.Runs.RemoveAll(r => r.Id == RunId) });
        yield return Of("whose record is damaged", true, c => Row(c, r => r with { Taken = "[" }));
        yield return Of("that was ended while it was damaged", true, c => With(Row(c, r => r with { Number = 7 }), BlockStored.EndOf(RunId, me)));
        yield return Of("of which only the end is left", true, c => With(c with { Notes = c.Notes.Remove(RunId), Runs = c.Runs.RemoveAll(r => r.Id == RunId) }, BlockStored.EndOf(RunId, me)));
        yield return Of("whose record names somebody else", false, c => Row(c, r => r with { Person = other }));
        yield return Of("whose note names somebody else", false, c => c with { Notes = c.Notes.SetItem(RunId, c.Notes[RunId] with { Person = other }) });
        yield return Of("with an end of somebody else", false, c => With(c, BlockStored.EndOf(RunId, other)));
        yield return Of("of which only an end is left that names nobody", false, c => With(c with { Notes = c.Notes.Remove(RunId), Runs = c.Runs.RemoveAll(r => r.Id == RunId) }, BlockStored.EndOf(RunId, me) with { Person = other }));
    }

    /// <summary>The account goes by the same evidence as every message: what is surely the person's is deleted, and what can't be told apart stays, is named in the log and is never called complete.</summary>
    [TestCaseSource(nameof(HalfRuns))]
    public async Task Deleting_the_account_finds_a_run_that_is_half_damaged(bool goes, object change)
    {
        var (whole, of) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await AtFileIssueAsync();
        await Good("start", Start(whole));
        await Good("start", Start(of), Other(seat: "a-third"));
        _tables.Now = ((Func<BlockContents, BlockContents>)change)(_tables.Now);
        _said.Lines.Clear();
        var erased = await In(s => s.GetRequiredService<BrainCellSeatEraser>().EraseAsync(Me, default));
        (erased.StatusCode, erased.Error).Should().Be(goes ? (200, null) : (503, BrainCellSeatEraser.NotCompleteError));
        var now = _tables.Now;
        now.Runs.Select(r => r.Id).Concat(now.Notes.Keys).Concat(now.Ends.Select(e => e.Key)).Distinct().Should().BeEquivalentTo(goes ? new[] { of } : new[] { of, RunId });
        if (!goes) _said.Lines.Should().Contain(l => l.Contains(RunId) && l.Contains("nobody can tell whose it is"));
    }

    // ── What a file has to be ───────────────────────────────────────────────

    private static IEnumerable<TestCaseData> WrongFiles()
    {
        static TestCaseData Of(string name, string problem, Action<JsonObject> change) => new TestCaseData(problem, change).SetName("Refused " + name);
        static JsonObject Props(JsonObject j) => j["customProperties"]!.AsObject();
        yield return Of("the flow with an activity", "it has no activity", j => j["root"]!["activities"] = new JsonArray(new JsonObject { ["id"] = "End", ["type"] = "Elsa.Finish", ["version"] = 1 }));
        yield return Of("for the other pool", "desktop pool only", j => Props(j)[BrainFlowKeys.Pools] = new JsonArray("desktop", "saas"));
        yield return Of("with another id", "another id", j => Props(j)[BrainFlowKeys.Blocks]!["workflow_id"] = "other-flow");
        yield return Of("a flow the form refuses", "state_missing", j => Props(j)[BrainFlowKeys.Blocks]!["stages"]![0]!.AsObject().Remove("state"));
        yield return Of("with a field of the other form", "of the other form", j => Props(j)["tamma:subflow"] = JsonNode.Parse(SampleSubFlows.NoInputs));
    }

    internal static IReadOnlyList<BrainFlowProblem> Validated(BrainFlowFile file)
    {
        using var scope = BrainFlowLoader.PrivateServices().CreateScope();
        return BrainFlowValidator.Validate(file, scope.ServiceProvider);
    }

    [TestCaseSource(nameof(WrongFiles))]
    public void A_wrong_file_is_refused(string problem, Action<JsonObject> change)
        => Validated(Blocks(change: change)).Should().Contain(p => p.Rule == BrainFlowValidator.InvalidBlocks && p.Detail.Contains(problem));

    private static IEnumerable<TestCaseData> Titles()
    {
        static string Times(string text, int n) => string.Concat(Enumerable.Repeat(text, n));
        static TestCaseData Of(string name, string? title, string? rule) => new TestCaseData(title, rule).SetName($"A title: {name}");
        const string tooLong = "more than 256 characters", control = "a control character";
        yield return Of("none", null, null);
        yield return Of("256 letters", Times("x", 256), null);
        yield return Of("257 letters", Times("x", 257), tooLong);
        yield return Of("256 characters of four bytes", Times("\U0001F600", 256), null);
        yield return Of("257 characters of four bytes", Times("\U0001F600", 257), tooLong);
        yield return Of("128 letters with an accent of its own", Times("e\u0301", 128), null);
        yield return Of("129 letters with an accent of its own", Times("e\u0301", 129), tooLong);
        yield return Of("a new line", "Sample\nflow", control);
        yield return Of("a tab", "Sample\tflow", control);
        yield return Of("delete", "Sample\u007fflow", control);
        yield return Of("a control character above the letters", "Sample\u0085flow", control);
        yield return Of("a space without width", "Sample\u200bflow", null);
    }

    /// <summary>The rule every title in a list of flows keeps. Whole characters are counted, not bytes and not halves.</summary>
    [TestCaseSource(nameof(Titles))]
    public void A_title_that_no_list_can_show_is_refused_when_the_flow_is_published(string? title, string? rule)
    {
        var file = Blocks(spec: f => { f.Remove("title"); if (title is not null) f["title"] = title; });
        var said = Validated(file);
        said.Select(p => (p.Rule, p.Detail)).Should().Equal(rule is null ? [] : [(BrainFlowValidator.InvalidBlocks, $"the title of the flow sample-flow has {rule}")]);
        using var scope = BrainFlowLoader.PrivateServices().CreateScope();
        BrainFlowValidator.Read(file.Json, file.Path, scope.ServiceProvider, published: true).Problems.Should().BeEmpty("a version that is published stays one");
    }

    [Test]
    public async Task A_version_that_is_there_with_such_a_title_is_started_run_and_listed()
    {
        var title = new string('x', 300) + "\n";
        await StoreHasAsync([Old(), Blocks(), Blocks("2.1.0", spec: f => f["title"] = title), Another()]);
        var kept = _tables.Now.Flows;
        await CheckAsync();
        _tables.Now.Flows.Should().BeEquivalentTo(kept);
        ((string)(await Good("start", Start()))["version"]!).Should().Be("2.1.0");
        foreach (var send in new[] { Looked(), Filed(), Linked() }) await Good("report", With(send, "version", "2.1.0"));
        ((string)(await Good("where", Only()))["ended"]!).Should().Be("completed");
        (await Good("catalog", new JsonObject { ["blocks_v1"] = true }))["blocks_v1_workflows"]!.AsArray().Select(f => ((string)f!["version"]!, (string)f["title"]!, (bool)f["available"]!)).Should().Contain(("2.1.0", title, true));
    }

    /// <summary>No activity is right for this form only.</summary>
    [Test]
    public void A_file_of_the_other_form_without_an_activity_is_refused_as_before()
        => Validated(SampleSubFlows.File(Id, Flow("", S("old_step")), contract: null, change: j => { j["root"]!["activities"] = new JsonArray(); j["root"]!["connections"] = new JsonArray(); }))
            .Should().Contain(p => p.Rule == BrainFlowValidator.Schema && p.Detail.Contains("activities"));

    [Test]
    public void A_good_file_is_taken_and_needs_the_engine_that_knows_the_form()
    {
        Validated(Blocks()).Should().BeEmpty();
        Validated(Blocks(change: j => j["requires"]!["engine"] = ">=29")).Should().NotBeEmpty();
    }

    /// <summary>A start has to say why it can't, so such a version is kept apart from a wrong one.</summary>
    [Test]
    public void A_version_for_a_later_engine_or_in_another_version_of_the_form_is_known_and_no_wrong_file()
    {
        foreach (var later in new[] { Blocks(flow: "sample-flow-of-piece-2.json"), Blocks(spec: f => f["form_version"] = "3.9.2") })
        {
            Validated(later).Should().OnlyContain(p => p.Rule == BrainFlowValidator.LaterBlocks);
            using var scope = BrainFlowLoader.PrivateServices().CreateScope();
            BrainFlowValidator.Read(later.Json, later.Path, scope.ServiceProvider, published: true).Problems.Should().BeEmpty("a start says why it can't");
        }
    }

    [Test]
    public void The_text_of_a_flow_stays_as_it_stands_in_the_file()
        => Blocks(spec: f => f["title"] = "Übung <1> & \"zwei\"").BlocksJson.Should().Contain("Übung <1> & \\\"zwei\\\"");
}
