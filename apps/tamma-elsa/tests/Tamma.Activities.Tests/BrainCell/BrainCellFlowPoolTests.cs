using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A catalog flow's own file says that it exists and which pools may run it. All flows here are made up, with ids
/// the cell has never heard of.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellFlowPoolTests
{
    private const string Id = "sample-new";
    private static readonly StepReceipt Done = new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private static BrainFlowFile In(string pools, string id = Id, string version = "1.0.0", string? spec = null, string? contract = null)
        => SampleSubFlows.File(id, spec ?? Flow("", S("a"), S("b")), contract, version, change: d =>
        {
            d["version"] = FlowSemVer.Parse(version).Minor + 1;
            d["customProperties"]![BrainFlowKeys.Pools] = new JsonArray(pools.Split('+').Select(p => (JsonNode)p).ToArray());
        });

    private static Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(
        TestCell cell, CellPool pool, string id = Id, string runId = "run-1", string protocol = "v3", bool context = true)
    {
        var r = StartRequest(id, pool);
        return cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = r.Caller, WorkflowId = id, Issue = r.Issue, ProtocolVersion = protocol,
            Capabilities = r.Capabilities, RunContext = context ? r.RunContext : null,
        }, default));
    }

    private static async Task<IEnumerable<string>> ListedAsync(TestCell cell, CellPool pool, string protocol = "v3")
        => (await cell.Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest { Caller = Caller(pool), ProtocolVersion = protocol }, default)))
            .Value!.Workflows.Select(w => w.Id);

    private static void ShouldBeRefused(BrainCellResult<InternalCellDirectiveResponse> start, CellPool pool)
        => (start.StatusCode, start.Error).Should().Be(pool == CellPool.Desktop ? (422, "CELL.UNSUPPORTED_IN_POOL") : (404, "unknown_workflow"));

    /// <summary>Other files for a cell that is running, as a new index does. The rows are seeded as usual.</summary>
    private static Task ReplaceAsync(TestCell cell, params BrainFlowFile[] flows) => BrainFlows.SampleFlowCell.SeedAsync(cell.Services, flows);

    [Test]
    public async Task A_flow_starts_in_the_pools_its_file_names_and_only_there(
        [Values("desktop", "saas", "desktop+saas")] string pools, [Values] CellPool pool)
    {
        await using var cell = await BuildCellAsync(pool, new[] { In(pools), In("desktop+saas", "sample-other") });
        var start = await StartAsync(cell, pool);
        if (pools.Split('+').Contains(pool.ToWire()))
        {
            start.Ok.Should().BeTrue(start.Error);
            (await ListedAsync(cell, pool)).Should().Equal(Id, "sample-other");
            return;
        }
        ShouldBeRefused(start, pool);
        (await ListedAsync(cell, pool)).Should().Equal("sample-other");
    }

    [Test]
    public async Task A_flow_for_desktop_only_needs_a_thread_and_protocol_v2()
    {
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { In("desktop"), In("desktop+saas", "sample-other") });
        var noThread = await StartAsync(cell, CellPool.Desktop, context: false);
        (noThread.StatusCode, noThread.Error).Should().Be((400, RunContextRules.InvalidCode));
        var v1 = await StartAsync(cell, CellPool.Desktop, protocol: "v1");
        (v1.StatusCode, v1.Error).Should().Be((422, "protocol_v2_required"));
        (await ListedAsync(cell, CellPool.Desktop, "v1")).Should().Equal("sample-other");
        (await StartAsync(cell, CellPool.Desktop, "sample-other", context: false, protocol: "v1")).Ok.Should().BeTrue("it runs in both pools");
    }

    [Test]
    public async Task The_newest_version_opens_and_closes_a_pool_and_a_run_keeps_its_own()
    {
        const CellPool pool = CellPool.Desktop;
        var (v10, v11, v12) = (In("saas"), In("desktop+saas", version: "1.1.0"), In("saas", version: "1.2.0"));
        await using var cell = await BuildCellAsync(pool, new[] { v10 });
        ShouldBeRefused(await StartAsync(cell, pool), pool);

        await ReplaceAsync(cell, v10, v11);
        var run = (await StartAsync(cell, pool)).Value!;
        run.FlowVersion.Should().Be("1.1.0");

        await ReplaceAsync(cell, v10, v11, v12);
        ShouldBeRefused(await StartAsync(cell, pool, runId: "run-2"), pool);
        (await ListedAsync(cell, pool)).Should().BeEmpty();

        // The run that started before goes on, also when its start is sent again.
        (await StartAsync(cell, pool)).Value!.ElsaInstanceId.Should().Be(run.ElsaInstanceId);
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(pool) }, default));
        active.Value!.Runs.Should().ContainSingle().Which.FlowVersion.Should().Be("1.1.0");
        var next = await cell.NextAsync(run, "a", Done);
        (await cell.NextAsync(next, "b", Done)).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_child_that_is_not_for_this_pool_is_not_started()
    {
        var parent = In("desktop+saas", spec: Flow("", S("first"), Sub("run", "sample-child", Plain)));
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { parent, In("saas", "sample-child", contract: NoInputs) });
        var start = await StartAsync(cell, CellPool.Desktop);
        (start.StatusCode, start.Error, start.Reason).Should().Be((503, "subflow_unavailable", BrainFlowReasons.NoValidVersion));
        (await ListedAsync(cell, CellPool.Desktop)).Should().BeEmpty();
    }

    [Test]
    public async Task A_child_for_every_target_that_is_not_for_this_pool_is_not_started()
    {
        var parent = In("desktop+saas", spec: Flow("", S("list"), Sub("parts", "sample-child", """
            "for_each": {"from_stage": "list", "max": 2}, "routes": {"completed": "next", "escalated": "escalate", "halted": "halt"}
            """)));
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { parent, In("saas", "sample-child", contract: NoInputs) });
        (await StartAsync(cell, CellPool.Desktop)).Error.Should().Be("subflow_unavailable");
    }

    [Test]
    public async Task A_flow_for_other_flows_is_started_by_its_callers_and_by_no_client([Values] CellPool pool)
    {
        var parent = In("desktop+saas", spec: Flow("", S("first"), Sub("run", "sample-child", Plain)));
        await using var cell = await BuildCellAsync(pool, new[] { parent, In("desktop+saas", "sample-child", contract: NoInputs) });
        ShouldBeRefused(await StartAsync(cell, pool, "sample-child"), pool);
        (await ListedAsync(cell, pool)).Should().Equal(Id);

        var next = await cell.NextAsync((await StartAsync(cell, pool, runId: "run-2")).Value!, "first", Done);
        next.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Which.Body.Children.Should().ContainSingle();
    }

    [Test]
    public async Task A_flow_for_other_flows_is_not_offered_next()
    {
        var parent = BrainCellNextFlowTests.Offering(Id, Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer}}}")), contract: null);
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { parent, In("desktop+saas", "sample-next", contract: NoInputs) });
        var end = await cell.NextAsync((await StartAsync(cell, CellPool.Desktop)).Value!, "a", Done);
        BrainCellWire.Serialize(end).Should().Contain("complete").And.NotContain("sample-next");
    }

    [Test]
    public async Task An_unknown_id_is_only_unknown_once_the_flows_are_loaded([Values] CellPool pool)
    {
        await using var cell = await BuildCellAsync(pool, new[] { In("desktop+saas") });
        var state = cell.Services.GetRequiredService<BrainFlowStoreState>();
        var loaded = state.Active!;
        state.Activate(null!);
        var early = await StartAsync(cell, pool, "no-such-flow");
        (early.StatusCode, early.Error).Should().Be((503, "flow_unavailable"));
        state.Activate(loaded);
        ShouldBeRefused(await StartAsync(cell, pool, "no-such-flow"), pool);
    }

    [TestCase("saas", false)]
    [TestCase("desktop+saas", true)]
    public async Task A_flow_is_offered_next_only_where_it_may_start(string pools, bool offered)
    {
        var parent = BrainCellNextFlowTests.Offering(Id, Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer}}}")), contract: null);
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { parent, In(pools, "sample-next") });
        var end = await cell.NextAsync((await StartAsync(cell, CellPool.Desktop)).Value!, "a", Done);
        end.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        BrainCellWire.Serialize(end).Contains("sample-next").Should().Be(offered);
    }

    [Test]
    public async Task A_store_flow_never_changes_the_rules_of_a_coded_one()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            In("desktop+saas", DesktopCodingPolicy.WorkflowId), In("desktop+saas", DesktopCyclePolicy.ChildWorkflowId), In("saas"),
        });
        foreach (var id in new[] { DesktopCodingPolicy.WorkflowId, DesktopCyclePolicy.ChildWorkflowId })
            ShouldBeRefused(await StartAsync(cell, CellPool.Saas, id), CellPool.Saas);
        (await ListedAsync(cell, CellPool.Saas)).Should().Equal(Id);
    }

    [Test]
    public async Task An_id_that_is_not_in_the_index_or_not_an_id_is_refused([Values] CellPool pool)
    {
        await using var cell = await BuildCellAsync(pool, new[] { In("desktop+saas") });
        var state = cell.Services.GetRequiredService<BrainFlowStoreState>();
        var ids = new[] { "no-such-flow", "", " ", "Sample-New", "sample_new", "sample-new\n", "../sample-new", new string('x', 65) };
        foreach (var id in ids) ShouldBeRefused(await StartAsync(cell, pool, id), pool);

        // Even when the index has it, and also before there is an index.
        state.Activate(state.Active! with { Index = state.Active!.Index with { FlowIds = ids.ToHashSet() } });
        foreach (var id in ids.Skip(1)) ShouldBeRefused(await StartAsync(cell, pool, id), pool);
        state.Activate(state.Active! with { Files = Array.Empty<BrainFlowFile>() });
        foreach (var id in ids.Skip(1)) ShouldBeRefused(await StartAsync(cell, pool, id), pool);
    }

    // ── the coded flows ─────────────────────────────────────────────────

    [Test]
    public void The_coded_flows_keep_their_lists()
    {
        foreach (var id in ElsaBrainCellBridgeService.RootWorkflows.Keys)
        {
            var desktopOnly = id is "desktop-requirements" or "desktop-coding" or "desktop-debug";
            BrainCellFlowRegistry.IsCatalogFlow(id).Should().BeFalse();
            BrainCellFlowRegistry.MayStart(null, id, CellPool.Desktop).Should().BeTrue(id);
            BrainCellFlowRegistry.MayStart(null, id, CellPool.Saas).Should().Be(!desktopOnly, id);
            BrainCellFlowRegistry.IsDesktopOnly(id, file: null).Should().Be(desktopOnly, id);
        }
        BrainCellFlowRegistry.MayStart(null, DesktopCyclePolicy.ChildWorkflowId, CellPool.Desktop).Should().BeFalse("only a fan-out starts it");
    }

    /// <summary>The issue cycle is for both pools and starts coding itself; only a client can't start coding on SaaS.</summary>
    [Test]
    public async Task A_saas_issue_cycle_still_fans_out_to_coding()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, BrainFlows.SampleFlowCell.Flows);
        ShouldBeRefused(await StartAsync(cell, CellPool.Saas, DesktopCodingPolicy.WorkflowId), CellPool.Saas);
        var start = await StartAsync(cell, CellPool.Saas, DesktopCyclePolicy.RootWorkflowId, runId: "run-2", protocol: "v2");
        start.Ok.Should().BeTrue(start.Error);
        (await cell.NextAsync(start.Value!, "plan", Done)).Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Which.Body.Children.Should().OnlyContain(c => c.WorkflowId == DesktopCodingPolicy.WorkflowId);
    }

    // ── runs that are open ──────────────────────────────────────────────

    [Test]
    public async Task An_open_run_is_found_when_its_flow_left_the_index_and_before_the_flows_are_loaded([Values] CellPool pool, [Values] bool loaded)
    {
        await using var cell = await BuildCellAsync(pool, new[] { In("desktop+saas"), In("desktop+saas", "sample-other") });
        var run = (await StartAsync(cell, pool)).Value!;
        var state = cell.Services.GetRequiredService<BrainFlowStoreState>();
        state.Activate(loaded ? BrainFlowSet.Local(new[] { In("desktop+saas", "sample-other") }) : null!);

        InternalCaller Of(string tenant, string seat) => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = pool };
        async Task<IEnumerable<string>> ActiveAsync(InternalCaller caller)
            => (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default))).Value!.Runs.Select(r => r.ElsaInstanceId);
        (await ActiveAsync(Caller(pool))).Should().Equal(run.ElsaInstanceId);
        (await ActiveAsync(Of(Caller(pool).TenantId, "seat-of-another"))).Should().BeEmpty();
        (await ActiveAsync(Of("tenant-of-another", Caller(pool).SeatId))).Should().BeEmpty();

        var options = cell.Services.GetRequiredService<BrainCellOptions>();
        using (var scope = cell.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>()
                .UpdateUpdatedTimestampAsync(run.ElsaInstanceId, DateTimeOffset.UtcNow.AddHours(-options.ParkedRunHours - 1));
        var sweep = new BrainCellParkedRunService(cell.Services.GetRequiredService<IServiceScopeFactory>(), options, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BrainCellParkedRunService>.Instance);
        (await sweep.SweepOnceAsync(default)).Should().Be(0, "running runs are never ended by age");
        (await ActiveAsync(Caller(pool))).Should().Equal(run.ElsaInstanceId);
    }
}
