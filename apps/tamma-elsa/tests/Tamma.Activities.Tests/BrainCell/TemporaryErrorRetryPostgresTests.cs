using System.Diagnostics;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.Scheduling;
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
/// + <see cref="SingleFireScheduler"/>):
/// <list type="number">
///   <item>Real OS <c>SIGKILL</c> of a worker process during <c>wait_retry</c>, followed by TWO live workers racing over PostgreSQL.</item>
///   <item>Real cancel during <c>wait_retry</c>, verifying timer never fires past its deadline across two workers.</item>
///   <item>Synchronized barrier (no blind sleeps) where a valid receipt/continue/cancel meets the timer firing across two workers.</item>
/// </list>
/// Runs when <c>TAMMA_PG_TEST_CONN</c> is set.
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

    /// <summary>Wraps <see cref="SingleFireScheduler"/> to signal a barrier right when the retry timer job is about to execute (no sleeps!).</summary>
    private sealed class SignallingScheduler(
        IScheduler inner,
        TaskCompletionSource<bool> onScheduleEntered,
        TaskCompletionSource<bool> releaseExecution) : IScheduler
    {
        private sealed class BarrierTask(ITask innerTask, TaskCompletionSource<bool> entered, TaskCompletionSource<bool> release) : ITask
        {
            public async ValueTask ExecuteAsync(CancellationToken cancellationToken)
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
                await innerTask.ExecuteAsync(cancellationToken);
            }
        }

        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default)
            => inner.ScheduleAsync(name, new BarrierTask(task, onScheduleEntered, releaseExecution), schedule, cancellationToken);

        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys = null, CancellationToken cancellationToken = default)
            => inner.ScheduleAsync(name, new BarrierTask(task, onScheduleEntered, releaseExecution), schedule, keys, cancellationToken);

        public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default)
            => inner.ClearScheduleAsync(name, cancellationToken);

        public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
            => inner.ClearScheduleAsync(keys, cancellationToken);
    }

    private static async Task<ServiceProvider> StartPostgresCellAsync(
        string connectionString,
        bool realScheduler,
        string cellId,
        Action<IServiceCollection>? customizeScheduler = null,
        params BrainFlowFile[] extraFlows)
    {
        WaitForDesktopStepActivity.CallChangesLookup = (type, key) => CatalogCalls.Find(type, key)?.Changes;

        var lockProvider = new PostgresAdvisoryDistributedLockProvider(connectionString, maxPoolSize: 8);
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
        customizeScheduler?.Invoke(services);

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = cellId,
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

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
    /// Parks a run in <c>wait_retry</c> on PostgreSQL, writes its instance id to the ready file, and stays alive
    /// until killed with <c>SIGKILL</c> by the parent test.
    /// </summary>
    [Test]
    public async Task PgKillChildHelper()
    {
        var readyFile = Environment.GetEnvironmentVariable("TAMMA_PG_KILL_READY_FILE");
        var runId = Environment.GetEnvironmentVariable("TAMMA_PG_KILL_RUN_ID");
        if (string.IsNullOrWhiteSpace(readyFile) || string.IsNullOrWhiteSpace(runId))
            Assert.Ignore("Internal helper invoked only as a child process by Postgres_sigkill_during_backoff_wait_recovers_on_two_workers.");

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

        // Signal parent that durable wait_retry is committed in PostgreSQL, then block forever waiting for SIGKILL!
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
            ? p : "/usr/local/share/dotnet/dotnet";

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
                // Event-driven wait for ready file (bounded, no blind sleep before kill).
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!File.Exists(readyFile) && !proc.HasExited && DateTime.UtcNow < deadline)
                    await Task.Delay(50);

                File.Exists(readyFile).Should().BeTrue("child worker must commit wait_retry before SIGKILL");
                var parts = (await File.ReadAllTextAsync(readyFile)).Split('|');
                instanceId = parts[0];

                // REAL SIGKILL — abrupt process termination with zero graceful shutdown!
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync();
            }
            finally
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                if (File.Exists(readyFile)) File.Delete(readyFile);
            }
        }

        // Boot TWO independent worker cells simultaneously over the SAME PostgreSQL database!
        var flow = RetryFlow("sample-pg-kill", "[1]", timeLimitSeconds: 120);
        var worker1 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-worker-1", extraFlows: flow);
        var worker2 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-worker-2", extraFlows: flow);
        try
        {
            InternalCellDirectiveResponse? ready = null;
            var waitUntil = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < waitUntil)
            {
                // Alternate queries across both workers!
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

            // Cancel on worker2 while timer was scheduled on worker1!
            var cancelled = (await Bridge(worker2, b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            }, default))).Value!;
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            // Wait until wall-clock is past retryAtMs + 500ms and verify neither worker fired the cancelled timer.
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
    public async Task Postgres_two_workers_timer_meets_valid_continue_and_cancel_via_barrier()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-barrier", "[1]", timeLimitSeconds: 60);

        // Race A: Synchronized barrier holds the timer callback on worker1 right at execution while worker2
        // runs concurrent valid /continue and stale /next-step calls, then releases both to collide under PostgreSQL advisory lock!
        var timerReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTimer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var worker1 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w1",
            customizeScheduler: s =>
            {
                var orig = s.Last(d => d.ServiceType == typeof(IScheduler));
                s.Remove(orig);
                s.AddSingleton<IScheduler>(sp =>
                {
                    var inner = orig.ImplementationFactory is not null
                        ? (IScheduler)orig.ImplementationFactory(sp)
                        : (IScheduler)ActivatorUtilities.CreateInstance(sp, orig.ImplementationType!);
                    return new SignallingScheduler(inner, timerReached, releaseTimer);
                });
            },
            extraFlows: flow);
        var worker2 = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w2", extraFlows: flow);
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

            // Wait deterministically until worker1's timer task reaches the barrier (no sleep guessing!).
            await timerReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Now release the timer AND simultaneously fire /continue + stale /next-step from worker2!
            releaseTimer.TrySetResult(true);
            var contTask = Bridge(worker2, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
            }, default));
            var staleTask = Bridge(worker2, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = pausedA.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "busy", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));
            var (contRes, staleRes) = (await contTask, await staleTask);
            contRes.Ok.Should().BeTrue();
            staleRes.StatusCode.Should().Be(409);
            staleRes.Error.Should().BeOneOf("retry_waiting", "stale_bookmark");

            // Retrieve fresh Execute token and submit a valid Succeeded receipt on worker2!
            InternalCellDirectiveResponse? readyA = null;
            var until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until)
            {
                var c = (await Bridge(worker2, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
                }, default))).Value!;
                if (c.Decision is InternalCellDecision.Execute)
                {
                    readyA = c;
                    break;
                }
                await Task.Delay(30);
            }
            readyA.Should().NotBeNull();
            var doneA = (await Bridge(worker2, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = readyA!.BookmarkToken, StepSeq = 2, StageId = "scan",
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
            releaseTimer.TrySetResult(true);
            await StopCellAsync(worker1);
            await StopCellAsync(worker2);
        }

        // Race B: Synchronized barrier where a valid CancelAsync on worker2 collides head-on with the timer firing on worker1!
        var cancelTimerReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelReleaseTimer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var w1b = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w1b",
            customizeScheduler: s =>
            {
                var orig = s.Last(d => d.ServiceType == typeof(IScheduler));
                s.Remove(orig);
                s.AddSingleton<IScheduler>(sp =>
                {
                    var inner = orig.ImplementationFactory is not null
                        ? (IScheduler)orig.ImplementationFactory(sp)
                        : (IScheduler)ActivatorUtilities.CreateInstance(sp, orig.ImplementationType!);
                    return new SignallingScheduler(inner, cancelTimerReached, cancelReleaseTimer);
                });
            },
            extraFlows: flow);
        var w2b = await StartPostgresCellAsync(cs, realScheduler: true, cellId: "pg-race-w2b", extraFlows: flow);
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

            await cancelTimerReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Collide CancelAsync on w2b with the exact timer execution on w1b!
            cancelReleaseTimer.TrySetResult(true);
            var cancelRes = await Bridge(w2b, b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            }, default));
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
            cancelReleaseTimer.TrySetResult(true);
            await StopCellAsync(w1b);
            await StopCellAsync(w2b);
        }
    }
}
