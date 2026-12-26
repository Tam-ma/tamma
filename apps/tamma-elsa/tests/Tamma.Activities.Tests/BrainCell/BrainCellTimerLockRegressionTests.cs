using System.Collections.Concurrent;
using Elsa.Common.DistributedHosting;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Results;
using Elsa.Workflows.State;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Regression tests for:
/// <list type="bullet">
///   <item><b>N5:</b> Timers scheduled inside a locked workflow run (<c>System.Timers.Timer</c>
///     via Elsa's <c>LocalScheduler</c>) must still acquire the distributed lock when they fire.</item>
///   <item><b>N6:</b> Lock acquisition timeout defaults to Elsa's 10-minute
///     <see cref="DistributedLockingOptions.LockAcquisitionTimeout"/>, lock pool size is
///     configurable (default 50), and a bookmark/timer resume that hits a lock timeout
///     reschedules via <see cref="IWorkflowScheduler"/> instead of losing the timer.</item>
/// </list>
/// </summary>
[TestFixture]
public class BrainCellTimerLockRegressionTests
{
    [Test]
    public async Task TimerScheduledUnderLock_FiresLater_StillAcquiresLock()
    {
        var provider = new CountingProvider();
        const string key = "workflow-instance:abc";
        var fired = new TaskCompletionSource();

        await WorkflowInstanceLock.RunAsync(provider, null, key, TimeSpan.FromSeconds(5), CancellationToken.None, async () =>
        {
            var t = new System.Timers.Timer(200) { AutoReset = false };
            t.Elapsed += async (_, _) =>
            {
                try
                {
                    await WorkflowInstanceLock.RunAsync(provider, null, key, TimeSpan.FromSeconds(5), CancellationToken.None,
                        () => Task.CompletedTask);
                    fired.TrySetResult();
                }
                catch (Exception ex)
                {
                    fired.TrySetException(ex);
                }
                finally
                {
                    t.Dispose();
                }
            };
            t.Start();
            await Task.CompletedTask;
        });

        provider.Acquired.Should().Be(1, "only the burst has run so far");
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.Acquired.Should().Be(2, "the timer firing after the burst released the lock must acquire it again");
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task RealElsaDelayForTimer_CreatedInsideLockedNextStep_AcquiresDistributedLockWhenFiring()
    {
        var provider = new CountingProvider();
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton<IDistributedLockProvider>(provider);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => provider);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });

        services.AddSingleFireScheduler();

        // Decorate IWorkflowRuntime exactly as Program.cs does.
        var runtimeDesc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(runtimeDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowRuntime),
            sp =>
            {
                var inner = runtimeDesc switch
                {
                    { ImplementationInstance: IWorkflowRuntime i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowRuntime)f(sp),
                    { ImplementationType: { } t } => (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return new DistributedLockingWorkflowRuntime(
                    inner,
                    sp.GetRequiredService<IDistributedLockProvider>(),
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromMinutes(10),
                    sp.GetService<IWorkflowScheduler>());
            },
            runtimeDesc.Lifetime));

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "desktop-cell-n5",
            Key = new byte[32],
            PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        await SampleFlowCell.SeedAsync(sp);

        var caller = new InternalCaller
        {
            TenantId = "tenant-n5",
            SeatId = "seat-n5",
            SeatTier = SeatTier.Pro,
            Pool = CellPool.Desktop,
        };

        using var scope = sp.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var started = (await bridge.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-n5-" + Guid.NewGuid().ToString("N")[..8],
            Caller = caller,
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext
            {
                Title = "Verify real DelayFor timer acquires distributed lock",
                Summary = string.Empty,
                Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                Language = "csharp",
            },
            ProtocolVersion = "v2",
        }, CancellationToken.None)).Value!;

        var instanceLockKey = WorkflowInstanceLock.KeyForInstance(started.ElsaInstanceId);
        // In Elsa 3.11+, StartAsync acquires workflow-instance:{id} around CreateAndRunInstanceAsync
        // to protect the pre-activity Pending row from concurrent restarter/peer access, and releases it.
        provider.CountFor(instanceLockKey).Should().Be(1, "StartAsync acquires the instance lock once in Elsa 3.11+");
        provider.ActiveFor(instanceLockKey).Should().Be(0, "StartAsync must release the instance lock before returning");

        // NextStepAsync acquires workflow-instance:{id}, runs the workflow on the unwrapped
        // runtime, and schedules Elsa's DelayFor System.Timers.Timer in-flow.
        var paused = (await bridge.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-n5",
            Caller = caller,
            ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
        }, CancellationToken.None)).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        provider.CountFor(instanceLockKey).Should().Be(2, "NextStepAsync acquired the instance lock once after StartAsync");
        provider.ActiveFor(instanceLockKey).Should().Be(0, "NextStepAsync must release the instance lock before returning");

        // Wait for Elsa's real DelayFor timer to fire autonomously via ResumeWorkflowTask.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        WorkflowState? state = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var pollScope = sp.CreateScope();
            var client = await pollScope.ServiceProvider.GetRequiredService<IWorkflowRuntime>()
                .CreateClientAsync(started.ElsaInstanceId);
            state = await client.ExportStateAsync();
            if (state.Status == WorkflowStatus.Finished) break;
            await Task.Delay(150);
        }

        state.Should().NotBeNull();
        state!.Status.Should().Be(WorkflowStatus.Finished);
        provider.CountFor(instanceLockKey).Should().BeGreaterThanOrEqualTo(3,
            "N5: Elsa's real DelayFor timer scheduled inside locked NextStepAsync must acquire workflow-instance:{id} when it fires");
        provider.ActiveFor(instanceLockKey).Should().Be(0, "timer firing must release the instance lock");
    }

    [Test]
    public async Task DistributedLockingWorkflowClient_ReschedulesBookmarkResume_OnLockTimeout()
    {
        var scheduler = new RecordingWorkflowScheduler();
        var runtime = new DistributedLockingWorkflowRuntime(
            new StubWorkflowRuntime("inst-timeout-1"),
            new AlwaysTimeoutLockProvider(),
            localLocks: null,
            lockTimeout: TimeSpan.FromMilliseconds(20),
            workflowScheduler: scheduler,
            timeoutRescheduleDelay: TimeSpan.FromSeconds(3));

        var client = await runtime.CreateClientAsync("inst-timeout-1");
        var resp = await client.RunInstanceAsync(new RunWorkflowInstanceRequest
        {
            BookmarkId = "bm-timer-42",
        });

        resp.WorkflowInstanceId.Should().Be("inst-timeout-1");
        resp.Status.Should().Be(WorkflowStatus.Running);
        resp.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        scheduler.Scheduled.Should().ContainSingle();
        var scheduled = scheduler.Scheduled[0];
        scheduled.Request.WorkflowInstanceId.Should().Be("inst-timeout-1");
        scheduled.Request.BookmarkId.Should().Be("bm-timer-42");
        scheduled.At.Should().BeAfter(DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Test]
    public void LockTimeoutAndPoolSize_DefaultToElsaValues_AndHonorConfiguration()
    {
        var emptyConfig = new ConfigurationBuilder().Build();
        var elsaDefaults = new DistributedLockingOptions();

        PostgresAdvisoryDistributedLockProvider.ResolveLockAcquisitionTimeout(emptyConfig, elsaDefaults)
            .Should().Be(TimeSpan.FromMinutes(10), "must default to Elsa's 10-minute LockAcquisitionTimeout");
        PostgresAdvisoryDistributedLockProvider.ResolveMaxPoolSize(emptyConfig)
            .Should().Be(PostgresAdvisoryDistributedLockProvider.DefaultMaxLockPoolSize);

        var customConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Elsa:DistributedLocking:LockAcquisitionTimeout"] = "00:05:00",
                ["Elsa:DistributedLocking:MaxPoolSize"] = "64",
            })
            .Build();

        PostgresAdvisoryDistributedLockProvider.ResolveLockAcquisitionTimeout(customConfig, elsaDefaults)
            .Should().Be(TimeSpan.FromMinutes(5));
        PostgresAdvisoryDistributedLockProvider.ResolveMaxPoolSize(customConfig)
            .Should().Be(64);

        var lockConn = PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(
            "Host=db;Database=elsa;Username=elsa;Password=secret", maxPoolSize: 64);
        new Npgsql.NpgsqlConnectionStringBuilder(lockConn).MaxPoolSize.Should().Be(64);
    }

    // ── test doubles ────────────────────────────────────────────────────

    private sealed class CountingProvider : IDistributedLockProvider
    {
        public int Acquired;
        private readonly ConcurrentDictionary<string, int> _byKey = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _activeByKey = new(StringComparer.Ordinal);
        public int CountFor(string key) => _byKey.TryGetValue(key, out var c) ? c : 0;
        public int ActiveFor(string key) => _activeByKey.TryGetValue(key, out var c) ? c : 0;

        public IDistributedLock CreateLock(string name) => new L(this, name);

        private void RecordAcquire(string name)
        {
            Interlocked.Increment(ref Acquired);
            _byKey.AddOrUpdate(name, 1, (_, c) => c + 1);
            _activeByKey.AddOrUpdate(name, 1, (_, c) => c + 1);
        }

        private void RecordRelease(string name)
            => _activeByKey.AddOrUpdate(name, 0, (_, c) => c - 1);

        private sealed class L(CountingProvider p, string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                p.RecordAcquire(name);
                return new H(p, name);
            }
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                p.RecordAcquire(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle>(new H(p, name));
            }
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default) => Acquire();
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                p.RecordAcquire(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle?>(new H(p, name));
            }
        }

        private sealed class H(CountingProvider p, string name) : IDistributedSynchronizationHandle
        {
            private int _released;
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    p.RecordRelease(name);
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class AlwaysTimeoutLockProvider : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new TimeoutLock(name);

        private sealed class TimeoutLock(string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => throw new TimeoutException("lock busy");
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
                => throw new TimeoutException("lock busy");
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default) => null;
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => ValueTask.FromResult<IDistributedSynchronizationHandle?>(null);
        }
    }

    private sealed class RecordingWorkflowScheduler : IWorkflowScheduler
    {
        public List<(string TaskName, ScheduleExistingWorkflowInstanceRequest Request, DateTimeOffset At)> Scheduled { get; } = new();

        public ValueTask ScheduleAtAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask ScheduleAtAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken ct = default)
        {
            Scheduled.Add((taskName, request, at));
            return ValueTask.CompletedTask;
        }

        public ValueTask ScheduleRecurringAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask ScheduleRecurringAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask ScheduleCronAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, string cronExpression, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask ScheduleCronAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, string cronExpression, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask UnscheduleAsync(string taskName, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

#pragma warning disable CS0618
    private sealed class StubWorkflowRuntime(string instanceId) : IWorkflowRuntime
    {
        public ValueTask<IWorkflowClient> CreateClientAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IWorkflowClient>(new StubClient(instanceId));

        public ValueTask<IWorkflowClient> CreateClientAsync(string? workflowInstanceId, CancellationToken ct = default)
            => ValueTask.FromResult<IWorkflowClient>(new StubClient(workflowInstanceId ?? instanceId));

        public Task<CanStartWorkflowResult> CanStartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => throw new NotImplementedException();
        public Task<WorkflowExecutionResult> StartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => throw new NotImplementedException();
        public Task<ICollection<WorkflowExecutionResult>> StartWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => throw new NotImplementedException();
        public Task<WorkflowExecutionResult?> TryStartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => throw new NotImplementedException();
        public Task<WorkflowExecutionResult?> ResumeWorkflowAsync(string workflowInstanceId, Elsa.Workflows.Runtime.Parameters.ResumeWorkflowRuntimeParams? options = null) => throw new NotImplementedException();
        public Task<ICollection<WorkflowExecutionResult>> ResumeWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => throw new NotImplementedException();
        public Task<Elsa.Workflows.Runtime.Results.TriggerWorkflowsResult> TriggerWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => throw new NotImplementedException();
        public Task<WorkflowExecutionResult> ExecuteWorkflowAsync(Elsa.Workflows.Runtime.Matches.WorkflowMatch match, Elsa.Workflows.Runtime.Params.ExecuteWorkflowParams? options = null) => throw new NotImplementedException();
        public Task<Elsa.Workflows.Runtime.Results.CancellationResult> CancelWorkflowAsync(string workflowInstanceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IEnumerable<Elsa.Workflows.Runtime.Matches.WorkflowMatch>> FindWorkflowsAsync(Elsa.Workflows.Runtime.Filters.WorkflowsFilter filter, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<WorkflowState?> ExportWorkflowStateAsync(string workflowInstanceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task ImportWorkflowStateAsync(WorkflowState workflowState, CancellationToken ct = default) => throw new NotImplementedException();
        public Task UpdateBookmarkAsync(Elsa.Workflows.Runtime.Entities.StoredBookmark bookmark, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<long> CountRunningWorkflowsAsync(Elsa.Workflows.Runtime.Requests.CountRunningWorkflowsRequest request, CancellationToken ct = default) => throw new NotImplementedException();

        private sealed class StubClient(string id) : IWorkflowClient
        {
            public string WorkflowInstanceId => id;
            public Task<CreateWorkflowInstanceResponse> CreateInstanceAsync(CreateWorkflowInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<RunWorkflowInstanceResponse> RunInstanceAsync(RunWorkflowInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<RunWorkflowInstanceResponse> CreateAndRunInstanceAsync(CreateAndRunWorkflowInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task<WorkflowState> ExportStateAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<bool> InstanceExistsAsync(CancellationToken ct = default) => Task.FromResult(true);
            public Task ImportStateAsync(WorkflowState workflowState, CancellationToken ct = default) => Task.CompletedTask;
            public Task<bool> DeleteAsync(CancellationToken ct = default) => Task.FromResult(true);
        }
    }
#pragma warning restore CS0618
}
