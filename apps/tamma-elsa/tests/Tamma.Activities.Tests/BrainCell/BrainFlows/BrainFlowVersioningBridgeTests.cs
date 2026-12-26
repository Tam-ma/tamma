using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;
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
/// Flow versions over the real bridge on the real Elsa runtime, seeded from the made-up
/// sample flows by the real seeder: runs report and keep their flow version, sub-flows are pinned when
/// the parent starts, and a run pinned to a version that needs a newer engine is left untouched.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainFlowVersioningBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";

    private const string Live = "1.0.0";
    private const string Newer = "1.1.0";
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
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);

        await SampleFlowCell.SeedAsync(_provider);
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
        foreach (var file in SampleFlowCell.Flows)
        {
            var rows = await store.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = file.FlowId });
            var row = rows.Single(r => WorkflowSeeder.FlowVersionOf(r) == file.Version.ToString());
            WorkflowSeeder.ReadCustomString(row.CustomProperties, BrainFlowKeys.RequiresEngine).Should().Be(file.RequiresEngine.ToString());
        }
    }

    [Test]
    public async Task A_start_never_runs_an_unpublished_studio_draft()
    {
        using (var scope = _provider.CreateScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var draft = (await publisher.GetDraftAsync(DesktopTriagePolicy.WorkflowId, VersionOptions.Latest))!;
            draft.CustomProperties = new Dictionary<string, object>(draft.CustomProperties);
            draft.CustomProperties[BrainFlowKeys.FlowVersion] = Newer;
            await publisher.SaveDraftAsync(draft);
        }
        (await VersionsInStoreAsync(DesktopTriagePolicy.WorkflowId)).Should().Contain(Newer, "the draft is stored");

        (await StartAsync(DesktopTriagePolicy.WorkflowId)).FlowVersion.Should().Be(Live);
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

    private static BrainFlowFile Variant(BrainFlowFile file, string version, int elsaVersion, int engine, string? flowchartMode = null)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(file.Json)!.AsObject();
        json["version"] = elsaVersion;
        json["requires"]!["engine"] = $">={engine}";
        var props = json["customProperties"]!.AsObject();
        props[BrainFlowKeys.FlowVersion] = version;
        if (flowchartMode is not null) props[BrainFlowKeys.FlowchartExecutionMode] = flowchartMode;
        else props.Remove(BrainFlowKeys.FlowchartExecutionMode);
        return BrainFlowCatalog.Parse(json.ToJsonString(), $"{file.FlowId}/{version}.json");
    }

    [Test]
    public async Task Flowchart_execution_mode_switches_from_unmarked_to_marked_and_back_to_unmarked()
    {
        // v1.0.0 (unmarked) -> CounterBased
        var v1Run = await StartAsync(DesktopTriagePolicy.WorkflowId);
        await AssertExecutionModeAsync(v1Run.ElsaInstanceId, expectTokenBased: false);

        // v1.1.0 (marked TokenBased) -> stamps Flowchart:ExecutionMode from file, runs TokenBased
        var v2File = Variant(SampleFlowCell.Flow(DesktopTriagePolicy.WorkflowId), Newer, elsaVersion: 2, engine: 1, flowchartMode: "TokenBased");
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Append(v2File).ToArray());

        var v2Run = await StartAsync(DesktopTriagePolicy.WorkflowId);
        v2Run.FlowVersion.Should().Be(Newer);
        await AssertExecutionModeAsync(v2Run.ElsaInstanceId, expectTokenBased: true);

        // v1.2.0 (unmarked again) -> explicitly removes Flowchart:ExecutionMode (does NOT inherit from v1.1.0)
        const string v3 = "1.2.0";
        var v3File = Variant(SampleFlowCell.Flow(DesktopTriagePolicy.WorkflowId), v3, elsaVersion: 3, engine: 1, flowchartMode: null);
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Concat([v2File, v3File]).ToArray());

        using (var scope = _provider.CreateScope())
        {
            var rows = (await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>()
                .FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = DesktopTriagePolicy.WorkflowId })).ToList();
            WorkflowSeeder.ReadCustomString(rows.Single(r => WorkflowSeeder.FlowVersionOf(r) == Live).CustomProperties, BrainFlowKeys.FlowchartExecutionMode).Should().BeNull();
            WorkflowSeeder.ReadCustomString(rows.Single(r => WorkflowSeeder.FlowVersionOf(r) == Newer).CustomProperties, BrainFlowKeys.FlowchartExecutionMode).Should().Be("TokenBased");
            WorkflowSeeder.ReadCustomString(rows.Single(r => WorkflowSeeder.FlowVersionOf(r) == v3).CustomProperties, BrainFlowKeys.FlowchartExecutionMode).Should().BeNull();
        }

        var v3Run = await StartAsync(DesktopTriagePolicy.WorkflowId);
        v3Run.FlowVersion.Should().Be(v3);
        await AssertExecutionModeAsync(v3Run.ElsaInstanceId, expectTokenBased: false);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Parent_and_child_with_different_flowchart_modes_each_run_their_own_mode(bool parentToken, bool childToken)
    {
        var parentFile = Variant(SampleFlowCell.Flow(DesktopCyclePolicy.RootWorkflowId), Newer, elsaVersion: 2, engine: 1,
            flowchartMode: parentToken ? "TokenBased" : null);
        var childFile = Variant(SampleFlowCell.Flow(DesktopCodingPolicy.WorkflowId), Newer, elsaVersion: 2, engine: 1,
            flowchartMode: childToken ? "TokenBased" : null);
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Concat([parentFile, childFile]).ToArray());

        var parent = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });
        parent.FlowVersion.Should().Be(Newer);
        await AssertExecutionModeAsync(parent.ElsaInstanceId, expectTokenBased: parentToken);

        var spawn = await NextAsync(parent, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
        var children = (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == parent.ElsaInstanceId).Children;
        children.Should().NotBeEmpty();
        foreach (var child in children)
        {
            child.FlowVersion.Should().Be(Newer);
            await AssertExecutionModeAsync(child.ElsaInstanceId, expectTokenBased: childToken);
        }
    }

    private async Task AssertExecutionModeAsync(string instanceId, bool expectTokenBased)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        var state = await client.ExportStateAsync();
        if (expectTokenBased)
        {
            state.Properties.Should().ContainKey(Flowchart.ExecutionModePropertyKey)
                .WhoseValue!.ToString().Should().Be("TokenBased");
            state.ActivityExecutionContexts.Should().Contain(c => c.Properties.ContainsKey("Flowchart.Tokens"));
            state.ActivityExecutionContexts.Should().NotContain(c => c.Properties.ContainsKey("FlowScope"));
        }
        else
        {
            state.Properties.Should().NotContainKey(Flowchart.ExecutionModePropertyKey);
            state.ActivityExecutionContexts.Should().Contain(c => c.Properties.ContainsKey("FlowScope"));
            state.ActivityExecutionContexts.Should().NotContain(c => c.Properties.ContainsKey("Flowchart.Tokens"));
        }
    }

    /// <summary>The cell takes a new set: the sample flows plus a newer version of each of <paramref name="flowIds"/>.</summary>
    private Task SwitchAsync(int engine, params string[] flowIds)
        => SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows
            .Concat(flowIds.Select(id => Variant(SampleFlowCell.Flow(id), Newer, elsaVersion: 2, engine))).ToArray());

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
        start.FlowVersion.Should().Be(Live);

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        events.Ok.Should().BeTrue(events.Error);
        events.Value!.FlowId.Should().Be(DesktopTriagePolicy.WorkflowId);
        events.Value.FlowVersion.Should().Be(Live);
        events.Value.Events.Should().NotBeEmpty().And.OnlyContain(e => e.FlowVersion == Live && e.FlowId == DesktopTriagePolicy.WorkflowId);

        var active = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        active.Value!.Runs.Should().ContainSingle().Which.FlowVersion.Should().Be(Live);
    }

    [Test]
    public async Task A_run_keeps_its_version_and_its_sub_flow_pins_after_a_newer_version_is_published()
    {
        var before = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });

        await SwitchAsync(engine: 1, DesktopCodingPolicy.WorkflowId, DesktopCyclePolicy.RootWorkflowId);

        // The run started before the publish spawns children on the sub-flow version it pinned.
        var spawn = await NextAsync(before, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
        spawn.FlowVersion.Should().Be(Live);
        var run = (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == before.ElsaInstanceId);
        run.Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowId == DesktopCodingPolicy.WorkflowId && c.FlowVersion == Live);

        // A run started now takes the new versions.
        var after = await StartAsync(DesktopCyclePolicy.RootWorkflowId, labels: new() { "fanout:2" });
        after.FlowVersion.Should().Be(Newer);
        await NextAsync(after, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        (await ActiveRunsAsync()).Single(r => r.ElsaInstanceId == after.ElsaInstanceId)
            .Children.Should().HaveCount(2).And.OnlyContain(c => c.FlowVersion == Newer);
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
    public async Task A_start_skips_a_version_this_cell_cannot_run()
    {
        await SwitchAsync(engine: 99, DesktopTriagePolicy.WorkflowId);

        var start = await StartAsync(DesktopTriagePolicy.WorkflowId);
        start.FlowVersion.Should().Be(Live, "the newest version this engine can run");
    }

    [Test]
    public void The_release_manifest_lists_every_flow_version_in_use()
    {
        var manifest = BrainReleaseManifest.For(
            _provider.GetRequiredService<BrainCellOptions>(), _provider.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>());
        manifest.CellVersion.Should().Be("tamma-elsa@9.9.9");
        manifest.EngineVersion.Should().Be(BrainEngine.ApiVersion);
        manifest.ProtocolVersions.Should().Equal(BrainEngine.ProtocolVersions);
        manifest.Flows.Select(f => $"{f.FlowId}@{f.Version}").Should().BeEquivalentTo(SampleFlowCell.Flows.Select(f => f.Key));
    }

    // ── helpers ─────────────────────────────────────────────────────────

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
