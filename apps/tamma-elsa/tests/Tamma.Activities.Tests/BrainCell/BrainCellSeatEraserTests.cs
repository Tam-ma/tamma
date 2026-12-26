using System.Collections.Concurrent;
using System.Reflection;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.LlmCall;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>POST /seats/erase</c>: seat erasure, owner rows, backfill, second pass, and start exclusion.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSeatEraserTests
{
    private ServiceProvider _provider = null!;
    private FakeTimeProvider _clock = null!;
    private InMemorySeatErasureStore _seatStore = null!;
    private InMemoryRunClaimFence _claimFence = null!;
    private SeatErasureMetrics _metrics = null!;
    private ConcurrentDictionary<string, Exception> _readFaults = null!;
    private CapturingLogger<BrainCellSeatEraser> _eraserLogger = null!;
    private CapturingLogger<BrainCellSeatErasureMaintenanceService> _maintLogger = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        _seatStore = new InMemorySeatErasureStore(_clock, backfillDone: true);
        _claimFence = new InMemoryRunClaimFence(_clock);
        _metrics = new SeatErasureMetrics();
        _readFaults = new ConcurrentDictionary<string, Exception>(StringComparer.Ordinal);
        _eraserLogger = new CapturingLogger<BrainCellSeatEraser>();
        _maintLogger = new CapturingLogger<BrainCellSeatErasureMaintenanceService>();

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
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

        var storeDesc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
        services.Remove(storeDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowInstanceStore),
            sp =>
            {
                var inner = storeDesc switch
                {
                    { ImplementationInstance: IWorkflowInstanceStore i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowInstanceStore)f(sp),
                    { ImplementationType: { } t } => (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return FaultingWorkflowInstanceStore.Wrap(inner, _readFaults);
            },
            storeDesc.Lifetime));

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "desktop-cell-test",
            Key = new byte[32],
            PackVersion = "tamma-elsa@test",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<IRunClaimFence>(_claimFence);
        services.AddSingleton<ISeatErasureStore>(_seatStore);
        services.AddSingleton(_metrics);
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();

        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown()
    {
        _metrics.Dispose();
        await _provider.DisposeAsync();
    }

    [Test]
    public async Task Erase_DeletesTheSeatsRunsAndChildren_KeepsOtherSeatsAndTenants()
    {
        var (_, victimA) = await StartAsync("Victim A", seatId: "seat-1", tenantId: "tenant-a");
        var (victimBRunId, victimB) = await StartAsync("Victim fan-out", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        var spawned = await NextStepAsync(victimBRunId, victimB, seatId: "seat-1", tenantId: "tenant-a");
        var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);

        var (_, otherSeat) = await StartAsync("Colleague", seatId: "seat-2", tenantId: "tenant-a");
        var (_, otherTenant) = await StartAsync("Other tenant", seatId: "seat-1", tenantId: "tenant-b");

        var result = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);

        result.Ok.Should().BeTrue();
        result.Value!.Erased.Should().BeTrue();
        result.Value.Deleted.Should().Be(4);

        foreach (var id in new[] { victimA.ElsaInstanceId, victimB.ElsaInstanceId }.Concat(children.Select(c => c.ElsaInstanceId)))
        {
            (await FindInstanceAsync(id)).Should().BeNull();
            (await BookmarksForAsync(id)).Should().BeEmpty();
            var ownerRow = _seatStore.OwnersForTesting[id];
            ownerRow.ErasedAt.Should().NotBeNull();
            ownerRow.TenantId.Should().BeNull();
            ownerRow.SeatId.Should().BeNull();
        }

        (await FindInstanceAsync(otherSeat.ElsaInstanceId)).Should().NotBeNull();
        (await FindInstanceAsync(otherTenant.ElsaInstanceId)).Should().NotBeNull();
    }

    [Test]
    public async Task Erase_DeletesFinishedRunsToo()
    {
        var (runId, run) = await StartAsync("Done", seatId: "seat-1", tenantId: "tenant-a");
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var cancelled = await bridge.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId,
                Caller = Caller("tenant-a", "seat-1"),
                ElsaInstanceId = run.ElsaInstanceId,
            }, default);
            cancelled.Ok.Should().BeTrue();
        }

        var result = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        result.Ok.Should().BeTrue();
        result.Value!.Deleted.Should().Be(1);
        (await FindInstanceAsync(run.ElsaInstanceId)).Should().BeNull();
    }

    [Test]
    public async Task Erase_RejectsAnEmptySeat()
    {
        var result = await Eraser().EraseAsync(Caller("tenant-a", ""), default);
        result.Ok.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.Error.Should().Be("invalid_caller");
    }

    [Test]
    public async Task Erase_KilledBetweenBookmarkAndInstance_ForRootAndChild_DeletesAllByOwnerRow()
    {
        const string rootId = "root-half-written-1";
        const string childId = "child-half-written-1";
        await _seatStore.ReserveOwnerAsync(rootId, rootId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await _seatStore.ReserveOwnerAsync(childId, rootId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        // Simulate crash after bookmarks were written and before WorkflowInstances rows were saved.
        using (var scope = _provider.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            await bmStore.SaveAsync(new StoredBookmark { Id = "bm-root-1", WorkflowInstanceId = rootId, Name = "test", Hash = "h1" }, default);
            await bmStore.SaveAsync(new StoredBookmark { Id = "bm-child-1", WorkflowInstanceId = childId, Name = "test", Hash = "h2" }, default);
        }

        var res = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        res.Value!.Erased.Should().BeTrue();
        (await BookmarksForAsync(rootId)).Should().BeEmpty();
        (await BookmarksForAsync(childId)).Should().BeEmpty();
    }

    [Test]
    public async Task Start_AfterErase_IsRefusedUntilGraceExpires_AndOtherSeatsStartNormally()
    {
        await StartAsync("Before erase", seatId: "seat-1", tenantId: "tenant-a");

        var erased = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        erased.Ok.Should().BeTrue();

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var refused = await bridge.StartAsync(MakeStartRequest("After erase", seatId: "seat-1"), default);
            refused.Ok.Should().BeFalse();
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);

            var otherSeat = await bridge.StartAsync(MakeStartRequest("Other seat", seatId: "seat-2"), default);
            otherSeat.Ok.Should().BeTrue();
        }

        // Repeat erase renews the 65-minute grace window.
        _clock.Advance(TimeSpan.FromMinutes(40));
        (await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default)).Ok.Should().BeTrue();

        _clock.Advance(TimeSpan.FromMinutes(30)); // 70 min since first erase, 30 min since renewal.
        using (var scope = _provider.CreateScope())
        {
            var stillRefused = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                .StartAsync(MakeStartRequest("Still inside renewed grace", seatId: "seat-1"), default);
            stillRefused.StatusCode.Should().Be(400);
            stillRefused.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
        }

        // After the renewed grace expires, a new start for the seat succeeds.
        _clock.Advance(BrainCellSeatEraser.SeatEraseGrace + TimeSpan.FromSeconds(1));
        var (_, afterExpiry) = await StartAsync("After grace expiry", seatId: "seat-1", tenantId: "tenant-a");
        afterExpiry.ElsaInstanceId.Should().NotBeNullOrEmpty();
    }

    [Test]
    public async Task Erase_UnreadableRowOfThisSeat_DeletesImmediately_AndOtherSeatUntouched()
    {
        var (_, owned) = await StartAsync("Owned unreadable", seatId: "seat-1", tenantId: "tenant-a");
        var (_, other) = await StartAsync("Other unreadable", seatId: "seat-2", tenantId: "tenant-a");

        _readFaults[owned.ElsaInstanceId] = new System.Text.Json.JsonException("corrupt");
        _readFaults[other.ElsaInstanceId] = new System.Text.Json.JsonException("corrupt");

        // Owned unreadable row is deleted by id on the very first call; other seat's row does not block.
        var res = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        res.Value!.Erased.Should().BeTrue();
        res.Value.Deleted.Should().Be(1);

        _readFaults.Clear();
        (await FindInstanceAsync(owned.ElsaInstanceId)).Should().BeNull();
        (await FindInstanceAsync(other.ElsaInstanceId)).Should().NotBeNull();
    }

    [Test]
    public async Task Backfill_BlocksEraseUntilDone_RetriesTimeout_SkipsNonBrain_AndReportsUnknownOwnerOnce()
    {
        var (_, preRun) = await StartAsync("Existing run", seatId: "seat-1", tenantId: "tenant-a");
        var (_, unknownRun) = await StartAsync("Unknown owner run", seatId: "seat-9", tenantId: "tenant-z");

        // Fresh store with backfillDone: false simulates existing runs without owner rows.

        var preStore = new InMemorySeatErasureStore(_clock, backfillDone: false);
        var preEraser = new BrainCellSeatEraser(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _eraserLogger,
            preStore,
            _metrics);
        var maintCellA = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            preStore,
            _metrics,
            _clock,
            _maintLogger);
        var maintCellB = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            preStore,
            _metrics,
            _clock,
            _maintLogger);

        // Insert a non-Brain workflow instance ("create-issues").
        using (var scope = _provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = "non-brain-1",
                DefinitionId = "create-issues",
                DefinitionVersionId = "create-issues:v1",
                Version = 1,
                WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = "non-brain-1", DefinitionId = "create-issues" },
            }, default);
        }

        // Before backfill completes, erase answers 503 seat_busy.
        var beforeBackfill = await preEraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
        beforeBackfill.StatusCode.Should().Be(503);
        beforeBackfill.Error.Should().Be(BrainCellSeatEraser.BusyError);

        // Corrupt unknownRun before backfill starts, and inject a transient timeout on preRun first.
        _readFaults[unknownRun.ElsaInstanceId] = new System.Text.Json.JsonException("corrupt");
        _readFaults[preRun.ElsaInstanceId] = new TimeoutException("transient db timeout");

        // Transient timeout during backfill is NOT treated as unreadable: job returns false and retries.
        (await maintCellA.RunOwnerBackfillOnceAsync(default)).Should().BeFalse();
        preStore.OwnersForTesting.Should().NotContainKey(preRun.ElsaInstanceId);

        // Clear timeout; backfill completes on cell A and re-runs on cell B -> unknown owner reported ONCE total.
        _readFaults.TryRemove(preRun.ElsaInstanceId, out _);

        (await maintCellA.RunOwnerBackfillOnceAsync(default)).Should().BeTrue();
        // Repeat on cell B: already done, and even if re-run unknown owner is reported only ONCE total.
        preStore.ResetBackfillForTesting(CellPool.Desktop.ToWire());
        (await maintCellB.RunOwnerBackfillOnceAsync(default)).Should().BeTrue();

        preStore.OwnersForTesting.Should().ContainKey(preRun.ElsaInstanceId);
        preStore.OwnersForTesting.Should().NotContainKey("non-brain-1", "non-Brain definitions are skipped");
        _metrics.UnreadableUnknownOwnerCount.Should().Be(1, "unknown owner must be reported exactly once across cells");
        _maintLogger.Entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle(e =>
            e.EventId == BrainCellSeatEraser.UnreadableUnknownOwnerEventId
            && e.Message.Contains(unknownRun.ElsaInstanceId)
            && !e.Message.Contains("tenant-z")
            && !e.Message.Contains("seat-9"));

        // While the unknown-owner instance exists, erase refuses with 503 and never deletes it.
        for (var i = 0; i < 3; i++)
        {
            var blocked = await preEraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
            blocked.StatusCode.Should().Be(503);
            blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
        }
        _metrics.UnreadableUnknownOwnerCount.Should().Be(1);

        // Once the broken instance is removed, pruning clears the unknown-owner marker and erase succeeds.
        _readFaults.Clear();
        using (var scope = _provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .DeleteAsync(new WorkflowInstanceFilter { Id = unknownRun.ElsaInstanceId }, default);
        await maintCellA.RunSecondPassOnceAsync(default);

        var ok = await preEraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
        ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
        ok.Value!.Deleted.Should().Be(1);
        (await FindInstanceAsync("non-brain-1")).Should().NotBeNull();
    }

    [Test]
    public async Task SecondPass_RemovesLateWriteAfterGraceExpires_AndDeletesOwnerRow()
    {
        var (_, run) = await StartAsync("Late write test", seatId: "seat-1", tenantId: "tenant-a");
        var erased = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        erased.Ok.Should().BeTrue();
        _seatStore.OwnersForTesting.Should().ContainKey(run.ElsaInstanceId);

        // Simulate a late bookmark written for that instance id after erased: true.
        using (var scope = _provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
            {
                Id = "late-bm-1",
                WorkflowInstanceId = run.ElsaInstanceId,
                Name = "test",
                Hash = "h-late",
            }, default);
        }

        var maint = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _seatStore,
            _metrics,
            _clock,
            _maintLogger);

        // Before 65 min elapses, owner row stays for the second pass.
        _clock.Advance(TimeSpan.FromMinutes(30));
        await maint.RunSecondPassOnceAsync(default);
        _seatStore.OwnersForTesting.Should().ContainKey(run.ElsaInstanceId);

        // After 65 min, the second pass deletes the late row and removes the owner row.
        _clock.Advance(TimeSpan.FromMinutes(36));
        await maint.RunSecondPassOnceAsync(default);
        (await BookmarksForAsync(run.ElsaInstanceId)).Should().BeEmpty();
        _seatStore.OwnersForTesting.Should().NotContainKey(run.ElsaInstanceId);
    }

    [Test]
    public async Task Erase_WhenRowsRemainAfterFirstPass_ReturnsSeatBusyInsteadOfErased()
    {
        var (_, run) = await StartAsync("Lingering row", seatId: "seat-1", tenantId: "tenant-a");

        // Wrap store so AnyInstanceRowsExistAsync reports a remaining row after step (d).
        var lingering = new LingeringRowsStore(_seatStore);
        var eraser = new BrainCellSeatEraser(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _eraserLogger,
            lingering,
            _metrics);

        var res = await eraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);
        _seatStore.OwnersForTesting[run.ElsaInstanceId].ErasedAt.Should().BeNull(
            "owner row must not be marked erased when verification check finds remaining rows");
    }

    [Test]
    public async Task Erase_FencesRunningWork_AndContinueAfterEraseCreatesNothing()
    {
        var (runId, run) = await StartAsync("Live run", seatId: "seat-1", tenantId: "tenant-a");
        var priorClaim = (await _claimFence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, default))!;

        var erased = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        erased.Ok.Should().BeTrue();

        (await _claimFence.IsCurrentAsync(run.ElsaInstanceId, priorClaim.Generation, default)).Should().BeFalse();

        using var scope = _provider.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var cont = await bridge.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = run.ElsaInstanceId,
        }, default);
        cont.Ok.Should().BeFalse();
        cont.StatusCode.Should().Be(404);
    }

    [Test]
    public void Startup_CellOffHasNoStore_AndCellOnWithoutStoreThrows()
    {
        // Cell off: no ISeatErasureStore registered, validation succeeds without throwing.
        IServiceCollection offServices = new ServiceCollection();
        offServices.AddLogging();
        var offOpts = offServices.AddBrainCell(new ConfigurationBuilder().Build());
        offOpts.Enabled.Should().BeFalse();
        using (var offSp = offServices.BuildServiceProvider())
        {
            offSp.GetService<ISeatErasureStore>().Should().BeNull();
            FluentActions.Invoking(() => BrainCellEndpoints.ValidateSeatErasureStoreConfigured(offSp, offOpts))
                .Should().NotThrow();
        }

        // Cell on without a configured store: startup validation throws (no silent in-memory fallback).
        IServiceCollection onServices = new ServiceCollection();
        onServices.AddLogging();
        var onConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BrainCell:Pool"] = "desktop",
            ["BrainCell:CellId"] = "cell-1",
            ["BrainCell:Key"] = Convert.ToBase64String(new byte[32]),
        }).Build();
        var onOpts = onServices.AddBrainCell(onConfig);
        onOpts.Enabled.Should().BeTrue();
        using var onSp = onServices.BuildServiceProvider();
        onSp.GetService<ISeatErasureStore>().Should().BeNull();
        FluentActions.Invoking(() => BrainCellEndpoints.ValidateSeatErasureStoreConfigured(onSp, onOpts))
            .Should().Throw<InvalidOperationException>();
    }

    [Test]
    public async Task Retention_LocksParentsBeforeGrandchildren_AndRemovesOwnerRowsLast()
    {
        var lockOrder = new List<string>();
        var recordingLock = new RecordingLockProvider(lockOrder);

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
        });
        var seatStore = new InMemorySeatErasureStore(_clock);
        var opts = new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "c1", Key = new byte[32], PackVersion = "t" };
        services.AddSingleton(opts);
        services.AddSingleton<IDistributedLockProvider>(recordingLock);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton<DesktopCellRetentionMetrics>();

        await using var sp = services.BuildServiceProvider();
        const string rootId = "z-root";
        const string childId = "m-child";
        const string grandChildId = "a-grandchild";

        var old = _clock.GetUtcNow().AddHours(-100);
        using (var scope = sp.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            foreach (var (id, parent) in new[] { (rootId, (string?)null), (childId, rootId), (grandChildId, childId) })
            {
                await seatStore.ReserveOwnerAsync(id, rootId, CellPool.Desktop.ToWire(), "t1", "s1", TimeSpan.FromSeconds(5), default);
                await store.SaveAsync(new WorkflowInstance
                {
                    Id = id,
                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                    DefinitionVersionId = "v1",
                    ParentWorkflowInstanceId = parent,
                    CreatedAt = old,
                    UpdatedAt = old,
                    WorkflowState = new Elsa.Workflows.State.WorkflowState
                    {
                        Id = id,
                        DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        Properties = new Dictionary<string, object>
                        {
                            [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                            [ElsaBrainCellBridgeService.PropTenant] = "t1",
                            [ElsaBrainCellBridgeService.PropSeat] = "s1",
                        },
                    },
                }, default);
            }
        }

        var retention = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            opts,
            _clock,
            sp.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        var deleted = await retention.SweepOnceAsync(default);
        deleted.Should().Be(3);

        // Root -> child -> grandchild, even though "a-grandchild" sorts before "m-child".
        lockOrder.Should().Equal(
            WorkflowInstanceLock.KeyForInstance(rootId),
            WorkflowInstanceLock.KeyForInstance(childId),
            WorkflowInstanceLock.KeyForInstance(grandChildId));
        seatStore.OwnersForTesting.Should().BeEmpty("normal delete removes owner rows last");
    }

    [Test]
    public void Wire_RequestAndResponse_UseTheProtocolNames()
    {
        var json = """{"caller":{"tenant_id":"t1","seat_id":"s1","seat_tier":"pro","pool":"desktop"}}""";
        var req = BrainCellWire.Deserialize<InternalCellEraseSeatRequest>(json);
        req.Caller.TenantId.Should().Be("t1");
        req.Caller.SeatId.Should().Be("s1");

        var resp = BrainCellWire.Serialize(new EraseSeatResponse { Deleted = 3 });
        resp.Should().Contain("\"erased\":true");
        resp.Should().Contain("\"deleted\":3");
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private BrainCellSeatEraser Eraser() => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        _provider.GetRequiredService<BrainCellOptions>(),
        _eraserLogger,
        _seatStore,
        _metrics);

    private static InternalCaller Caller(string tenantId, string seatId) => new()
    {
        TenantId = tenantId,
        SeatId = seatId,
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static InternalCellStartRequest MakeStartRequest(
        string title, string seatId, string tenantId = "tenant-a", List<string>? labels = null) => new()
    {
        RunId = $"run-{Guid.NewGuid():N}",
        Caller = Caller(tenantId, seatId),
        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
        Issue = new IssueContext
        {
            Title = title,
            Summary = "s",
            Labels = labels ?? new List<string> { "docs" },
            Language = "csharp",
        },
        ProtocolVersion = "v2",
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
    };

    private async Task<(string RunId, InternalCellDirectiveResponse Resp)> StartAsync(
        string title, string seatId, string tenantId, List<string>? labels = null)
    {
        var req = MakeStartRequest(title, seatId, tenantId, labels);
        using var scope = _provider.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var res = await bridge.StartAsync(req, default);
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return (req.RunId, res.Value!);
    }

    private async Task<InternalCellDirectiveResponse> NextStepAsync(
        string runId, InternalCellDirectiveResponse current, string seatId, string tenantId)
    {
        using var scope = _provider.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var res = await bridge.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller(tenantId, seatId),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
            },
        }, default);
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private async Task<WorkflowInstance?> FindInstanceAsync(string id)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = id });
    }

    private async Task<IReadOnlyList<StoredBookmark>> BookmarksForAsync(string id)
    {
        using var scope = _provider.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = id })).ToList();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, EventId EventId, string Message);
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue(new Entry(logLevel, eventId, formatter(state, exception)));
    }

    private sealed class RecordingLockProvider(List<string> acquired) : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new RecordingLock(name, acquired);

        private sealed class RecordingLock(string name, List<string> acquired) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                lock (acquired) acquired.Add(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle>(new Handle());
            }
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => Acquire(timeout, cancellationToken);
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                lock (acquired) acquired.Add(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle?>(new Handle());
            }

            private sealed class Handle : IDistributedSynchronizationHandle
            {
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }

    private class FaultingWorkflowInstanceStore : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private ConcurrentDictionary<string, Exception> _faults = null!;

        public static IWorkflowInstanceStore Wrap(
            IWorkflowInstanceStore inner, ConcurrentDictionary<string, Exception> faults)
        {
            var proxy = Create<IWorkflowInstanceStore, FaultingWorkflowInstanceStore>();
            var impl = (FaultingWorkflowInstanceStore)(object)proxy;
            impl._inner = inner;
            impl._faults = faults;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowInstanceStore.FindAsync)
                && args is [WorkflowInstanceFilter { Id: { } id }, ..]
                && _faults.TryGetValue(id, out var ex))
            {
                return targetMethod.ReturnType == typeof(ValueTask<WorkflowInstance?>)
                    ? ValueTask.FromException<WorkflowInstance?>(ex)
                    : Task.FromException<WorkflowInstance?>(ex);
            }
            return targetMethod!.Invoke(_inner, args);
        }
    }

    private sealed class LingeringRowsStore(ISeatErasureStore inner) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
            => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct);
        public Task VerifySeatWriteInTransactionAsync(System.Data.Common.DbConnection? connection, System.Data.Common.DbTransaction? transaction, SeatWriteLease lease, CancellationToken ct)
            => inner.VerifySeatWriteInTransactionAsync(connection, transaction, lease, ct);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> ListSeatInstanceIdsAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.ListSeatInstanceIdsAsync(pool, tenantId, seatId, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool bumpClaims, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null) => inner.DeleteInstancesByIdsAsync(instanceIds, bumpClaims, deleteOwnerRows, ct, services);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null) => Task.FromResult(true);
        public Task MarkOwnersErasedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.MarkOwnersErasedAsync(instanceIds, ct);
        public Task<IReadOnlyList<string>> ListErasedOwnerIdsBeforeAsync(DateTimeOffset erasedBefore, int limit, CancellationToken ct) => inner.ListErasedOwnerIdsBeforeAsync(erasedBefore, limit, ct);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
        public Task<bool> IsOwnerBackfillDoneAsync(string pool, CancellationToken ct) => inner.IsOwnerBackfillDoneAsync(pool, ct);
        public Task MarkOwnerBackfillDoneAsync(string pool, CancellationToken ct) => inner.MarkOwnerBackfillDoneAsync(pool, ct);
        public Task<IReadOnlyList<UnownedInstanceRow>> ListUnownedInstancesBatchAsync(string? afterId, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.ListUnownedInstancesBatchAsync(afterId, limit, ct, services);
        public Task BackfillOwnerRowAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, CancellationToken ct) => inner.BackfillOwnerRowAsync(instanceId, rootId, pool, tenantId, seatId, ct);
        public Task<bool> RecordUnknownOwnerOnceAsync(string instanceId, string pool, CancellationToken ct) => inner.RecordUnknownOwnerOnceAsync(instanceId, pool, ct);
        public Task<bool> HasUnresolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null) => inner.HasUnresolvedUnknownOwnersAsync(pool, ct, services);
        public Task<int> PruneResolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null) => inner.PruneResolvedUnknownOwnersAsync(pool, ct, services);
    }
}
