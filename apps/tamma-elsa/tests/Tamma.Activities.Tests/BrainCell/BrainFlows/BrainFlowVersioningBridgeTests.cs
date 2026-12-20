using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// Flow versions over the real bridge on the real Elsa runtime, seeded from the definition files
/// the way a cell seeds them: runs report and keep their flow version, sub-flows are pinned when
/// the parent starts, and a run pinned to a version that needs a newer engine is left untouched.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainFlowVersioningBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";

    /// <summary>The newest file version of a flow (what a fresh cell starts runs on).</summary>
    private static string Live(string flowId) => BrainFlowCatalog.Latest(flowId).Version.ToString();

    /// <summary>A version above every file version of a flow, for a release this cell does not ship.</summary>
    private static string Next(string flowId)
    {
        var v = BrainFlowCatalog.Latest(flowId).Version;
        return new FlowSemVer(v.Major, v.Minor + 1, 0).ToString();
    }

    /// <summary>The store's flow versions, oldest first, as the files plus <paramref name="extra"/>.</summary>
    private static string[] FilesPlus(string flowId, params string[] extra)
        => BrainFlowCatalog.VersionsOf(flowId).Select(v => v.Version.ToString()).Concat(extra).ToArray();
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        BrainFlowFiles.RequireShipped();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);

        await new WorkflowSeeder(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IConfiguration>(),
            NullLogger<WorkflowSeeder>.Instance,
            _provider.GetRequiredService<BrainCellOptions>(),
            _provider.GetRequiredService<WorkflowSeedReadiness>()).SeedAllAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_provider is not null) await _provider.DisposeAsync();
    }

    [Test]
    public async Task The_seeder_stamps_every_row_with_its_file_version_and_engine()
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        foreach (var file in BrainFlowCatalog.Embedded.Where(f => f.RunsIn(CellPool.Desktop)))
        {
            var rows = await store.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = file.FlowId });
            var row = rows.Single(r => WorkflowSeeder.FlowVersionOf(r) == file.Version.ToString());
            WorkflowSeeder.ReadCustomString(row.CustomProperties, BrainFlowKeys.RequiresEngine).Should().Be(file.RequiresEngine.ToString());
        }
    }

    [Test]
    public async Task The_seeder_loads_every_version_never_republishes_an_older_one_and_skips_versions_for_a_newer_engine()
    {
        const string flow = DesktopTriagePolicy.WorkflowId;
        var live = BrainFlowCatalog.Latest(flow);
        var minor = Variant(live, Next(flow), elsaVersion: live.ElsaVersion + 1, engine: 1);
        var major = Variant(live, $"{live.Version.Major + 1}.0.0", elsaVersion: live.ElsaVersion + 2, engine: 99);

        await SeedAsync(live, minor, major);
        (await VersionsInStoreAsync(flow)).Should().Equal(FilesPlus(flow, Next(flow)));

        // An older cell (it ships only the live file) restarts: the newer version stays live, nothing is republished.
        await SeedAsync(live);
        (await VersionsInStoreAsync(flow)).Should().Equal(FilesPlus(flow, Next(flow)));
        (await StartAsync(flow)).FlowVersion.Should().Be(Next(flow));
    }

    [Test]
    public async Task A_forced_seed_from_an_older_cell_never_publishes_below_a_newer_version()
    {
        const string flow = DesktopTriagePolicy.WorkflowId;
        var live = BrainFlowCatalog.Latest(flow);
        await SeedAsync(live, Variant(live, Next(flow), elsaVersion: live.ElsaVersion + 1, engine: 1));

        await SeedAsync(force: true, live);

        (await VersionsInStoreAsync(flow)).Should().Equal(FilesPlus(flow, Next(flow)));
        (await StartAsync(flow)).FlowVersion.Should().Be(Next(flow));
    }

    [Test]
    public async Task A_start_never_runs_an_unpublished_studio_draft()
    {
        using (var scope = _provider.CreateScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var draft = (await publisher.GetDraftAsync(DesktopTriagePolicy.WorkflowId, VersionOptions.Latest))!;
            draft.CustomProperties = new Dictionary<string, object>(draft.CustomProperties);
            draft.CustomProperties[BrainFlowKeys.FlowVersion] = Next(DesktopTriagePolicy.WorkflowId);
            await publisher.SaveDraftAsync(draft);
        }
        (await VersionsInStoreAsync(DesktopTriagePolicy.WorkflowId)).Should().Contain(Next(DesktopTriagePolicy.WorkflowId), "the draft is stored");

        (await StartAsync(DesktopTriagePolicy.WorkflowId)).FlowVersion.Should().Be(Live(DesktopTriagePolicy.WorkflowId));
    }

    [Test]
    public void Only_the_versions_that_list_a_pool_are_seeded_in_it()
    {
        var v100 = BrainFlowCatalog.Latest(DesktopTriagePolicy.WorkflowId);
        var json = System.Text.Json.Nodes.JsonNode.Parse(Variant(v100, Next(DesktopTriagePolicy.WorkflowId), elsaVersion: v100.ElsaVersion + 1, engine: 1).Json)!.AsObject();
        json["customProperties"]![BrainFlowKeys.Pools] = new System.Text.Json.Nodes.JsonArray("saas");
        var saasOnly = BrainFlowCatalog.Parse(json.ToJsonString(), $"desktop-triage/{Next(DesktopTriagePolicy.WorkflowId)}.json");

        WorkflowSeeder.VersionsToSeed(new[] { v100, saasOnly }, CellPool.Desktop).Should().Equal(v100);
        WorkflowSeeder.VersionsToSeed(new[] { v100, saasOnly }, CellPool.Saas).Should().Contain(saasOnly);
    }

    [Test]
    public async Task The_parked_run_sweep_leaves_a_run_whose_child_needs_a_newer_cell()
    {
        var start = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });
        await NextAsync(start, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == start.ElsaInstanceId).Children.First();
        await SetPropertyAsync(child.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, "99");

        var idleBefore = DateTimeOffset.UtcNow.AddMinutes(5);
        (await ExpireAsync(start.ElsaInstanceId, idleBefore)).Should().BeFalse("a part of the run waits for a newer cell");

        // The same run with every part runnable here is closed: the engine is what kept it.
        await SetPropertyAsync(child.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, BrainEngine.ApiVersion.ToString());
        (await ExpireAsync(start.ElsaInstanceId, idleBefore)).Should().BeTrue();
    }

    private async Task<bool> ExpireAsync(string rootId, DateTimeOffset idleBefore)
    {
        using var scope = _provider.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        return await bridge.ExpireParkedRunAsync(rootId, idleBefore, default);
    }

    private static BrainFlowFile Variant(BrainFlowFile file, string version, int elsaVersion, int engine)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(file.Json)!.AsObject();
        json["version"] = elsaVersion;
        json["requires"]!["engine"] = $">={engine}";
        json["customProperties"]![BrainFlowKeys.FlowVersion] = version;
        return BrainFlowCatalog.Parse(json.ToJsonString(), $"{file.FlowId}/{version}.json");
    }

    private Task SeedAsync(params BrainFlowFile[] versions) => SeedAsync(force: false, versions);

    private async Task SeedAsync(bool force, params BrainFlowFile[] versions)
    {
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        await new WorkflowSeeder(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IConfiguration>(),
                NullLogger<WorkflowSeeder>.Instance, sp.GetRequiredService<BrainCellOptions>(), sp.GetRequiredService<WorkflowSeedReadiness>())
            .SeedFlowVersionsAsync(versions, sp, sp.GetRequiredService<IActivitySerializer>(), sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<IWorkflowDefinitionPublisher>(), force, default);
    }

    private async Task<List<string?>> VersionsInStoreAsync(string definitionId)
    {
        using var scope = _provider.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>()
            .FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId });
        return rows.OrderBy(r => r.Version).Select(WorkflowSeeder.FlowVersionOf).ToList();
    }

    [Test]
    public async Task A_run_reports_its_flow_id_and_version_on_directives_and_events()
    {
        var start = await StartAsync(DesktopTriagePolicy.WorkflowId);
        start.FlowId.Should().Be(DesktopTriagePolicy.WorkflowId);
        start.FlowVersion.Should().Be(Live(DesktopTriagePolicy.WorkflowId));

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        events.Ok.Should().BeTrue(events.Error);
        events.Value!.FlowId.Should().Be(DesktopTriagePolicy.WorkflowId);
        events.Value.FlowVersion.Should().Be(Live(DesktopTriagePolicy.WorkflowId));
        events.Value.Events.Should().NotBeEmpty().And.OnlyContain(e => e.FlowVersion == Live(DesktopTriagePolicy.WorkflowId) && e.FlowId == DesktopTriagePolicy.WorkflowId);

        var active = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        active.Value!.Runs.Should().ContainSingle().Which.FlowVersion.Should().Be(Live(DesktopTriagePolicy.WorkflowId));
    }

    [Test]
    public async Task A_run_keeps_its_version_and_its_sub_flow_pins_after_a_newer_version_is_published()
    {
        var before = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });

        await PublishNewVersionAsync(DesktopCodingPolicy.WorkflowId, Next(DesktopCodingPolicy.WorkflowId));
        await PublishNewVersionAsync(DesktopCyclePolicy.RootWorkflowId, Next(DesktopCyclePolicy.RootWorkflowId));

        // The run started before the publish spawns children on the sub-flow version it pinned.
        var spawn = await NextAsync(before, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
        spawn.FlowVersion.Should().Be(Live(DesktopCyclePolicy.RootWorkflowId));
        var run = (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == before.ElsaInstanceId);
        run.Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowId == DesktopCodingPolicy.WorkflowId && c.FlowVersion == Live(DesktopCodingPolicy.WorkflowId));

        // A run started now takes the new versions.
        var after = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });
        after.FlowVersion.Should().Be(Next(DesktopCyclePolicy.RootWorkflowId));
        await NextAsync(after, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == after.ElsaInstanceId)
            .Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowVersion == Next(DesktopCodingPolicy.WorkflowId));
    }

    [Test]
    public async Task A_run_pinned_to_a_version_that_needs_a_newer_cell_is_refused_untouched_and_resumes_on_one()
    {
        var start = await StartAsync(DesktopTriagePolicy.WorkflowId);
        await SetPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, "99");

        var refused = await Bridge(b => b.NextStepAsync(Next(start, "triage.mark"), default));
        refused.Ok.Should().BeFalse();
        refused.StatusCode.Should().Be(409);
        refused.Error.Should().Be("needs_newer_cell");
        refused.RequiredEngine.Should().Be(99);

        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(start.ElsaInstanceId);
            var state = await client.ExportStateAsync();
            state.Status.Should().Be(WorkflowStatus.Running, "the run is left suspended, not failed or deleted");
            state.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        }

        // A cell with that engine (simulated by lowering the pin) picks the run up where it was.
        await SetPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, BrainEngine.ApiVersion.ToString());
        var resumed = await Bridge(b => b.NextStepAsync(Next(start, "triage.mark"), default));
        resumed.Ok.Should().BeTrue(resumed.Error);
    }

    [Test]
    public async Task A_start_skips_a_published_version_this_cell_cannot_run()
    {
        await PublishNewVersionAsync(DesktopTriagePolicy.WorkflowId, Next(DesktopTriagePolicy.WorkflowId), requiresEngine: 99);

        var start = await StartAsync(DesktopTriagePolicy.WorkflowId);
        start.FlowVersion.Should().Be(Live(DesktopTriagePolicy.WorkflowId), "the newest version this engine can run");
    }

    [Test]
    public void The_release_manifest_lists_every_shipped_flow_version()
    {
        var manifest = BrainReleaseManifest.For(_provider.GetRequiredService<BrainCellOptions>());
        manifest.CellVersion.Should().Be("tamma-elsa@9.9.9");
        manifest.EngineVersion.Should().Be(BrainEngine.ApiVersion);
        manifest.ProtocolVersions.Should().Equal(BrainEngine.ProtocolVersions);
        manifest.Flows.Select(f => $"{f.FlowId}@{f.Version}").Should().BeEquivalentTo(BrainFlowCatalog.Embedded.Select(f => f.Key));
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>Publishes a new Elsa version of a seeded flow stamped as <paramref name="flowVersion"/>, as a later cell release would.</summary>
    private async Task PublishNewVersionAsync(string definitionId, string flowVersion, int? requiresEngine = null)
    {
        using var scope = _provider.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
        var draft = (await publisher.GetDraftAsync(definitionId, VersionOptions.Latest))!;
        // A new version gets its own properties (the in-memory store would otherwise share the dictionary).
        draft.CustomProperties = new Dictionary<string, object>(draft.CustomProperties);
        draft.CustomProperties[BrainFlowKeys.FlowVersion] = flowVersion;
        if (requiresEngine is { } engine) draft.CustomProperties[BrainFlowKeys.RequiresEngine] = engine.ToString();
        (await publisher.PublishAsync(draft)).Succeeded.Should().BeTrue();
    }

    private async Task SetPropertyAsync(string instanceId, string key, string value)
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        instance.WorkflowState.Properties[key] = value;
        await store.SaveAsync(instance);
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string workflowId, List<string>? labels = null)
    {
        var result = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(),
            WorkflowId = workflowId,
            Issue = new IssueContext { Title = "Add CSV export", Labels = labels ?? new() },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", RequestId = "msg-1", Origin = RunOrigin.Chat },
        }, default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
    {
        var result = await Bridge(b => b.NextStepAsync(Next(current, stage, receipt), default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellNextStepRequest Next(InternalCellDirectiveResponse current, string stage, StepReceipt? receipt = null) => new()
    {
        RunId = "run",
        Caller = Caller(),
        ElsaInstanceId = current.ElsaInstanceId,
        BookmarkToken = current.BookmarkToken,
        StepSeq = 1,
        StageId = stage,
        Receipt = receipt ?? new StepReceipt { Status = ReceiptStatus.Succeeded },
    };

    private async Task<List<ActiveRunDto>> ActiveRunsAsync()
    {
        var active = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        active.Ok.Should().BeTrue(active.Error);
        return active.Value!.Runs;
    }

    private static InternalCaller Caller()
        => new() { TenantId = Tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }
}
