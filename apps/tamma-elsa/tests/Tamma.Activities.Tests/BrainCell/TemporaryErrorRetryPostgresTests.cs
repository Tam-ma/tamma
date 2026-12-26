using System.Diagnostics;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
/// Real PostgreSQL integration tests for durable backoff retry timers under the production locking stack
/// (<see cref="PostgresAdvisoryDistributedLockProvider"/> + <see cref="DistributedLockingWorkflowRuntime"/>
/// + <see cref="SingleFireScheduler"/>). Compatible with the PostgreSQL 16 CI job that sets
/// <c>TAMMA_PG_TEST_CONN</c> and selects tests by <c>"Postgres"</c>:
/// <list type="number">
///   <item>Real OS <c>SIGKILL</c> of a worker process during <c>wait_retry</c>, followed by TWO live workers racing over PostgreSQL.</item>
///   <item>Real cancel during <c>wait_retry</c>, verifying timer never fires past its deadline across two workers.</item>
///   <item>Two-party rendezvous barrier right AT PostgreSQL advisory-lock acquisition (<see cref="WorkflowInstanceLock.KeyForInstance"/>)
///         where a timer firing on worker 1 collides head-on with a competing late <c>NextStepAsync</c> and <c>CancelAsync</c> on worker 2.</item>
/// </list>
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class TemporaryErrorRetryPostgresTests
{
    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-pg", SeatId = "seat-pg", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static List<string> RetryCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static RunContext Context(string thread) => new()
    {
        DeviceId = "dev-pg", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static string RequireConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable("TAMMA_PG_TEST_CONN");
        if (string.IsNullOrWhiteSpace(cs))
            Assert.Ignore("Set TAMMA_PG_TEST_CONN to run real PostgreSQL retry timer tests.");
        return cs!;
    }

    private sealed class NeverFires : IScheduler
    {
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default) => default;
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys = null, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) => default;
    }

    /// <summary>
    /// Wraps <see cref="PostgresAdvisoryDistributedLockProvider"/> to participate in a two-party rendezvous
    /// barrier right AT acquisition of <see cref="WorkflowInstanceLock.KeyForInstance"/> (zero production hooks).
    /// Fires at most once per worker when the target instance lock is requested, so both the timer worker and
    /// the competing bridge worker meet directly at the PostgreSQL advisory lock.
    /// </summary>
    private sealed class SignallingLockProvider(
        IDistributedLockProvider inner,
        Func<string?> targetLockKey,
        TaskCompletionSource<bool> onAtLock,
        TaskCompletionSource<bool> releaseBoth) : IDistributedLockProvider
    {
        private int _fired;

        public IDistributedLock CreateLock(string name)
            => new SignallingLock(inner.CreateLock(name), this);

        private async ValueTask WaitAtLockOnceAsync(string lockName, CancellationToken ct)
        {
            var target = targetLockKey();
            if (target is null || !string.Equals(lockName, target, StringComparison.Ordinal))
                return;
            if (Interlocked.CompareExchange(ref _fired, 1, 0) != 0)
                return;
            onAtLock.TrySetResult(true);
            await releaseBoth.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        private sealed class SignallingLock(IDistributedLock innerLock, SignallingLockProvider owner) : IDistributedLock
        {
            public string Name => innerLock.Name;

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(
                TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                await owner.WaitAtLockOnceAsync(innerLock.Name, cancellationToken).ConfigureAwait(false);
                return await innerLock.TryAcquireAsync(timeout, cancellationToken).ConfigureAwait(false);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(
                TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                await owner.WaitAtLockOnceAsync(innerLock.Name, cancellationToken).ConfigureAwait(false);
                return await innerLock.AcquireAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<ServiceProvider> StartPostgresCellAsync(
        string connectionString,
        bool realScheduler,
        string cellId,
        Func<IDistributedLockProvider, IDistributedLockProvider>? wrapLocks = null,
        TimeSpan? takeoverSweepInterval = null,
        TimeSpan? takeoverOverdueGrace = null,
        params BrainFlowFile[] extraFlows)
    {
        IDistributedLockProvider rawLocks = new PostgresAdvisoryDistributedLockProvider(connectionString, maxPoolSize: 8);
        var lockProvider = wrapLocks is null ? rawLocks : wrapLocks(rawLocks);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton<IDistributedLockProvider>(lockProvider);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseEntityFrameworkCore(ef =>
            {
                ef.UsePostgreSql(connectionString);
                ef.RunMigrations = true;
            }));
            elsa.UseWorkflowRuntime(r =>
            {
                r.UseEntityFrameworkCore(ef =>
                {
                    ef.UsePostgreSql(connectionString);
                    ef.RunMigrations = true;
                });
                r.DistributedLockProvider = _ => lockProvider;
            });
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });

        var runtimeDescriptor = services.LastOrDefault(d => d.ServiceType == typeof(IWorkflowRuntime));
        if (runtimeDescriptor is not null)
        {
            services.Remove(runtimeDescriptor);
            services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp =>
            {
                var inner = runtimeDescriptor switch
                {
                    { ImplementationInstance: IWorkflowRuntime i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowRuntime)f(sp),
                    { ImplementationType: { } t } => (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException("No inner IWorkflowRuntime"),
                };
                return new DistributedLockingWorkflowRuntime(
                    inner,
                    sp.GetRequiredService<IDistributedLockProvider>(),
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromSeconds(15),
                    sp.GetService<IWorkflowScheduler>(),
                    TimeSpan.FromMilliseconds(200),
                    sp.GetService<ILogger<DistributedLockingWorkflowRuntime>>());
            }, runtimeDescriptor.Lifetime));
        }

        if (realScheduler) services.AddSingleFireScheduler();
        else services.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>());

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = cellId,
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        if (takeoverSweepInterval is { } interval)
        {
            services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<BrainCellOverdueTimerService>>())
            {
                SweepInterval = interval,
                OverdueGrace = takeoverOverdueGrace ?? TimeSpan.FromMilliseconds(100),
            });
        }

        var cell = services.BuildServiceProvider();
        using (var scope = cell.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ManagementElsaDbContext>>().CreateDbContext().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IDbContextFactory<RuntimeElsaDbContext>>().CreateDbContext().Database.MigrateAsync();
        }
        await ElsaRuntimeHarness.StartAsync(cell);
        await SampleFlowCell.SeedAsync(cell, SampleFlowCell.Flows.Concat(extraFlows).ToArray());
        return cell;
    }

    private static async Task StopCellAsync(ServiceProvider cell)
    {
        foreach (var hosted in cell.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
        await cell.DisposeAsync();
    }

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> run)
    {
        using var scope = cell.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private static BrainFlowFile RetryFlow(string id, string pausesJson = "[1]", int timeLimitSeconds = 60)
        => SampleSubFlows.File(id, $$"""
        {
          "retry_backoff_seconds": {{pausesJson}},
          "retry_time_limit_seconds": {{timeLimitSeconds}},
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, contract: null);

    /// <summary>
    /// Child process entry point for <see cref="Postgres_sigkill_during_backoff_wait_recovers_on_two_workers"/>.
    /// Parks a run in <c>wait_retry</c> on PostgreSQL, writes its instance id to the ready file, and blocks until killed with <c>SIGKILL</c>.
    /// </summary>
    [Test]
    public async Task PgKillChildHelper()
    {
        var readyFile = Environment.GetEnvironmentVariable("TAMMA_PG_KILL_READY_FILE");
        var runId = Environment.GetEnvironmentVariable("TAMMA_PG_KILL_RUN_ID");
        if (string.IsNullOrWhiteSpace(readyFile) || string.IsNullOrWhiteSpace(runId))
            return; // Internal helper invoked only as a child process by Postgres_sigkill_during_backoff_wait_recovers_on_two_workers.

        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-kill", "[1]", timeLimitSeconds: 120);
        var cell = await StartPostgresCellAsync(cs, realScheduler: false, cellId: "pg-kill-victim", extraFlows: flow);
        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId!, Caller = Caller, WorkflowId = "sample-pg-kill",
            Issue = new IssueContext { Title = "PG SIGKILL" }, ProtocolVersion = "v2",
            RunContext = Context("pg-kill"), Capabilities = RetryCaps,
        }, default))).Value!;

        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId!, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        await File.WriteAllTextAsync(readyFile!, $"{start.ElsaInstanceId}|{paused.BookmarkToken}");
        await new TaskCompletionSource<bool>().Task;
    }

    [Test]
    public async Task Postgres_sigkill_during_backoff_wait_recovers_on_two_workers()
    {
        var cs = RequireConnectionString();
        var runId = $"pg-kill-{Guid.NewGuid():N}";
        var readyFile = Path.Combine(Path.GetTempPath(), $"tamma-pg-kill-{Guid.NewGuid():N}.ready");
        var testDll = typeof(TemporaryErrorRetryPostgresTests).Assembly.Location;
        var dotnetExe = Environment.ProcessPath is { } p && p.EndsWith("dotnet", StringComparison.Ordinal)
            ? p : "dotnet";

        var psi = new ProcessStartInfo
        {
            FileName = dotnetExe,
            Arguments = $"vstest \"{testDll}\" --TestCaseFilter:FullyQualifiedName~PgKillChildHelper",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["TAMMA_PG_TEST_CONN"] = cs;
        psi.Environment["TAMMA_PG_KILL_READY_FILE"] = readyFile;
        psi.Environment["TAMMA_PG_KILL_RUN_ID"] = runId;

        string instanceId;
        using (var proc = Process.Start(psi)!)
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!File.Exists(readyFile) && !proc.HasExited && DateTime.UtcNow < deadline)
                    await Task.Delay(50);

                File.Exists(readyFile).Should().BeTrue("child worker must commit wait_retry before SIGKILL");
                var parts = (await File.ReadAllTextAsync(readyFile)).Split('|');
                instanceId = parts[0];

                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync();
            }
            finally
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                if (File.Exists(readyFile)) File.Delete(readyFile);
            }
        }

        var flow = RetryFlow("sample-pg-kill", "[1]", timeLimitSeconds: 120);
        var worker1 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-worker-1", extraFlows: flow);
        var worker2 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-worker-2", extraFlows: flow);
        try
        {
            InternalCellDirectiveResponse? ready = null;
            var waitUntil = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < waitUntil)
            {
                var cont = (await Bridge(worker2, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
                }, default))).Value!;
                if (cont.Decision is InternalCellDecision.Execute)
                {
                    ready = cont;
                    break;
                }
                await Task.Delay(50);
            }

            ready.Should().NotBeNull("durable retry timer committed before SIGKILL must fire on recovering workers");
            var done = (await Bridge(worker1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = ready!.BookmarkToken, StepSeq = 2, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var events = (await Bridge(worker2, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!.Events;
            events.Count(e => e.Kind == DesktopRunEventKinds.RetryScheduled).Should().Be(1);
            events.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1, "two workers + advisory locks fire the timer exactly once");
        }
        finally
        {
            await StopCellAsync(worker1);
            await StopCellAsync(worker2);
        }
    }

    [Test]
    public async Task Postgres_cancel_during_backoff_wait_never_fires_after_deadline_across_two_workers()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-cancel", "[1]", timeLimitSeconds: 60);
        var runId = $"pg-cancel-{Guid.NewGuid():N}";

        var worker1 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-cancel-w1", extraFlows: flow);
        var worker2 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-cancel-w2", extraFlows: flow);
        try
        {
            var start = (await Bridge(worker1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = Caller, WorkflowId = "sample-pg-cancel",
                Issue = new IssueContext { Title = "PG cancel" }, ProtocolVersion = "v2",
                RunContext = Context("pg-t2"), Capabilities = RetryCaps,
            }, default))).Value!;

            var paused = (await Bridge(worker1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            var retryAtMs = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry.RetryAtMs;

            var cancelled = (await Bridge(worker2, b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            }, default))).Value!;
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var remainingMs = (int)Math.Max(100, retryAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 600);
            await Task.Delay(remainingMs);

            var afterDeadline = (await Bridge(worker1, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            afterDeadline.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var events = (await Bridge(worker2, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!.Events;
            events.Select(e => e.Kind).Should().NotContain(DesktopRunEventKinds.RetryReady);
        }
        finally
        {
            await StopCellAsync(worker1);
            await StopCellAsync(worker2);
        }
    }

    [Test]
    public async Task Postgres_two_workers_rendezvous_barrier_races_timer_against_late_receipt_and_cancel()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-barrier", "[2]", timeLimitSeconds: 60);

        // Race A: Both worker1's timer execution AND worker2's late NextStepAsync (carrying the OLD attempt's
        // bookmark startA.BookmarkToken) signal right AT WorkflowInstanceLock.KeyForInstance acquisition and
        // release together directly into pg_try_advisory_lock!
        var timerAtLockA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerAtLockA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBothA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? targetKeyA = null;

        var worker1 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w1",
            wrapLocks: inner => new SignallingLockProvider(inner, () => Volatile.Read(ref targetKeyA), timerAtLockA, releaseBothA),
            extraFlows: flow);
        var worker2 = await StartPostgresCellAsync(cs, realScheduler: false, cellId: "pg-race-w2",
            wrapLocks: inner => new SignallingLockProvider(inner, () => Volatile.Read(ref targetKeyA), callerAtLockA, releaseBothA),
            extraFlows: flow);
        try
        {
            var runA = $"pg-barrier-a-{Guid.NewGuid():N}";
            var startA = (await Bridge(worker1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runA, Caller = Caller, WorkflowId = "sample-pg-barrier",
                Issue = new IssueContext { Title = "PG barrier A" }, ProtocolVersion = "v2",
                RunContext = Context("pg-ba"), Capabilities = RetryCaps,
            }, default))).Value!;

            var pausedA = (await Bridge(worker1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "busy", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            pausedA.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

            // Arm the lock barrier AFTER pausedA returns so both the firing timer and competing late receipt meet AT the lock!
            Volatile.Write(ref targetKeyA, WorkflowInstanceLock.KeyForInstance(startA.ElsaInstanceId));

            var lateReceiptTask = Bridge(worker2, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));

            // Open the barrier ONLY once BOTH the timer AND worker2's NextStepAsync are waiting right AT the advisory lock!
            await Task.WhenAll(timerAtLockA.Task, callerAtLockA.Task).WaitAsync(TimeSpan.FromSeconds(15));
            releaseBothA.TrySetResult(true);

            var lateRes = await lateReceiptTask;
            lateRes.Ok.Should().BeFalse("a late receipt for an already-reported attempt must never succeed");
            lateRes.StatusCode.Should().Be(409);
            (lateRes.Error == "retry_waiting" || lateRes.Error == "stale_bookmark")
                .Should().BeTrue($"expected 409 retry_waiting or stale_bookmark, got {lateRes.Error}");

            // Once the timer completes, ContinueAsync hands out the NEW attempt bookmark and StepSeq = 2 completes cleanly.
            InternalCellDirectiveResponse? readyA = null;
            var until = DateTime.UtcNow.AddSeconds(10);
            while (readyA is null && DateTime.UtcNow < until)
            {
                var c = (await Bridge(worker2, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
                }, default))).Value!;
                if (c.Decision is InternalCellDecision.Execute) readyA = c;
                else await Task.Delay(30);
            }
            readyA.Should().NotBeNull();
            readyA!.BookmarkToken.Should().NotBe(startA.BookmarkToken);

            var doneA = (await Bridge(worker1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = readyA.BookmarkToken, StepSeq = 2, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            doneA.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var eventsA = (await Bridge(worker1, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!.Events;
            eventsA.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
        }
        finally
        {
            releaseBothA.TrySetResult(true);
            await StopCellAsync(worker1);
            await StopCellAsync(worker2);
        }

        // Race B: Both worker1's timer execution AND worker2's CancelAsync signal right AT WorkflowInstanceLock.KeyForInstance
        // acquisition and release together directly into pg_try_advisory_lock!
        var timerAtLockB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerAtLockB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBothB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? targetKeyB = null;

        var w1b = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w1b",
            wrapLocks: inner => new SignallingLockProvider(inner, () => Volatile.Read(ref targetKeyB), timerAtLockB, releaseBothB),
            extraFlows: flow);
        var w2b = await StartPostgresCellAsync(cs, realScheduler: false, cellId: "pg-race-w2b",
            wrapLocks: inner => new SignallingLockProvider(inner, () => Volatile.Read(ref targetKeyB), callerAtLockB, releaseBothB),
            extraFlows: flow);
        try
        {
            var runB = $"pg-barrier-b-{Guid.NewGuid():N}";
            var startB = (await Bridge(w1b, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runB, Caller = Caller, WorkflowId = "sample-pg-barrier",
                Issue = new IssueContext { Title = "PG barrier B" }, ProtocolVersion = "v2",
                RunContext = Context("pg-bb"), Capabilities = RetryCaps,
            }, default))).Value!;
            var pausedB = (await Bridge(w1b, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
                BookmarkToken = startB.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            pausedB.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

            Volatile.Write(ref targetKeyB, WorkflowInstanceLock.KeyForInstance(startB.ElsaInstanceId));

            var cancelTask = Bridge(w2b, b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            }, default));

            await Task.WhenAll(timerAtLockB.Task, callerAtLockB.Task).WaitAsync(TimeSpan.FromSeconds(15));
            releaseBothB.TrySetResult(true);

            var cancelRes = await cancelTask;
            cancelRes.Ok.Should().BeTrue();
            cancelRes.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var afterB = (await Bridge(w1b, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            afterB.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        }
        finally
        {
            releaseBothB.TrySetResult(true);
            await StopCellAsync(w1b);
            await StopCellAsync(w2b);
        }
    }

    [Test]
    public async Task Dead_cell_retry_pause_and_person_deadline_taken_over_by_healthy_peer_on_Postgres()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-takeover", pausesJson: "[1]");

        // Start healthy peer cell B BEFORE cell A creates the runs (never restarted).
        var cellB = await StartPostgresCellAsync(
            cs, realScheduler: true, cellId: "pg-takeover-b",
            takeoverSweepInterval: TimeSpan.FromMilliseconds(200),
            takeoverOverdueGrace: TimeSpan.FromMilliseconds(100),
            extraFlows: [flow]);

        try
        {
            var runRetry = $"pg-takeover-retry-{Guid.NewGuid():N}";
            var runHuman = $"pg-takeover-human-{Guid.NewGuid():N}";
            string retryInstanceId, humanInstanceId;

            var cellA = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-takeover-a", extraFlows: [flow]);
            try
            {
                var rStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runRetry, Caller = Caller, WorkflowId = "sample-pg-takeover",
                    Issue = new IssueContext { Title = "PG dead cell retry" }, ProtocolVersion = "v2",
                    RunContext = Context("pg-tk-r"), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runRetry, Caller = Caller, ElsaInstanceId = rStart.ElsaInstanceId,
                    BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                retryInstanceId = rStart.ElsaInstanceId;

                var hStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runHuman, Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext
                    {
                        Title = "PG dead cell human", Summary = string.Empty,
                        Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                    },
                    ProtocolVersion = "v2",
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runHuman, Caller = Caller, ElsaInstanceId = hStart.ElsaInstanceId,
                    BookmarkToken = hStart.BookmarkToken, StepSeq = 1, StageId = "plan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
                humanInstanceId = hStart.ElsaInstanceId;
            }
            finally
            {
                // Kill cell A before the 1 s timers fire; its in-memory SingleFireScheduler dies here.
                await StopCellAsync(cellA);
            }

            // Without restarting anything, healthy peer cell B must pick up BOTH overdue timers from Postgres
            // and fire each exactly once.
            await ElsaRuntimeHarness.UntilAsync(async () =>
                (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runRetry, Caller = Caller, ElsaInstanceId = retryInstanceId, Capabilities = RetryCaps,
                }, default))).Value!.Decision is InternalCellDecision.Execute,
                "healthy peer cell B to take over dead cell's retry pause on Postgres", TimeSpan.FromSeconds(10));

            await ElsaRuntimeHarness.WaitForFinishedAsync(cellB, humanInstanceId, TimeSpan.FromSeconds(10));
            await Task.Delay(350);

            var retryEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runRetry, Caller = Caller, ElsaInstanceId = retryInstanceId, Capabilities = RetryCaps,
            }, default))).Value!.Events;
            retryEvents.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);

            var humanEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runHuman, Caller = Caller, ElsaInstanceId = humanInstanceId,
            }, default))).Value!.Events;
            humanEvents.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
        }
        finally
        {
            await StopCellAsync(cellB);
        }
    }
}
