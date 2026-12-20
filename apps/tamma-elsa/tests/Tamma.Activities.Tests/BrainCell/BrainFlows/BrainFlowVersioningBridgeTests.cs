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
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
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
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task The_seeder_stamps_every_row_with_its_file_version_and_engine()
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        foreach (var file in BrainFlowCatalog.Embedded.Where(f => f.RunsIn(CellPool.Desktop)))
        {
            var row = (await store.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = file.FlowId })).Single();
            WorkflowSeeder.FlowVersionOf(row).Should().Be(file.Version.ToString());
            WorkflowSeeder.ReadCustomString(row.CustomProperties, BrainFlowKeys.RequiresEngine).Should().Be(file.RequiresEngine.ToString());
        }
    }

    [Test]
    public async Task The_seeder_loads_every_version_never_republishes_an_older_one_and_skips_versions_for_a_newer_engine()
    {
        var v100 = BrainFlowCatalog.Latest(DesktopTriagePolicy.WorkflowId);
        var v110 = Variant(v100, "1.1.0", elsaVersion: 2, engine: 1);
        var v200 = Variant(v100, "2.0.0", elsaVersion: 3, engine: 99);

        await SeedAsync(v100, v110, v200);
        (await VersionsInStoreAsync(DesktopTriagePolicy.WorkflowId)).Should().Equal("1.0.0", "1.1.0");

        // An older cell (it ships only 1.0.0) restarts: the newer version stays live, nothing is republished.
        await SeedAsync(v100);
        (await VersionsInStoreAsync(DesktopTriagePolicy.WorkflowId)).Should().Equal("1.0.0", "1.1.0");
        (await StartAsync(DesktopTriagePolicy.WorkflowId)).FlowVersion.Should().Be("1.1.0");
    }

    private static BrainFlowFile Variant(BrainFlowFile file, string version, int elsaVersion, int engine)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(file.Json)!.AsObject();
        json["version"] = elsaVersion;
        json["requires"]!["engine"] = $">={engine}";
        json["customProperties"]![BrainFlowKeys.FlowVersion] = version;
        return BrainFlowCatalog.Parse(json.ToJsonString(), $"{file.FlowId}/{version}.json");
    }

    private async Task SeedAsync(params BrainFlowFile[] versions)
    {
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        await new WorkflowSeeder(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IConfiguration>(),
                NullLogger<WorkflowSeeder>.Instance, sp.GetRequiredService<BrainCellOptions>(), sp.GetRequiredService<WorkflowSeedReadiness>())
            .SeedFlowVersionsAsync(versions, sp, sp.GetRequiredService<IActivitySerializer>(), sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<IWorkflowDefinitionPublisher>(), force: false, default);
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
        start.FlowVersion.Should().Be("1.0.0");

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        events.Ok.Should().BeTrue(events.Error);
        events.Value!.FlowId.Should().Be(DesktopTriagePolicy.WorkflowId);
        events.Value.FlowVersion.Should().Be("1.0.0");
        events.Value.Events.Should().NotBeEmpty().And.OnlyContain(e => e.FlowVersion == "1.0.0" && e.FlowId == DesktopTriagePolicy.WorkflowId);

        var active = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        active.Value!.Runs.Should().ContainSingle().Which.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task A_run_keeps_its_version_and_its_sub_flow_pins_after_a_newer_version_is_published()
    {
        var before = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });

        await PublishNewVersionAsync(DesktopCodingPolicy.WorkflowId, "1.1.0");
        await PublishNewVersionAsync(DesktopCyclePolicy.RootWorkflowId, "1.1.0");

        // The run started before the publish spawns children on the sub-flow version it pinned.
        var spawn = await NextAsync(before, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
        spawn.FlowVersion.Should().Be("1.0.0");
        var run = (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == before.ElsaInstanceId);
        run.Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowId == DesktopCodingPolicy.WorkflowId && c.FlowVersion == "1.0.0");

        // A run started now takes the new versions.
        var after = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });
        after.FlowVersion.Should().Be("1.1.0");
        await NextAsync(after, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == after.ElsaInstanceId)
            .Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowVersion == "1.1.0");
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
        await PublishNewVersionAsync(DesktopTriagePolicy.WorkflowId, "1.1.0", requiresEngine: 99);

        var start = await StartAsync(DesktopTriagePolicy.WorkflowId);
        start.FlowVersion.Should().Be("1.0.0", "the newest version this engine can run");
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
