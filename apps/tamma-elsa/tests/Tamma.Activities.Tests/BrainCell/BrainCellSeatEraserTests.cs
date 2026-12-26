using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Mediator.Middleware.Command;
using Elsa.Scheduling;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.LlmCall;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;
using Tamma.ElsaServer.Workflows;
using Tamma.FlowStore;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>POST /seats/erase</c>: seat erasure, owner rows, trigger checks, second pass, and start exclusion.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSeatEraserTests
{
    private ElsaRuntimeHarness.Host _provider = null!;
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
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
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
            EnableFullV3 = true,
        });
        services.AddSingleton(new Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>());
        services.AddSampleFlows();
        services.AddErasedRunSkippingWorkflowResumer();
        services.AddSchemaGatedBackgroundExecution();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<IRunClaimFence>(_claimFence);
        services.AddSingleton<ISeatErasureStore>(_seatStore);
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();

        _provider = await ElsaRuntimeHarness.StartHostAsync(services);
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

        // Require a configured store.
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

        await _seatStore.ReserveOwnerAsync(rootId, rootId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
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
    public async Task SecondPass_RespectsRenewalAndPoolScope()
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
        var health = (JsonHttpResult<Dictionary<string, object?>>)await BrainCellEndpoints.HealthAsync(
            _provider.GetRequiredService<BrainCellOptions>(),
            _provider.GetRequiredService<BrainFlowStoreState>(),
            readiness,
            _seatStore,
            default);
        health.StatusCode.Should().Be(503);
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

        // Validate the enabled configuration.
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
    public async Task Lock_lost_exception_names_only_the_instance()
    {
        const string lockKey = "tamma:brain-cell:start:tenant-a:run-42";
        var lossProvider = new ImmediateHandleLostLockProvider();

        var act = () => WorkflowInstanceLock.RunAsync(
            lossProvider,
            new BrainCellInstanceLocks(),
            lockKey,
            TimeSpan.FromSeconds(5),
            CancellationToken.None,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(1);
            },
            claimFence: null);

        var ex = await FluentActions.Awaiting(act).Should().ThrowAsync<RunClaimLostException>();
        ex.Which.InstanceId.Should().Be("lock");
        ex.Which.Message.Should().NotContain("tenant-a");
        ex.Which.Message.Should().NotContain("run-42");
        ex.Which.Message.Should().NotContain(lockKey);
    }

    [Test]
    public async Task CleanupHalfStartedChild_WithStaleClaimLease_RefusesAndDeletesNothing()
    {
        var pool = CellPool.Desktop.ToWire();
        const string rootId = "root-stale-1";
        const string parentId = "root-stale-1";
        const string childId = "child-stale-1";
        const string defId = "desktop-coding-cycle";

        await _seatStore.ReserveOwnerAsync(rootId, rootId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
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

        // Acquire gen 1, then bump to gen 2 so gen 1 is stale.
        var staleAcq = (await _claimFence.AcquireAsync(parentId, createIfMissing: true, default))!;
        await _claimFence.AcquireAsync(parentId, createIfMissing: false, default);

        using (WorkflowRunClaimContext.Push(new RunClaimLease(parentId, staleAcq.Generation, CancellationToken.None, _claimFence)))
        {
            await FluentActions.Awaiting(() => _seatStore.CleanupHalfStartedChildAsync(
                    childId, parentId, rootId, defId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider))
                .Should().ThrowAsync<RunClaimLostException>();
        }

        (await FindInstanceAsync(childId)).Should().NotBeNull("a stale claim lease must not delete the child");
    }

    [Test]
    public async Task CleanupHalfStartedChild_WhenChildAlreadyHasDirective_RefusesAndDeletesNothing()
    {
        var pool = CellPool.Desktop.ToWire();
        const string rootId = "root-live-child-1";
        const string parentId = "root-live-child-1";
        const string childId = "child-already-live-1";
        const string defId = "desktop-coding-cycle";

        await _seatStore.ReserveOwnerAsync(rootId, rootId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        await _seatStore.ReserveOwnerAsync(childId, rootId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        using (var scope = _provider.CreateScope())
        {
            var liveDirective = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Execute,
                BookmarkId = "bm-live",
                StageId = "plan",
                StepJson = "{}",
            });
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = childId,
                DefinitionId = defId,
                DefinitionVersionId = "v1",
                ParentWorkflowInstanceId = parentId,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = childId,
                    DefinitionId = defId,
                    Properties = new Dictionary<string, object> { [DesktopStepMailbox.DirectiveProperty] = liveDirective },
                },
            }, default);
        }

        await FluentActions.Awaiting(() => _seatStore.CleanupHalfStartedChildAsync(
                childId, parentId, rootId, defId, pool, "t1", "s1", TimeSpan.FromSeconds(5), default, _provider))
            .Should().ThrowAsync<SeatOwnerConflictException>();

        (await FindInstanceAsync(childId)).Should().NotBeNull("a live child with a saved directive must not be deleted");
    }

    [Test]
    public async Task DistributedLockingWorkflowClient_PropagatesErasedError_AndSingleFireSchedulerTreatsItAsGone()
    {
        // 1. DistributedLockingWorkflowClient must propagate SeatErasedException (never synthesize Finished/Cancelled).
        var throwingClient = new Mock<IWorkflowClient>();
        throwingClient.SetupGet(c => c.WorkflowInstanceId).Returns("inst-erased-timer");
        throwingClient
            .Setup(c => c.RunInstanceAsync(It.IsAny<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SeatErasedException("erased"));
        var innerRuntimeMock = new Mock<IWorkflowRuntime>();
        innerRuntimeMock
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(throwingClient.Object);
        var wrapped = new DistributedLockingWorkflowClient(
            throwingClient.Object, innerRuntimeMock.Object, distributedLocks: null, localLocks: new BrainCellInstanceLocks(), TimeSpan.FromSeconds(5));

        await FluentActions.Awaiting(() => wrapped.RunInstanceAsync(new Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest(), default))
            .Should().ThrowAsync<SeatErasedException>();

        // 2. SingleFireScheduler treats an erased ResumeWorkflowTask as gone (no retry scheduled).
        var runCount = 0;
        var schedulerClock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        const string erasedTimerInstId = "tbr-00000000000000000000000000000005";
        var timerSeatStore = new InMemorySeatErasureStore(schedulerClock);
        await timerSeatStore.ReserveOwnerAsync(erasedTimerInstId, erasedTimerInstId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await timerSeatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        var runtimeClient = new Mock<IWorkflowClient>();
        runtimeClient.SetupGet(c => c.WorkflowInstanceId).Returns(erasedTimerInstId);
        runtimeClient
            .Setup(c => c.RunInstanceAsync(It.IsAny<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref runCount);
                return Task.FromException<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse>(new SeatErasedException("erased"));
            });
        var runtimeMock = new Mock<IWorkflowRuntime>();
        runtimeMock
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeClient.Object);

        var innerServices = new ServiceCollection();
        innerServices.AddScoped<IWorkflowRuntime>(_ => runtimeMock.Object);
        innerServices.AddSingleton<ISeatErasureStore>(timerSeatStore);
        await using var innerSp = innerServices.BuildServiceProvider();

        using var scheduler = new SingleFireScheduler(
            innerSp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            schedulerClock,
            NullLogger<SingleFireScheduler>.Instance)
        {
            RetryDelay = TimeSpan.FromSeconds(2),
        };

        var resumeTask = new ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
        {
            WorkflowInstanceId = erasedTimerInstId,
            BookmarkId = "bm-1",
        });
        await scheduler.ScheduleAsync("job-erased-1", resumeTask, new SpecificInstantSchedule(schedulerClock.GetUtcNow() + TimeSpan.FromSeconds(1)), default);

        // Before the due time, the timer stays armed in memory and has not fired.
        schedulerClock.Advance(TimeSpan.FromMilliseconds(500));
        await Task.Delay(30);
        Volatile.Read(ref runCount).Should().Be(0, "timer stays armed until due");

        schedulerClock.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => Volatile.Read(ref runCount) >= 1, TimeSpan.FromSeconds(2));
        // Advance well past RetryDelay: if treated as gone, no retry fires.
        schedulerClock.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);
        Volatile.Read(ref runCount).Should().Be(1, "an erased run must be treated as gone and never retried");
    }

    [Test]
    public async Task Retention_RacingWithErase_LeavesErasedOwnerRowAndRunForEraser()
    {
        var (_, run) = await StartAsync("Retention race", seatId: "seat-1", tenantId: "tenant-a");
        // Backdate the stored instance so it is definitively past retention regardless of host wall clock.
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId }))!;
            var expiredAt = _clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultRunMaxAgeHours + 24));
            inst.CreatedAt = expiredAt;
            inst.UpdatedAt = expiredAt;
            await store.SaveAsync(inst, default);
        }

        // Mark owner erased (as erase step c does) while the expired instance row is still present.
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        var retention = new DesktopCellRetentionService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            new DesktopCellRetentionMetrics(),
            NullLogger<DesktopCellRetentionService>.Instance);

        (await retention.SweepOnceAsync(default)).Should().Be(0, "retention must leave an erased run to the eraser");
        _seatStore.OwnersForTesting.Should().ContainKey(run.ElsaInstanceId, "erased owner row must remain for its 24h retention");
        _seatStore.OwnersForTesting[run.ElsaInstanceId].ErasedAt.Should().NotBeNull();
        (await FindInstanceAsync(run.ElsaInstanceId)).Should().NotBeNull("retention must leave the whole run untouched for the eraser");
    }

    [Test]
    public async Task Start_WhenTriggersUnhealthy_FailsClosedWith503SeatBusy()
    {
        _seatStore.TriggersHealthy = false;
        using var scope = _provider.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var res = await bridge.StartAsync(MakeStartRequest("Trigger down", seatId: "seat-1"), default);
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);
    }

    [TestCase("40P01")]
    [TestCase("40001")]
    public async Task Erase_MapsDeadlockAndSerializationFailuresTo503SeatBusy(string sqlState)
    {
        var pgEx = new PostgresException("conflict", "ERROR", "ERROR", sqlState);
        var failingStore = new ThrowingOnMarkStore(_seatStore, pgEx);
        var eraser = new BrainCellSeatEraser(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _eraserLogger,
            failingStore);

        var res = await eraser.EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);
    }

    [Test]
    public async Task Start_NonSeatLockTimeout_IsNotMappedToSeatBusy()
    {
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var bridge = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(),
            sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<IWorkflowDefinitionStore>(),
            sp.GetRequiredService<BrainFlowStoreState>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            NullLogger<ElsaBrainCellBridgeService>.Instance,
            distributedLocks: new AlwaysTimeoutLockProvider(),
            seatErasureStore: _seatStore);

        var res = await bridge.StartAsync(MakeStartRequest("Lock timeout", seatId: "seat-1"), default);
        (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, "instance_unavailable"),
            "a non-seat lock timeout must return instance_unavailable instead of seat_busy");
    }

    [Test]
    public async Task NextStep_OmittedSeatProperty_IsRefusedWith404UnknownInstance()
    {
        var (runId, parent) = await StartAsync("Missing parent owner", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);

        // Exercise parent validation with an omitted seat property.
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = parent.ElsaInstanceId }))!;
            inst.WorkflowState.Properties.Remove(ElsaBrainCellBridgeService.PropSeat);
            await store.SaveAsync(inst, default);
        }

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var res = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = new InternalCaller { TenantId = "tenant-a", SeatId = "", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
                ElsaInstanceId = parent.ElsaInstanceId,
                BookmarkToken = parent.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                },
            }, default);
            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(404);
            res.Error.Should().Be("unknown_instance");
        }
    }

    [Test]
    public async Task Brain_instance_ids_carry_tbr_prefix_for_root_and_fanout_children()
    {
        var (runId, parent) = await StartAsync("Prefix check", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        Regex.IsMatch(parent.ElsaInstanceId, "^tbr-[0-9a-f]{32}$")
            .Should().BeTrue($"root instance id '{parent.ElsaInstanceId}' must carry tbr- prefix");

        var spawned = await NextStepAsync(runId, parent, seatId: "seat-1", tenantId: "tenant-a");
        var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);
        foreach (var child in children)
        {
            Regex.IsMatch(child.ElsaInstanceId, "^tbr-[0-9a-f]{32}$")
                .Should().BeTrue($"fan-out child id '{child.ElsaInstanceId}' must carry tbr- prefix");
        }
    }

    [Test]
    public async Task SingleFireScheduler_TreatsOnlyPositivelyRecognisedErasedBrainRunAsGone()
    {
        var schedulerClock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(schedulerClock);
        const string erasedBrainId = "tbr-00000000000000000000000000000001";
        const string unownedBrainId = "tbr-00000000000000000000000000000002";
        const string nonBrainId = "ordinary-workflow-1";

        await seatStore.ReserveOwnerAsync(erasedBrainId, erasedBrainId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        var counts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var runtimeMock = new Mock<IWorkflowRuntime>();
        runtimeMock
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var client = new Mock<IWorkflowClient>();
                client.SetupGet(c => c.WorkflowInstanceId).Returns(id ?? string.Empty);
                client
                    .Setup(c => c.RunInstanceAsync(It.IsAny<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        counts.AddOrUpdate(id ?? string.Empty, 1, (_, c) => c + 1);
                        return Task.FromException<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse>(
                            new PostgresException("erased", "ERROR", "ERROR", SeatErasureErrors.ErasedSqlState));
                    });
                return client.Object;
            });

        var innerServices = new ServiceCollection();
        innerServices.AddScoped<IWorkflowRuntime>(_ => runtimeMock.Object);
        innerServices.AddSingleton<ISeatErasureStore>(seatStore);
        await using var innerSp = innerServices.BuildServiceProvider();

        using var scheduler = new SingleFireScheduler(
            innerSp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            schedulerClock,
            NullLogger<SingleFireScheduler>.Instance)
        {
            RetryDelay = TimeSpan.FromSeconds(2),
        };

        var fireAt = schedulerClock.GetUtcNow() + TimeSpan.FromSeconds(1);
        foreach (var id in new[] { erasedBrainId, unownedBrainId, nonBrainId })
        {
            await scheduler.ScheduleAsync(
                $"job-{id}",
                new ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest { WorkflowInstanceId = id, BookmarkId = $"bm-{id}" }),
                new SpecificInstantSchedule(fireAt),
                default);
        }

        schedulerClock.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() =>
            counts.GetValueOrDefault(erasedBrainId) >= 1
            && counts.GetValueOrDefault(unownedBrainId) >= 1
            && counts.GetValueOrDefault(nonBrainId) >= 1,
            TimeSpan.FromSeconds(3));

        // Advance past retry delay: only the positively recognised erased Brain run stops retrying.
        schedulerClock.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
            counts.GetValueOrDefault(unownedBrainId) >= 2
            && counts.GetValueOrDefault(nonBrainId) >= 2,
            TimeSpan.FromSeconds(3));

        counts.GetValueOrDefault(erasedBrainId).Should().Be(1, "positively recognised erased Brain run must stop retrying");
        counts.GetValueOrDefault(unownedBrainId).Should().BeGreaterOrEqualTo(2, "unowned Brain run is not positively erased and must retry");
        counts.GetValueOrDefault(nonBrainId).Should().BeGreaterOrEqualTo(2, "non-Brain workflow must never be treated as erased");
    }

    [Test]
    public async Task BookmarkQueueProcessor_ErasedBrainItemDoesNotHoldUpLaterItem()
    {
        const string unownedPrefixedId = "tbr-00000000000000000000000000000011";
        const string erasedPrefixedId = "tbr-00000000000000000000000000000012";
        const string liveId = "live-workflow-1";
        await _seatStore.ReserveOwnerAsync(erasedPrefixedId, erasedPrefixedId, CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        var resumedIds = new ConcurrentBag<string>();
        var resumerLogger = new CapturingLogger<ErasedRunSkippingWorkflowResumer>();
        var lockProvider = new ExcludingDistributedLockProvider();
        var runtimeMock = new Mock<IWorkflowRuntime>();
        runtimeMock
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var client = new Mock<IWorkflowClient>();
                client
                    .Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .Returns((RunWorkflowInstanceRequest _, CancellationToken _) =>
                    {
                        if (id == "db-conflict-id")
                            return Task.FromException<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse>(
                                new PostgresException("deadlock", "ERROR", "ERROR", "40P01"));
                        if (id == liveId)
                        {
                            resumedIds.Add(liveId);
                            return Task.FromResult(new Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse { WorkflowInstanceId = liveId });
                        }
                        return Task.FromResult(new Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse());
                    });
                return client.Object;
            });

        IServiceCollection qServices = new ServiceCollection();
        qServices.AddLogging();
        qServices.AddSingleton<TimeProvider>(_clock);
        qServices.AddElsa(e => e.UseWorkflowRuntime());
        qServices.AddSingleton<ISeatErasureStore>(_seatStore);
        qServices.AddSingleton<ILogger<ErasedRunSkippingWorkflowResumer>>(resumerLogger);
        qServices.AddSingleton<IDistributedLockProvider>(lockProvider);
        var runtimeDesc = qServices.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        qServices.Remove(runtimeDesc);
        qServices.AddScoped<IWorkflowRuntime>(_ => runtimeMock.Object);
        qServices.AddErasedRunSkippingWorkflowResumer();

        await using var qSp = qServices.BuildServiceProvider();
        using var scope = qSp.CreateScope();
        var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        foreach (var (bmId, instId) in new[]
        {
            ("bm-unowned", unownedPrefixedId),
            ("bm-erased", erasedPrefixedId),
            ("bm-live", liveId),
            ("bm-db-conflict", "db-conflict-id"),
        })
        {
            await bmStore.SaveAsync(new StoredBookmark
            {
                Id = bmId,
                Name = "Test",
                Hash = bmId,
                WorkflowInstanceId = instId,
                CreatedAt = _clock.GetUtcNow(),
            }, default);
        }

        var queueStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
        await queueStore.AddAsync(new BookmarkQueueItem
        {
            Id = "q-1-unowned",
            WorkflowInstanceId = unownedPrefixedId,
            BookmarkId = "bm-unowned",
            CreatedAt = _clock.GetUtcNow().AddSeconds(-15),
        }, default);
        await queueStore.AddAsync(new BookmarkQueueItem
        {
            Id = "q-2-erased",
            WorkflowInstanceId = erasedPrefixedId,
            BookmarkId = "bm-erased",
            CreatedAt = _clock.GetUtcNow().AddSeconds(-10),
        }, default);
        await queueStore.AddAsync(new BookmarkQueueItem
        {
            Id = "q-3-live",
            WorkflowInstanceId = liveId,
            BookmarkId = "bm-live",
            CreatedAt = _clock.GetUtcNow().AddSeconds(-5),
        }, default);

        var processor = scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>();
        await processor.ProcessAsync(default);

        resumedIds.Should().Contain(liveId, "prefixed Brain items must not hold up later ordinary items on the page");
        runtimeMock.Verify(r => r.CreateClientAsync(unownedPrefixedId, It.IsAny<CancellationToken>()), Times.Never);
        runtimeMock.Verify(r => r.CreateClientAsync(erasedPrefixedId, It.IsAny<CancellationToken>()), Times.Never);
        var infoLogs = resumerLogger.Entries.Where(e => e.Level >= LogLevel.Information).ToList();
        infoLogs.Should().ContainSingle();
        infoLogs[0].Message.Should().Be("Skipped bookmark resume for an erased run.");
        foreach (var entry in resumerLogger.Entries)
        {
            entry.Message.Should().NotContain(unownedPrefixedId);
            entry.Message.Should().NotContain(erasedPrefixedId);
        }

        // Non-P0410 database errors stay as they are and propagate unchanged.
        var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
        await FluentActions.Awaiting(() => resumer.ResumeAsync(new BookmarkFilter { WorkflowInstanceId = "db-conflict-id" }, null, default))
            .Should().ThrowAsync<PostgresException>()
            .Where(ex => ex.SqlState == "40P01");
    }

    [Test]
    public async Task Unprefixed_state_with_all_brain_properties_is_unknown_for_every_endpoint()
    {
        const string unprefixedId = "unprefixed-brain-state-1";
        const string runId = "run-unprefixed-1";
        const string bookmarkId = "bm-unprefixed-1";
        var caller = Caller("tenant-a", "seat-1");

        using (var scope = _provider.CreateScope())
        {
            var directive = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Execute,
                BookmarkId = bookmarkId,
                StageId = "plan",
                StepJson = """{"step_seq":1,"stage_id":"plan","role":"architect","brief":"b"}""",
            });
            var oldAt = _clock.GetUtcNow().AddHours(-200);
            const string missingDelayBmId = "bm-delay-unprefixed-1";
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = unprefixedId,
                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                DefinitionVersionId = "v1",
                CorrelationId = runId,
                Status = Elsa.Workflows.WorkflowStatus.Running,
                SubStatus = Elsa.Workflows.WorkflowSubStatus.Suspended,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = unprefixedId,
                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                    CorrelationId = runId,
                    Status = Elsa.Workflows.WorkflowStatus.Running,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Suspended,
                    Bookmarks = new List<Elsa.Workflows.Models.Bookmark>
                    {
                        new()
                        {
                            Id = missingDelayBmId,
                            Name = "Elsa.Delay",
                            Hash = "delay-unprefixed-hash",
                            ActivityId = "delay-1",
                            ActivityInstanceId = "delay-inst-1",
                            Payload = new Elsa.Scheduling.Bookmarks.DelayPayload(oldAt.AddMinutes(5)),
                        },
                    },
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropRunId] = runId,
                        [ElsaBrainCellBridgeService.PropWorkflowId] = DesktopCyclePolicy.RootWorkflowId,
                        [ElsaBrainCellBridgeService.PropProtocolVersion] = "v3",
                        [ElsaBrainCellBridgeService.PropFullV3] = "true",
                        [ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled",
                        [DesktopStepMailbox.DirectiveProperty] = directive,
                    },
                },
            }, default);
        }

        // Seed an existing claim generation on the ordinary instance to prove neither bridge endpoints
        // nor maintenance sweeps ever acquire or bump an unprefixed instance's claim.
        var ordinaryClaim = (await _claimFence.AcquireAsync(unprefixedId, createIfMissing: true, default))!;
        ordinaryClaim.Generation.Should().Be(1);

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

            var next = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId, BookmarkToken = bookmarkId,
                StepSeq = 1, StageId = "plan", Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default);
            (next.Ok, next.StatusCode, next.Error).Should().Be((false, 404, "unknown_instance"));

            var respond = await bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId, BookmarkToken = bookmarkId,
                WaitId = "w1", Choice = "approve", AnsweredBy = AnsweredBy.User,
            }, default);
            (respond.Ok, respond.StatusCode, respond.Error).Should().Be((false, 404, "unknown_instance"));

            var cont = await bridge.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId,
            }, default);
            (cont.Ok, cont.StatusCode, cont.Error).Should().Be((false, 404, "unknown_instance"));

            var cancel = await bridge.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId,
            }, default);
            (cancel.Ok, cancel.StatusCode, cancel.Error).Should().Be((false, 404, "unknown_instance"));

            var cancelByRun = await bridge.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = caller,
            }, default);
            (cancelByRun.Ok, cancelByRun.StatusCode, cancelByRun.Error).Should().Be((false, 404, "unknown_instance"));

            var events = await bridge.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId,
            }, default);
            (events.Ok, events.StatusCode, events.Error).Should().Be((false, 404, "unknown_instance"));

            var eval = await bridge.EvaluateAsync(new InternalCellEvaluateRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId, BookmarkToken = bookmarkId,
                Kind = EvaluateKind.Ambiguity, Autonomy = AutonomyLevel.Guided,
            }, default);
            (eval.Ok, eval.StatusCode, eval.Error).Should().Be((false, 404, "unknown_instance"));

            var orc = await bridge.OrcDecideAsync(new InternalCellOrcRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId, BookmarkToken = bookmarkId,
            }, default);
            (orc.Ok, orc.StatusCode, orc.Error).Should().Be((false, 404, "unknown_instance"));

            var intervene = await bridge.InterveneAsync(new InternalCellInterveneRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = unprefixedId, BookmarkToken = bookmarkId,
                Kind = InterventionKind.Steer, Instruction = "pause",
            }, default);
            (intervene.Ok, intervene.StatusCode, intervene.Error).Should().Be((false, 404, "unknown_instance"));

            var active = await bridge.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default);
            active.Ok.Should().BeTrue();
            active.Value!.Runs.Should().BeEmpty();

            var open = await bridge.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default);
            open.Ok.Should().BeTrue();
            open.Value!.Runs.Should().BeEmpty();

            // StartAsync with the same runId must NOT replay the unprefixed instance.
            var started = await bridge.StartAsync(MakeStartRequest("Fresh prefixed start", seatId: caller.SeatId, tenantId: caller.TenantId, runId: runId), default);
            started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
            started.Value!.ElsaInstanceId.Should().NotBe(unprefixedId);
            SeatErasureKeys.IsBrainInstanceId(started.Value.ElsaInstanceId).Should().BeTrue();
        }

        // Maintenance sweeps (retention, parked-run cancel/idle, and delay-bookmark repair) must ignore the unprefixed row.
        // Prove SnapshotCandidatesAsync alone skips the unprefixed root, and delay-bookmark repair skips its missing Elsa.Delay bookmark.
        using var retMetrics = new DesktopCellRetentionMetrics();
        var retention = new DesktopCellRetentionService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            retMetrics,
            NullLogger<DesktopCellRetentionService>.Instance);
        (await retention.SweepOnceAsync(default)).Should().Be(0);

        var parked = new BrainCellParkedRunService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await parked.SweepOnceAsync(default)).Should().Be(0);

        using (var overdue = new BrainCellOverdueTimerService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            _provider.GetRequiredService<WorkflowSeedReadiness>()))
        {
            (await overdue.BackfillAsync(default)).Should().Be(0);
            (await overdue.SweepOnceAsync(default)).Should().Be(0);
        }

        using (var scope = _provider.CreateScope())
        {
            var delayRows = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = unprefixedId, Name = "Elsa.Delay" }, default)).ToList();
            delayRows.Should().BeEmpty("overdue-timer backfill/sweep must not touch or create a Delay bookmark for an unprefixed row");
        }

        // Prove DesktopCellRetentionService.FindAsync alone filters out an unprefixed child under an expired prefixed root.
        const string prefixedRootId = "tbr-ret-filter-root-1";
        const string unprefixedChildId = "unprefixed-child-under-prefixed-1";
        await _seatStore.ReserveOwnerAsync(prefixedRootId, prefixedRootId, CellPool.Desktop.ToWire(), caller.TenantId, caller.SeatId, TimeSpan.FromSeconds(5), default);
        using (var scope = _provider.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var oldAt = _clock.GetUtcNow().AddHours(-200);
            await instStore.SaveAsync(new WorkflowInstance
            {
                Id = prefixedRootId,
                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                DefinitionVersionId = "v1",
                Status = Elsa.Workflows.WorkflowStatus.Finished,
                SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = prefixedRootId,
                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                    Status = Elsa.Workflows.WorkflowStatus.Finished,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                    },
                },
            }, default);
            await instStore.SaveAsync(new WorkflowInstance
            {
                Id = unprefixedChildId,
                DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                DefinitionVersionId = "v1",
                ParentWorkflowInstanceId = prefixedRootId,
                Status = Elsa.Workflows.WorkflowStatus.Finished,
                SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = unprefixedChildId,
                    DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                    Status = Elsa.Workflows.WorkflowStatus.Finished,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropParentInstance] = prefixedRootId,
                    },
                },
            }, default);
        }
        (await retention.SweepOnceAsync(default)).Should().Be(1, "only the expired prefixed root should be deleted");
        (await FindInstanceAsync(prefixedRootId)).Should().BeNull();
        (await FindInstanceAsync(unprefixedChildId)).Should().NotBeNull("FindAsync must filter out unprefixed children of a prefixed root");

        // Prove RootsOfAsync AND BrainCellParkedRunService do NOT derive an unprefixed parent id from a prefixed child.
        const string prefixedChildUnderUnprefixedId = "tbr-child-under-unprefixed-1";
        await _seatStore.ReserveOwnerAsync(prefixedChildUnderUnprefixedId, prefixedChildUnderUnprefixedId, CellPool.Desktop.ToWire(), caller.TenantId, caller.SeatId, TimeSpan.FromSeconds(5), default);
        using (var scope = _provider.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var oldAt = _clock.GetUtcNow().AddHours(-200);
            var childDirective = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Execute,
                BookmarkId = "bm-prefixed-child-1",
                StageId = "implement",
                StepJson = """{"step_seq":1,"stage_id":"implement","role":"developer","brief":"b"}""",
            });
            await instStore.SaveAsync(new WorkflowInstance
            {
                Id = prefixedChildUnderUnprefixedId,
                DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                DefinitionVersionId = "v1",
                ParentWorkflowInstanceId = unprefixedId,
                Status = Elsa.Workflows.WorkflowStatus.Running,
                SubStatus = Elsa.Workflows.WorkflowSubStatus.Suspended,
                CreatedAt = oldAt,
                UpdatedAt = oldAt,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = prefixedChildUnderUnprefixedId,
                    DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                    Status = Elsa.Workflows.WorkflowStatus.Running,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Suspended,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropParentInstance] = unprefixedId,
                        [DesktopStepMailbox.DirectiveProperty] = childDirective,
                    },
                },
            }, default);
        }
        (await parked.SweepOnceAsync(default)).Should().Be(0, "parked-run sweep must not derive an unprefixed parent id");
        (await retention.SweepOnceAsync(default)).Should().Be(0, "retention RootsOfAsync must not derive an unprefixed parent id");

        (await FindInstanceAsync(unprefixedId)).Should().NotBeNull("unprefixed ordinary row must stay untouched");
        (await _claimFence.IsCurrentAsync(unprefixedId, ordinaryClaim.Generation, default))
            .Should().BeTrue("ordinary run's claim generation must remain unchanged after all bridge calls and maintenance sweeps");
    }

    [Test]
    public async Task Start_FollowUpLookupFailure_MapsTo503SeatBusy_AndInitializedBrokenStoreFailsConnection()
    {
        // 1. FollowUpOf DB lookup is inside the guarded try: DB failure maps to 503 seat_busy.
        var failingInstStore = new Mock<IWorkflowInstanceStore>();
        failingInstStore
            .Setup(s => s.FindManyAsync(It.IsAny<WorkflowInstanceFilter>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection failed during follow-up lookup"));

        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var bridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                failingInstStore.Object,
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                runClaimFence: _claimFence,
                seatErasureStore: _seatStore,
                services: sp);

            var followUpReq = new InternalCellStartRequest
            {
                RunId = DesktopFileIssue.FollowUpRunId("parent-run-1", 42),
                Caller = Caller("tenant-a", "seat-1"),
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Follow-up", Summary = "s", Labels = ["docs"], Language = "csharp" },
                ProtocolVersion = "v2",
                RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
                FollowUpOf = new FollowUpOf { RunId = "parent-run-1", IssueNumber = 42 },
            };
            var res = await bridge.StartAsync(followUpReq, default);
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }

        // 2. An initialized PostgresSeatErasureStore whose TCP connection really fails answers 503 seat_busy (never throws).
        var brokenStore = new PostgresSeatErasureStore("Host=127.0.0.1;Port=1;Database=none;Timeout=1");
        brokenStore.MarkInitializedForTesting();
        brokenStore.IsReady.Should().BeTrue("must exercise live connection failure rather than uninitialized short-circuit");
        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var bridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IWorkflowInstanceStore>(),
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                seatErasureStore: brokenStore,
                services: sp);
            var res = await bridge.StartAsync(MakeStartRequest("Real conn fail", seatId: "seat-1"), default);
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }
    }

    [Test]
    public async Task Erase_WithAnotherSeatsOrphan_OrClaimOnlyOrphan_BlocksEraseAndLogsCountOnly()
    {
        // Case A: Another seat's unowned prefixed instance blocks Seat A's erase across the pool.
        await StartAsync("Seat A run", seatId: "seat-a", tenantId: "tenant-a");
        var (_, seatBRun) = await StartAsync("Seat B orphan", seatId: "seat-b", tenantId: "tenant-b");
        _seatStore.RemoveOwnerForTesting(seatBRun.ElsaInstanceId).Should().BeTrue();

        var resA = await Eraser().EraseAsync(Caller("tenant-a", "seat-a"), default);
        (resA.Ok, resA.StatusCode, resA.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        _eraserLogger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("2"));
        foreach (var entry in _eraserLogger.Entries)
        {
            entry.Message.Should().NotContain(seatBRun.ElsaInstanceId);
            entry.Message.Should().NotContain("tenant-a");
            entry.Message.Should().NotContain("tenant-b");
            entry.Message.Should().NotContain("seat-a");
            entry.Message.Should().NotContain("seat-b");
        }

        // Remove Seat B's orphaned instance so only a claim-only orphan exists next.
        using (var scope = _provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .DeleteAsync(new WorkflowInstanceFilter { Id = seatBRun.ElsaInstanceId }, default);

        // Case B: Claim-only unowned prefixed row (no WorkflowInstances row) blocks erase on its own.
        const string claimOnlyId = "tbr-00000000000000000000000000000088";
        await _claimFence.AcquireAsync(claimOnlyId, createIfMissing: true, default);
        var resClaimOnly = await Eraser().EraseAsync(Caller("tenant-c", "seat-c"), default);
        (resClaimOnly.Ok, resClaimOnly.StatusCode, resClaimOnly.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
    }

    [Test]
    public async Task Scheduled_work_waits_for_schema_readiness()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock) { IsReady = false };
        var claimFence = new GateableClaimFence();
        var scheduledRuns = 0;

        var schedTask = new Mock<Elsa.Scheduling.ITask>();
        schedTask
            .Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref scheduledRuns);
                return ValueTask.CompletedTask;
            });

        var gateServices = new ServiceCollection();
        gateServices.AddLogging();
        gateServices.AddSingleton<ISeatErasureStore>(seatStore);
        gateServices.AddSingleton<IRunClaimFence>(claimFence);
        await using var gateSp = gateServices.BuildServiceProvider();

        using var scheduler = new SingleFireScheduler(
            gateSp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            clock,
            NullLogger<SingleFireScheduler>.Instance);

        var innerChannel = new TestCommandsChannel();
        var gatedChannel = new SchemaGatedCommandsChannel(innerChannel, gateSp);
        var queuedCmd = new CommandContext(
            Mock.Of<ICommand>(),
            Mock.Of<ICommandStrategy>(),
            typeof(object),
            new Dictionary<object, object>(),
            gateSp,
            default);
        gatedChannel.Writer.TryWrite(queuedCmd).Should().BeTrue("enqueuing dispatches stays non-blocking");

        var waitToReadTask = gatedChannel.Reader.WaitToReadAsync(default).AsTask();
        await scheduler.ScheduleAsync("due-start", schedTask.Object, new SpecificInstantSchedule(clock.GetUtcNow()), default);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await Task.Delay(100);
        Volatile.Read(ref scheduledRuns).Should().Be(0, "due start must wait while both stores are unready");
        gatedChannel.Reader.TryRead(out _).Should().BeFalse("queued dispatch must not drain while both stores are unready");
        waitToReadTask.IsCompleted.Should().BeFalse("WaitToReadAsync must stay held while both stores are unready");

        // Releasing ONLY the seat store keeps both waiters held until the claim fence is ready too.
        seatStore.IsReady = true;
        await Task.Delay(100);
        Volatile.Read(ref scheduledRuns).Should().Be(0, "due start must stay held while claim fence is still unready");
        gatedChannel.Reader.TryRead(out _).Should().BeFalse("queued dispatch must stay held while claim fence is still unready");
        waitToReadTask.IsCompleted.Should().BeFalse("WaitToReadAsync must stay held while claim fence is still unready");

        // Releasing the claim fence unblocks both scheduled work and queued dispatch once.
        claimFence.SetReady();
        (await waitToReadTask.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeTrue();
        gatedChannel.Reader.TryRead(out var drained).Should().BeTrue();
        drained.Should().BeSameAs(queuedCmd);

        await WaitUntilAsync(() => Volatile.Read(ref scheduledRuns) == 1, TimeSpan.FromSeconds(3));
        await Task.Delay(100);
        Volatile.Read(ref scheduledRuns).Should().Be(1);
    }

    [Test]
    public async Task WorkflowSeeder_retries_unready_seat_store_when_flow_store_offline_and_unblocks_waiters()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var innerSeatStore = new InMemorySeatErasureStore(clock);
        var delayedSeatStore = new DelayedReadySeatStore(innerSeatStore, failCount: 15);
        var readyClaimFence = new InMemoryRunClaimFence(clock);
        var readiness = new WorkflowSeedReadiness();
        var brainOpts = new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "seeder-retry-cell", Key = new byte[32] };

        var flowStoreOpts = new BrainFlowStoreOptions { Refresh = TimeSpan.FromMilliseconds(10) };
        var flowState = new BrainFlowStoreState(flowStoreOpts);
        var offlineObjStore = new Mock<IBrainFlowObjectStore>();
        offlineObjStore
            .Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BrainFlowRefusedException(BrainFlowReasons.Unreachable));

        var flowReader = new BrainFlowStoreReader(
            flowStoreOpts,
            flowState,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BrainFlowStoreReader>.Instance,
            offlineObjStore.Object,
            brainOpts);

        // Two background waiters (scheduled task + queued dispatch channel) blocked on StartupSchemaReadiness.
        var scheduledRuns = 0;
        var schedTask = new Mock<Elsa.Scheduling.ITask>();
        schedTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>())).Returns(() =>
        {
            Interlocked.Increment(ref scheduledRuns);
            return ValueTask.CompletedTask;
        });

        var gateServices = new ServiceCollection();
        gateServices.AddLogging();
        gateServices.AddSingleton<IRunClaimFence>(readyClaimFence);
        gateServices.AddSingleton<ISeatErasureStore>(delayedSeatStore);
        await using var gateSp = gateServices.BuildServiceProvider();

        using var scheduler = new SingleFireScheduler(
            gateSp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            clock,
            NullLogger<SingleFireScheduler>.Instance);
        await scheduler.ScheduleAsync("seeder-waiter", schedTask.Object, new SpecificInstantSchedule(clock.GetUtcNow()), default);
        clock.Advance(TimeSpan.FromMilliseconds(50));

        var gatedChannel = new SchemaGatedCommandsChannel(new TestCommandsChannel(), gateSp);
        var cmd = new CommandContext(
            Mock.Of<ICommand>(), Mock.Of<ICommandStrategy>(), typeof(object), new Dictionary<object, object>(), gateSp, default);
        gatedChannel.Writer.TryWrite(cmd).Should().BeTrue();
        var dispatchWait = gatedChannel.Reader.WaitToReadAsync(default).AsTask();

        var seederLog = new CapturingLogger<WorkflowSeeder>();
        var seeder = new WorkflowSeeder(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            seederLog,
            brainCell: brainOpts,
            readiness: readiness,
            flowStore: flowReader,
            time: new InstantDelayTimeProvider(),
            claimFence: readyClaimFence,
            seatErasureStore: delayedSeatStore);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await seeder.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => delayedSeatStore.IsReady && readiness.IsReady, TimeSpan.FromSeconds(8));
            delayedSeatStore.IsReady.Should().BeTrue("WorkflowSeeder must retry unready seat store even when claim fence is ready and remote flow store is offline");
            delayedSeatStore.EnsureCalls.Should().BeGreaterOrEqualTo(16);
            flowState.Active.Should().BeNull("remote flow store stayed offline throughout recovery");
            readiness.IsReady.Should().BeTrue(
                $"readiness.FailureReason={readiness.FailureReason} ex={string.Join(" | ", seederLog.Entries.Where(e => e.Exception is not null).TakeLast(3).Select(e => $"{e.Exception!.GetType().Name}: {e.Exception.Message}"))}");

            (await dispatchWait.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeTrue("queued dispatch waiter must continue once seat store becomes ready");
            await WaitUntilAsync(() => Volatile.Read(ref scheduledRuns) == 1, TimeSpan.FromSeconds(3));
            Volatile.Read(ref scheduledRuns).Should().Be(1, "scheduled waiter must continue once seat store becomes ready");
        }
        finally
        {
            await seeder.StopAsync(CancellationToken.None);
        }
        // Also verify a transient DB error in LoadKeptAsync AFTER both schema stores are ready still retries
        // and becomes ready while the remote flow store stays offline.
        var kvFailOnce = 1;
        var transientKv = new Mock<Elsa.KeyValues.Contracts.IKeyValueStore>();
        transientKv
            .Setup(s => s.FindAsync(It.IsAny<Elsa.KeyValues.Models.KeyValueFilter>(), It.IsAny<CancellationToken>()))
            .Returns((Elsa.KeyValues.Models.KeyValueFilter _, CancellationToken _) =>
            {
                if (Interlocked.Decrement(ref kvFailOnce) == 0)
                    throw new NpgsqlException("transient kv read outage");
                return Task.FromResult<Elsa.KeyValues.Entities.SerializedKeyValuePair?>(null);
            });
        var kvServices = new ServiceCollection();
        kvServices.AddLogging();
        kvServices.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
        });
        kvServices.AddSingleton(transientKv.Object);
        await using var kvHost = await ElsaRuntimeHarness.StartHostAsync(kvServices);

        var postSchemaReadiness = new WorkflowSeedReadiness();
        var postSchemaFlowState = new BrainFlowStoreState(flowStoreOpts);
        var postSchemaReader = new BrainFlowStoreReader(
            flowStoreOpts,
            postSchemaFlowState,
            kvHost.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BrainFlowStoreReader>.Instance,
            offlineObjStore.Object,
            brainOpts);
        var postSchemaSeatStore = new DelayedReadySeatStore(new InMemorySeatErasureStore(clock), failCount: 15);
        var postSchemaSeeder = new WorkflowSeeder(
            kvHost.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            brainCell: brainOpts,
            readiness: postSchemaReadiness,
            flowStore: postSchemaReader,
            time: new InstantDelayTimeProvider(),
            claimFence: readyClaimFence,
            seatErasureStore: postSchemaSeatStore);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await postSchemaSeeder.StartAsync(cts2.Token);
        try
        {
            await WaitUntilAsync(() => postSchemaReadiness.IsReady, TimeSpan.FromSeconds(8));
            postSchemaSeatStore.IsReady.Should().BeTrue();
            postSchemaReadiness.IsReady.Should().BeTrue(
                "seeder must keep retrying transient post-schema failures even when both schema stores are ready and flow store is offline");
            postSchemaFlowState.Active.Should().BeNull();
        }
        finally
        {
            await postSchemaSeeder.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task SingleFireScheduler_rechecks_cleared_replaced_and_recurring_after_schema_wait_and_omits_erased_job_name()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock);
        var schedLogger = new CapturingLogger<SingleFireScheduler>();

        var runtime = new Mock<IWorkflowRuntime>();
        var wfClient = new Mock<IWorkflowClient>();
        const string erasedId = "tbr-00000000000000000000000000000777";
        await seatStore.ReserveOwnerAsync(erasedId, erasedId, CellPool.Desktop.ToWire(), "t-sched", "s-sched", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-sched", "s-sched", TimeSpan.FromSeconds(5), default);
        seatStore.IsReady = false;
        wfClient
            .Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PostgresException("erased", "ERROR", "ERROR", SeatErasureErrors.ErasedSqlState));
        runtime
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(wfClient.Object);

        var gateServices = new ServiceCollection();
        gateServices.AddLogging();
        gateServices.AddSingleton<ISeatErasureStore>(seatStore);
        gateServices.AddSingleton(runtime.Object);
        await using var gateSp = gateServices.BuildServiceProvider();

        using var scheduler = new SingleFireScheduler(
            gateSp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            clock,
            schedLogger);

        var clearedRuns = 0;
        var oldReplacedRuns = 0;
        var newReplacedRuns = 0;
        var recurringRunTimes = new ConcurrentQueue<DateTimeOffset>();

        var clearedTask = new Mock<Elsa.Scheduling.ITask>();
        clearedTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>())).Returns(() =>
        {
            Interlocked.Increment(ref clearedRuns);
            return ValueTask.CompletedTask;
        });

        var oldTask = new Mock<Elsa.Scheduling.ITask>();
        oldTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>())).Returns(() =>
        {
            Interlocked.Increment(ref oldReplacedRuns);
            return ValueTask.CompletedTask;
        });

        var newTask = new Mock<Elsa.Scheduling.ITask>();
        newTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>())).Returns(() =>
        {
            Interlocked.Increment(ref newReplacedRuns);
            return ValueTask.CompletedTask;
        });

        var recurringTask = new Mock<Elsa.Scheduling.ITask>();
        recurringTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>())).Returns(() =>
        {
            recurringRunTimes.Enqueue(clock.GetUtcNow());
            return ValueTask.CompletedTask;
        });

        var t0 = clock.GetUtcNow();
        await scheduler.ScheduleAsync("cleared-job", clearedTask.Object, new SpecificInstantSchedule(t0), default);
        await scheduler.ScheduleAsync("replaced-job", oldTask.Object, new SpecificInstantSchedule(t0), default);
        await scheduler.ScheduleAsync("recurring-job", recurringTask.Object, new RecurringSchedule(t0, TimeSpan.FromSeconds(10)), default);

        // Fire all three ticks while schema readiness is held.
        clock.Advance(TimeSpan.Zero);
        await Task.Delay(50);

        // Clear one job, replace the second, and let 30s pass while waiting on schema readiness.
        await scheduler.ClearScheduleAsync("cleared-job", default);
        await scheduler.ScheduleAsync("replaced-job", newTask.Object, new SpecificInstantSchedule(clock.GetUtcNow()), default);
        clock.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);

        Volatile.Read(ref clearedRuns).Should().Be(0);
        Volatile.Read(ref oldReplacedRuns).Should().Be(0);
        Volatile.Read(ref newReplacedRuns).Should().Be(0);
        recurringRunTimes.Should().BeEmpty();

        // Release schema readiness.
        seatStore.IsReady = true;
        await WaitUntilAsync(() => Volatile.Read(ref newReplacedRuns) == 1 && recurringRunTimes.Count == 1, TimeSpan.FromSeconds(3));
        await Task.Delay(100);

        Volatile.Read(ref clearedRuns).Should().Be(0, "a job cleared while waiting for schema readiness must never run");
        Volatile.Read(ref oldReplacedRuns).Should().Be(0, "a job replaced while waiting for schema readiness must never run");
        Volatile.Read(ref newReplacedRuns).Should().Be(1, "only the replacement job may run once");

        // Recurring job captured startedAt AFTER waiting (t0 + 30s), so advancing 5s must NOT fire LatePause (+1s),
        // and advancing another 5s (to t0 + 40s) fires the second occurrence on its true 10s interval.
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        recurringRunTimes.Should().HaveCount(1, "startedAt taken after WaitAsync must not treat startup wait as a late run");

        clock.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => recurringRunTimes.Count == 2, TimeSpan.FromSeconds(3));
        var times = recurringRunTimes.ToArray();
        (times[1] - times[0]).Should().Be(TimeSpan.FromSeconds(10));
        await scheduler.ClearScheduleAsync("recurring-job", default);

        // Erased Brain run log must NOT include job name.
        const string sensitiveJobName = "resume:tbr-00000000000000000000000000000777:secret-bookmark";
        var resumeTask = new ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
        {
            WorkflowInstanceId = erasedId,
            BookmarkId = "bm-erased-log",
        });
        await scheduler.ScheduleAsync(sensitiveJobName, resumeTask, new SpecificInstantSchedule(clock.GetUtcNow()), default);
        clock.Advance(TimeSpan.Zero);
        await WaitUntilAsync(() => schedLogger.Entries.Any(e => e.Message.Contains("no longer exists", StringComparison.Ordinal)), TimeSpan.FromSeconds(3));
        schedLogger.Entries.Should().Contain(e => e.Message == "Scheduled task stopped: its run no longer exists.");
        schedLogger.Entries.Should().NotContain(e => e.Message.Contains(sensitiveJobName, StringComparison.Ordinal));
    }

    [Test]
    public async Task SpawnRequest_fingerprint_canonicalizes_json_key_order_rejects_changed_receipt_and_covers_respond()
    {
        // 1. Direct canonicalization check: nested JSON objects and dictionaries with reordered keys produce identical digests.
        var reqA = new InternalCellNextStepRequest
        {
            RunId = "r-fp",
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = "tbr-fp-1",
            BookmarkToken = "bm-fp-1",
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Counts = new Dictionary<string, int> { ["z"] = 1, ["a"] = 2 },
                Report = new Dictionary<string, JsonElement>
                {
                    ["outer"] = JsonDocument.Parse("""{"b":2,"a":{"y":9,"x":8}}""").RootElement.Clone(),
                    ["flag"] = JsonDocument.Parse("true").RootElement.Clone(),
                },
            },
        };
        var reqReordered = new InternalCellNextStepRequest
        {
            RunId = "r-fp",
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = "tbr-fp-1",
            BookmarkToken = "bm-fp-1",
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Counts = new Dictionary<string, int> { ["a"] = 2, ["z"] = 1 },
                Report = new Dictionary<string, JsonElement>
                {
                    ["flag"] = JsonDocument.Parse("true").RootElement.Clone(),
                    ["outer"] = JsonDocument.Parse("""{"a":{"x":8,"y":9},"b":2}""").RootElement.Clone(),
                },
            },
        };
        var reqChanged = new InternalCellNextStepRequest
        {
            RunId = "r-fp",
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = "tbr-fp-1",
            BookmarkToken = "bm-fp-1",
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Counts = new Dictionary<string, int> { ["a"] = 99, ["z"] = 1 },
                Report = reqReordered.Receipt.Report,
            },
        };
        ElsaBrainCellBridgeService.NextStepRequestFingerprint(reqReordered)
            .Should().Be(ElsaBrainCellBridgeService.NextStepRequestFingerprint(reqA),
                "reordered JSON keys must hash to the same request fingerprint");
        ElsaBrainCellBridgeService.NextStepRequestFingerprint(reqChanged)
            .Should().NotBe(ElsaBrainCellBridgeService.NextStepRequestFingerprint(reqA),
                "a changed receipt value must produce a different request fingerprint");

        // 2. End-to-end through /next-step parked at SpawnRequest: reordered keys succeed, changed receipt returns 409 stale_bookmark.
        var (runId, root) = await StartAsync("Canonical fp next-step", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        var firstReq = new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Counts = new Dictionary<string, int> { ["z"] = 1, ["a"] = 2 },
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
            },
        };
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new PostgresException("conflict", "ERROR", "ERROR", "40P01");
            var paused = await bridge.NextStepAsync(firstReq, default);
            (paused.Ok, paused.StatusCode, paused.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var diffReceipt = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = Caller("tenant-a", "seat-1"),
                ElsaInstanceId = root.ElsaInstanceId,
                BookmarkToken = root.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Counts = new Dictionary<string, int> { ["a"] = 99, ["z"] = 1 },
                    Documents = firstReq.Receipt.Documents,
                },
            }, default);
            (diffReceipt.Ok, diffReceipt.StatusCode, diffReceipt.Error).Should().Be((false, 409, "stale_bookmark"));

            var sameReordered = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = Caller("tenant-a", "seat-1"),
                ElsaInstanceId = root.ElsaInstanceId,
                BookmarkToken = root.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Counts = new Dictionary<string, int> { ["a"] = 2, ["z"] = 1 },
                    Documents = firstReq.Receipt.Documents,
                },
            }, default);
            sameReordered.Ok.Should().BeTrue($"reordered keys retry must succeed, got {sameReordered.StatusCode} {sameReordered.Error}");
            sameReordered.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().HaveCount(2);
        }

        // 3. End-to-end through /respond parked at SpawnRequest: different answer refused, same answer succeeds.
        var (respRunId, respRoot) = await StartAsync("Canonical fp respond", seatId: "seat-1", tenantId: "tenant-a", labels: ["plan-approval", "fanout:2"]);
        var planWait = await NextStepAsync(respRunId, respRoot, "seat-1", "tenant-a");
        var waitId = planWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
        var respondReq = new InternalCellRespondRequest
        {
            RunId = respRunId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = planWait.ElsaInstanceId,
            BookmarkToken = planWait.BookmarkToken,
            WaitId = waitId,
            Choice = "approve",
            AnsweredBy = AnsweredBy.User,
        };
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new PostgresException("conflict", "ERROR", "ERROR", "40P01");
            var paused = await bridge.RespondAsync(respondReq, default);
            (paused.Ok, paused.StatusCode, paused.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var changedRespond = await bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = respRunId,
                Caller = Caller("tenant-a", "seat-1"),
                ElsaInstanceId = planWait.ElsaInstanceId,
                BookmarkToken = planWait.BookmarkToken,
                WaitId = waitId,
                Choice = "reject",
                AnsweredBy = AnsweredBy.User,
            }, default);
            (changedRespond.Ok, changedRespond.StatusCode).Should().Be((false, 409));

            var retryRespond = await bridge.RespondAsync(respondReq, default);
            retryRespond.Ok.Should().BeTrue($"same /respond retry must succeed, got {retryRespond.StatusCode} {retryRespond.Error}");
            retryRespond.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().HaveCount(2);
        }
    }

    [Test]
    public async Task PrepareExistingChildForSpawn_maps_seat_busy_and_db_conflicts_to_seat_busy_and_plain_timeout_to_instance_unavailable()
    {
        var (runId, root) = await StartAsync("Spawn child conflict mapping", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        var nextReq = new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
            },
        };

        // Pause parent at SpawnRequest after spawning children, then reset child 0 to unstarted Pending.
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new PostgresException("pause", "ERROR", "ERROR", "40P01");
            (await bridge.NextStepAsync(nextReq, default)).StatusCode.Should().Be(503);
        }

        string childId;
        using (var scope = _provider.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var child = (await instStore.FindManyAsync(
                new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { root.ElsaInstanceId } }, default)).First();
            childId = child.Id;
            child.SubStatus = WorkflowSubStatus.Pending;
            child.WorkflowState.SubStatus = WorkflowSubStatus.Pending;
            child.WorkflowState.ExecutionLogSequence = 0;
            child.WorkflowState.ActivityExecutionContexts.Clear();
            child.WorkflowState.Bookmarks.Clear();
            foreach (var k in child.WorkflowState.Properties.Keys
                .Where(k => !ElsaBrainCellBridgeService.InitialChildProperties.Contains(k)).ToList())
                child.WorkflowState.Properties.Remove(k);
            await instStore.SaveAsync(child, default);
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, default);
        }

        // SeatBusyException, 40P01, and 40001 during child cleanup must map to 503 seat_busy.
        foreach (var ex in new Exception[]
        {
            new SeatBusyException("seat lock busy"),
            new PostgresException("deadlock", "ERROR", "ERROR", "40P01"),
            new PostgresException("serialization", "ERROR", "ERROR", "40001"),
        })
        {
            using var scope = _provider.CreateScope();
            var sp = scope.ServiceProvider;
            var bridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IWorkflowInstanceStore>(),
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                runClaimFence: _claimFence,
                seatErasureStore: new ThrowingOnChildCleanupStore(_seatStore, ex),
                services: sp);
            var res = await bridge.NextStepAsync(nextReq, default);
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError),
                $"{ex.GetType().Name} must map to 503 seat_busy, not instance_unavailable");
        }

        // Plain lock TimeoutException on the child lock still maps to 503 instance_unavailable.
        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var childTimeoutLock = new SelectiveTimeoutLockProvider(WorkflowInstanceLock.KeyForInstance(childId));
            var bridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IWorkflowInstanceStore>(),
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                distributedLocks: childTimeoutLock,
                runClaimFence: _claimFence,
                seatErasureStore: _seatStore,
                services: sp);
            var res = await bridge.NextStepAsync(nextReq, default);
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, "instance_unavailable"));
        }
    }

    [Test]
    public async Task ErasedRunSkippingWorkflowResumer_handles_mixed_stimulus_matches_vanishing_erased_bookmark_and_propagates_errors()
    {
        const string erasedBrainId = "tbr-00000000000000000000000000000801";
        const string liveBrainId = "tbr-00000000000000000000000000000802";
        const string ordinaryLiveId = "ordinary-stimulus-live-1";
        const string stimHash = "shared-stimulus-hash-1";

        await _seatStore.ReserveOwnerAsync(erasedBrainId, erasedBrainId, CellPool.Desktop.ToWire(), "t-stim", "s-erased", TimeSpan.FromSeconds(5), default);
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-stim", "s-erased", TimeSpan.FromSeconds(5), default);
        await _seatStore.ReserveOwnerAsync(liveBrainId, liveBrainId, CellPool.Desktop.ToWire(), "t-stim", "s-live", TimeSpan.FromSeconds(5), default);

        var bookmarkList = new List<StoredBookmark>
        {
            new() { Id = "bm-live-brain", Hash = stimHash, Name = "Shared", WorkflowInstanceId = liveBrainId, CreatedAt = _clock.GetUtcNow() },
            new() { Id = "bm-erased", Hash = stimHash, Name = "Shared", WorkflowInstanceId = erasedBrainId, CreatedAt = _clock.GetUtcNow() },
            new() { Id = "bm-ordinary", Hash = stimHash, Name = "Shared", WorkflowInstanceId = ordinaryLiveId, CreatedAt = _clock.GetUtcNow() },
        };

        var bookmarkStore = new Mock<IBookmarkStore>();
        bookmarkStore
            .Setup(s => s.FindManyAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => bookmarkList.ToList());

        var resumedIds = new List<string>();
        var runtime = new Mock<IWorkflowRuntime>();
        runtime
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var client = new Mock<IWorkflowClient>();
                client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        if (string.Equals(id, erasedBrainId, StringComparison.Ordinal))
                        {
                            bookmarkList.RemoveAll(b => b.Id == "bm-erased");
                            return Task.FromException<RunWorkflowInstanceResponse>(
                                new PostgresException("erased", "ERROR", "ERROR", SeatErasureErrors.ErasedSqlState));
                        }
                        if (id is not null) resumedIds.Add(id);
                        return Task.FromResult(new RunWorkflowInstanceResponse { WorkflowInstanceId = id ?? "" });
                    });
                return client.Object;
            });

        var hasher = Mock.Of<IStimulusHasher>();
        var lockProvider = new ExcludingDistributedLockProvider();
        var lockOptions = Microsoft.Extensions.Options.Options.Create(
            new Elsa.Common.DistributedHosting.DistributedLockingOptions { LockAcquisitionTimeout = TimeSpan.FromSeconds(5) });
        var logger = new CapturingLogger<ErasedRunSkippingWorkflowResumer>();
        var resumer = new ErasedRunSkippingWorkflowResumer(
            runtime.Object, bookmarkStore.Object, hasher, lockProvider, lockOptions, _seatStore, logger);

        var responses = (await resumer.ResumeAsync(new BookmarkFilter { Hash = stimHash }, null, default)).ToList();
        responses.Should().ContainSingle();
        resumedIds.Should().Equal(new[] { ordinaryLiveId },
            "Brain bookmarks (live and erased) are skipped by prefix while ordinary live runs are delivered once");
        logger.Entries.Should().ContainSingle(e => e.Message == "Skipped bookmark resume for an erased run.");

        // Any non-cancellation error from the optional IsInstanceErasedAsync pre-check is treated
        // as "not known to be erased" so the batch proceeds and ordinary live runs are still delivered.
        var dbErrStore = new ThrowingOnInstanceErasedStore(_seatStore, new PostgresException("deadlock", "ERROR", "ERROR", "40P01"));
        var dbErrResumer = new ErasedRunSkippingWorkflowResumer(
            runtime.Object, bookmarkStore.Object, hasher, lockProvider, lockOptions, dbErrStore, logger);
        resumedIds.Clear();
        var dbErrResponses = (await dbErrResumer.ResumeAsync(new BookmarkFilter { Hash = stimHash }, null, default)).ToList();
        dbErrResponses.Should().ContainSingle(
            "a transient pre-check DB error must not abort a batch; Brain bookmarks stay skipped and ordinary runs still execute");
        resumedIds.Should().Equal(new[] { ordinaryLiveId });

        // Caller cancellation from IsInstanceErasedAsync still propagates unchanged.
        using var cancelCts = new CancellationTokenSource();
        cancelCts.Cancel();
        var cancelStore = new ThrowingOnInstanceErasedStore(_seatStore, new OperationCanceledException(cancelCts.Token));
        var cancelResumer = new ErasedRunSkippingWorkflowResumer(
            runtime.Object, bookmarkStore.Object, hasher, lockProvider, lockOptions, cancelStore, logger);
        await FluentActions.Awaiting(() => cancelResumer.ResumeAsync(new BookmarkFilter { WorkflowInstanceId = liveBrainId }, null, cancelCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task Start_ChecksReadinessLive_ForFreshAndReplayedStart_MapsConnectionErrorsTo503_AndRecoversWithoutHealthCheck()
    {
        var (runId, first) = await StartAsync("Live readiness", seatId: "seat-1", tenantId: "tenant-a");

        // Disable triggers: BOTH replayed start AND fresh start must return 503 seat_busy.
        _seatStore.TriggersHealthy = false;
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var replayBlocked = await bridge.StartAsync(MakeStartRequest("Live readiness", seatId: "seat-1", runId: runId), default);
            (replayBlocked.Ok, replayBlocked.StatusCode, replayBlocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

            var freshBlocked = await bridge.StartAsync(MakeStartRequest("Fresh blocked", seatId: "seat-1"), default);
            (freshBlocked.Ok, freshBlocked.StatusCode, freshBlocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }

        // Later good check makes both replayed and fresh starts work again WITHOUT health check or restart.
        _seatStore.TriggersHealthy = true;
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var replayOk = await bridge.StartAsync(MakeStartRequest("Live readiness", seatId: "seat-1", runId: runId), default);
            replayOk.Ok.Should().BeTrue($"{replayOk.StatusCode} {replayOk.Error}");
            replayOk.Value!.ElsaInstanceId.Should().Be(first.ElsaInstanceId);

            var freshOk = await bridge.StartAsync(MakeStartRequest("Fresh recovered", seatId: "seat-1"), default);
            freshOk.Ok.Should().BeTrue($"{freshOk.StatusCode} {freshOk.Error}");
        }

        // Failed DB connection gives 503 seat_busy, never an unhandled exception.
        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var failingConnBridge = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IWorkflowInstanceStore>(),
                sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<BrainCellInstanceLocks>(),
                NullLogger<ElsaBrainCellBridgeService>.Instance,
                runClaimFence: _claimFence,
                seatErasureStore: new ThrowingOnIsErasedStore(_seatStore, new NpgsqlException("connection refused")),
                services: sp);

            var connFail = await failingConnBridge.StartAsync(MakeStartRequest("Conn fail", seatId: "seat-1"), default);
            (connFail.Ok, connFail.StatusCode, connFail.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }
    }

    [Test]
    public async Task Erase_WithUnownedPrefixedInstanceOrClaim_Returns503AndLogsCountOnly()
    {
        var (_, started) = await StartAsync("Unowned after start", seatId: "seat-1", tenantId: "tenant-a");
        _seatStore.RemoveOwnerForTesting(started.ElsaInstanceId).Should().BeTrue();

        var res = await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default);
        res.Ok.Should().BeFalse("an unowned tbr- instance must prevent returning erased");
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be(BrainCellSeatEraser.BusyError);

        _eraserLogger.Entries.Should().Contain(e => e.Message.Contains("2"));
        foreach (var entry in _eraserLogger.Entries)
        {
            entry.Message.Should().NotContain(started.ElsaInstanceId);
            entry.Message.Should().NotContain("tenant-a");
            entry.Message.Should().NotContain("seat-1");
        }
    }

    [Test]
    public async Task PostgresRunClaimFence_OperationalMethods_RefuseWhenNotInitialized_WithoutRunningDdl()
    {
        var fence = new PostgresRunClaimFence("Host=127.0.0.1;Port=1;Database=none");
        fence.IsReady.Should().BeFalse();

        await FluentActions.Awaiting(() => fence.AcquireAsync("tbr-uninit", createIfMissing: true, default))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => fence.TryClaimBookmarkAsync("tbr-uninit", 1, "bm-1", "{}", false, null, default))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => fence.ClearBookmarkClaimAsync("tbr-uninit", 1, default))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => fence.IsCurrentAsync("tbr-uninit", 1, default))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => fence.PruneExpiredTombstonesAsync(DateTimeOffset.UtcNow, default))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task ReserveOwner_ChildRefusesWhenRootOwnerIsErasedOrMissing()
    {
        var pool = CellPool.Desktop.ToWire();

        // Missing root owner row -> child reservation refuses.
        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("child-missing-root", "missing-root", pool, "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatOwnerConflictException>();

        // Erased root owner row -> child reservation refuses with SeatErasedException.
        await _seatStore.ReserveOwnerAsync("erased-root", "erased-root", pool, "t1", "s1", TimeSpan.FromSeconds(5), default);
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(pool, "t1", "s1", TimeSpan.FromSeconds(5), default);

        await FluentActions.Awaiting(() =>
                _seatStore.ReserveOwnerAsync("child-of-erased-root", "erased-root", pool, "t1", "s1", TimeSpan.FromSeconds(5), default))
            .Should().ThrowAsync<SeatErasedException>();
    }

    [Test]
    public async Task MaintenanceService_HostedLoop_CleansAgedErasedOwnersAfterRestart()
    {
        var (_, run) = await StartAsync("Hosted loop cleanup", seatId: "seat-1", tenantId: "tenant-a");
        (await Eraser().EraseAsync(Caller("tenant-a", "seat-1"), default)).Ok.Should().BeTrue();
        _clock.Advance(BrainCellSeatEraser.ErasedOwnerRetention + TimeSpan.FromMinutes(1));

        using var hosted = new BrainCellSeatErasureMaintenanceService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _seatStore,
            _clock,
            _maintLogger);

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !_seatStore.OwnersForTesting.ContainsKey(run.ElsaInstanceId), TimeSpan.FromSeconds(3));
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }

        _seatStore.OwnersForTesting.Should().NotContainKey(run.ElsaInstanceId);
    }

    [Test]
    public async Task Start_WhenStoreNotReady_Returns503SeatBusy_ForFreshAndReplay_AndThroughHttpPipeline()
    {
        var (existingRunId, _) = await StartAsync("Replay seed", seatId: "seat-1", tenantId: "tenant-a");

        // In-memory store itself fails closed when IsReady is false (matching PostgreSQL).
        _seatStore.IsReady = false;
        using (var directScope = _provider.CreateScope())
        {
            var directBridge = directScope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var unreadyFresh = await directBridge.StartAsync(MakeStartRequest("Direct unready", seatId: "seat-1"), default);
            (unreadyFresh.Ok, unreadyFresh.StatusCode, unreadyFresh.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
            var unreadyReplay = await directBridge.StartAsync(MakeStartRequest("Replay seed", seatId: "seat-1", runId: existingRunId), default);
            (unreadyReplay.Ok, unreadyReplay.StatusCode, unreadyReplay.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
        }
        _seatStore.IsReady = true;

        // Store whose IsSeatErasedAsync fails closed with SeatBusyException (unready / triggers disabled).
        var unreadyStore = new ThrowingOnIsErasedStore(_seatStore, new SeatBusyException("seat_erasure_triggers_missing"));
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var opts = sp.GetRequiredService<BrainCellOptions>();
        var bridge = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(),
            sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<IWorkflowDefinitionStore>(),
            sp.GetRequiredService<BrainFlowStoreState>(),
            opts,
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            NullLogger<ElsaBrainCellBridgeService>.Instance,
            runClaimFence: _claimFence,
            seatErasureStore: unreadyStore,
            services: sp);

        // Fresh start returns 503 seat_busy instead of throwing.
        var fresh = await bridge.StartAsync(MakeStartRequest("Fresh unready", seatId: "seat-1"), default);
        (fresh.Ok, fresh.StatusCode, fresh.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

        // Replayed start also returns 503 seat_busy instead of throwing.
        var replayReq = MakeStartRequest("Replay seed", seatId: "seat-1", runId: existingRunId);
        var replay = await bridge.StartAsync(replayReq, default);
        (replay.Ok, replay.StatusCode, replay.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

        // HTTP-level check through BrainCellAuthFilter + BrainCellEndpoints.Start.
        var body = Encoding.UTF8.GetBytes(BrainCellWire.Serialize(replayReq));
        var ts = (ulong)_clock.GetUtcNow().ToUnixTimeMilliseconds();
        var sig = BrainCellSignature.Sign(opts.Key, "POST", BrainCellWire.PathStart, ts, opts.Pool, opts.CellId, "tenant-a", body);
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = BrainCellWire.PathStart;
        http.Request.Body = new MemoryStream(body);
        http.Request.ContentLength = body.Length;
        http.Request.Headers[BrainCellWire.HeaderPool] = opts.Pool.ToWire();
        http.Request.Headers[BrainCellWire.HeaderCellId] = opts.CellId;
        http.Request.Headers[BrainCellWire.HeaderTs] = ts.ToString();
        http.Request.Headers[BrainCellWire.HeaderTenantId] = "tenant-a";
        http.Request.Headers[BrainCellWire.HeaderSig] = sig;
        http.Response.Body = new MemoryStream();
        http.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();

        var filter = new BrainCellAuthFilter(new BrainCellRequestVerifier(opts, _clock), NullLogger<BrainCellAuthFilter>.Instance);
        var result = await filter.InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            async _ => await BrainCellEndpoints.Start(http, bridge, opts, CancellationToken.None));
        await ((IResult)result!).ExecuteAsync(http);
        http.Response.Body.Position = 0;
        var respBody = await new StreamReader(http.Response.Body).ReadToEndAsync();
        http.Response.StatusCode.Should().Be(503);
        respBody.Should().Contain(BrainCellSeatEraser.BusyError);
    }

    [TestCase("40P01")]
    [TestCase("40001")]
    public async Task BridgeEdges_MapDeadlockAndSerializationFailuresTo503SeatBusy(string sqlState)
    {
        var (runId, run) = await StartAsync("Conflict edge", seatId: "seat-1", tenantId: "tenant-a");
        var pgEx = new PostgresException("conflict", "ERROR", "ERROR", sqlState);

        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var bridgeStart = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(),
            sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<IWorkflowDefinitionStore>(),
            sp.GetRequiredService<BrainFlowStoreState>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            NullLogger<ElsaBrainCellBridgeService>.Instance,
            runClaimFence: _claimFence,
            seatErasureStore: new ThrowingOnIsErasedStore(_seatStore, pgEx),
            services: sp);

        var startRes = await bridgeStart.StartAsync(MakeStartRequest("Conflict start", seatId: "seat-1"), default);
        (startRes.Ok, startRes.StatusCode, startRes.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

        var bridgeOp = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(),
            sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<IWorkflowDefinitionStore>(),
            sp.GetRequiredService<BrainFlowStoreState>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            NullLogger<ElsaBrainCellBridgeService>.Instance,
            runClaimFence: new ThrowingAcquireClaimFence(pgEx),
            seatErasureStore: _seatStore,
            services: sp);

        var nextRes = await bridgeOp.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = run.ElsaInstanceId,
            BookmarkToken = run.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
        }, default);
        (nextRes.Ok, nextRes.StatusCode, nextRes.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

        var contRes = await bridgeOp.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = run.ElsaInstanceId,
        }, default);
        (contRes.Ok, contRes.StatusCode, contRes.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
    }

    [Test]
    public async Task ErasedRun_BeforeDelete_HiddenFromListsAndAllRunEndpoints_IncludingRespondPreCheck()
    {
        var caller = Caller("tenant-a", "seat-1");
        var (runId, run) = await StartAsync("Paused erase target", seatId: "seat-1", tenantId: "tenant-a");

        // Advance a second run to await_human so RespondAsync exercises the automatic-direction pre-check lock.
        var (waitRunId, waitStart) = await StartAsync("Wait target", seatId: "seat-1", tenantId: "tenant-a", labels: ["docs", "plan-approval"]);
        InternalCellDirectiveResponse atWait;
        using (var scope = _provider.CreateScope())
        {
            atWait = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                new InternalCellNextStepRequest
                {
                    RunId = waitRunId,
                    Caller = caller,
                    ElsaInstanceId = waitStart.ElsaInstanceId,
                    BookmarkToken = waitStart.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                    },
                }, default)).Value!;
        }
        var wait = atWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Pause erase right after marking owners erased (before batch delete removes WorkflowInstances).
        await _seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(5), default);

        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

            var events = await bridge.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
            (events.StatusCode, events.Error).Should().Be((404, "unknown_instance"));

            var active = await bridge.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default);
            active.Ok.Should().BeTrue();
            active.Value!.Runs.Should().BeEmpty("erased runs must not appear in /active");

            var open = await bridge.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default);
            open.Ok.Should().BeTrue();
            open.Value!.Runs.Should().BeEmpty("erased runs must not appear in /open");

            var eval = await bridge.EvaluateAsync(new InternalCellEvaluateRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
                Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default);
            (eval.StatusCode, eval.Error).Should().Be((404, "unknown_instance"));

            var orc = await bridge.OrcDecideAsync(new InternalCellOrcRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
                Providers = new(), Budget = new BudgetHint(),
            }, default);
            (orc.StatusCode, orc.Error).Should().Be((404, "unknown_instance"));

            var next = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId,
                BookmarkToken = run.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default);
            (next.StatusCode, next.Error).Should().Be((404, "unknown_instance"));

            var cont = await bridge.ContinueAsync(new InternalCellContinueRequest { RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
            (cont.StatusCode, cont.Error).Should().Be((404, "unknown_instance"));

            var cancel = await bridge.CancelAsync(new InternalCellCancelRequest { RunId = runId, Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
            (cancel.StatusCode, cancel.Error).Should().Be((404, "unknown_instance"));

            // RespondAsync automatic-direction first lock must return 404 unknown_instance (not throw).
            var respond = await bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = waitRunId,
                Caller = caller,
                ElsaInstanceId = atWait.ElsaInstanceId,
                BookmarkToken = atWait.BookmarkToken,
                WaitId = wait.WaitId,
                Choice = "approve",
                Answer = "auto direction",
                AnsweredBy = AnsweredBy.Auto,
                Capabilities = new List<string>(),
            }, default);
            (respond.StatusCode, respond.Error).Should().Be((404, "unknown_instance"));
        }
    }

    [Test]
    public async Task Retention_DeletesClaimAndOwnerInOneStep_AndRespectsSeatErasureMark()
    {
        // Case A: Retention running after seat erasure mark backs off and leaves run, claim and owner to the eraser.
        var (_, markedRun) = await StartAsync("Ret marked", seatId: "seat-ret-a", tenantId: "tenant-a");
        await _claimFence.AcquireAsync(markedRun.ElsaInstanceId, createIfMissing: true, default);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = markedRun.ElsaInstanceId }))!;
            var expired = _clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultRunMaxAgeHours + 24));
            inst.Status = Elsa.Workflows.WorkflowStatus.Finished;
            inst.SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = Elsa.Workflows.WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished;
            inst.CreatedAt = expired;
            inst.UpdatedAt = expired;
            await store.SaveAsync(inst, default);
        }
        await _seatStore.MarkSeatErasedAsync(CellPool.Desktop.ToWire(), "tenant-a", "seat-ret-a", BrainCellSeatEraser.SeatEraseGrace, default);

        var retention = new DesktopCellRetentionService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            new DesktopCellRetentionMetrics(),
            NullLogger<DesktopCellRetentionService>.Instance);

        (await retention.SweepOnceAsync(default)).Should().Be(0, "retention must not delete while a seat erasure mark is active");
        _claimFence.Contains(markedRun.ElsaInstanceId).Should().BeTrue();
        _seatStore.OwnersForTesting.Should().ContainKey(markedRun.ElsaInstanceId);

        // Case B: Retention finishing just before erase removes instance, claim AND owner row directly.
        var (_, cleanRun) = await StartAsync("Ret clean", seatId: "seat-ret-b", tenantId: "tenant-a");
        await _claimFence.AcquireAsync(cleanRun.ElsaInstanceId, createIfMissing: true, default);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = cleanRun.ElsaInstanceId }))!;
            var expired = _clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultRunMaxAgeHours + 24));
            inst.Status = Elsa.Workflows.WorkflowStatus.Finished;
            inst.SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = Elsa.Workflows.WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished;
            inst.CreatedAt = expired;
            inst.UpdatedAt = expired;
            await store.SaveAsync(inst, default);
        }

        (await retention.SweepOnceAsync(default)).Should().Be(1);
        _claimFence.Contains(cleanRun.ElsaInstanceId).Should().BeFalse("retention must remove the claim row in the same step");
        _seatStore.OwnersForTesting.Should().NotContainKey(cleanRun.ElsaInstanceId);

        (await Eraser().EraseAsync(Caller("tenant-a", "seat-ret-b"), default)).Ok.Should().BeTrue();
        _claimFence.Contains(cleanRun.ElsaInstanceId).Should().BeFalse();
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
        sp.GetRequiredService<WorkflowSeedReadiness>().MarkReady();
        const string rootId = "tbr-z-root";
        const string childId = "tbr-m-child";
        const string grandChildId = "tbr-a-grandchild";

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
                    Status = Elsa.Workflows.WorkflowStatus.Finished,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                    CreatedAt = old,
                    UpdatedAt = old,
                    WorkflowState = new Elsa.Workflows.State.WorkflowState
                    {
                        Id = id,
                        DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        Status = Elsa.Workflows.WorkflowStatus.Finished,
                        SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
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

    [TestCase("40P01")]
    [TestCase("40001")]
    public async Task FanOut_DeadlockOrSerializationFailure_Returns503AndSameRequestRetrySucceedsWithOneChildSet(string sqlState)
    {
        var (runId, root) = await StartAsync("Fan-out conflict retry", seatId: "seat-1", tenantId: "tenant-a", labels: ["fanout:2"]);
        var req = new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller("tenant-a", "seat-1"),
            ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
            },
        };

        // First call advances parent to SpawnRequest, spawns the children, then hits 40P01/40001 before resuming parent.
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new PostgresException("conflict", "ERROR", "ERROR", sqlState);
            var first = await bridge.NextStepAsync(req, default);
            (first.Ok, first.StatusCode, first.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError),
                "40P01/40001 during fan-out must escape as retryable 503, not 500 fan_out_failed");
        }

        // A DIFFERENT request while parked at SpawnRequest still gets 409 stale_bookmark.
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var wrongBookmark = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller("tenant-a", "seat-1"),
                ElsaInstanceId = root.ElsaInstanceId, BookmarkToken = "wrong-token",
                StepSeq = 1, StageId = "plan", Receipt = req.Receipt,
            }, default);
            (wrongBookmark.Ok, wrongBookmark.StatusCode, wrongBookmark.Error).Should().Be((false, 409, "stale_bookmark"));
        }

        // Sending the EXACT SAME request again completes the spawn with ONE set of children (not 409 stale_bookmark).
        InternalCellDirectiveResponse retried;
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var second = await bridge.NextStepAsync(req, default);
            second.Ok.Should().BeTrue($"same request retry must succeed, got {second.StatusCode} {second.Error}");
            retried = second.Value!;
        }

        var children = retried.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);

        using (var scope = _provider.CreateScope())
        {
            var allChildren = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { root.ElsaInstanceId } }, default)).ToList();
            allChildren.Should().HaveCount(2, "retry must adopt existing children and never create duplicate sets");
            allChildren.Select(c => c.Id).Should().BeEquivalentTo(children.Select(c => c.ElsaInstanceId));
        }

        // After SpawnRequest moved on to AwaitChildren, sending the old bookmark again returns 409 stale_bookmark.
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var afterDone = await bridge.NextStepAsync(req, default);
            (afterDone.Ok, afterDone.StatusCode, afterDone.Error).Should().Be((false, 409, "stale_bookmark"));
        }
    }

    [Test]
    public async Task IsUnstartedInitialChildData_RequiresPositiveProofAndRejectsUnreadableOrStartedState()
    {
        var allowed = ElsaBrainCellBridgeService.InitialChildProperties;

        SeatErasureErrors.IsUnstartedInitialChildData(null, allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("{broken-json", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("{}", allowed).Should().BeFalse("missing properties object");
        SeatErasureErrors.IsUnstartedInitialChildData("""{"subStatus":"Suspended","properties":{}}""", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("""{"subStatus":"Pending","executionLogSequence":1,"properties":{}}""", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("""{"subStatus":"Pending","bookmarks":[{"id":"b1"}],"properties":{}}""", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("""{"subStatus":"Pending","activityExecutionContexts":[{"id":"c1"}],"properties":{}}""", allowed).Should().BeFalse();
        SeatErasureErrors.IsUnstartedInitialChildData("""{"subStatus":"Pending","properties":{"Tamma:BrainCell:Directive":"{}"}}""", allowed).Should().BeFalse();

        var cleanChildJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            subStatus = "Pending",
            executionLogSequence = 0,
            bookmarks = Array.Empty<object>(),
            activityExecutionContexts = Array.Empty<object>(),
            incidents = Array.Empty<object>(),
            properties = new Dictionary<string, object>
            {
                [ElsaBrainCellBridgeService.PropTenant] = "t1",
                [ElsaBrainCellBridgeService.PropPool] = "desktop",
            },
        });
        SeatErasureErrors.IsUnstartedInitialChildData(cleanChildJson, allowed).Should().BeTrue();

        // Real Elsa 3.5.3 IWorkflowStateSerializer output from a genuinely saved unstarted Pending child must be accepted,
        // and any mutation that adds a bookmark, activity context, or disallowed property must be rejected.
        using (var scope = _provider.CreateScope())
        {
            var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            const string unstartedId = "tbr-real-unstarted-1";
            var unstarted = new WorkflowInstance
            {
                Id = unstartedId,
                DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                DefinitionVersionId = "v1",
                ParentWorkflowInstanceId = "tbr-real-parent-1",
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Pending,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = unstartedId,
                    DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Pending,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = "t1",
                        [ElsaBrainCellBridgeService.PropSeat] = "s1",
                        [ElsaBrainCellBridgeService.PropPool] = "desktop",
                        [ElsaBrainCellBridgeService.PropParentInstance] = "tbr-real-parent-1",
                    },
                },
            };
            await instStore.SaveAsync(unstarted, default);
            var reloaded = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = unstartedId }, default))!;
            var realJson = serializer.Serialize(reloaded.WorkflowState);
            SeatErasureErrors.IsUnstartedInitialChildData(realJson, allowed).Should().BeTrue();

            reloaded.WorkflowState.Properties["Tamma:BrainCell:Tenant"] = "wrong-property-name";
            var unknownPropJson = serializer.Serialize(reloaded.WorkflowState);
            SeatErasureErrors.IsUnstartedInitialChildData(unknownPropJson, allowed).Should().BeFalse("unknown property name must fail closed");

            reloaded.WorkflowState.Properties.Remove("Tamma:BrainCell:Tenant");
            reloaded.WorkflowState.Bookmarks.Add(new Elsa.Workflows.Models.Bookmark { Id = "bm-1", Name = "Wait", Hash = "h" });
            var withBookmarkJson = serializer.Serialize(reloaded.WorkflowState);
            SeatErasureErrors.IsUnstartedInitialChildData(withBookmarkJson, allowed).Should().BeFalse("child with bookmark must fail closed");
        }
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

    [Test]
    public async Task All_endpoints_return_503_when_either_schema_store_is_unready_and_succeed_once_released()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock);
        var innerFence = new InMemoryRunClaimFence(clock);
        var fence = new ToggleableRunClaimFence(innerFence);
        var readiness = new WorkflowSeedReadiness();
        readiness.MarkReady();

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton(readiness);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "desktop-cell-schema-both",
            Key = new byte[32],
            PackVersion = "tamma-elsa@test",
            EnableFullV3 = true,
        });
        services.AddSingleton(new Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>());
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<IRunClaimFence>(fence);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();

        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(host);
        var opts = host.GetRequiredService<BrainCellOptions>();
        var flowState = host.GetRequiredService<BrainFlowStoreState>();
        var caller = Caller("tenant-both", "seat-both");

        // Seed two runs while both stores are ready: one at an execute step, one at an await_human wait.
        InternalCellDirectiveResponse stepRun, waitRun;
        const string stepRunId = "run-both-step";
        const string waitRunId = "run-both-wait";
        using (var scope = host.CreateScope())
        {
            var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            stepRun = (await b.StartAsync(MakeStartRequest("Step run", seatId: caller.SeatId, tenantId: caller.TenantId, runId: stepRunId), default)).Value!;
            waitRun = (await b.StartAsync(new InternalCellStartRequest
            {
                RunId = waitRunId,
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Wait run", Summary = "s", Labels = ["docs", "plan-approval"], Language = "csharp" },
                ProtocolVersion = "v2",
                RunContext = new RunContext { DeviceId = "dev-b", ThreadId = "th-b", Origin = RunOrigin.Chat },
            }, default)).Value!;
            var toWait = await b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = waitRunId, Caller = caller, ElsaInstanceId = waitRun.ElsaInstanceId, BookmarkToken = waitRun.BookmarkToken,
                StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "spec" } },
                },
            }, default);
            toWait.Ok.Should().BeTrue();
            waitRun = toWait.Value!;
            waitRun.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        }

        async Task AssertAll503AndUnchangedAsync(string label)
        {
            int instancesBefore;
            int claimsBefore;
            using (var scope = host.CreateScope())
            {
                instancesBefore = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindManyAsync(new WorkflowInstanceFilter(), default)).Count();
                claimsBefore = innerFence.Count;
            }

            using (var scope = host.CreateScope())
            {
                var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var e = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();

                var freshStart = await b.StartAsync(MakeStartRequest($"Fresh-{label}", seatId: caller.SeatId, tenantId: caller.TenantId, runId: $"run-fresh-{label}"), default);
                (freshStart.Ok, freshStart.StatusCode).Should().Be((false, 503), $"{label}: fresh start");

                var replayStart = await b.StartAsync(MakeStartRequest("Step run", seatId: caller.SeatId, tenantId: caller.TenantId, runId: stepRunId), default);
                (replayStart.Ok, replayStart.StatusCode).Should().Be((false, 503), $"{label}: replay start");

                var erase = await e.EraseAsync(caller, default);
                (erase.Ok, erase.StatusCode).Should().Be((false, 503), $"{label}: erase");

                var next = await b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId, BookmarkToken = stepRun.BookmarkToken,
                    StepSeq = 1, StageId = "plan", Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
                }, default);
                (next.Ok, next.StatusCode).Should().Be((false, 503), $"{label}: next-step");

                var waitBody = waitRun.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
                var respond = await b.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = waitRunId, Caller = caller, ElsaInstanceId = waitRun.ElsaInstanceId, BookmarkToken = waitRun.BookmarkToken,
                    WaitId = waitBody.WaitId, Choice = "approve", AnsweredBy = AnsweredBy.User,
                }, default);
                (respond.Ok, respond.StatusCode).Should().Be((false, 503), $"{label}: respond");

                var cont = await b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId,
                }, default);
                (cont.Ok, cont.StatusCode).Should().Be((false, 503), $"{label}: continue");

                var cancel = await b.CancelAsync(new InternalCellCancelRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId,
                }, default);
                (cancel.Ok, cancel.StatusCode).Should().Be((false, 503), $"{label}: cancel");

                var open = await b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default);
                (open.Ok, open.StatusCode).Should().Be((false, 503), $"{label}: open");

                var active = await b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default);
                (active.Ok, active.StatusCode).Should().Be((false, 503), $"{label}: active");

                var events = await b.EventsAsync(new InternalCellEventsRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId,
                }, default);
                (events.Ok, events.StatusCode).Should().Be((false, 503), $"{label}: events");

                var eval = await b.EvaluateAsync(new InternalCellEvaluateRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId, BookmarkToken = stepRun.BookmarkToken,
                    Kind = EvaluateKind.Ambiguity, Autonomy = AutonomyLevel.Guided,
                }, default);
                (eval.Ok, eval.StatusCode).Should().Be((false, 503), $"{label}: evaluate");

                var orc = await b.OrcDecideAsync(new InternalCellOrcRequest
                {
                    RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId, BookmarkToken = stepRun.BookmarkToken,
                }, default);
                (orc.Ok, orc.StatusCode).Should().Be((false, 503), $"{label}: orc");

                var health = (JsonHttpResult<Dictionary<string, object?>>)await BrainCellEndpoints.HealthAsync(
                    opts, flowState, readiness, seatStore, CancellationToken.None, fence);
                health.StatusCode.Should().Be(503, $"{label}: health");
            }

            using (var scope = host.CreateScope())
            {
                var instancesAfter = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindManyAsync(new WorkflowInstanceFilter(), default)).Count();
                instancesAfter.Should().Be(instancesBefore, $"{label}: nothing created or deleted while unready");
                innerFence.Count.Should().Be(claimsBefore, $"{label}: no claim rows modified while unready");
            }
        }

        // Direction 1: seat store ready, claim fence NOT ready.
        seatStore.IsReady = true;
        fence.IsReady = false;
        await AssertAll503AndUnchangedAsync("fence-unready");

        // Release claim fence -> repeat succeeds.
        fence.IsReady = true;
        using (var scope = host.CreateScope())
        {
            var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await b.StartAsync(MakeStartRequest("Fresh-after-fence", seatId: caller.SeatId, tenantId: caller.TenantId, runId: "run-fresh-after-fence"), default)).Ok.Should().BeTrue();
            (await b.StartAsync(MakeStartRequest("Step run", seatId: caller.SeatId, tenantId: caller.TenantId, runId: stepRunId), default)).Ok.Should().BeTrue();
            (await b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default)).Ok.Should().BeTrue();
            (await b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default)).Ok.Should().BeTrue();
            (await b.EventsAsync(new InternalCellEventsRequest { RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId }, default)).Ok.Should().BeTrue();
            (await b.ContinueAsync(new InternalCellContinueRequest { RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId }, default)).Ok.Should().BeTrue();
        }

        // Direction 2: claim fence ready, seat store NOT ready.
        fence.IsReady = true;
        seatStore.IsReady = false;
        await AssertAll503AndUnchangedAsync("seat-unready");

        // Release seat store -> repeat succeeds (including next-step, respond, cancel, erase).
        seatStore.IsReady = true;
        using (var scope = host.CreateScope())
        {
            var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var e = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
            (await b.StartAsync(MakeStartRequest("Fresh-after-seat", seatId: caller.SeatId, tenantId: caller.TenantId, runId: "run-fresh-after-seat"), default)).Ok.Should().BeTrue();
            (await b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default)).Ok.Should().BeTrue();
            (await b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default)).Ok.Should().BeTrue();
            (await b.EventsAsync(new InternalCellEventsRequest { RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId }, default)).Ok.Should().BeTrue();
            (await b.ContinueAsync(new InternalCellContinueRequest { RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId }, default)).Ok.Should().BeTrue();
            var nextOk = await b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId, BookmarkToken = stepRun.BookmarkToken,
                StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('b', 64), ByteLen = 10, Summary = "ok" } },
                },
            }, default);
            nextOk.Ok.Should().BeTrue($"{nextOk.StatusCode} {nextOk.Error}");
            var waitBody = waitRun.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            var respOk = await b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = waitRunId, Caller = caller, ElsaInstanceId = waitRun.ElsaInstanceId, BookmarkToken = waitRun.BookmarkToken,
                WaitId = waitBody.WaitId, Choice = "approve", AnsweredBy = AnsweredBy.User,
            }, default);
            respOk.Ok.Should().BeTrue($"{respOk.StatusCode} {respOk.Error}");
            (await b.CancelAsync(new InternalCellCancelRequest { RunId = stepRunId, Caller = caller, ElsaInstanceId = stepRun.ElsaInstanceId }, default)).Ok.Should().BeTrue();
            var eraseOk = await e.EraseAsync(caller, default);
            eraseOk.Ok.Should().BeTrue($"{eraseOk.StatusCode} {eraseOk.Error}");
            eraseOk.Value!.Erased.Should().BeTrue();
        }
    }

    [Test]
    public async Task ErasedRunSkippingWorkflowResumer_real_elsa_single_pass_reusable_bookmark_with_erased_second_match()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock);
        var resumerLog = new CapturingLogger<ErasedRunSkippingWorkflowResumer>();
        var lockRecorder = new ExcludingDistributedLockProvider();
        var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var erasedSet = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton<ILogger<ErasedRunSkippingWorkflowResumer>>(resumerLog);
        services.AddSingleton(new ReusableStimulusTracker(executions, erasedSet));
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddActivity<ReusableStimulusActivity>();
            elsa.AddWorkflow<ReusableStimulusWorkflow>();
        });
        var instStoreDesc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
        services.Remove(instStoreDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowInstanceStore),
            sp =>
            {
                var innerStore = instStoreDesc switch
                {
                    { ImplementationInstance: IWorkflowInstanceStore i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowInstanceStore)f(sp),
                    { ImplementationType: { } t } => (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return ErasedOnSaveWorkflowInstanceStore.Wrap(innerStore, erasedSet);
            },
            instStoreDesc.Lifetime));
        services.AddSingleton<IDistributedLockProvider>(lockRecorder);
        services.AddErasedRunSkippingWorkflowResumer();

        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);

        async Task<string> StartInstanceAsync(string id, string stimulusKey)
        {
            using var scope = host.CreateScope();
            var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await runtime.CreateClientAsync(id, default);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(ReusableStimulusWorkflow.DefId, Elsa.Common.Models.VersionOptions.Latest),
                Input = new Dictionary<string, object> { ["StimulusKey"] = stimulusKey },
            }, default);
            return (await client.ExportStateAsync(default)).Id;
        }

        // Case 1: [live A (reusable), erased B (2nd place), live C] via BookmarkQueueProcessor.
        const string stim1 = "stim-case-1";
        var idA = await StartInstanceAsync("ordinary-live-A", stim1);
        var idB = await StartInstanceAsync("tbr-erased-B", stim1);
        var idC = await StartInstanceAsync("ordinary-live-C", stim1);
        await seatStore.ReserveOwnerAsync(idB, idB, CellPool.Desktop.ToWire(), "t-res", "s-res-1", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-res", "s-res-1", TimeSpan.FromSeconds(5), default);
        erasedSet[idB] = true;

        string hash1;
        using (var scope = host.CreateScope())
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IStimulusHasher>();
            hash1 = hasher.Hash(Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>(), new ReusableStimulusPayload(stim1));
            var qStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-reusable-1",
                StimulusHash = hash1,
                ActivityTypeName = Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>(),
                CreatedAt = clock.GetUtcNow(),
            }, default);

            var processor = scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>();
            await processor.ProcessAsync(default);

            var remaining = (await qStore.PageAsync(
                Elsa.Common.Models.PageArgs.All,
                new Elsa.Workflows.Runtime.OrderDefinitions.BookmarkQueueItemOrder<DateTimeOffset>(x => x.CreatedAt, Elsa.Common.Entities.OrderDirection.Ascending),
                default)).Items.ToList();
            remaining.Should().BeEmpty("queue item must be deleted once live matches are resumed");
        }

        executions.GetValueOrDefault(idA).Should().Be(1, "reusable bookmark on live A must execute exactly once, never retried");
        executions.GetValueOrDefault(idC).Should().Be(1, "live C after erased B must execute once");
        lockRecorder.AcquiredKeys.Should().Contain(k => k.StartsWith("workflow-resumer:", StringComparison.Ordinal),
            "Elsa's filter lock must still be acquired");

        // Case 2: [live A2 (reusable), erased B2] where A2 is the ONLY live match -> queue item still deleted.
        const string stim2 = "stim-case-2";
        var idA2 = await StartInstanceAsync("ordinary-live-A2", stim2);
        var idB2 = await StartInstanceAsync("tbr-erased-B2", stim2);
        await seatStore.ReserveOwnerAsync(idB2, idB2, CellPool.Desktop.ToWire(), "t-res", "s-res-2", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-res", "s-res-2", TimeSpan.FromSeconds(5), default);
        erasedSet[idB2] = true;

        using (var scope = host.CreateScope())
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IStimulusHasher>();
            var hash2 = hasher.Hash(Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>(), new ReusableStimulusPayload(stim2));
            var qStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-reusable-2",
                StimulusHash = hash2,
                ActivityTypeName = Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>(),
                CreatedAt = clock.GetUtcNow(),
            }, default);
            await scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>().ProcessAsync(default);

            var remaining = (await qStore.PageAsync(
                Elsa.Common.Models.PageArgs.All,
                new Elsa.Workflows.Runtime.OrderDefinitions.BookmarkQueueItemOrder<DateTimeOffset>(x => x.CreatedAt, Elsa.Common.Entities.OrderDirection.Ascending),
                default)).Items.ToList();
            remaining.Should().BeEmpty("queue item with A2 as sole live match must be deleted");
        }
        executions.GetValueOrDefault(idA2).Should().Be(1);

        // Case 3: generic stimulus overload AND ResumeBookmarkRequest overload on [live A3, erased B3, live C3].
        const string stim3 = "stim-case-3";
        var idA3 = await StartInstanceAsync("ordinary-live-A3", stim3);
        var idB3 = await StartInstanceAsync("tbr-erased-B3", stim3);
        var idC3 = await StartInstanceAsync("ordinary-live-C3", stim3);
        await seatStore.ReserveOwnerAsync(idB3, idB3, CellPool.Desktop.ToWire(), "t-res", "s-res-3", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-res", "s-res-3", TimeSpan.FromSeconds(5), default);
        erasedSet[idB3] = true;

        using (var scope = host.CreateScope())
        {
            var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
            var responses = (await resumer.ResumeAsync<ReusableStimulusActivity>(new ReusableStimulusPayload(stim3), cancellationToken: default)).ToList();
            responses.Should().HaveCount(2, "generic stimulus overload must return one response per live match");
            responses.Select(r => r.WorkflowInstanceId).Should().BeEquivalentTo(new[] { idA3, idC3 });
        }
        executions.GetValueOrDefault(idA3).Should().Be(1);
        executions.GetValueOrDefault(idC3).Should().Be(1);

        // ResumeBookmarkRequest overload: when ActivityInstanceId is shared across live + erased bookmarks (or null -> matches all).
        using (var scope = host.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var bms3 = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceIds = new[] { idA3, idB3, idC3 } }, default)).ToList();
            var sharedActInstId = "shared-act-inst-req-1";
            foreach (var bm in bms3)
            {
                bm.ActivityInstanceId = sharedActInstId;
                await bmStore.SaveAsync(bm, default);
            }
            var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
            var reqResponses = (await resumer.ResumeAsync(new ResumeBookmarkRequest { ActivityInstanceId = sharedActInstId }, default)).ToList();
            reqResponses.Should().HaveCount(2, "request overload must return one response per live match in one pass");
            reqResponses.Select(r => r.WorkflowInstanceId).Should().BeEquivalentTo(new[] { idA3, idC3 });
        }
        executions.GetValueOrDefault(idA3).Should().Be(2, "second single-pass call via ResumeBookmarkRequest executes A3 once more");
        executions.GetValueOrDefault(idC3).Should().Be(2);
        var infoEntries = resumerLog.Entries.Where(e => e.Level >= LogLevel.Information).ToList();
        infoEntries.Should().HaveCount(4, "each of the four single-pass calls skipped one erased match");
        infoEntries.Should().OnlyContain(e => e.Message == "Skipped bookmark resume for an erased run.");
        resumerLog.Entries.Should().OnlyContain(e =>
            !e.Message.Contains(idB) && !e.Message.Contains(idB2) && !e.Message.Contains(idB3));
    }

    [Test]
    public async Task WorkflowSeeder_names_the_store_that_actually_failed_with_permission_denied()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var readiness = new WorkflowSeedReadiness();
        var brainOpts = new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "desktop-cell-perm-reason",
            Key = new byte[32],
            PackVersion = "tamma-elsa@test",
        };
        var transientFence = new FailingSchemaClaimFence(new NpgsqlException("transient claim fence error"));
        var permSeatStore = new FailingSchemaSeatStore(
            new PostgresException("permission denied", "ERROR", "ERROR", "42501"),
            failureReason: "seat_erasure_permission_denied");

        var seeder = new WorkflowSeeder(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            brainCell: brainOpts,
            readiness: readiness,
            time: new InstantDelayTimeProvider(),
            claimFence: transientFence,
            seatErasureStore: permSeatStore);

        await seeder.RunSeedLoopAsync(maxAttempts: 2, retryDelay: TimeSpan.Zero, CancellationToken.None);
        readiness.HasFailed.Should().BeTrue();
        readiness.FailureReason.Should().Be("seat_erasure_permission_denied",
            "WorkflowSeeder must report the store that actually threw SQLSTATE 42501, not the other unready store");
    }

    [Test]
    public void ErasedRunSkippingWorkflowResumer_matches_pinned_elsa_runtime_assembly_version()
    {
        var version = typeof(Elsa.Workflows.Runtime.WorkflowResumer).Assembly.GetName().Version;
        version.Should().Be(new Version(3, 5, 3, 0),
            "Elsa.Workflows.Runtime version changed; re-compare ErasedRunSkippingWorkflowResumer against "
            + "Elsa.Workflows.Runtime.WorkflowResumer (distributed lock key/timeout/message, bookmark lookup, "
            + "RunWorkflowInstanceRequest fields, WorkflowInstanceNotFoundException handling, and all IWorkflowResumer overloads).");
    }

    [Test]
    public async Task WorkflowResumer_instance_scoped_filter_with_no_bookmark_returns_empty_under_excluding_lock()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock);
        var lockProvider = new ExcludingDistributedLockProvider();

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
        });
        services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(o =>
            o.LockAcquisitionTimeout = TimeSpan.FromMilliseconds(400));
        services.AddSingleton<IDistributedLockProvider>(lockProvider);
        services.AddErasedRunSkippingWorkflowResumer();

        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);
        using var scope = host.CreateScope();
        var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var responses = (await resumer.ResumeAsync(
            new BookmarkFilter { WorkflowInstanceId = "tbr-unmatched-instance-1" },
            options: null,
            cancellationToken: default)).ToList();
        sw.Stop();

        responses.Should().BeEmpty("instance-scoped filter with no bookmark must return an empty list");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1),
            "must not re-enter the same distributed lock key and block until timeout");
    }

    [Test]
    public async Task BookmarkQueueProcessor_delivers_live_item_after_unmatched_instance_scoped_item_in_same_batch()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock);
        var lockProvider = new ExcludingDistributedLockProvider();
        var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var erasedSet = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton(new ReusableStimulusTracker(executions, erasedSet));
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddActivity<ReusableStimulusActivity>();
            elsa.AddWorkflow<ReusableStimulusWorkflow>();
        });
        services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(o =>
            o.LockAcquisitionTimeout = TimeSpan.FromMilliseconds(400));
        services.AddSingleton<IDistributedLockProvider>(lockProvider);
        services.AddErasedRunSkippingWorkflowResumer();

        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);

        const string liveStim = "stim-after-unmatched";
        string liveId;
        using (var scope = host.CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await runtime.CreateClientAsync("ordinary-live-after-unmatched", default);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(
                    ReusableStimulusWorkflow.DefId, Elsa.Common.Models.VersionOptions.Latest),
                Input = new Dictionary<string, object> { ["StimulusKey"] = liveStim },
            }, default);
            liveId = (await client.ExportStateAsync(default)).Id;

            var hasher = scope.ServiceProvider.GetRequiredService<IStimulusHasher>();
            var activityName = Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>();
            var liveHash = hasher.Hash(activityName, new ReusableStimulusPayload(liveStim));
            var qStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-1-unmatched-instance",
                WorkflowInstanceId = "tbr-no-matching-bookmark-2",
                StimulusHash = "hash-does-not-exist",
                ActivityTypeName = activityName,
                CreatedAt = clock.GetUtcNow(),
            }, default);
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-2-live-after-unmatched",
                StimulusHash = liveHash,
                ActivityTypeName = activityName,
                CreatedAt = clock.GetUtcNow().AddSeconds(1),
            }, default);

            await scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>().ProcessAsync(default);

            var remainingIds = (await qStore.PageAsync(
                Elsa.Common.Models.PageArgs.All,
                new Elsa.Workflows.Runtime.OrderDefinitions.BookmarkQueueItemOrder<DateTimeOffset>(
                    x => x.CreatedAt, Elsa.Common.Entities.OrderDirection.Ascending),
                default)).Items.Select(i => i.Id).ToList();
            remainingIds.Should().NotContain("bmq-2-live-after-unmatched",
                "the live item after an unmatched instance-scoped item must be delivered and removed in the same ProcessAsync");
        }

        executions.GetValueOrDefault(liveId).Should().Be(1,
            "the live item queued behind an unmatched instance-scoped item must execute once in the same batch");
    }

    [Test]
    public async Task WorkflowResumer_bookmark_disappearing_after_lookup_matches_elsa_resumer_response_count()
    {
        async Task<int> RunWithResumerAsync(bool useWrapper)
        {
            var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
            var seatStore = new InMemorySeatErasureStore(clock);
            var lockProvider = new ExcludingDistributedLockProvider();
            var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var erasedSet = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            var vanishArmed = new StrongBox<bool>(false);

            IServiceCollection services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ISeatErasureStore>(seatStore);
            services.AddSingleton(new ReusableStimulusTracker(executions, erasedSet));
            services.AddElsa(elsa =>
            {
                elsa.UseWorkflowManagement();
                elsa.UseWorkflowRuntime();
                elsa.AddActivity<ReusableStimulusActivity>();
                elsa.AddWorkflow<ReusableStimulusWorkflow>();
            });
            var bmDesc = services.Last(d => d.ServiceType == typeof(IBookmarkStore));
            services.Remove(bmDesc);
            services.Add(new ServiceDescriptor(
                typeof(IBookmarkStore),
                sp =>
                {
                    var inner = bmDesc switch
                    {
                        { ImplementationInstance: IBookmarkStore i } => i,
                        { ImplementationFactory: { } f } => (IBookmarkStore)f(sp),
                        { ImplementationType: { } t } => (IBookmarkStore)ActivatorUtilities.CreateInstance(sp, t),
                        _ => throw new InvalidOperationException(),
                    };
                    return VanishingAfterLookupBookmarkStore.Wrap(inner, vanishArmed);
                },
                bmDesc.Lifetime));
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            if (useWrapper)
                services.AddErasedRunSkippingWorkflowResumer();

            await using var host = await ElsaRuntimeHarness.StartHostAsync(services);
            const string stim = "stim-vanishing-bm";
            using var scope = host.CreateScope();
            var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await runtime.CreateClientAsync("ordinary-vanish-1", default);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(
                    ReusableStimulusWorkflow.DefId, Elsa.Common.Models.VersionOptions.Latest),
                Input = new Dictionary<string, object> { ["StimulusKey"] = stim },
            }, default);

            vanishArmed.Value = true;
            var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
            var responses = (await resumer.ResumeAsync<ReusableStimulusActivity>(
                new ReusableStimulusPayload(stim), cancellationToken: default)).ToList();
            return responses.Count;
        }

        var elsaCount = await RunWithResumerAsync(useWrapper: false);
        var wrapperCount = await RunWithResumerAsync(useWrapper: true);
        elsaCount.Should().Be(1, "Elsa's WorkflowResumer executes the workflow client for each bookmark it looked up");
        wrapperCount.Should().Be(elsaCount,
            "ErasedRunSkippingWorkflowResumer must return the same number of responses as Elsa when a bookmark disappears after lookup");
    }

    [Test]
    public async Task BookmarkQueueProcessor_when_triggers_unhealthy_resumes_reusable_live_once_and_deletes_queue_item()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var seatStore = new InMemorySeatErasureStore(clock) { TriggersHealthy = false };
        var lockProvider = new ExcludingDistributedLockProvider();
        var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var erasedSet = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton(new ReusableStimulusTracker(executions, erasedSet));
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddActivity<ReusableStimulusActivity>();
            elsa.AddWorkflow<ReusableStimulusWorkflow>();
        });
        var instStoreDesc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
        services.Remove(instStoreDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowInstanceStore),
            sp =>
            {
                var inner = instStoreDesc switch
                {
                    { ImplementationInstance: IWorkflowInstanceStore i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowInstanceStore)f(sp),
                    { ImplementationType: { } t } => (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return ErasedOnSaveWorkflowInstanceStore.Wrap(inner, erasedSet);
            },
            instStoreDesc.Lifetime));
        services.AddSingleton<IDistributedLockProvider>(lockProvider);
        services.AddErasedRunSkippingWorkflowResumer();

        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);

        async Task<string> StartAsyncLocal(string id, string stimKey)
        {
            using var scope = host.CreateScope();
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(id, default);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(
                    ReusableStimulusWorkflow.DefId, Elsa.Common.Models.VersionOptions.Latest),
                Input = new Dictionary<string, object> { ["StimulusKey"] = stimKey },
            }, default);
            return (await client.ExportStateAsync(default)).Id;
        }

        // Case 1: TriggersHealthy=false, [live reusable A, live Brain B] -> A runs once, item deleted.
        const string stimLive = "stim-unhealthy-live";
        var idA = await StartAsyncLocal("ordinary-live-unhealthy-A", stimLive);
        var idB = await StartAsyncLocal("tbr-live-unhealthy-B", stimLive);

        // Case 2: TriggersHealthy=false, [live reusable A2, erased Brain B2 refusing with P0410] -> A2 runs once, B2 skipped by trigger refusal, item deleted.
        const string stimErased = "stim-unhealthy-erased";
        var idA2 = await StartAsyncLocal("ordinary-live-unhealthy-A2", stimErased);
        var idB2 = await StartAsyncLocal("tbr-erased-unhealthy-B2", stimErased);
        erasedSet[idB2] = true;

        using (var scope = host.CreateScope())
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IStimulusHasher>();
            var actName = Elsa.Workflows.Helpers.ActivityTypeNameHelper.GenerateTypeName<ReusableStimulusActivity>();
            var qStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-unhealthy-1",
                StimulusHash = hasher.Hash(actName, new ReusableStimulusPayload(stimLive)),
                ActivityTypeName = actName,
                CreatedAt = clock.GetUtcNow(),
            }, default);
            await qStore.AddAsync(new BookmarkQueueItem
            {
                Id = "bmq-unhealthy-2",
                StimulusHash = hasher.Hash(actName, new ReusableStimulusPayload(stimErased)),
                ActivityTypeName = actName,
                CreatedAt = clock.GetUtcNow().AddSeconds(1),
            }, default);

            var processor = scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>();
            await processor.ProcessAsync(default);

            var remaining = (await qStore.PageAsync(
                Elsa.Common.Models.PageArgs.All,
                new Elsa.Workflows.Runtime.OrderDefinitions.BookmarkQueueItemOrder<DateTimeOffset>(
                    x => x.CreatedAt, Elsa.Common.Entities.OrderDirection.Ascending),
                default)).Items.ToList();
            remaining.Should().BeEmpty("unhealthy pre-check must fall back to running and deleting the queue items");
        }

        executions.GetValueOrDefault(idA).Should().Be(1, "reusable live A must execute exactly once");
        executions.GetValueOrDefault(idB).Should().Be(0, "prefixed Brain B must be skipped by Elsa's bookmark queue resumer");
        executions.GetValueOrDefault(idA2).Should().Be(1, "reusable live A2 must execute exactly once even when Brain B2 is erased");
        executions.GetValueOrDefault(idB2).Should().Be(0, "erased Brain B2 must be skipped by Elsa's bookmark queue resumer");
    }

    [Test]
    public async Task StartupSchemaGate_and_SingleFireScheduler_gate_in_every_pool_and_release_after_seeder_retry()
    {
        // Pool WITHOUT a Brain cell (Enabled = false, no ISeatErasureStore):
        // due one-shot RunWorkflowTask AND queued command must wait until the claim fence is ready,
        // including across WorkflowSeeder's 2 s attempts and 30 s retry, then each runs exactly once.
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var retryingFence = new RetryingUnreadyClaimFence(failAttempts: 16);
        var readiness = new WorkflowSeedReadiness();
        var runCount = 0;
        var ranTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(new BrainCellOptions { Enabled = false, Pool = CellPool.Saas, CellId = "non-brain", Key = new byte[32], PackVersion = "t" });
        services.AddSingleton(readiness);
        services.AddSingleton<IRunClaimFence>(retryingFence);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
        });
        var rawChannel = Channel.CreateUnbounded<CommandContext>();
        var innerChannel = new Mock<ICommandsChannel>();
        innerChannel.SetupGet(c => c.Reader).Returns(rawChannel.Reader);
        innerChannel.SetupGet(c => c.Writer).Returns(rawChannel.Writer);
        var existingChan = services.LastOrDefault(d => d.ServiceType == typeof(ICommandsChannel));
        if (existingChan is not null) services.Remove(existingChan);
        services.AddSingleton(innerChannel.Object);
        services.AddSchemaGatedBackgroundExecution();

        await using var sp = services.BuildServiceProvider();

        // Schedule a due one-shot RunWorkflowTask-equivalent job and enqueue a command on the gated channel.
        using var scheduler = new SingleFireScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new NullCronParser(),
            clock,
            NullLogger<SingleFireScheduler>.Instance);
        var oneShotTask = new Mock<ITask>();
        oneShotTask.Setup(t => t.ExecuteAsync(It.IsAny<TaskExecutionContext>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref runCount);
                ranTcs.TrySetResult(true);
                return ValueTask.CompletedTask;
            });

        var gatedChannel = sp.GetRequiredService<ICommandsChannel>();
        var cmd = new CommandContext(
            Mock.Of<ICommand>(),
            Mock.Of<ICommandStrategy>(),
            typeof(object),
            new Dictionary<object, object>(),
            sp,
            default);
        gatedChannel.Writer.TryWrite(cmd).Should().BeTrue();
        var drainedCount = 0;
        var drainTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainLoop = Task.Run(async () =>
        {
            if (await gatedChannel.Reader.WaitToReadAsync(default) && gatedChannel.Reader.TryRead(out _))
            {
                Interlocked.Increment(ref drainedCount);
                drainTcs.TrySetResult(true);
            }
        });

        await scheduler.ScheduleAsync("non-brain-oneshot", oneShotTask.Object, new SpecificInstantSchedule(clock.GetUtcNow()), default);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.Delay(120);

        StartupSchemaReadiness.IsReady(sp).Should().BeFalse("claim fence must gate background work in every pool");
        Volatile.Read(ref runCount).Should().Be(0, "one-shot task must not run before the claim fence is ready");
        Volatile.Read(ref drainedCount).Should().Be(0, "queued command must not drain before the claim fence is ready");

        // Start WorkflowSeeder: 15 attempts (2 s apart) fail transiently -> MarkFailed -> 30 s retry -> attempt 16 fails -> next 30 s retry -> attempt 17 succeeds!
        var seeder = new WorkflowSeeder(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            brainCell: sp.GetRequiredService<BrainCellOptions>(),
            readiness: readiness,
            time: clock,
            claimFence: retryingFence);
        await seeder.StartAsync(default);
        try
        {
            for (var step = 0; step < 30 && !retryingFence.IsReady; step++)
            {
                // Advance through the 2 s retries, then the 30 s startup retry loop.
                clock.Advance(step < 16 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30));
                await Task.Delay(25);
            }

            retryingFence.IsReady.Should().BeTrue("WorkflowSeeder retry loop must eventually initialize the claim fence");
            retryingFence.Attempts.Should().BeGreaterOrEqualTo(17, "must have crossed the 15x2s attempts and 30s retry");
            (await Task.WhenAny(ranTcs.Task, Task.Delay(2000))).Should().Be(ranTcs.Task, "scheduled task must run once fence is ready");
            (await Task.WhenAny(drainTcs.Task, Task.Delay(2000))).Should().Be(drainTcs.Task, "queued command must drain once fence is ready");
            await drainLoop;
            await Task.Delay(50);

            Volatile.Read(ref runCount).Should().Be(1, "scheduled one-shot task must run exactly once");
            Volatile.Read(ref drainedCount).Should().Be(1, "queued command must drain exactly once");
        }
        finally
        {
            await seeder.StopAsync(default);
            seeder.Dispose();
        }
    }

    [Test]
    public async Task DesktopCellRetentionService_waits_for_schema_readiness_then_runs_first_sweep_immediately_once()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var unreadyFence = new GatedUnreadyClaimFence();
        var seatStore = new InMemorySeatErasureStore(clock);
        var opts = new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "ret-wait-cell",
            Key = new byte[32],
            PackVersion = "t",
            RetentionSweepMinutes = 30,
        };
        var metrics = new DesktopCellRetentionMetrics();

        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton(opts);
        services.AddSingleton<IRunClaimFence>(unreadyFence);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton(metrics);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
        });
        await using var sp = services.BuildServiceProvider();

        const string expiredId = "tbr-ret-startup-wait-1";
        var old = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultRunMaxAgeHours + 24));
        await seatStore.ReserveOwnerAsync(expiredId, expiredId, CellPool.Desktop.ToWire(), "t1", "s1", TimeSpan.FromSeconds(5), default);
        using (var scope = sp.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            await store.SaveAsync(new WorkflowInstance
            {
                Id = expiredId,
                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                DefinitionVersionId = "v1",
                Status = Elsa.Workflows.WorkflowStatus.Finished,
                SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                CreatedAt = old,
                UpdatedAt = old,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = expiredId,
                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                    Status = Elsa.Workflows.WorkflowStatus.Finished,
                    SubStatus = Elsa.Workflows.WorkflowSubStatus.Finished,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropTenant] = "t1",
                        [ElsaBrainCellBridgeService.PropSeat] = "s1",
                    },
                },
            }, default);
        }

        var retentionLogger = new CapturingLogger<DesktopCellRetentionService>();
        var retention = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            opts,
            clock,
            metrics,
            retentionLogger);
        await retention.StartAsync(default);
        try
        {
            await Task.Delay(120);
            using (var scope = sp.CreateScope())
            {
                var found = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = expiredId }, default);
                found.Should().NotBeNull("retention sweep must wait while schema readiness is false");
            }

            // Release schema readiness WITHOUT advancing the 30-minute sweep timer.
            unreadyFence.Release();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline
                && !retentionLogger.Entries.Any(e => e.Message.Contains("Desktop run retention deleted ", StringComparison.Ordinal)))
            {
                await Task.Delay(25);
            }

            using (var scope = sp.CreateScope())
            {
                (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = expiredId }, default))
                    .Should().BeNull("first retention sweep must run immediately once schema becomes ready, not after RetentionSweepMinutes");
            }
            await Task.Delay(100);
            retentionLogger.Entries.Count(e => e.Message.Contains("Desktop run retention deleted ", StringComparison.Ordinal))
                .Should().Be(1, "first sweep must run exactly once immediately after readiness");
        }
        finally
        {
            await retention.StopAsync(default);
            retention.Dispose();
        }

        // Stopping cleanly on cancellation while still waiting for schema readiness.
        var neverReadyFence = new GatedUnreadyClaimFence();
        IServiceCollection cancelServices = new ServiceCollection();
        cancelServices.AddLogging();
        cancelServices.AddSingleton<IRunClaimFence>(neverReadyFence);
        await using var cancelSp = cancelServices.BuildServiceProvider();
        var cancelRetention = new DesktopCellRetentionService(
            cancelSp.GetRequiredService<IServiceScopeFactory>(),
            opts,
            clock,
            new DesktopCellRetentionMetrics(),
            NullLogger<DesktopCellRetentionService>.Instance);
        await cancelRetention.StartAsync(default);
        await Task.Delay(50);
        await FluentActions.Awaiting(() => cancelRetention.StopAsync(default)).Should().NotThrowAsync();
        cancelRetention.Dispose();
    }

    [Test]
    public async Task BrainCellParkedRunService_waits_for_schema_readiness_then_runs_first_sweep_immediately_once()
    {
        var clock = new ManualTimerProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var unreadyFence = new GatedUnreadyClaimFence();
        var seatStore = new InMemorySeatErasureStore(clock);
        var opts = new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "park-wait-cell",
            Key = new byte[32],
            PackVersion = "t",
            ParkedRunHours = 1,
            RetentionSweepMinutes = 30,
        };

        var parkedStart = await StartAsync("Parked startup wait", seatId: "seat-park-wait", tenantId: "tenant-park");
        var parkedId = parkedStart.Resp.ElsaInstanceId;
        var old = clock.GetUtcNow().AddHours(-5);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = parkedId }, default))!;
            inst.UpdatedAt = old;
            inst.CreatedAt = old;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(inst, default);
        }

        // Wrap the fixture provider with an unready claim fence while sharing the underlying stores & bridge.
        var wrappedScopes = new DelegatingScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), unreadyFence);
        var parkedLogger = new CapturingLogger<BrainCellParkedRunService>();
        var parkedSvc = new BrainCellParkedRunService(
            wrappedScopes,
            opts,
            clock,
            parkedLogger);

        await parkedSvc.StartAsync(default);
        try
        {
            await Task.Delay(120);
            using (var scope = _provider.CreateScope())
            {
                var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = parkedId }, default))!;
                inst.Status.Should().Be(WorkflowStatus.Running, "cancel-recovery sweep must wait while schema readiness is false");
            }

            // Release schema readiness WITHOUT advancing either the 5 s retry timer or the 30 min sweep timer.
            unreadyFence.Release();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline
                && !parkedLogger.Entries.Any(e => e.Message.Contains("Brain cell cancel-recovery sweep finished ", StringComparison.Ordinal)))
            {
                await Task.Delay(25);
            }

            using (var scope = _provider.CreateScope())
            {
                var updated = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = parkedId }, default);
                updated.Should().NotBeNull();
                updated!.Status.Should().Be(WorkflowStatus.Finished,
                    "first cancel-recovery sweep must run immediately once schema becomes ready");
                updated.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            }
            await Task.Delay(100);
            parkedLogger.Entries.Count(e => e.Message.Contains("Brain cell cancel-recovery sweep finished ", StringComparison.Ordinal))
                .Should().Be(1, "first cancel-recovery sweep must run exactly once immediately after readiness");
        }
        finally
        {
            await parkedSvc.StopAsync(default);
            parkedSvc.Dispose();
        }

        // Stopping cleanly on cancellation while still waiting for schema readiness.
        var neverReadyFence = new GatedUnreadyClaimFence();
        var cancelScopes = new DelegatingScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), neverReadyFence);
        var cancelSvc = new BrainCellParkedRunService(
            cancelScopes,
            opts,
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        await cancelSvc.StartAsync(default);
        await Task.Delay(50);
        await FluentActions.Awaiting(() => cancelSvc.StopAsync(default)).Should().NotThrowAsync();
        cancelSvc.Dispose();
    }

    [Test]
    public async Task PrepareExistingChildForSpawn_deletes_leftover_bookmarks_without_instance_and_new_child_resumes_cleanly()
    {
        var caller = Caller("tenant-s3a", "seat-s3a");
        var (runId, start) = await StartAsync("Leftover child bookmarks", seatId: "seat-s3a", tenantId: "tenant-s3a",
            labels: new() { "tamma:chore", "fanout:2" });

        // First attempt: interrupt fan-out before child 1 is created (child 0 is created, parent remains at SpawnRequest).
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutChildCreateForTesting = idx =>
                idx == 1 ? Task.FromException(new InvalidOperationException("simulated crash before child 1")) : Task.CompletedTask;
            var failRes = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                },
            }, default);
            failRes.StatusCode.Should().Be(500);
        }

        // Discover child 1's deterministic id (from parent's SpawnRequest directive) and plant leftover bookmarks with NO WorkflowInstance.
        string child1Id;
        using (var scope = _provider.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var parentInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = start.ElsaInstanceId }, default))!;
            var dir = DesktopStepMailbox.Read(parentInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            dir.Kind.Should().Be(DesktopDirectiveKinds.SpawnRequest);
            child1Id = $"{SeatErasureKeys.BrainInstanceIdPrefix}{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes($"{parentInst.Id}:{dir.BookmarkId}:fanout:1")))[..32].ToLowerInvariant()}";

            (await instStore.FindAsync(new WorkflowInstanceFilter { Id = child1Id }, default))
                .Should().BeNull("child 1 has not been created yet");

            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            await bmStore.SaveAsync(new StoredBookmark
            {
                Id = "leftover-child1-bm-a",
                Name = "DesktopStep",
                Hash = "stale-hash-a",
                WorkflowInstanceId = child1Id,
                CreatedAt = _clock.GetUtcNow(),
            }, default);
            await bmStore.SaveAsync(new StoredBookmark
            {
                Id = "leftover-child1-bm-b",
                Name = "DesktopStep",
                Hash = "stale-hash-b",
                WorkflowInstanceId = child1Id,
                CreatedAt = _clock.GetUtcNow(),
            }, default);
        }

        // Recover via /continue: leftover bookmarks for child 1 must be deleted before creation,
        // only the new child's bookmark survives, and the new child can be resumed cleanly.
        InternalCellDirectiveResponse cont;
        using (var scope = _provider.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var res = await bridge.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId,
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
            }, default);
            res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
            cont = res.Value!;
        }

        var children = cont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        var child1 = children.Should().ContainSingle(c => c.ElsaInstanceId == child1Id).Subject;

        using (var scope = _provider.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var bms = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = child1Id }, default)).ToList();
            bms.Should().ContainSingle("all leftover pre-creation bookmarks must be deleted")
                .Which.Id.Should().Be(child1.BookmarkToken);

            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var step = child1.Step;
            var next = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = caller,
                ElsaInstanceId = child1.ElsaInstanceId,
                BookmarkToken = child1.BookmarkToken,
                StepSeq = 1,
                StageId = step.StageId,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('b', 64), ByteLen = 10, Summary = "ok" } },
                },
            }, default);
            next.Ok.Should().BeTrue($"new child's surviving bookmark must resume cleanly: {next.StatusCode} {next.Error}");
        }
    }

    [Test]
    public async Task PrepareExistingChildForSpawn_preserves_bookmarks_of_existing_child()
    {
        var caller = Caller("tenant-s3b", "seat-s3b");
        var (runId, start) = await StartAsync("Existing child keeps bookmarks", seatId: "seat-s3b", tenantId: "tenant-s3b",
            labels: new() { "tamma:chore", "fanout:2" });

        // Create child 0, then abort before child 1 so parent stays at SpawnRequest with child 0 already created.
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutChildCreateForTesting = idx =>
                idx == 1 ? Task.FromException(new InvalidOperationException("simulated crash after child 0")) : Task.CompletedTask;
            var failRes = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                },
            }, default);
            failRes.StatusCode.Should().Be(500);
        }

        string child0Id;
        List<string> child0BookmarksBefore;
        using (var scope = _provider.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var parentInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = start.ElsaInstanceId }, default))!;
            var dir = DesktopStepMailbox.Read(parentInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            child0Id = $"{SeatErasureKeys.BrainInstanceIdPrefix}{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes($"{parentInst.Id}:{dir.BookmarkId}:fanout:0")))[..32].ToLowerInvariant()}";

            (await instStore.FindAsync(new WorkflowInstanceFilter { Id = child0Id }, default))
                .Should().NotBeNull("child 0 already exists");
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            child0BookmarksBefore = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = child0Id }, default))
                .Select(b => b.Id).ToList();
            child0BookmarksBefore.Should().NotBeEmpty();
        }

        // Recover via /continue: PrepareExistingChildForSpawnAsync finds existing child 0 and must keep all its bookmarks untouched.
        InternalCellDirectiveResponse cont;
        using (var scope = _provider.CreateScope())
        {
            var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                new InternalCellContinueRequest { RunId = runId, Caller = caller, ElsaInstanceId = start.ElsaInstanceId }, default);
            res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
            cont = res.Value!;
        }

        var children = cont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        var child0 = children.Should().ContainSingle(c => c.ElsaInstanceId == child0Id).Subject;
        using (var scope = _provider.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var child0BookmarksAfter = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = child0Id }, default))
                .Select(b => b.Id).ToList();
            child0BookmarksAfter.Should().BeEquivalentTo(child0BookmarksBefore,
                "PrepareExistingChildForSpawnAsync must keep an existing child's bookmarks intact");
            child0BookmarksAfter.Should().Contain(child0.BookmarkToken);

            var next = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = caller,
                    ElsaInstanceId = child0.ElsaInstanceId,
                    BookmarkToken = child0.BookmarkToken,
                    StepSeq = 1,
                    StageId = child0.Step.StageId,
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('c', 64), ByteLen = 10, Summary = "ok" } },
                    },
                }, default);
            next.Ok.Should().BeTrue($"existing child's kept bookmark must resume cleanly: {next.StatusCode} {next.Error}");
        }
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
        string title, string seatId, string tenantId = "tenant-a", List<string>? labels = null, string? runId = null) => new()
    {
        RunId = runId ?? $"run-{Guid.NewGuid():N}",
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
        public sealed record Entry(LogLevel Level, EventId EventId, string Message, Exception? Exception = null);
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue(new Entry(logLevel, eventId, formatter(state, exception), exception));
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
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null)
            => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
            => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null)
            => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => Task.FromResult(true);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
    }

    private sealed class ThrowingOnMarkStore(ISeatErasureStore inner, Exception ex) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => Task.FromException<IReadOnlyList<string>>(ex);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private sealed class ThrowingOnIsErasedStore(ISeatErasureStore inner, Exception ex) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => Task.FromException<bool>(ex);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private sealed class ThrowingAcquireClaimFence(Exception ex) : IRunClaimFence
    {
        public bool IsReady => true;
        public string? FailureReason => null;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => Task.FromException<RunClaimAcquisition?>(ex);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => Task.FromResult(false);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null) => Task.FromException<BookmarkClaimResult>(ex);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => Task.FromResult(false);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UtcNow);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct) => Task.CompletedTask;
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => Task.FromResult(new ClaimBacklogSnapshot(0, null, 0, null, DateTimeOffset.UtcNow));
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class AlwaysTimeoutLockProvider : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new TimeoutLock(name);

        private sealed class TimeoutLock(string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new TimeoutException("lock busy");
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => ValueTask.FromException<IDistributedSynchronizationHandle>(new TimeoutException("lock busy"));
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default) => null;
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default) => ValueTask.FromResult<IDistributedSynchronizationHandle?>(null);
        }
    }

    private sealed class NullCronParser : ICronParser
    {
        public DateTimeOffset GetNextOccurrence(string expression) => DateTimeOffset.MaxValue;
    }

    private sealed class TestCommandsChannel : ICommandsChannel
    {
        private readonly Channel<CommandContext> _channel = Channel.CreateUnbounded<CommandContext>();
        public ChannelWriter<CommandContext> Writer => _channel.Writer;
        public ChannelReader<CommandContext> Reader => _channel.Reader;
    }

    private sealed class GateableClaimFence : IRunClaimFence
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _isReady;
        public bool IsReady => _isReady;
        public string? FailureReason => _isReady ? null : "unready";
        public void SetReady() { _isReady = true; _ready.TrySetResult(); }
        public Task EnsureSchemaAsync(CancellationToken ct = default) { SetReady(); return Task.CompletedTask; }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _isReady ? Task.CompletedTask : _ready.Task.WaitAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => Task.FromResult<RunClaimAcquisition?>(new RunClaimAcquisition(1, null, null));
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => Task.FromResult(true);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null) => Task.FromResult(new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, inputJson));
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => Task.FromResult(false);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UtcNow);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct) => Task.CompletedTask;
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => Task.FromResult(new ClaimBacklogSnapshot(0, null, 0, null, DateTimeOffset.UtcNow));
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class DelayedReadySeatStore(ISeatErasureStore inner, int failCount) : ISeatErasureStore
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private volatile bool _isReady;
        public int EnsureCalls => Volatile.Read(ref _calls);
        public bool IsReady => _isReady;
        public bool TriggersHealthy => _isReady;
        public string? FailureReason => _isReady ? null : "seat_erasure_store_unavailable";
        public Task EnsureSchemaAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) <= failCount)
                throw new NpgsqlException("transient db outage");
            _isReady = true;
            _ready.TrySetResult();
            return Task.CompletedTask;
        }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _isReady ? Task.CompletedTask : _ready.Task.WaitAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => Task.FromResult(_isReady);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private sealed class InstantDelayTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => TimeProvider.System.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : dueTime, period);
    }

    private sealed class ManualTimerProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = new();
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset end;
            lock (_gate) end = _now + by;
            while (true)
            {
                ManualTimer? next;
                lock (_gate)
                {
                    next = _timers.Where(t => t.Due <= end).MinBy(t => t.Due);
                    if (next is null)
                    {
                        if (end > _now) _now = end;
                        return;
                    }
                    _timers.Remove(next);
                    if (next.Due > _now) _now = next.Due;
                }
                next.Tick();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, _now + (dueTime > TimeSpan.Zero ? dueTime : TimeSpan.Zero), () => callback(state));
                _timers.Add(timer);
                return timer;
            }
        }

        private sealed class ManualTimer(ManualTimerProvider owner, DateTimeOffset due, Action tick) : ITimer
        {
            public DateTimeOffset Due => due;
            public void Tick() => tick();
            public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }

    private sealed class ThrowingOnChildCleanupStore(ISeatErasureStore inner, Exception ex) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => Task.FromException(ex);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private sealed class ThrowingOnInstanceErasedStore(ISeatErasureStore inner, Exception ex) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => Task.FromException<bool>(ex);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier);
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
    }

    private sealed class SelectiveTimeoutLockProvider(string timeoutKey) : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new SelectiveLock(name, string.Equals(name, timeoutKey, StringComparison.Ordinal));

        private sealed class SelectiveLock(string name, bool shouldTimeout) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => shouldTimeout ? throw new TimeoutException("child lock busy") : new Handle();
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => shouldTimeout
                    ? ValueTask.FromException<IDistributedSynchronizationHandle>(new TimeoutException("child lock busy"))
                    : ValueTask.FromResult<IDistributedSynchronizationHandle>(new Handle());
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => shouldTimeout ? null : new Handle();
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IDistributedSynchronizationHandle?>(shouldTimeout ? null : new Handle());

            private sealed class Handle : IDistributedSynchronizationHandle
            {
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ToggleableRunClaimFence(IRunClaimFence inner) : IRunClaimFence
    {
        public bool IsReady { get; set; } = true;
        public string? FailureReason => IsReady ? null : "claim_fence_not_ready";
        public Task EnsureSchemaAsync(CancellationToken ct = default) { IsReady = true; return Task.CompletedTask; }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;

        private void RequireReady()
        {
            if (!IsReady)
                throw new InvalidOperationException("Run claim fence is not initialized; call EnsureSchemaAsync at startup.");
        }

        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
        { RequireReady(); return inner.AcquireAsync(instanceId, createIfMissing, ct); }
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null)
        { RequireReady(); return inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey); }
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
        { RequireReady(); return inner.ClearBookmarkClaimAsync(instanceId, generation, ct); }
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct)
        { RequireReady(); return inner.ClearMissingInstanceClaimAsync(instanceId, generation, ct); }
        public Task<bool> IsCurrentAsync(string instanceId, long expectedGeneration, CancellationToken ct)
        { RequireReady(); return inner.IsCurrentAsync(instanceId, expectedGeneration, ct); }
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct)
        { RequireReady(); return inner.HasStoredInputAsync(instanceId, ct); }
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct)
        { RequireReady(); return inner.GetCurrentTimeAsync(ct); }
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct)
        { RequireReady(); return inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct); }
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct)
        { RequireReady(); return inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeInstanceIds, ct); }
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct)
        { RequireReady(); return inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeInstanceIds, ct); }
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
        { RequireReady(); return inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct); }
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct)
        { RequireReady(); return inner.ReleaseSweepLeaseAsync(instanceId, expectedLeaseUntil, ct); }
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct)
        { RequireReady(); return inner.SyncDueAtAsync(instanceId, generation, dueAt, ct); }
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct)
        { RequireReady(); return inner.BackfillDueAtAsync(instanceId, dueAt, ct); }
        public Task BackfillAcceptedAtAsync(CancellationToken ct)
        { RequireReady(); return inner.BackfillAcceptedAtAsync(ct); }
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct)
        { RequireReady(); return inner.GetBacklogSnapshotAsync(ct); }
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        { RequireReady(); return inner.FindPendingClaimIdsAsync(instanceIds, ct); }
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct)
        { RequireReady(); return inner.PruneExpiredTombstonesAsync(olderThan, ct); }
    }

    private sealed class FailingSchemaClaimFence(Exception ex) : IRunClaimFence
    {
        public bool IsReady => false;
        public string? FailureReason => null;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.FromException(ex);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => throw new InvalidOperationException();
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null) => throw new InvalidOperationException();
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => throw new InvalidOperationException();
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> IsCurrentAsync(string instanceId, long expectedGeneration, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => throw new InvalidOperationException();
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => throw new InvalidOperationException();
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => throw new InvalidOperationException();
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => throw new InvalidOperationException();
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct) => throw new InvalidOperationException();
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => throw new InvalidOperationException();
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => throw new InvalidOperationException();
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new InvalidOperationException();
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class FailingSchemaSeatStore(Exception ex, string? failureReason) : ISeatErasureStore
    {
        public bool IsReady => false;
        public bool TriggersHealthy => false;
        public string? FailureReason => failureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.FromException(ex);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null) => throw new SeatBusyException("unready");
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null) => throw new SeatBusyException("unready");
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new SeatBusyException("unready");
        public Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null) => throw new SeatBusyException("unready");
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => throw new SeatBusyException("unready");
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => throw new SeatBusyException("unready");
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => throw new SeatBusyException("unready");
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => throw new SeatBusyException("unready");
    }

    private sealed class ExcludingDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> AcquiredKeys { get; } = new();

        public IDistributedLock CreateLock(string name) => new ExcludingLock(name, _gates.GetOrAdd(name, static _ => new SemaphoreSlim(1, 1)), AcquiredKeys);

        private sealed class ExcludingLock(string name, SemaphoreSlim gate, ConcurrentQueue<string> keys) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                if (!gate.Wait(timeout ?? TimeSpan.FromSeconds(5), cancellationToken))
                    throw new TimeoutException($"Timed out acquiring lock '{name}'.");
                keys.Enqueue(name);
                return new Handle(gate);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                if (!await gate.WaitAsync(timeout ?? TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
                    throw new TimeoutException($"Timed out acquiring lock '{name}'.");
                keys.Enqueue(name);
                return new Handle(gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                if (!gate.Wait(timeout, cancellationToken)) return null;
                keys.Enqueue(name);
                return new Handle(gate);
            }

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                if (!await gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)) return null;
                keys.Enqueue(name);
                return new Handle(gate);
            }

            private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                        gate.Release();
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private sealed class RetryingUnreadyClaimFence(int failAttempts) : IRunClaimFence
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;
        private volatile bool _isReady;
        public int Attempts => Volatile.Read(ref _attempts);
        public bool IsReady => _isReady;
        public string? FailureReason => _isReady ? null : "claim_fence_transient";
        public Task EnsureSchemaAsync(CancellationToken ct = default)
        {
            if (_isReady) return Task.CompletedTask;
            if (Interlocked.Increment(ref _attempts) <= failAttempts)
                return Task.FromException(new NpgsqlException("transient claim fence error"));
            _isReady = true;
            _ready.TrySetResult();
            return Task.CompletedTask;
        }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _isReady ? Task.CompletedTask : _ready.Task.WaitAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => Task.FromResult<RunClaimAcquisition?>(null);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null) => throw new NotSupportedException();
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsCurrentAsync(string instanceId, long expectedGeneration, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => Task.FromResult(false);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UtcNow);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct) => Task.CompletedTask;
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => Task.FromResult(new ClaimBacklogSnapshot(0, null, 0, null, DateTimeOffset.UtcNow));
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class DelegatingScopeFactory(IServiceScopeFactory inner, IRunClaimFence fenceOverride) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), fenceOverride);

        private sealed class Scope(IServiceScope innerScope, IRunClaimFence fenceOverride) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(innerScope.ServiceProvider, fenceOverride);
            public void Dispose() => innerScope.Dispose();
        }

        private sealed class Provider(IServiceProvider innerSp, IRunClaimFence fenceOverride) : IServiceProvider
        {
            public object? GetService(Type serviceType)
                => serviceType == typeof(IRunClaimFence) ? fenceOverride : innerSp.GetService(serviceType);
        }
    }

    private sealed class GatedUnreadyClaimFence : IRunClaimFence
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _isReady;
        public bool IsReady => _isReady;
        public string? FailureReason => _isReady ? null : "claim_fence_unready";
        public void Release() { _isReady = true; _ready.TrySetResult(); }
        public Task EnsureSchemaAsync(CancellationToken ct = default) { Release(); return Task.CompletedTask; }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _isReady ? Task.CompletedTask : _ready.Task.WaitAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => Task.FromResult<RunClaimAcquisition?>(null);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null) => throw new NotSupportedException();
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsCurrentAsync(string instanceId, long expectedGeneration, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => Task.FromResult(false);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => Task.FromResult(DateTimeOffset.UtcNow);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeInstanceIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset expectedLeaseUntil, CancellationToken ct) => Task.CompletedTask;
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => Task.CompletedTask;
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => Task.FromResult(new ClaimBacklogSnapshot(0, null, 0, null, DateTimeOffset.UtcNow));
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.FromResult(0);
    }

    public class VanishingAfterLookupBookmarkStore : DispatchProxy
    {
        private IBookmarkStore _inner = null!;
        private StrongBox<bool> _armed = null!;

        public static IBookmarkStore Wrap(IBookmarkStore inner, StrongBox<bool> armed)
        {
            var proxy = Create<IBookmarkStore, VanishingAfterLookupBookmarkStore>();
            var impl = (VanishingAfterLookupBookmarkStore)(object)proxy;
            impl._inner = inner;
            impl._armed = armed;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            if (targetMethod.Name == nameof(IBookmarkStore.FindManyAsync) && _armed.Value)
            {
                if (result is ValueTask<IEnumerable<StoredBookmark>> vt)
                    return DeleteAfterAsync(vt);
                if (result is Task<IEnumerable<StoredBookmark>> t)
                    return DeleteAfterTaskAsync(t);
            }
            return result;
        }

        private async ValueTask<IEnumerable<StoredBookmark>> DeleteAfterAsync(ValueTask<IEnumerable<StoredBookmark>> innerTask)
        {
            var found = (await innerTask.ConfigureAwait(false)).ToList();
            if (found.Count > 0 && _armed.Value)
            {
                _armed.Value = false;
                await _inner.DeleteAsync(new BookmarkFilter { BookmarkIds = found.Select(b => b.Id).ToList() }, CancellationToken.None).ConfigureAwait(false);
            }
            return found;
        }

        private async Task<IEnumerable<StoredBookmark>> DeleteAfterTaskAsync(Task<IEnumerable<StoredBookmark>> innerTask)
        {
            var found = (await innerTask.ConfigureAwait(false)).ToList();
            if (found.Count > 0 && _armed.Value)
            {
                _armed.Value = false;
                await _inner.DeleteAsync(new BookmarkFilter { BookmarkIds = found.Select(b => b.Id).ToList() }, CancellationToken.None).ConfigureAwait(false);
            }
            return found;
        }
    }

    public sealed class StrongBox<T>(T value)
    {
        public T Value { get; set; } = value;
    }

    private sealed record ReusableStimulusPayload(string Key);

    private sealed class ReusableStimulusTracker(
        ConcurrentDictionary<string, int> executions,
        ConcurrentDictionary<string, bool> erasedSet)
    {
        public ConcurrentDictionary<string, int> Executions => executions;
        public ConcurrentDictionary<string, bool> ErasedSet => erasedSet;
    }

    private sealed class ReusableStimulusActivity : Elsa.Workflows.Activity
    {
        protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            var key = context.WorkflowInput.TryGetValue("StimulusKey", out var raw) ? raw?.ToString() ?? "" : "";
            context.CreateBookmark(new Elsa.Workflows.Models.CreateBookmarkArgs
            {
                Stimulus = new ReusableStimulusPayload(key),
                Callback = OnResumedAsync,
                AutoBurn = false,
            });
            return ValueTask.CompletedTask;
        }

        private static ValueTask OnResumedAsync(ActivityExecutionContext context)
        {
            var tracker = context.GetRequiredService<ReusableStimulusTracker>();
            var id = context.WorkflowExecutionContext.Id;
            tracker.Executions.AddOrUpdate(id, 1, (_, c) => c + 1);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Simulates the PostgreSQL write-guard trigger refusing persistence (SQLSTATE P0410) for erased
    /// instances during <c>DefaultCommitStateHandler</c> (outside Elsa's activity exception handler).
    /// </summary>
    public class ErasedOnSaveWorkflowInstanceStore : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private ConcurrentDictionary<string, bool> _erasedSet = null!;

        public static IWorkflowInstanceStore Wrap(
            IWorkflowInstanceStore inner, ConcurrentDictionary<string, bool> erasedSet)
        {
            var proxy = Create<IWorkflowInstanceStore, ErasedOnSaveWorkflowInstanceStore>();
            var impl = (ErasedOnSaveWorkflowInstanceStore)(object)proxy;
            impl._inner = inner;
            impl._erasedSet = erasedSet;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var isErasedWrite = false;
            if (targetMethod?.Name is nameof(IWorkflowInstanceStore.SaveAsync)
                or nameof(IWorkflowInstanceStore.AddAsync)
                or nameof(IWorkflowInstanceStore.UpdateAsync)
                && args is [WorkflowInstance { Id: { } id }, ..]
                && _erasedSet.ContainsKey(id))
            {
                isErasedWrite = true;
            }
            else if (targetMethod?.Name == nameof(IWorkflowInstanceStore.SaveManyAsync)
                && args is [IEnumerable<WorkflowInstance> instances, ..]
                && instances.Any(i => _erasedSet.ContainsKey(i.Id)))
            {
                isErasedWrite = true;
            }

            if (isErasedWrite)
            {
                var ex = new PostgresException("tamma_instance_erased", "ERROR", "ERROR", SeatErasureErrors.ErasedSqlState);
                return targetMethod!.ReturnType == typeof(ValueTask)
                    ? ValueTask.FromException(ex)
                    : Task.FromException(ex);
            }

            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class ReusableStimulusWorkflow : Elsa.Workflows.WorkflowBase
    {
        public const string DefId = "reusable-stimulus-test-workflow";
        protected override void Build(Elsa.Workflows.IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new ReusableStimulusActivity();
        }
    }
}
