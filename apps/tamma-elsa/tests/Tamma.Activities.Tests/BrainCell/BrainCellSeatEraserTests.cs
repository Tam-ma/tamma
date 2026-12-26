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
using Microsoft.AspNetCore.Http.HttpResults;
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

/// <summary><c>POST /seats/erase</c>: seat erasure, owner rows, trigger checks, second pass, and start exclusion.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSeatEraserTests
{
    private ServiceProvider _provider = null!;
    private FakeTimeProvider _clock = null!;
    private InMemorySeatErasureStore _seatStore = null!;
    private InMemoryRunClaimFence _claimFence = null!;
    private ConcurrentDictionary<string, Exception> _readFaults = null!;
    private CapturingLogger<BrainCellSeatEraser> _eraserLogger = null!;
    private CapturingLogger<BrainCellSeatErasureMaintenanceService> _maintLogger = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        _seatStore = new InMemorySeatErasureStore(_clock);
        _claimFence = new InMemoryRunClaimFence(_clock);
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
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();

        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _provider.DisposeAsync();
    }

    [Test]
    public async Task Erase_DeletesTheSeatsRunsChildrenAndClaims_KeepsOtherSeatsAndTenants()
    {
        var (_, victimA) = await StartAsync("Victim A", seatId: "seat-1", tenantId: "tenant-a");
        var (victimBRunId, victimB) = await StartAsync("Victim fan-out", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        var spawned = await NextStepAsync(victimBRunId, victimB, seatId: "seat-1", tenantId: "tenant-a");
        var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);

        // Acquire claims on victim runs so claim deletion is exercised too.
        await _claimFence.AcquireAsync(victimA.ElsaInstanceId, createIfMissing: true, default);
        await _claimFence.AcquireAsync(victimB.ElsaInstanceId, createIfMissing: true, default);

        var (_, otherSeat) = await StartAsync("Colleague", seatId: "seat-2", tenantId: "tenant-a");
        var (_, otherTenant) = await StartAsync("Other tenant", seatId: "seat-1", tenantId: "tenant-b");

        var result = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);

        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        result.Value!.Erased.Should().BeTrue();
        result.Value.Deleted.Should().Be(4);

        foreach (var id in new[] { victimA.ElsaInstanceId, victimB.ElsaInstanceId }.Concat(children.Select(c => c.ElsaInstanceId)))
        {
            (await FindInstanceAsync(id)).Should().BeNull();
            (await BookmarksForAsync(id)).Should().BeEmpty();
            _claimFence.Contains(id).Should().BeFalse("erasure must delete claim rows too");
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
    public async Task Erase_RejectsBlankSeatOrTenant()
    {
        var emptySeat = await Eraser().EraseAsync(Caller("tenant-a", ""), default);
        emptySeat.Ok.Should().BeFalse();
        emptySeat.StatusCode.Should().Be(400);
        emptySeat.Error.Should().Be("invalid_caller");

        var emptyTenant = await Eraser().EraseAsync(Caller("  ", "seat-1"), default);
        emptyTenant.Ok.Should().BeFalse();
        emptyTenant.StatusCode.Should().Be(400);
        emptyTenant.Error.Should().Be("invalid_caller");
    }

    [Test]
    public async Task Start_RejectsBlankSeatOrTenant_AndMissingStoreThrows()
    {
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var blankSeat = await bridge.StartAsync(MakeStartRequest("Blank seat", seatId: ""), default);
            blankSeat.StatusCode.Should().Be(400);
            blankSeat.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);

            var blankTenant = await bridge.StartAsync(MakeStartRequest("Blank tenant", seatId: "seat-1", tenantId: " "), default);
            blankTenant.StatusCode.Should().Be(400);
            blankTenant.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
        }

        // Missing ISeatErasureStore fails closed instead of silently skipping owner reservation.
        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var misconfiguredBridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IWorkflowInstanceStore>(),
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                seatErasureStore: null);

            await FluentActions.Awaiting(() =>
                    misconfiguredBridge.StartAsync(MakeStartRequest("No store", seatId: "seat-1"), default))
                .Should().ThrowAsync<InvalidOperationException>();
        }
    }

    [Test]
    public async Task ReserveOwner_AllowsIdempotentMatch_RefusesErasedAndConflictingOwners()
    {
        var pool = CellPool.Desktop.ToWire();
        await _seatStore.ReserveOwnerAsync("inst-1", "inst-1", pool, "t1", "s1", TimeSpan.FromSeconds(5), default);

        // Exact same active owner + root succeeds idempotently.
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "inst-1", pool, "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().NotThrowAsync();

        // Different seat, tenant, pool, or root conflicts.
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "inst-1", pool, "t1", "s2", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "inst-1", pool, "t2", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "other-root", pool, "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "inst-1", "saas", "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();

        // Blank identifiers are rejected.
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-2", "inst-2", "", "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();

        // Once erased, reserving the same instance id is refused with SeatErasedException.
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("inst-1", "inst-1", pool, "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatErasedException>();
    }

    [Test]
    public async Task CleanupHalfStartedChild_ValidatesOwnerParentAndDefinition_RefusesMismatch()
    {
        var pool = CellPool.Desktop.ToWire();
        const string rootId = "root-1";
        const string parentId = "parent-1";
        const string childId = "child-half-1";
        const string defId = "desktop-coding-cycle";

        await _seatStore.ReserveOwnerAsync(childId, rootId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        using (var scope = _provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = childId,
                DefinitionId = defId,
                DefinitionVersionId = "v1",
                ParentWorkflowInstanceId = parentId,
                WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = childId, DefinitionId = defId },
            }, default);
        }

        // Wrong seat, wrong parent, wrong definition, or wrong root must refuse without deleting.
        await FluentActions.Awaiting(() =>
                _seatStore.CleanupHalfStartedChildAsync(childId, parentId, rootId, defId, pool, "t1", "s2", TimeSpan.FromSeconds(5), default, _provider))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        await FluentActions.Awaiting(() =>
                _seatStore.CleanupHalfStartedChildAsync(childId, "other-parent", rootId, defId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        await FluentActions.Awaiting(() =>
                _seatStore.CleanupHalfStartedChildAsync(childId, parentId, rootId, "other-def", pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider))
            .Should().ThrowAsync<SeatOwnerConflictException>();
        (await FindInstanceAsync(childId)).Should().NotBeNull("mismatched cleanup must leave child intact");

        // Exact match deletes the half-started child while keeping the owner row for the retry.
        await _seatStore.CleanupHalfStartedChildAsync(childId, parentId, rootId, defId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider);
        (await FindInstanceAsync(childId)).Should().BeNull();
        _seatStore.OwnersForTesting.Should().ContainKey(childId);

        // Once erased, cleanup refuses with SeatErasedException.
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        await FluentActions.Awaiting(() =>
                _seatStore.CleanupHalfStartedChildAsync(childId, parentId, rootId, defId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider))
            .Should().ThrowAsync<SeatErasedException>();
    }

    [Test]
    public async Task Erase_KilledBetweenBookmarkAndInstance_ForRootAndChild_DeletesAllByOwnerRow()
    {
        const string rootId = "root-half-written-1";
        const string childId = "child-half-written-1";
        await _seatStore.ReserveOwnerAsync(rootId, rootId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await _seatStore.ReserveOwnerAsync(childId, rootId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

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

        var res = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        res.Value!.Erased.Should().BeTrue();
        res.Value.Deleted.Should().Be(1);

        _readFaults.Clear();
        (await FindInstanceAsync(owned.ElsaInstanceId)).Should().BeNull();
        (await FindInstanceAsync(other.ElsaInstanceId)).Should().NotBeNull();
    }

    [Test]
    public async Task SecondPass_KeepsErasedOwnersFor24Hours_MovesWindowOnRepeat_AndScopesByPool()
    {
        var (_, run) = await StartAsync("24h test", seatId: "seat-1", tenantId: "tenant-a");
        await _seatStore.ReserveOwnerAsync("saas-other-pool", "saas-other-pool", CellPool.Saas.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Saas.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        (await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default)).Ok.Should().BeTrue();
        var firstErasedAt = _seatStore.OwnersForTesting[run.ElsaInstanceId].ErasedAt!.Value;

        // Advance 20 hours and repeat erase: erased_at moves forward to NOW.
        _clock.Advance(TimeSpan.FromHours(20));
        (await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default)).Ok.Should().BeTrue();
        var renewedErasedAt = _seatStore.OwnersForTesting[run.ElsaInstanceId].ErasedAt!.Value;
        renewedErasedAt.Should().BeAfter(firstErasedAt);

        var maint = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _seatStore,
            _clock,
            _maintLogger);

        // At 23h59m after the renewed erase, owner row is still kept.
        _clock.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        await maint.RunSecondPassOnceAsync(default);
        _seatStore.OwnersForTesting.Should().ContainKey(run.ElsaInstanceId);

        // Past 24h after the renewed erase, Desktop second pass removes the Desktop owner row
        // and leaves the SaaS pool's erased owner row untouched.
        _clock.Advance(TimeSpan.FromMinutes(2));
        await maint.RunSecondPassOnceAsync(default);
        _seatStore.OwnersForTesting.Should().NotContainKey(run.ElsaInstanceId);
        _seatStore.OwnersForTesting.Should().ContainKey("saas-other-pool", "second pass must only touch its own pool");
    }

    [Test]
    public async Task TriggersUnhealthy_BlocksEraseWith503_AndHealthEndpointReturns503()
    {
        _seatStore.TriggersHealthy = false;

        var res = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);

        var readiness = _provider.GetRequiredService<WorkflowSeedReadiness>();
        readiness.MarkReady();
        var health = (JsonHttpResult<Dictionary<string, object?>>)BrainCellEndpoints.Health(
            _provider.GetRequiredService<BrainCellOptions>(),
            _provider.GetRequiredService<BrainFlowStoreState>(),
            readiness,
            _seatStore);
        health.StatusCode.Should().Be(503);
    }

    [Test]
    public async Task UnownedBrainRun_LogsCountOnlyAtStartupAndBlocksErase_NonBrainIgnored()
    {
        // Insert a non-Brain workflow instance ("create-issues") without an owner row: must NOT block.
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

        var maint = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _seatStore,
            _clock,
            _maintLogger);
        (await maint.CheckUnownedBrainInstancesAtStartupAsync(default)).Should().Be(0);
        (await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default)).Ok.Should().BeTrue();

        // Insert a Brain workflow instance without an owner row: logs ONE line with count only, and erase returns 503.
        const string unownedId = "unowned-brain-instance-xyz";
        using (var scope = _provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = unownedId,
                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                DefinitionVersionId = "v1",
                Version = 1,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = unownedId,
                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = "secret-tenant-xyz",
                        [ElsaBrainCellBridgeService.PropSeat] = "secret-seat-xyz",
                    },
                },
            }, default);
        }

        (await maint.CheckUnownedBrainInstancesAtStartupAsync(default)).Should().Be(1);
        _maintLogger.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle(e =>
            e.Message.Contains("1")
            && !e.Message.Contains(unownedId)
            && !e.Message.Contains("secret-tenant-xyz")
            && !e.Message.Contains("secret-seat-xyz"));

        var blocked = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        blocked.Ok.Should().BeFalse();
        blocked.StatusCode.Should().Be(503);
        blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
    }

    [Test]
    public async Task Erase_WhenRowsRemainAfterFirstPass_ReturnsSeatBusyInsteadOfErased()
    {
        await StartAsync("Lingering row", seatId: "seat-1", tenantId: "tenant-a");

        var lingering = new LingeringRowsStore(_seatStore);
        var eraser = new BrainCellSeatEraser(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _eraserLogger,
            lingering);

        var res = await eraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);
    }

    [Test]
    public async Task Erase_RemovesClaims_AndContinueAfterEraseCreatesNothing()
    {
        var (runId, run) = await StartAsync("Live run", seatId: "seat-1", tenantId: "tenant-a");
        var priorClaim = (await _claimFence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, default))!;

        var erased = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        erased.Ok.Should().BeTrue();

        (await _claimFence.IsCurrentAsync(run.ElsaInstanceId, priorClaim.Generation, default)).Should().BeFalse();
        _claimFence.Contains(run.ElsaInstanceId).Should().BeFalse();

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
    public void Startup_CellOffOmitsSeatEraser_ValidatesScopesAndBuild_AndCellOnWithoutStoreThrows()
    {
        // Cell off: BrainCellSeatEraser is NOT registered, so building with ValidateOnBuild + ValidateScopes
        // succeeds even without ISeatErasureStore.
        IServiceCollection offServices = new ServiceCollection();
        offServices.AddLogging();
        offServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        offServices.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
        });
        var offOpts = offServices.AddBrainCell(new ConfigurationBuilder().Build());
        offOpts.Enabled.Should().BeFalse();
        offServices.Any(d => d.ServiceType == typeof(BrainCellSeatEraser)).Should().BeFalse();

        using (var offSp = offServices.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }))
        {
            offSp.GetService<ISeatErasureStore>().Should().BeNull();
            using var scope = offSp.CreateScope();
            scope.ServiceProvider.GetService<BrainCellSeatEraser>().Should().BeNull();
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
        onServices.Any(d => d.ServiceType == typeof(BrainCellSeatEraser)).Should().BeTrue();
        using var onSp = onServices.BuildServiceProvider();
        onSp.GetService<ISeatErasureStore>().Should().BeNull();
        FluentActions.Invoking(() => BrainCellEndpoints.ValidateSeatErasureStoreConfigured(onSp, onOpts))
            .Should().Throw<InvalidOperationException>();
    }

    [Test]
    public async Task LockLostException_OnNonInstanceLockKey_OmitsLockKeyTenantAndRunId()
    {
        const string sensitiveLockKey = "tamma:brain-cell:start:tenant-secret-42:run-secret-99";
        var lossProvider = new ImmediateHandleLostLockProvider();

        var act = () => WorkflowInstanceLock.RunAsync(
            lossProvider,
            new BrainCellInstanceLocks(),
            sensitiveLockKey,
            TimeSpan.FromSeconds(5),
            CancellationToken.None,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(1);
            },
            claimFence: null);

        var ex = await FluentActions.Awaiting(act).Should().ThrowAsync<RunClaimLostException>();
        ex.Which.InstanceId.Should().NotContain("tenant-secret-42");
        ex.Which.InstanceId.Should().NotContain("run-secret-99");
        ex.Which.Message.Should().NotContain("tenant-secret-42");
        ex.Which.Message.Should().NotContain("run-secret-99");
        ex.Which.Message.Should().NotContain(sensitiveLockKey);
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
        _seatStore);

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

    private sealed class ImmediateHandleLostLockProvider : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new LostLock(name);

        private sealed class LostLock(string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => new LostHandle();
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IDistributedSynchronizationHandle>(new LostHandle());
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default) => new LostHandle();
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IDistributedSynchronizationHandle?>(new LostHandle());

            private sealed class LostHandle : IDistributedSynchronizationHandle
            {
                private readonly CancellationTokenSource _cts = new();
                public LostHandle() => _cts.Cancel();
                public CancellationToken HandleLostToken => _cts.Token;
                public void Dispose() => _cts.Dispose();
                public ValueTask DisposeAsync() { _cts.Dispose(); return ValueTask.CompletedTask; }
            }
        }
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
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
            => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
            => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteClaimRows, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteClaimRows, deleteOwnerRows, ct, services);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null) => Task.FromResult(true);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
        public Task<long> CountUnownedBrainInstancesAsync(IReadOnlyCollection<string> brainDefinitionIds, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainInstancesAsync(brainDefinitionIds, ct, services);
    }
}
