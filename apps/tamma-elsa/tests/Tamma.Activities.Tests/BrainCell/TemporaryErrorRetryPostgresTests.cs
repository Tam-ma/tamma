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
/// + <see cref="SingleFireScheduler"/>). Runs when <c>TAMMA_PG_TEST_CONN</c> is set.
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

    private static async Task<ServiceProvider> StartPostgresCellAsync(
        string connectionString,
        bool realScheduler,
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

        // Production DistributedLockingWorkflowRuntime decorator over Elsa's IWorkflowRuntime.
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
            Enabled = true, Pool = CellPool.Desktop, CellId = "pg-cell-1",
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

    private static BrainFlowFile RetryFlow(string id, string pausesJson = "[1]")
        => SampleSubFlows.File(id, $$"""
        {
          "retry_backoff_seconds": {{pausesJson}},
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, contract: null);

    [Test]
    public async Task Postgres_restart_during_backoff_wait_fires_timer_and_reemits_step()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-restart", "[1]");
        var runId = $"pg-restart-{Guid.NewGuid():N}";
        string instanceId;

        var cell1 = await StartPostgresCellAsync(cs, realScheduler: false, flow);
        try
        {
            var start = (await Bridge(cell1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = Caller, WorkflowId = "sample-pg-restart",
                Issue = new IssueContext { Title = "PG restart" }, ProtocolVersion = "v2",
                RunContext = Context("pg-t1"), Capabilities = RetryCaps,
            }, default))).Value!;
            instanceId = start.ElsaInstanceId;

            var paused = (await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
        }
        finally
        {
            await StopCellAsync(cell1);
        }

        // Wait past the 1s timer while NO cell is running, then boot a brand-new cell over PostgreSQL.
        await Task.Delay(1300);
        await using var cell2 = await StartPostgresCellAsync(cs, realScheduler: true, flow);

        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 80; i++)
        {
            var cont = (await Bridge(cell2, b => b.ContinueAsync(new InternalCellContinueRequest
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

        ready.Should().NotBeNull("overdue backoff timer persisted in PostgreSQL must fire after cell restart");
        var done = (await Bridge(cell2, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = ready!.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var events = (await Bridge(cell2, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Count(e => e.Kind == DesktopRunEventKinds.RetryScheduled).Should().Be(1);
        events.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
    }

    [Test]
    public async Task Postgres_cancel_during_backoff_wait_never_fires_after_deadline()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-cancel", "[1]");
        var runId = $"pg-cancel-{Guid.NewGuid():N}";

        await using var cell = await StartPostgresCellAsync(cs, realScheduler: true, flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = "sample-pg-cancel",
            Issue = new IssueContext { Title = "PG cancel" }, ProtocolVersion = "v2",
            RunContext = Context("pg-t2"), Capabilities = RetryCaps,
        }, default))).Value!;

        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var cancelled = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
        }, default))).Value!;
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        // Wait well past the 1s timer deadline and verify the timer NEVER fired or altered the cancelled run!
        await Task.Delay(2200);

        var afterDeadline = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        afterDeadline.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Select(e => e.Kind).Should().NotContain(DesktopRunEventKinds.RetryReady, "cancelled timer must never fire after its deadline");
    }

    [Test]
    public async Task Postgres_race_of_timer_against_receipt_continue_and_cancel_under_advisory_locks()
    {
        var cs = RequireConnectionString();
        var flow = RetryFlow("sample-pg-race", "[1]");

        await using var cell = await StartPostgresCellAsync(cs, realScheduler: true, flow);

        // Race A: timer firing vs concurrent /continue and stale /next-step under PostgreSQL advisory lock.
        var runA = $"pg-race-a-{Guid.NewGuid():N}";
        var startA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runA, Caller = Caller, WorkflowId = "sample-pg-race",
            Issue = new IssueContext { Title = "PG race A" }, ProtocolVersion = "v2",
            RunContext = Context("pg-ra"), Capabilities = RetryCaps,
        }, default))).Value!;

        var pausedA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "busy", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        pausedA.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // Hammer /continue and stale /next-step across the 1s timer boundary.
        await Task.Delay(800);
        var storm = Enumerable.Range(0, 8).Select(async i =>
        {
            await Task.Delay(i * 60);
            var c = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
            }, default));
            c.Ok.Should().BeTrue();
            var stale = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
                BookmarkToken = pausedA.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "busy", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));
            stale.StatusCode.Should().Be(409);
            stale.Error.Should().BeOneOf("retry_waiting", "stale_bookmark");
        });
        await Task.WhenAll(storm);

        // Poll until Execute is ready and finish cleanly.
        InternalCellDirectiveResponse? readyA = null;
        for (var i = 0; i < 40; i++)
        {
            var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                readyA = cont;
                break;
            }
            await Task.Delay(50);
        }
        readyA.Should().NotBeNull();
        var doneA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = readyA!.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        doneA.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var eventsA = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runA, Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        eventsA.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1, "advisory lock prevents duplicate timer fire");

        // Race B: timer firing vs concurrent /cancel right at the 1s boundary.
        var runB = $"pg-race-b-{Guid.NewGuid():N}";
        var startB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runB, Caller = Caller, WorkflowId = "sample-pg-race",
            Issue = new IssueContext { Title = "PG race B" }, ProtocolVersion = "v2",
            RunContext = Context("pg-rb"), Capabilities = RetryCaps,
        }, default))).Value!;
        var pausedB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = startB.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        pausedB.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        await Task.Delay(980);
        var cancelResult = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
        }, default));
        cancelResult.Ok.Should().BeTrue();
        cancelResult.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        await Task.Delay(500);
        var afterB = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runB, Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        afterB.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
    }
}
