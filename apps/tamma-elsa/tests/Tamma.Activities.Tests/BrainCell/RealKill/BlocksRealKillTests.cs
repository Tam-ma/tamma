using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.Tests.BrainCell.Blocks;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Runs in the form <c>blocks.v1</c> in real cells on a real PostgreSQL: a cell killed in the middle of a write, two cells on one database,
/// and the way back to an engine that doesn't know the form and forward again.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillBlocks")]
public class BlocksRealKillTests
{
    private const string OldRun = "rk-blocks-old";
    private PostgresKillHarness _harness = null!;
    private static readonly InternalCaller Me = new() { TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01", SeatId = "seat-rk-blocks", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _harness = await PostgresKillHarness.CreateTemplateAsync();

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    // ── Cells and messages ──────────────────────────────────────────────────

    /// <summary>A database whose signed store has a flow in blocks beside the others.</summary>
    private async Task<IsolatedTestDatabase> DatabaseAsync(string label)
    {
        var db = await _harness.CreateTestDbAsync(label);
        await PostgresKillHarness.WriteKeptFlowsAsync(db.ConnectionString, [.. PostgresKillHarness.BuildAllTestFlows(), BlockRunBridgeTests.Blocks()]);
        return db;
    }

    private static async Task<RealCellServerProcess> CellAsync(IsolatedTestDatabase db, byte[] key, string id = "rk-blocks", string? older = null)
    {
        var cell = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: id, blocksPiece: older is null ? 1 : 0, serverDll: older);
        try { await cell.WaitReadyAsync(TimeSpan.FromSeconds(90)); }
        catch { await cell.DisposeAsync(); throw; }
        // The pause of a flow that has just opened isn't waited for here; it is over five minutes earlier.
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString);
        await conn.OpenAsync();
        await using var over = new NpgsqlCommand($"UPDATE \"Elsa\".{PostgresBlockTables.Prefix}flow_openings SET since = since - interval '5 minutes' WHERE since > clock_timestamp() - interval '5 minutes'", conn);
        if (older is null) await over.ExecuteNonQueryAsync();
        return cell;
    }

    private static Task<BridgeHttpResponse<JsonObject>> SendAsync(SignedBridgeHttpClient cell, string path, string run, string fields = "{}")
    {
        var message = JsonNode.Parse(fields)!.AsObject();
        message["caller"] = JsonSerializer.SerializeToNode(Me);
        if (path != "workflows/active") message["run_id"] = run;
        if (path is "runs/start" or "runs/report") (message["computer"], message["paid"]) = (BlockSends.Computer, true);
        if (path is "runs/start") message["may_begin"] = true;
        return cell.SendAsync(path, Me.TenantId, message);
    }

    private static Task<BridgeHttpResponse<JsonObject>> StartAsync(SignedBridgeHttpClient cell, string run)
        => SendAsync(cell, "runs/start", run, """{"flow":"sample-flow","inputs":{"mode":"file_and_link"}}""");

    private static Task<BridgeHttpResponse<JsonObject>> ReportAsync(SignedBridgeHttpClient cell, string run, int number) => BlockSends.Way[number - 1] is var (block, result, state)
        ? SendAsync(cell, "runs/report", run, $$"""{"flow":"sample-flow","version":"2.0.0","block":"{{block}}","number":{{number}},"result":"{{result}}","state":{{state}}}""") : null!;

    private static async Task<JsonObject> Good(Task<BridgeHttpResponse<JsonObject>> call)
    {
        var answer = await call;
        answer.Ok.Should().BeTrue($"expected 200 OK, got {answer.SafeSummary}");
        return answer.Value!;
    }

    private static async Task Good(Task<BridgeHttpResponse<JsonObject>> call, int number) => ((int)(await Good(call))["number"]!).Should().Be(number);

    private static async Task<List<string>> TablesAsync(IsolatedTestDatabase db)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString);
        await conn.OpenAsync();
        var all = new List<string>();
        foreach (var table in PostgresBlockTables.Tables)
        {
            await using var command = new NpgsqlCommand($"SELECT '{table} ' || t::text FROM \"Elsa\".{table} t ORDER BY 1", conn);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) all.Add(reader.GetString(0));
        }
        return all;
    }

    // ── The tests ───────────────────────────────────────────────────────────

    /// <summary>Killed while the run or its note is written: nothing of the message is there, and the same message to the next cell does all of it.</summary>
    [Test]
    public async Task A_cell_killed_in_the_middle_of_a_write_has_done_nothing_and_the_next_one_goes_on()
    {
        await using var db = await DatabaseAsync("bl_kill");
        var (key, run) = (RealCellServerProcess.CreateTestCellKey(), BlockSends.NewId());
        for (var number = 0; number <= 3; number++)
        {
            Task<BridgeHttpResponse<JsonObject>> Message(SignedBridgeHttpClient c) => number == 0 ? StartAsync(c, run) : ReportAsync(c, run, number);
            List<string> before;
            int pid;
            await using (var cell = await CellAsync(db, key))
            {
                before = await TablesAsync(db);
                using var client = new SignedBridgeHttpClient(cell);
                // Every write touches the run first and then its note.
                await using var trap = await PostgresKillHarness.InstallBeforeBlockWriteTrapAsync(db.ConnectionString, PostgresBlockTables.Tables[number % 2]);
                var inflight = Message(client);
                pid = await trap.WaitUntilBlockedAndGetPidAsync(cell);
                await cell.SigKillAsync();
                await FluentActions.Awaiting(() => inflight).Should().ThrowAsync<Exception>("nobody was there to answer");
                await PostgresKillHarness.TerminateBackendAsync(db.ConnectionString, pid);
                await trap.ReleaseAndDropAsync();
            }
            await PostgresKillHarness.WaitUntilBackendGoneAsync(db.ConnectionString, pid);
            (await TablesAsync(db)).Should().Equal(before);

            await using var next = await CellAsync(db, key);
            using var again = new SignedBridgeHttpClient(next);
            for (var times = 0; times < 2; times++)
            {
                var answer = await Good(Message(again));
                if (number < 3) ((int)answer["number"]!).Should().Be(number + 1);
                else ((string)answer["ended"]!).Should().Be("completed");
            }
        }
    }

    /// <summary>A cell that is killed after the answer was sent, and another one that is asked the same again.</summary>
    [Test]
    public async Task After_every_step_another_cell_goes_on_where_the_killed_one_was()
    {
        await using var db = await DatabaseAsync("bl_steps");
        var (key, run) = (RealCellServerProcess.CreateTestCellKey(), BlockSends.NewId());
        JsonObject? last = null;
        for (var number = 0; number <= 3; number++)
        {
            await using var cell = await CellAsync(db, key);
            using var client = new SignedBridgeHttpClient(cell);
            // What the last cell answered is asked again and is the same, word for word; and then the next.
            if (number > 0) (await Good(number == 1 ? StartAsync(client, run) : ReportAsync(client, run, number - 1))).ToJsonString().Should().Be(last!.ToJsonString());
            var answer = await Good(number == 0 ? StartAsync(client, run) : ReportAsync(client, run, number));
            if (number < 3) ((int)answer["number"]!).Should().Be(number + 1);
            else ((string)answer["ended"]!).Should().Be("completed");
            last = answer;
            await cell.SigKillAsync();
        }
    }

    [Test]
    public async Task Two_cells_that_start_at_once_on_one_database_make_the_tables_once_and_move_a_run_once()
    {
        await using var db = await DatabaseAsync("bl_two");
        var key = RealCellServerProcess.CreateTestCellKey();
        var cells = await Task.WhenAll(CellAsync(db, key, "rk-blocks-1"), CellAsync(db, key, "rk-blocks-2"));
        await using var first = cells[0];
        await using var second = cells[1];
        using var one = new SignedBridgeHttpClient(first);
        using var two = new SignedBridgeHttpClient(second);
        for (var round = 0; round < 5; round++)
        {
            var run = BlockSends.NewId();
            foreach (var answer in await Task.WhenAll(new[] { one, two, one, two }.Select(c => Good(StartAsync(c, run))))) ((int)answer["number"]!).Should().Be(1);
            foreach (var answer in await Task.WhenAll(new[] { one, two, one, two }.Select(c => Good(ReportAsync(c, run, 1))))) ((int)answer["number"]!).Should().Be(2);
            await Good(SendAsync(one, "runs/where", run), 2);
        }
        foreach (var client in new[] { one, two })
        {
            var blocks = (await client.HealthAsync())["blocks"]!;
            ((string)blocks["tables"]!, (int)blocks["open_runs"]!).Should().Be(("ready", 5));
        }
    }

    /// <summary>The engine before this form runs on the same database: it leaves the tables alone and its own flows go on. Forward again, the runs go on too.</summary>
    [Test]
    public async Task The_way_back_to_an_older_engine_and_forward_again_loses_no_run()
    {
        var older = Environment.GetEnvironmentVariable(RealCellServerProcess.OlderServerDllEnvVar);
        if (string.IsNullOrWhiteSpace(older)) Assert.Ignore($"{RealCellServerProcess.OlderServerDllEnvVar} is not set.");
        await using var db = await DatabaseAsync("bl_back");
        var (key, run, ended) = (RealCellServerProcess.CreateTestCellKey(), BlockSends.NewId(), BlockSends.NewId());
        InternalCellStartRequest old = new()
        {
            RunId = OldRun, Caller = Me, WorkflowId = PostgresKillHarness.CatalogBasicFlowId, ProtocolVersion = "v3", Capabilities = [BrainCellCapabilities.FullV3],
            Issue = new IssueContext { Title = "Sample", Summary = "", Labels = [], Language = "csharp" },
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = "t-blocks", ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        };
        string instance;
        await using (var cell = await CellAsync(db, key))
        {
            using var client = new SignedBridgeHttpClient(cell);
            instance = (await MustOk(client.StartAsync(old))).ElsaInstanceId;
            await Good(StartAsync(client, run), 1);
            await Good(ReportAsync(client, run, 1), 2);
            await Good(StartAsync(client, ended), 1);
            ((string)(await Good(SendAsync(client, "runs/end", ended)))["ended"]!).Should().Be("cancelled");
            await cell.SigTermAsync();
        }
        var kept = await TablesAsync(db);
        kept.Should().NotBeEmpty();

        await using (var cell = await CellAsync(db, key, older: older))
        {
            using var client = new SignedBridgeHttpClient(cell);
            (await MustOk(client.StartAsync(old))).ElsaInstanceId.Should().Be(instance, "the run in the other form goes on");
            (await StartAsync(client, BlockSends.NewId())).StatusCode.Should().Be(404, "this engine doesn't know the form");
            await cell.SigTermAsync();
        }
        (await TablesAsync(db)).Should().Equal(kept);

        await using (var cell = await CellAsync(db, key))
        {
            using var client = new SignedBridgeHttpClient(cell);
            (await MustOk(client.StartAsync(old))).ElsaInstanceId.Should().Be(instance);
            await Good(ReportAsync(client, run, 1), 2);
            await Good(ReportAsync(client, run, 2), 3);
            ((string)(await Good(ReportAsync(client, run, 3)))["ended"]!).Should().Be("completed");
            ((string)(await Good(SendAsync(client, "runs/where", ended)))["ended"]!).Should().Be("cancelled");
        }
    }
}
