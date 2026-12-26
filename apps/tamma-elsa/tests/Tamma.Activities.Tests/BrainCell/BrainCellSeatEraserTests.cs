using System.Collections.Concurrent;
using System.Reflection;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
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
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>POST /seats/erase</c>: seat erasure and starts exclude each other.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSeatEraserTests
{
    private ServiceProvider _provider = null!;
    private FakeTimeProvider _clock = null!;
    private InMemorySeatErasureStore _seatStore = null!;
    private InMemoryRunClaimFence _claimFence = null!;
    private SeatErasureMetrics _metrics = null!;
    private ConcurrentDictionary<string, bool> _unreadableIds = null!;
    private CapturingLogger<BrainCellSeatEraser> _eraserLogger = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        _seatStore = new InMemorySeatErasureStore(_clock);
        _claimFence = new InMemoryRunClaimFence(_clock);
        _metrics = new SeatErasureMetrics();
        _unreadableIds = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        _eraserLogger = new CapturingLogger<BrainCellSeatEraser>();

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

        // Wrap IWorkflowInstanceStore so tests can simulate unreadable rows on demand.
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
                return FaultingWorkflowInstanceStore.Wrap(inner, _unreadableIds);
            },
            storeDesc.Lifetime));

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32],
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<IRunClaimFence>(_claimFence);
        services.AddSingleton<ISeatErasureStore>(_seatStore);
        services.AddSingleton(_metrics);
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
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
        var mine = await StartAsync("Mine", labels: new() { "fanout:2" });
        var spawn = await Bridge(b => b.NextStepAsync(Next(mine, "plan"), default));
        var children = spawn.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children;
        var second = await StartAsync("Mine too");
        var otherSeat = await StartAsync("Other seat", seatId: "seat-2");
        var otherTenant = await StartAsync("Other tenant", tenantId: "tenant-b");
        (await BookmarkCountAsync(mine.ElsaInstanceId)).Should().BeGreaterThan(0);

        var result = await Eraser().EraseAsync(Caller(), default);

        result.Ok.Should().BeTrue($"erase failed: {result.StatusCode} {result.Error}");
        result.Value!.Erased.Should().BeTrue();
        result.Value.Deleted.Should().Be(4, "two roots plus two fan-out children");
        foreach (var id in children.Select(c => c.ElsaInstanceId).Append(mine.ElsaInstanceId).Append(second.ElsaInstanceId))
            (await InstanceExistsAsync(id)).Should().BeFalse();
        (await BookmarkCountAsync(mine.ElsaInstanceId)).Should().Be(0);
        foreach (var child in children)
            (await BookmarkCountAsync(child.ElsaInstanceId)).Should().Be(0);

        (await InstanceExistsAsync(otherSeat.ElsaInstanceId)).Should().BeTrue("another seat of the same tenant is kept");
        (await InstanceExistsAsync(otherTenant.ElsaInstanceId)).Should().BeTrue("the same seat id in another tenant is kept");

        var again = await Eraser().EraseAsync(Caller(), default);
        again.Ok.Should().BeTrue();
        again.Value!.Deleted.Should().Be(0, "a repeat erase is a no-op");
    }

    [Test]
    public async Task Erase_DeletesFinishedRunsToo()
    {
        var run = await StartAsync("Cancelled");
        var cancel = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = run.ElsaInstanceId,
        }, default));
        cancel.Ok.Should().BeTrue($"cancel failed: {cancel.StatusCode} {cancel.Error}");

        var result = await Eraser().EraseAsync(Caller(), default);

        result.Value!.Deleted.Should().Be(1);
        (await InstanceExistsAsync(run.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Erase_WhenARunIsLocked_DeletesTheRest_AndAnswersBusy_ThenFinishesOnRetry()
    {
        var locked = await StartAsync("Locked");
        var free = await StartAsync("Free");

        var handle = await HoldLockAsync(locked.ElsaInstanceId);
        try
        {
            var busy = await Eraser(TimeSpan.FromMilliseconds(200)).EraseAsync(Caller(), default);
            busy.Ok.Should().BeFalse();
            busy.StatusCode.Should().Be(503);
            busy.Error.Should().Be(BrainCellSeatEraser.BusyError);
            (await InstanceExistsAsync(free.ElsaInstanceId)).Should().BeFalse("other runs are deleted while one is busy");
            (await InstanceExistsAsync(locked.ElsaInstanceId)).Should().BeTrue();
        }
        finally
        {
            await handle.DisposeAsync();
        }
        var retry = await Eraser().EraseAsync(Caller(), default);
        retry.Ok.Should().BeTrue();
        retry.Value!.Deleted.Should().Be(1);
        (await InstanceExistsAsync(locked.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Erase_WhenAChildIsLocked_KeepsTheWholeRun_AndAnswersBusy()
    {
        var root = await StartAsync("Fan-out", labels: new() { "fanout:2" });
        var spawn = await Bridge(b => b.NextStepAsync(Next(root, "plan"), default));
        var children = spawn.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children;

        var handle = await HoldLockAsync(children[1].ElsaInstanceId);
        try
        {
            var busy = await Eraser(TimeSpan.FromMilliseconds(200)).EraseAsync(Caller(), default);
            busy.StatusCode.Should().Be(503);
            (await InstanceExistsAsync(root.ElsaInstanceId)).Should().BeTrue("a run is deleted all or nothing");
            (await InstanceExistsAsync(children[0].ElsaInstanceId)).Should().BeTrue();
        }
        finally
        {
            await handle.DisposeAsync();
        }

        (await Eraser().EraseAsync(Caller(), default)).Value!.Deleted.Should().Be(3);
    }

    [Test]
    public async Task Erase_DeletesChildrenWhoseRootIsAlreadyGone()
    {
        var root = await StartAsync("Orphans", labels: new() { "fanout:2" });
        var spawn = await Bridge(b => b.NextStepAsync(Next(root, "plan"), default));
        var children = spawn.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children;
        using (var scope = _provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>()
                .BulkDeleteAsync(new WorkflowInstanceFilter { Id = root.ElsaInstanceId });

        var result = await Eraser().EraseAsync(Caller(), default);

        result.Value!.Deleted.Should().Be(2);
        foreach (var child in children)
            (await InstanceExistsAsync(child.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Start_AfterErase_IsRefusedUntilGraceExpires_AndOtherSeatsStartNormally()
    {
        var first = await StartAsync("Before erase");
        var erased = await Eraser().EraseAsync(Caller(), default);
        erased.Ok.Should().BeTrue();
        erased.Value!.Deleted.Should().Be(1);

        // Start for the erased seat is refused while the mark is active.
        var refused = await TryStartAsync("After erase");
        refused.Ok.Should().BeFalse();
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);

        // Another seat in the same tenant and same seat id in another tenant are unaffected.
        var otherSeat = await TryStartAsync("Other seat", seatId: "seat-2");
        otherSeat.Ok.Should().BeTrue();
        var otherTenant = await TryStartAsync("Other tenant", tenantId: "tenant-b");
        otherTenant.Ok.Should().BeTrue();

        // Repeated erase renews the grace window.
        _clock.Advance(TimeSpan.FromMinutes(40));
        (await Eraser().EraseAsync(Caller(), default)).Ok.Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(40));
        (await TryStartAsync("Still within renewed grace")).StatusCode.Should().Be(400);

        // Once the mark expires, the seat can start again.
        _clock.Advance(BrainCellSeatEraser.SeatEraseGrace + TimeSpan.FromSeconds(1));
        var afterExpiry = await TryStartAsync("After grace expiry");
        afterExpiry.Ok.Should().BeTrue();
        (await InstanceExistsAsync(first.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Start_WaitingOnExclusiveSeatLock_ReturnsSeatBusy_WhileOtherSeatSucceeds()
    {
        await using var exclusive = await _seatStore.TryAcquireExclusiveSeatLockAsync(
            CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(1), default);
        exclusive.Should().NotBeNull();

        using var scope = _provider.CreateScope();
        var bridge = new ElsaBrainCellBridgeService(
            scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>(),
            scope.ServiceProvider.GetRequiredService<IBookmarkStore>(),
            scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>(),
            scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>(),
            scope.ServiceProvider.GetRequiredService<BrainFlowStoreState>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _provider.GetRequiredService<BrainCellInstanceLocks>(),
            NullLogger<ElsaBrainCellBridgeService>.Instance,
            time: _clock,
            runClaimFence: _claimFence,
            seatErasureStore: _seatStore)
        {
            SeatLockTimeout = TimeSpan.FromMilliseconds(150),
        };

        var busyStart = await bridge.StartAsync(MakeStartRequest("Blocked", seatId: "seat-1"), default);
        busyStart.Ok.Should().BeFalse();
        busyStart.StatusCode.Should().Be(503);
        busyStart.Error.Should().Be(BrainCellSeatEraser.BusyError);

        var otherSeat = await bridge.StartAsync(MakeStartRequest("Unblocked", seatId: "seat-2"), default);
        otherSeat.Ok.Should().BeTrue("another seat's start is not held up by seat-1's lock");
    }

    [Test]
    public async Task Erase_WhenStartHoldsSharedSeatLock_ReturnsSeatBusy()
    {
        await using var shared = await _seatStore.TryAcquireSharedSeatLockAsync(
            CellPool.Desktop.ToWire(), "tenant-a", "seat-1", TimeSpan.FromSeconds(1), default);
        shared.Should().NotBeNull();

        var busy = await Eraser(TimeSpan.FromMilliseconds(150)).EraseAsync(Caller(), default);
        busy.Ok.Should().BeFalse();
        busy.StatusCode.Should().Be(503);
        busy.Error.Should().Be(BrainCellSeatEraser.BusyError);
    }

    [Test]
    public async Task Erase_ContinueAndChildSpawnAfterErase_CreateNothing()
    {
        var run = await StartAsync("Pending fan-out", labels: new() { "fanout:2" });
        (await Eraser().EraseAsync(Caller(), default)).Ok.Should().BeTrue();

        var cont = await Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = run.ElsaInstanceId,
        }, default));
        cont.Ok.Should().BeFalse();
        cont.StatusCode.Should().Be(404);

        var step = await Bridge(b => b.NextStepAsync(Next(run, "plan"), default));
        step.Ok.Should().BeFalse();
        step.StatusCode.Should().Be(404);

        using var scope = _provider.CreateScope();
        var remaining = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .SummarizeManyAsync(new WorkflowInstanceFilter(), default);
        remaining.Should().BeEmpty();
    }

    [Test]
    public async Task Erase_UnreadableRowOfThisSeat_RetriesFiveTimes_ThenDeletesAndErases()
    {
        var run = await StartAsync("Unreadable owned");
        (await _claimFence.TryGetOwnershipAsync(run.ElsaInstanceId, default))
            .Should().Be(new RunInstanceOwnership("desktop", "tenant-a", "seat-1"));
        _unreadableIds[run.ElsaInstanceId] = true;

        for (var attempt = 1; attempt <= BrainCellSeatEraser.UnreadableForceDeleteAfterFailures; attempt++)
        {
            var busy = await Eraser().EraseAsync(Caller(), default);
            busy.Ok.Should().BeFalse($"attempt {attempt} must return 503");
            busy.StatusCode.Should().Be(503);
            busy.Error.Should().Be(BrainCellSeatEraser.BusyError);
            (await InstanceExistsRawAsync(run.ElsaInstanceId)).Should().BeTrue();
        }

        var finalAttempt = await Eraser().EraseAsync(Caller(), default);
        finalAttempt.Ok.Should().BeTrue("after 5 failed erasure calls, the confirmed-owner row is deleted");
        finalAttempt.Value!.Erased.Should().BeTrue();
        finalAttempt.Value.Deleted.Should().Be(1);
        (await InstanceExistsRawAsync(run.ElsaInstanceId)).Should().BeFalse();
        (await _claimFence.TryGetOwnershipAsync(run.ElsaInstanceId, default)).Should().BeNull();
    }

    [Test]
    public async Task Erase_UnreadableRowOfUnknownOwner_NeverDeletes_RaisesErrorLogAndMetricEachTime()
    {
        var run = await StartAsync("Unreadable unknown owner");
        // Remove separate ownership metadata so ownership cannot be determined outside the broken state.
        await _claimFence.ClearOwnershipAsync([run.ElsaInstanceId], default);
        _unreadableIds[run.ElsaInstanceId] = true;

        var calls = BrainCellSeatEraser.UnreadableForceDeleteAfterFailures + 2;
        for (var i = 1; i <= calls; i++)
        {
            var res = await Eraser().EraseAsync(Caller(), default);
            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(503);
            res.Error.Should().Be(BrainCellSeatEraser.BusyError);
            (await InstanceExistsRawAsync(run.ElsaInstanceId)).Should().BeTrue("unknown-owner row is never deleted");
        }

        _metrics.UnreadableUnknownOwnerCount.Should().Be(calls);
        var errorLogs = _eraserLogger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        errorLogs.Should().HaveCount(calls);
        foreach (var entry in errorLogs)
        {
            entry.EventId.Should().Be(BrainCellSeatEraser.UnreadableUnknownOwnerEventId);
            entry.Message.Should().Contain(run.ElsaInstanceId);
            entry.Message.Should().NotContain("tenant-a");
            entry.Message.Should().NotContain("seat-1");
            entry.Message.Should().NotContain("Unreadable unknown owner");
        }
    }

    [Test]
    public async Task Erase_UnreadableRowOfAnotherSeat_DoesNotBlockThisSeatsErase()
    {
        var other = await StartAsync("Other seat broken", seatId: "seat-2");
        var mine = await StartAsync("Mine healthy", seatId: "seat-1");
        _unreadableIds[other.ElsaInstanceId] = true;

        var res = await Eraser().EraseAsync(Caller(seatId: "seat-1"), default);

        res.Ok.Should().BeTrue();
        res.Value!.Erased.Should().BeTrue();
        res.Value.Deleted.Should().Be(1);
        (await InstanceExistsRawAsync(mine.ElsaInstanceId)).Should().BeFalse();
        (await InstanceExistsRawAsync(other.ElsaInstanceId)).Should().BeTrue();
        _metrics.UnreadableUnknownOwnerCount.Should().Be(0);
    }

    [Test]
    public async Task Erase_OtherRowsDeletedDuringScan_DoesNotSkipRemainingOwnedInstances()
    {
        var otherIds = new List<string>();
        var mineIds = new List<string>();
        for (var i = 0; i < 65; i++)
        {
            otherIds.Add((await StartAsync($"Other {i}", seatId: "seat-2")).ElsaInstanceId);
            mineIds.Add((await StartAsync($"Mine {i}", seatId: "seat-1")).ElsaInstanceId);
        }

        var eraser = Eraser();
        eraser.OnScanBatchForTesting = async (batchIndex, ct) =>
        {
            if (batchIndex == 0)
            {
                using var scope = _provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>()
                    .BulkDeleteAsync(new WorkflowInstanceFilter { Ids = otherIds.Take(10).ToList() }, ct);
            }
        };

        var res = await eraser.EraseAsync(Caller(seatId: "seat-1"), default);

        res.Ok.Should().BeTrue();
        res.Value!.Deleted.Should().Be(mineIds.Count);
        foreach (var id in mineIds)
            (await InstanceExistsAsync(id)).Should().BeFalse();
    }

    [Test]
    public void Wire_RequestAndResponse_UseTheProtocolNames()
    {
        var request = BrainCellWire.Deserialize<InternalCellEraseSeatRequest>(System.Text.Encoding.UTF8.GetBytes(
            """{"caller":{"tenant_id":"tenant-a","seat_id":"seat-1","seat_tier":"pro","pool":"desktop"}}"""));
        request.Caller.SeatId.Should().Be("seat-1");
        BrainCellWire.Serialize(new EraseSeatResponse { Deleted = 3 })
            .Should().Contain("\"erased\":true").And.Contain("\"deleted\":3");
    }

    [Test]
    public async Task Erase_RejectsAnEmptySeat()
    {
        var result = await Eraser().EraseAsync(Caller(seatId: ""), default);
        result.StatusCode.Should().Be(400);
    }

    private async Task<IAsyncDisposable> HoldLockAsync(string instanceId)
    {
        var key = WorkflowInstanceLock.KeyForInstance(instanceId);
        var distributed = _provider.GetService<IDistributedLockProvider>();
        return distributed is not null
            ? await distributed.AcquireLockAsync(key)
            : new Sync(await _provider.GetRequiredService<BrainCellInstanceLocks>().AcquireAsync(key, default));
    }

    private sealed class Sync(IDisposable inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private BrainCellSeatEraser Eraser(TimeSpan? lockTimeout = null) => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        _provider.GetRequiredService<BrainCellOptions>(),
        _eraserLogger,
        _seatStore,
        _metrics)
    {
        LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5),
    };

    private async Task<bool> InstanceExistsAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }) is not null;
    }

    private async Task<bool> InstanceExistsRawAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var summaries = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .SummarizeManyAsync(new WorkflowInstanceFilter { Id = instanceId });
        return summaries.Any();
    }

    private async Task<int> BookmarkCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId });
        return found.Count();
    }

    private static InternalCellStartRequest MakeStartRequest(
        string title, List<string>? labels = null, string tenantId = "tenant-a", string seatId = "seat-1") => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(tenantId, seatId),
        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
        Issue = new IssueContext { Title = title, Summary = string.Empty, Labels = labels ?? new(), Language = "csharp" },
        ProtocolVersion = "v2",
    };

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(
        string title, List<string>? labels = null, string tenantId = "tenant-a", string seatId = "seat-1")
        => Bridge(b => b.StartAsync(MakeStartRequest(title, labels, tenantId, seatId), default));

    private async Task<InternalCellDirectiveResponse> StartAsync(
        string title, List<string>? labels = null, string tenantId = "tenant-a", string seatId = "seat-1")
    {
        var result = await TryStartAsync(title, labels, tenantId, seatId);
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellNextStepRequest Next(InternalCellDirectiveResponse current, string stage) => new()
    {
        RunId = "run-1",
        Caller = Caller(),
        ElsaInstanceId = current.ElsaInstanceId,
        BookmarkToken = current.BookmarkToken,
        StepSeq = 1,
        StageId = stage,
        Receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        },
    };

    private static InternalCaller Caller(string tenantId = "tenant-a", string seatId = "seat-1")
        => new() { TenantId = tenantId, SeatId = seatId, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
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

    private class FaultingWorkflowInstanceStore : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private ConcurrentDictionary<string, bool> _unreadableIds = null!;

        public static IWorkflowInstanceStore Wrap(IWorkflowInstanceStore inner, ConcurrentDictionary<string, bool> unreadableIds)
        {
            var proxy = Create<IWorkflowInstanceStore, FaultingWorkflowInstanceStore>();
            var impl = (FaultingWorkflowInstanceStore)(object)proxy!;
            impl._inner = inner;
            impl._unreadableIds = unreadableIds;
            return proxy!;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null
                && (targetMethod.Name is nameof(IWorkflowInstanceStore.FindAsync) or nameof(IWorkflowInstanceStore.FindManyAsync))
                && args is { Length: > 0 }
                && args[0] is WorkflowInstanceFilter filter
                && ((!string.IsNullOrEmpty(filter.Id) && _unreadableIds.ContainsKey(filter.Id))
                    || (filter.Ids?.Any(id => _unreadableIds.ContainsKey(id)) == true)))
            {
                throw new InvalidOperationException("Simulated unreadable workflow state.");
            }
            return targetMethod!.Invoke(_inner, args);
        }
    }
}
