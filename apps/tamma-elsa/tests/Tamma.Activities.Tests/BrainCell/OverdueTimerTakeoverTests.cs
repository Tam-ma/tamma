using System.Collections.Concurrent;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Scheduling;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Multi-cell tests for overdue <c>Elsa.Delay</c> timer takeover when the cell holding the
/// in-memory <see cref="SingleFireScheduler"/> job dies (no restart): a healthy peer picks up
/// both retry pauses and person-wait deadlines and fires each exactly once, even when multiple
/// healthy cells sweep concurrently.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class OverdueTimerTakeoverTests
{
    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-takeover", SeatId = "seat-takeover", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread) => new()
    {
        DeviceId = "dev-takeover", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static List<string> RetryCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static BrainFlowFile RetryFlow(string id, int pauseSeconds) => SampleSubFlows.File(id, $$"""
    {
      "retry_backoff_seconds": [{{pauseSeconds}}],
      "stages": [
        { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
          "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    [Test]
    public async Task Dead_cell_retry_pause_is_picked_up_by_healthy_peer_and_fires_exactly_once()
    {
        var flow = RetryFlow("sample-takeover-retry", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Start healthy peer cell B BEFORE cell A even creates the run (so cell B's startup
        // scheduler never saw the timer, and cell B is never restarted).
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(150),
            overdueGrace: TimeSpan.FromMilliseconds(100),
            extraFlows: [flow]);

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-dead-retry", Caller = Caller, WorkflowId = "sample-takeover-retry",
                Issue = new IssueContext { Title = "Dead cell retry" }, ProtocolVersion = "v2",
                RunContext = Context("th-dead-retry"), Capabilities = RetryCaps,
            }, default))).Value!;

            var paused = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-dead-retry", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;

            // Kill cell A BEFORE the 1 s timer fires: its in-memory SingleFireScheduler dies here,
            // while the Elsa.Delay row stays in the shared bookmark store.
            await StopCellAsync(cellA);
        }

        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Without restarting anything, healthy peer cell B must pick up the overdue retry pause
        // and fire it exactly once.
        InternalCellDirectiveResponse? ready = null;
        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-dead-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                ready = cont;
                return true;
            }
            return false;
        }, "healthy peer cell B to take over and fire the dead cell's retry pause", TimeSpan.FromSeconds(5));

        ready.Should().NotBeNull();
        // Give any accidental duplicate firing time to manifest, then assert exactly one firing.
        await Task.Delay(350);

        var events = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-dead-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1,
            "an overdue retry timer taken over by a peer cell must fire exactly once");
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
    }

    [Test]
    public async Task Dead_cell_person_wait_deadline_is_picked_up_by_healthy_peer_and_fires_exactly_once()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Start healthy peer cell B first (never restarted).
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(150),
            overdueGrace: TimeSpan.FromMilliseconds(100));

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30)))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-dead-human", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Dead cell person deadline",
                    Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"],
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;

            var waiting = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-dead-human", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!;
            waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
            instanceId = start.ElsaInstanceId;

            // Kill cell A BEFORE the 1 s deadline expires.
            await StopCellAsync(cellA);
        }

        disk.Bookmarks.List().Should().Contain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Cell B must take over the overdue person deadline and expire it exactly once.
        await ElsaRuntimeHarness.WaitForFinishedAsync(cellB, instanceId, TimeSpan.FromSeconds(5));
        await Task.Delay(350);

        var events = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-dead-human", Caller = Caller, ElsaInstanceId = instanceId,
        }, default))).Value!.Events;
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1,
            "an overdue person deadline taken over by a peer cell must expire exactly once");
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId);
    }

    [Test]
    public async Task Both_cells_sweeping_same_overdue_timers_concurrently_fire_each_exactly_once()
    {
        var flow = RetryFlow("sample-takeover-both", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Two healthy peers with long background intervals so we trigger both sweeps at the exact same instant.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            extraFlows: [flow]);
        await using var cellC = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-c",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            extraFlows: [flow]);

        string retryInst, humanInst;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [flow]))
        {
            var rStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-both-retry", Caller = Caller, WorkflowId = "sample-takeover-both",
                Issue = new IssueContext { Title = "Both retry" }, ProtocolVersion = "v2",
                RunContext = Context("th-both-retry"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = rStart.ElsaInstanceId,
                BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            retryInst = rStart.ElsaInstanceId;

            var hStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-both-human", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Both human", Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-both-human", Caller = Caller, ElsaInstanceId = hStart.ElsaInstanceId,
                BookmarkToken = hStart.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
            humanInst = hStart.ElsaInstanceId;

            await StopCellAsync(cellA);
        }

        // Wait past the 1 s pause/deadline + 50 ms grace so both timers are overdue.
        await Task.Delay(1200);

        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var sweepC = cellC.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var counts = await Task.WhenAll(sweepB.SweepOnceAsync(default), sweepC.SweepOnceAsync(default));
        counts.Sum().Should().BeGreaterThanOrEqualTo(2, "at least one peer must re-arm both overdue timers");

        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = retryInst, Capabilities = RetryCaps,
            }, default))).Value!;
            return cont.Decision is InternalCellDecision.Execute;
        }, "retry timer to fire after concurrent sweeps", TimeSpan.FromSeconds(5));
        await ElsaRuntimeHarness.WaitForFinishedAsync(cellB, humanInst, TimeSpan.FromSeconds(5));
        await Task.Delay(350);

        var retryEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = retryInst, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        retryEvents.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);

        var humanEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-both-human", Caller = Caller, ElsaInstanceId = humanInst,
        }, default))).Value!.Events;
        humanEvents.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
    }

    [Test]
    public async Task Takeover_sweep_skips_non_overdue_timers_and_honors_per_sweep_bound()
    {
        var shortFlow = RetryFlow("sample-takeover-short", pauseSeconds: 1);
        var longFlow = RetryFlow("sample-takeover-long", pauseSeconds: 60);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            maxPerSweep: 1,
            extraFlows: [shortFlow, longFlow]);

        string short1, short2, longInst;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [shortFlow, longFlow]))
        {
            async Task<string> ParkAsync(string runId, string wf)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runId, Caller = Caller, WorkflowId = wf,
                    Issue = new IssueContext { Title = runId }, ProtocolVersion = "v2",
                    RunContext = Context(runId), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                return s.ElsaInstanceId;
            }

            short1 = await ParkAsync("run-short-1", "sample-takeover-short");
            await Task.Delay(30);
            short2 = await ParkAsync("run-short-2", "sample-takeover-short");
            longInst = await ParkAsync("run-long-1", "sample-takeover-long");
            await StopCellAsync(cellA);
        }

        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();

        // Before the 1 s pause is overdue: sweep must re-arm nothing.
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "non-overdue timers must never be fired early");

        // Wait past 1 s + 50 ms grace: short1 and short2 are overdue, longInst (60 s) is NOT.
        await Task.Delay(1200);

        // MaxPerSweep = 1: first sweep takes over ONLY the oldest overdue timer (short1).
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);
        await ElsaRuntimeHarness.UntilAsync(async () =>
            (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-short-1", Caller = Caller, ElsaInstanceId = short1, Capabilities = RetryCaps,
            }, default))).Value!.Decision is InternalCellDecision.Execute,
            "oldest overdue timer (short1) to fire", TimeSpan.FromSeconds(5));

        // Second sweep takes over short2, and leaves longInst (60 s) untouched.
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);
        await ElsaRuntimeHarness.UntilAsync(async () =>
            (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-short-2", Caller = Caller, ElsaInstanceId = short2, Capabilities = RetryCaps,
            }, default))).Value!.Decision is InternalCellDecision.Execute,
            "second overdue timer (short2) to fire", TimeSpan.FromSeconds(5));

        // Third sweep finds nothing overdue (longInst still has ~58 s remaining).
        (await sweepB.SweepOnceAsync(default)).Should().Be(0);
        (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-long-1", Caller = Caller, ElsaInstanceId = longInst, Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
    }

    // ── multi-cell test harness ─────────────────────────────────────────

    private static async Task<ServiceProvider> StartCellAsync(
        OverdueWaitRestartTests.Stores disk,
        IDistributedLockProvider sharedLocks,
        string cellId,
        TimeSpan sweepInterval,
        TimeSpan overdueGrace,
        int maxPerSweep = BrainCellOverdueTimerService.DefaultMaxPerSweep,
        params BrainFlowFile[] extraFlows)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(sharedLocks);
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
                OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk)));
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => sharedLocks);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleFireScheduler();

        var elsaRuntime = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(elsaRuntime);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsaRuntime.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsaRuntime.ImplementationType!)),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            lockTimeout: TimeSpan.FromSeconds(10),
            workflowScheduler: sp.GetRequiredService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50)), elsaRuntime.Lifetime));

        var options = new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = cellId,
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        };
        services.AddSingleton(options);
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance)
        {
            SweepInterval = sweepInterval,
            OverdueGrace = overdueGrace,
            MaxPerSweep = maxPerSweep,
        });

        var cell = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(cell);
        var allFlows = SampleFlowCell.Flows.Concat(extraFlows).ToArray();
        await SampleFlowCell.SeedAsync(cell, allFlows);
        return cell;
    }

    private static async Task StopCellAsync(ServiceProvider cell)
    {
        foreach (var hosted in cell.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
        if (cell.GetService<IScheduler>() is IDisposable disp)
            disp.Dispose();
    }

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> run)
    {
        using var scope = cell.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    /// <summary>Shared in-process distributed lock provider simulating a pool-wide Postgres advisory lock across cells.</summary>
    private sealed class SharedInMemoryDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public IDistributedLock CreateLock(string name) => new SharedLock(_gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), name);

        private sealed class SharedLock(SemaphoreSlim gate, string name) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                if (!gate.Wait(timeout ?? Timeout.InfiniteTimeSpan, ct))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                return new Handle(gate);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                if (!await gate.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                return new Handle(gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => gate.Wait(timeout, ct) ? new Handle(gate) : null;

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await gate.WaitAsync(timeout, ct).ConfigureAwait(false) ? new Handle(gate) : null;

            private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }
}
