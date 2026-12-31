using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>The health answer is asked again and again, so it only counts the open runs in blocks for whoever asks for that.</summary>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class BlockHealthTests
{
    /// <summary>Empty tables that count how often they are asked.</summary>
    private sealed class Asked : IBlockTables
    {
        private readonly MemoryBlockTables _tables = new();
        public int Times;
        public Func<CancellationToken, Task> Before = _ => Task.CompletedTask;
        public BlockTablesState State { get; set; } = BlockTablesState.Ready;
        public Task EnsureAsync(CancellationToken ct) { Interlocked.Increment(ref Times); return Before(ct); }
        /// <summary>What a look finds, and whether the role may make them.</summary>
        public Func<(BlockTablesState State, bool? May)>? Found;
        public int Looks;
        public Task<bool?> LookOnlyAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Looks);
            if (Found is null) return Task.FromResult<bool?>(null);
            (State, var may) = Found();
            return Task.FromResult(may);
        }
        public Task<T> WorkAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool There, T? Found)> AskAsync<T>(BlockReads what, Func<BlockStore, T> look, CancellationToken ct) => throw new NotSupportedException();
        public async Task<T> WorkAsync<T>(BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct)
        {
            Interlocked.Increment(ref Times);
            await Before(ct);
            // Only Before decides whether this can be stopped.
            return await _tables.WorkAsync(what, decide, CancellationToken.None);
        }
    }

    private readonly BrainCellOptions _options = new() { Enabled = true, Pool = CellPool.Desktop, CellId = "c1" };
    private readonly BrainFlowStoreState _flows = new(new BrainFlowStoreOptions());
    private readonly WorkflowSeedReadiness _seeding = new();
    private readonly RecurringTaskFailures _recurring = new(TimeProvider.System);

    /// <summary>The endpoint as a cell maps it.</summary>
    private Func<string, Task<(int Status, string Body)>> Cell(IBlockTables? tables)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(_options).AddSingleton(_flows).AddSingleton(_seeding).AddSingleton(_recurring).AddSingleton(Mock.Of<IBrainCellBridgeService>());
        if (tables is not null) builder.Services.AddSingleton(tables);
        var app = builder.Build();
        app.MapBrainCellEndpoints(_options);
        var health = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == BrainCellWire.PathHealth);
        return async query =>
        {
            using var body = new MemoryStream();
            using var scope = app.Services.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            (http.Request.Method, http.Request.Path, http.Request.QueryString, http.Response.Body) = ("GET", BrainCellWire.PathHealth, new QueryString(query), body);
            await health.RequestDelegate!(http);
            return (http.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        };
    }

    private static string BlocksOf(string body) => JsonNode.Parse(body)!["blocks"]!.ToJsonString();
    private const string Count = "?open_runs=1";

    [Test]
    public async Task The_plain_question_never_asks_the_tables_and_answers_at_once_even_if_they_hang()
    {
        var tables = new Asked { Before = ct => Task.Delay(Timeout.Infinite, ct) };
        var ask = Cell(tables);
        await ask("");
        foreach (var state in new[] { BlockTablesState.Ready, BlockTablesState.Unclear, BlockTablesState.Absent })
            foreach (var query in new[] { "", "?", "?open_runs", "?open_runs=", "?open_runs=0", "?open_runs=true", "?open_runs=01", "?open_runs=1&open_runs=1", "?open_runs=2&open_runs=1", "?other=1" })
            {
                tables.State = state;
                var watch = Stopwatch.StartNew();
                var (status, body) = await ask(query);
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), query);
                status.Should().Be(503, "it isn't seeded, and that alone decides");
                BlocksOf(body).Should().Be($$"""{"piece":0,"tables":"{{state.ToString().ToLowerInvariant()}}","unclear_flows":[]}""", query);
            }
        tables.Times.Should().Be(0);
    }

    [Test]
    public async Task Asked_for_the_count_it_says_the_number_or_that_nobody_can_tell()
    {
        var tables = new Asked { Before = ct => Task.Delay(Timeout.Infinite, ct) };
        var ask = Cell(tables);
        for (var n = 1; n <= 2; n++)
        {
            var watch = Stopwatch.StartNew();
            BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"ready","open_runs":null,"unclear_flows":[]}""");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        }
        tables.Before = _ => throw new IOException("MARKER");
        BlocksOf((await ask(Count)).Body).Should().Contain("\"open_runs\":null");
        tables.Before = _ => Task.CompletedTask;
        BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"ready","open_runs":0,"unclear_flows":[]}""");
        tables.State = BlockTablesState.Unclear;
        BlocksOf((await ask(Count)).Body).Should().Contain("\"open_runs\":null");
    }

    /// <summary>Zero because there are no tables is only said when this very question has seen it.</summary>
    [Test]
    public async Task Without_the_tables_the_count_looks_again_and_the_plain_question_does_not()
    {
        var tables = new Asked { State = BlockTablesState.Absent, Found = () => (BlockTablesState.Absent, true) };
        var ask = Cell(tables);
        BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"absent","may_make_tables":true,"open_runs":0,"unclear_flows":[]}""");
        tables.Found = () => (BlockTablesState.Absent, false);
        BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"absent","may_make_tables":false,"open_runs":0,"unclear_flows":[]}""");
        tables.Looks.Should().Be(2);
        BlocksOf((await ask("")).Body).Should().Be("""{"piece":0,"tables":"absent","unclear_flows":[]}""");
        tables.Looks.Should().Be(2);

        // The look fails: nobody can tell, whatever was so before.
        tables.Found = () => (BlockTablesState.Unclear, null);
        BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"unclear","may_make_tables":null,"open_runs":null,"unclear_flows":[]}""");
        tables.Found = () => throw new IOException("MARKER");
        BlocksOf((await ask(Count)).Body).Should().Contain("\"open_runs\":null").And.NotContain("MARKER");

        // Another cell has made them meanwhile.
        (tables.State, tables.Found) = (BlockTablesState.Absent, () => (BlockTablesState.Ready, true));
        BlocksOf((await ask(Count)).Body).Should().Be("""{"piece":0,"tables":"ready","open_runs":0,"unclear_flows":[]}""");
        tables.Times.Should().Be(1);
    }

    /// <summary>However many ask at once, the records are gone through once. If the first one goes away, the others still get the number.</summary>
    [Test]
    public async Task Only_one_count_runs_at_a_time()
    {
        var go = new TaskCompletionSource();
        var tables = new Asked { Before = ct => go.Task.WaitAsync(ct) };
        var ask = Cell(tables);
        await ask("");
        var all = Enumerable.Range(0, 8).Select(_ => Task.Run(() => ask(Count))).ToList();
        await Task.Delay(300);
        tables.Times.Should().Be(1);
        BlocksOf((await ask("")).Body).Should().NotContain("open_runs", "the plain question doesn't wait for it");
        go.SetResult();
        foreach (var (_, body) in await Task.WhenAll(all)) BlocksOf(body).Should().Contain("\"open_runs\":0");
        tables.Times.Should().Be(1);
        await ask(Count);
        tables.Times.Should().Be(2, "a later question counts anew");
    }

    /// <summary>A count nobody can stop is still the only one, and what it says in the end is too old for whoever joined it.</summary>
    [Test]
    public async Task A_count_that_cannot_be_stopped_holds_nobody_up_and_is_not_joined_by_a_second_one()
    {
        var go = new TaskCompletionSource();
        var tables = new Asked { Before = _ => go.Task };
        var ask = Cell(tables);
        var (soon, none) = (TimeSpan.FromSeconds(10), "\"open_runs\":null");
        BlocksOf((await ask(Count).WaitAsync(soon)).Body).Should().Contain(none);
        var joined = ask(Count);
        await Task.Delay(300);
        tables.Times.Should().Be(1);
        go.SetResult();
        BlocksOf((await joined.WaitAsync(soon)).Body).Should().Contain(none);
        BlocksOf((await ask(Count).WaitAsync(soon)).Body).Should().Contain("\"open_runs\":0");
        tables.Times.Should().Be(2);
    }

    /// <summary>The count doesn't decide whether the cell is ready, and a cell without these tables answers as before.</summary>
    [Test]
    public async Task Whether_the_cell_is_ready_and_the_answer_without_the_tables_stay_as_they_are()
    {
        foreach (var failed in new[] { false, true })
        {
            if (failed) _seeding.MarkFailed("why");
            var reason = failed ? "why" : "seeding";
            var flows = System.Text.Json.JsonSerializer.Serialize(BrainReleaseManifest.StoreOf(_flows), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            var before = $$"""{"ready":false,"pool":"desktop","cell_id":"c1","pack_version":{{System.Text.Json.JsonSerializer.Serialize(_options.PackVersion)}},"protocol_version":"v1","flows":{{flows}},"reason":"{{reason}}"}""";
            foreach (var query in new[] { "", Count }) (await Cell(null)(query)).Should().Be((503, before));
            foreach (var query in new[] { "", Count })
            {
                var (status, body) = await Cell(new Asked())(query);
                (status, (string?)JsonNode.Parse(body)!["reason"], (bool)JsonNode.Parse(body)!["ready"]!).Should().Be((503, reason, false));
            }
        }
    }

    [Test]
    public async Task A_recurring_task_that_fails_stands_beside_the_runs_in_blocks()
    {
        var ask = Cell(new Asked());
        _recurring.Failed("a-task");
        foreach (var query in new[] { "", Count })
        {
            var body = JsonNode.Parse((await ask(query)).Body)!;
            ((string)body["recurring_tasks_failing"]![0]!["task"]!).Should().Be("a-task");
            ((string)body["blocks"]!["tables"]!).Should().Be("ready");
        }
        _recurring.Ended("a-task");
        JsonNode.Parse((await ask(Count)).Body)!.AsObject().Select(f => f.Key).Should().Contain("blocks").And.NotContain("recurring_tasks_failing");
    }

    [Test]
    public async Task A_cell_that_is_ready_stays_ready_when_nobody_can_tell_the_count()
    {
        _seeding.MarkReady();
        _flows.Activate(BrainFlowSet.Local([SampleSubFlows.File("sample", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("a"), BrainCellRoutesTests.S("b")))]));
        var ask = Cell(new Asked { Before = _ => throw new IOException("MARKER") });
        foreach (var query in new[] { "", Count })
        {
            var (status, body) = await ask(query);
            (status, (bool)JsonNode.Parse(body)!["ready"]!, body.Contains("\"reason\"")).Should().Be((200, true, false), query);
            body.Contains("\"open_runs\":null").Should().Be(query == Count);
            body.Should().NotContain("MARKER");
        }
    }
}
