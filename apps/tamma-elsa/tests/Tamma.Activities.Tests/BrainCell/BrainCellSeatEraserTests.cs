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
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>POST /seats/erase</c>: account deletion removes the seat's runs from the cell.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSeatEraserTests
{
    private ElsaRuntimeHarness.Host _provider = null!;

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
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32],
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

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

    /// <summary>A run that cannot be read could be the seat's, so the answer never says that everything is gone.</summary>
    [Test]
    public async Task Erase_WhenARunCannotBeRead_DeletesTheRest_AndAnswersNotComplete()
    {
        var mine = await StartAsync("Mine");
        var unreadable = await StartAsync("Somebody else's", seatId: "seat-2");

        BrainCellSeatEraser Failing(Func<WorkflowInstanceFilter, bool> fails) => new(
            new DesktopCellRetentionExecutionTests.FailingReadScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), fails),
            _provider.GetRequiredService<BrainCellOptions>(), NullLogger<BrainCellSeatEraser>.Instance) { LockTimeout = TimeSpan.FromSeconds(5) };
        var result = await Failing(f => f.Id == unreadable.ElsaInstanceId || f.Ids?.Contains(unreadable.ElsaInstanceId) == true).EraseAsync(Caller(), default);

        (result.Ok, result.StatusCode, result.Error).Should().Be((false, 503, "seat_erase_not_complete"));
        (await InstanceExistsAsync(mine.ElsaInstanceId)).Should().BeFalse("what can be read is deleted all the same");
        (await InstanceExistsAsync(unreadable.ElsaInstanceId)).Should().BeTrue();

        // The daily count says how many there are, and nothing else about them.
        var log = new RecordingLogger();
        async Task<int> CountAsync(Func<WorkflowInstanceFilter, bool> fails) => await new BrainCellUnreadableRunsService(
            new DesktopCellRetentionExecutionTests.FailingReadScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), fails),
            _provider.GetRequiredService<BrainCellOptions>(), TimeProvider.System, log).CountAsync(default);
        (await CountAsync(f => f.Id == unreadable.ElsaInstanceId || f.Ids?.Contains(unreadable.ElsaInstanceId) == true)).Should().Be(1);
        (await CountAsync(_ => false)).Should().Be(0);
        log.Lines.Should().Equal("Error: Runs this cell cannot read: 1.", "Information: Runs this cell cannot read: 0.");

        // Once it can be read again the erase is complete, and the other seat's run stays.
        (await Eraser().EraseAsync(Caller(), default)).Ok.Should().BeTrue();
        (await InstanceExistsAsync(unreadable.ElsaInstanceId)).Should().BeTrue();
    }

    /// <summary>More runs than one page holds, and one of the first page goes while the next is still to be read.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task Erase_WhenARunGoesBetweenTwoPages_StillSeesTheLastOne(bool lastIsUnreadable)
    {
        var other = await StartAsync("Somebody else's", seatId: "seat-2");
        var last = await CopyAsync((await StartAsync("Mine")).ElsaInstanceId, "zzz-last");
        (await DeleteAsync((await OwnIdsAsync()).Where(id => id != last))).Should().BeGreaterThan(0);
        // With the one they are copied from: a page of 100, and the last one alone on the next.
        for (var i = 0; i < 99; i++) await CopyAsync(other.ElsaInstanceId, $"000-{i:000}");

        IServiceScopeFactory Changing()
        {
            var gone = false;
            return new DesktopCellRetentionExecutionTests.FailingReadScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), f =>
            {
                if (!gone && f.Ids?.Contains("000-000") == true)
                {
                    gone = true;
                    DeleteAsync(["000-000"]).GetAwaiter().GetResult();
                }
                return lastIsUnreadable && (f.Id == last || f.Ids?.Contains(last) == true);
            });
        }

        var unreadable = await new BrainCellUnreadableRunsService(Changing(), _provider.GetRequiredService<BrainCellOptions>(), TimeProvider.System,
            NullLogger<BrainCellUnreadableRunsService>.Instance).CountAsync(default);
        (await InstanceExistsAsync("000-000")).Should().BeFalse("it went while the runs were read");
        unreadable.Should().Be(lastIsUnreadable ? 1 : 0);

        await CopyAsync(other.ElsaInstanceId, "000-000");
        var result = await new BrainCellSeatEraser(Changing(), _provider.GetRequiredService<BrainCellOptions>(), NullLogger<BrainCellSeatEraser>.Instance).EraseAsync(Caller(), default);
        (await InstanceExistsAsync("000-000")).Should().BeFalse();
        if (lastIsUnreadable) (result.Ok, result.Error).Should().Be((false, BrainCellSeatEraser.NotCompleteError));
        else
        {
            (result.Ok, result.Value?.Deleted).Should().Be((true, 1L));
            (await InstanceExistsAsync(last)).Should().BeFalse();
        }
    }

    private async Task<string> CopyAsync(string instanceId, string id)
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var i = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
        {
            Id = id, DefinitionId = i.DefinitionId, DefinitionVersionId = i.DefinitionVersionId, Version = i.Version, WorkflowState = i.WorkflowState,
            Status = i.Status, SubStatus = i.SubStatus, CreatedAt = i.CreatedAt, UpdatedAt = i.UpdatedAt, ParentWorkflowInstanceId = i.ParentWorkflowInstanceId,
        });
        return id;
    }

    private async Task<List<string>> OwnIdsAsync()
    {
        using var scope = _provider.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter());
        return all.Where(i => i.WorkflowState.Properties.Values.Any(v => Equals(v, "seat-1"))).Select(i => i.Id).ToList();
    }

    private async Task<long> DeleteAsync(IEnumerable<string> ids)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().DeleteAsync(new WorkflowInstanceFilter { Ids = ids.ToList() });
    }

    [Test]
    public async Task Erase_WhenARunIsLocked_DeletesTheRest_AndAnswersBusy_ThenFinishesOnRetry()
    {
        var locked = await StartAsync("Locked");
        var free = await StartAsync("Free");

        // Hold the run's lock the way the bridge does: the distributed provider when one is
        // registered, otherwise the in-process locks.
        var key = WorkflowInstanceLock.KeyForInstance(locked.ElsaInstanceId);
        var distributed = _provider.GetService<IDistributedLockProvider>();
        IAsyncDisposable handle = distributed is not null
            ? await distributed.AcquireLockAsync(key)
            : new Sync(await _provider.GetRequiredService<BrainCellInstanceLocks>().AcquireAsync(key, default));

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
    public void Wire_RequestAndResponse_UseTheProtocolNames()
    {
        var request = BrainCellWire.Deserialize<InternalCellEraseSeatRequest>(System.Text.Encoding.UTF8.GetBytes(
            """{"caller":{"tenant_id":"tenant-a","seat_id":"seat-1","seat_tier":"pro","pool":"desktop"}}"""));
        request.Caller.SeatId.Should().Be("seat-1");
        BrainCellWire.Serialize(new EraseSeatResponse { Deleted = 3 })
            .Should().Contain("\"erased\":true").And.Contain("\"deleted\":3");
    }

    private async Task<IAsyncDisposable> HoldLockAsync(string instanceId)
    {
        var key = WorkflowInstanceLock.KeyForInstance(instanceId);
        var distributed = _provider.GetService<IDistributedLockProvider>();
        return distributed is not null
            ? await distributed.AcquireLockAsync(key)
            : new Sync(await _provider.GetRequiredService<BrainCellInstanceLocks>().AcquireAsync(key, default));
    }

    [Test]
    public async Task Erase_RejectsAnEmptySeat()
    {
        var result = await Eraser().EraseAsync(Caller(seatId: ""), default);
        result.StatusCode.Should().Be(400);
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
        NullLogger<BrainCellSeatEraser>.Instance)
    {
        LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5),
    };

    private async Task<bool> InstanceExistsAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }) is not null;
    }

    private async Task<int> BookmarkCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId });
        return found.Count();
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(
        string title, List<string>? labels = null, string tenantId = "tenant-a", string seatId = "seat-1")
    {
        var result = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(tenantId, seatId),
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = title, Summary = string.Empty, Labels = labels ?? new(), Language = "csharp" },
            ProtocolVersion = "v2",
        }, default));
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

    private sealed class RecordingLogger : ILogger<BrainCellUnreadableRunsService>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }
}
