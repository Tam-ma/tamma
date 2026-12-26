using System.Reflection;
using Elsa.Common.Services;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Mappers;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Scheduling;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A cell restarts while runs wait on a person, and the waits are overdue when it comes back. With
/// Elsa 3.5.3's own scheduler this ended the process and left the runs waiting for ever.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class OverdueWaitRestartTests
{
    /// <summary>Many at once: with Elsa's scheduler a single overdue wait only sometimes fires twice.</summary>
    [Test]
    public async Task OverdueWaits_ExpireOnce_AfterARestart()
    {
        var disk = new Stores();
        var instances = await ParkOverdueRunsAsync(disk, 100);

        using var busy = new BusyThreadPool();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        await ExpectExpiredOnceAsync(cell, disk, instances);
    }

    /// <summary>
    /// The resume has already deleted the wait's bookmarks when saving the run fails, so only a
    /// retry can bring the wait back.
    /// </summary>
    [Test]
    public async Task AnOverdueWait_WhoseRunCannotBeSaved_IsTriedAgain()
    {
        var disk = new Stores();
        var instances = await ParkOverdueRunsAsync(disk, 1);

        disk.SavesToFail = 2;
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler>(sp => new SingleFireScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICronParser>(), TimeProvider.System,
            NullLogger<SingleFireScheduler>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(50) })));

        await ExpectExpiredOnceAsync(cell, disk, instances);
        disk.SavesToFail.Should().BeNegative("both failures were used up");
    }

    /// <summary>The runtime schedules the wait again itself when another cell holds the run's lock too long.</summary>
    [Test]
    public async Task AnOverdueWait_WhoseRunIsLocked_ExpiresLater()
    {
        var disk = new Stores();
        var instances = await ParkOverdueRunsAsync(disk, 1);

        var attempts = 0;
        var runLock = new Mock<IDistributedLock>();
        runLock.Setup(l => l.AcquireAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).Returns(() =>
            Interlocked.Increment(ref attempts) == 1
                ? throw new TimeoutException("Another cell holds the lock.")
                : ValueTask.FromResult(Mock.Of<IDistributedSynchronizationHandle>()));
        var locks = Mock.Of<IDistributedLockProvider>(p => p.CreateLock(It.IsAny<string>()) == runLock.Object);
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), locks);

        await ExpectExpiredOnceAsync(cell, disk, instances);
        attempts.Should().BeGreaterThan(1);
    }

    /// <summary>Runs a cell that stops while its runs wait, and returns once the waits are overdue.</summary>
    private static async Task<List<string>> ParkOverdueRunsAsync(Stores disk, int runs)
    {
        var instances = new List<string>();
        await using (var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>())))
        {
            for (var i = 0; i < runs; i++) instances.Add(await ParkOnHumanWaitAsync(cell, i));
        }
        disk.Bookmarks.List().Should().HaveCount(runs * 2, "each run waits on an answer and on its timeout");
        await Task.Delay(1100);
        return instances;
    }

    private static async Task ExpectExpiredOnceAsync(IServiceProvider cell, Stores disk, List<string> instances)
    {
        foreach (var id in instances)
        {
            await ElsaRuntimeHarness.WaitForFinishedAsync(cell, id);
            (await EventsAsync(cell, id)).Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
        }
        disk.Bookmarks.List().Should().BeEmpty();
    }

    /// <summary>What a cell's database keeps over a restart.</summary>
    public sealed class Stores
    {
        public int SavesToFail;
        public MemoryStore<WorkflowDefinition> Definitions { get; } = new();
        public MemoryStore<WorkflowInstance> Instances { get; } = new();
        public MemoryStore<StoredBookmark> Bookmarks { get; } = new();
        public InMemorySeatErasureStore SeatErasure { get; } = new();
    }

    private static async Task<ServiceProvider> StartCellAsync(
        Stores disk, Action<IServiceCollection> scheduler, IDistributedLockProvider? locks = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddSingleton<ISeatErasureStore>(disk.SeatErasure);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
                DatabaseLikeStore.Over(sp, disk)));
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        scheduler(services);
        LockRuntime(services, locks);
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        var cell = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(cell);
        await SampleFlowCell.SeedAsync(cell);
        return cell;
    }

    /// <summary>Wraps the runtime as Program.cs does.</summary>
    private static void LockRuntime(IServiceCollection services, IDistributedLockProvider? locks)
    {
        var elsa = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(elsa);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsa.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsa.ImplementationType!)),
            locks,
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            workflowScheduler: sp.GetRequiredService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50)), elsa.Lifetime));
    }

    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    /// <summary>Starts a run and brings it to a plan approval that times out after a second.</summary>
    private static async Task<string> ParkOnHumanWaitAsync(IServiceProvider cell, int n)
    {
        using var scope = cell.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var started = (await bridge.StartAsync(new InternalCellStartRequest
        {
            RunId = $"run-{n}",
            Caller = Caller,
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext
            {
                Title = "Overdue wait",
                Summary = string.Empty,
                Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"],
                Language = "csharp",
            },
            ProtocolVersion = "v2",
        }, default)).Value!;
        var waiting = (await bridge.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-{n}",
            Caller = Caller,
            ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
        }, default)).Value!;
        waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        return started.ElsaInstanceId;
    }

    private static async Task<List<RunEventDto>> EventsAsync(IServiceProvider cell, string instanceId)
    {
        using var scope = cell.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().EventsAsync(
            new InternalCellEventsRequest { RunId = "run-1", Caller = Caller, ElsaInstanceId = instanceId }, default);
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!.Events;
    }

    /// <summary>
    /// Treats a run as the EF store does, where the memory store differs: it saves and loads a
    /// serialized copy, and refuses a save whose token is cancelled. Fails the next saves on request.
    /// </summary>
    public class DatabaseLikeStore : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private IWorkflowStateSerializer _serializer = null!;
        private Stores _disk = null!;

        public static IWorkflowInstanceStore Over(IServiceProvider sp, Stores disk)
        {
            var store = Create<IWorkflowInstanceStore, DatabaseLikeStore>();
            var self = (DatabaseLikeStore)(object)store;
            self._inner = sp.GetRequiredService<MemoryWorkflowInstanceStore>();
            self._serializer = sp.GetRequiredService<IWorkflowStateSerializer>();
            self._disk = disk;
            return store;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IWorkflowInstanceStore.SaveAsync))
            {
                if (((CancellationToken)args![1]!) is { IsCancellationRequested: true } ct)
                    return ValueTask.FromCanceled(ct);
                if (Interlocked.Decrement(ref _disk.SavesToFail) >= 0)
                    return ValueTask.FromException(new IOException("The database is away."));
                return _inner.SaveAsync(Copy((WorkflowInstance)args[0]!)!);
            }
            var result = method.Invoke(_inner, args);
            return method.Name == nameof(IWorkflowInstanceStore.FindAsync)
                ? ValueTask.FromResult(Copy(((ValueTask<WorkflowInstance?>)result!).Result))
                : result;
        }

        private WorkflowInstance? Copy(WorkflowInstance? instance) => instance is null
            ? null
            : new WorkflowStateMapper().Map(_serializer.Deserialize(_serializer.Serialize(instance.WorkflowState)));
    }

    /// <summary>Makes a timer's tick wait for a thread, as on a small machine that is starting up.</summary>
    private sealed class BusyThreadPool : IDisposable
    {
        private volatile bool _stop;

        public BusyThreadPool()
        {
            for (var i = 0; i < Environment.ProcessorCount * 4; i++) ThreadPool.QueueUserWorkItem(Work);
        }

        private void Work(object? state)
        {
            if (_stop) return;
            Thread.Sleep(1);
            ThreadPool.QueueUserWorkItem(Work);
        }

        public void Dispose() => _stop = true;
    }

    private sealed class NeverFires : IScheduler
    {
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default) => default;
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys = null, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) => default;
    }
}
