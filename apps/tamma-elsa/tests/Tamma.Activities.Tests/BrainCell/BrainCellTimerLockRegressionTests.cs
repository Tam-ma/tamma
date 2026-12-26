using System.Collections.Concurrent;
using Elsa.Common.DistributedHosting;
using Elsa.Common.DistributedHosting.DistributedLocks;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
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

        await using var sp = await ElsaRuntimeHarness.StartHostAsync(services);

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
        provider.CountFor(instanceLockKey).Should().Be(0);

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
        provider.CountFor(instanceLockKey).Should().Be(1, "NextStepAsync acquired the instance lock once");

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
        provider.CountFor(instanceLockKey).Should().BeGreaterThanOrEqualTo(2,
            "N5: Elsa's real DelayFor timer scheduled inside locked NextStepAsync must acquire workflow-instance:{id} when it fires");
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

    [Test]
    public void LockPoolSize_BelowMinimumForFullTree_ClampsToMinimum()
    {
        PostgresAdvisoryDistributedLockProvider.MaxTreeLocks.Should().Be(17);
        PostgresAdvisoryDistributedLockProvider.MinLockPoolSize.Should().BeGreaterThanOrEqualTo(24,
            "minimum lock pool size must cover the widest 3-level workflow tree plus reserve");

        var lowConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TAMMA_LOCK_MAX_POOL_SIZE"] = "4",
            })
            .Build();

        var warnings = new List<string>();
        PostgresAdvisoryDistributedLockProvider.ResolveMaxPoolSize(lowConfig, warnings.Add)
            .Should().Be(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        warnings.Should().ContainSingle(w => w.Contains("4") && w.Contains(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize.ToString()));

        var okWarnings = new List<string>();
        var okConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TAMMA_LOCK_MAX_POOL_SIZE"] = "32",
            })
            .Build();
        PostgresAdvisoryDistributedLockProvider.ResolveMaxPoolSize(okConfig, okWarnings.Add).Should().Be(32);
        okWarnings.Should().BeEmpty();

        var lowConn = PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(
            "Host=db;Database=elsa;Username=elsa;Password=secret", maxPoolSize: 4);
        new Npgsql.NpgsqlConnectionStringBuilder(lowConn).MaxPoolSize
            .Should().Be(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
    }

    [Test]
    public async Task WorkflowInstanceLock_and_RetentionLock_ignore_Elsa_NoopDistributedSynchronizationProvider_and_serialize_via_local_locks()
    {
        var noop = new NoopDistributedSynchronizationProvider();
        var local = new BrainCellInstanceLocks();
        const string instanceId = "inst-noop-fallback";
        var key = WorkflowInstanceLock.KeyForInstance(instanceId);

        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retentionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = WorkflowInstanceLock.RunAsync(noop, local, key, TimeSpan.FromSeconds(5), CancellationToken.None, async () =>
        {
            enteredFirst.SetResult();
            await releaseFirst.Task;
        });
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = WorkflowInstanceLock.RunAsync(null, local, key, TimeSpan.FromSeconds(5), CancellationToken.None, () =>
        {
            secondEntered.TrySetResult();
            return Task.CompletedTask;
        });

        var retention = Task.Run(async () =>
        {
            await using var _ = await DesktopCellRetentionService.AcquireAsync(
                noop, local, instanceId, CancellationToken.None, TimeSpan.FromSeconds(5));
            retentionEntered.TrySetResult();
        });

        await Task.Delay(120);
        secondEntered.Task.IsCompleted.Should().BeFalse(
            "WorkflowInstanceLock must fall back to localLocks when given Elsa's NoopDistributedSynchronizationProvider");
        retentionEntered.Task.IsCompleted.Should().BeFalse(
            "DesktopCellRetentionService.AcquireAsync must fall back to localLocks when given Elsa's NoopDistributedSynchronizationProvider");

        releaseFirst.SetResult();
        await Task.WhenAll(first, second, retention).WaitAsync(TimeSpan.FromSeconds(5));
        secondEntered.Task.IsCompleted.Should().BeTrue();
        retentionEntered.Task.IsCompleted.Should().BeTrue();
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task Bridge_and_DelayFor_retry_timer_share_instance_lock_so_ContinueAsync_never_overwrites_timer_wakeup(
        bool useNoopDistributedLock)
    {
        var flow = SampleSubFlows.File("sample-lock-race", """
        {
          "retry_backoff_seconds": [1],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        if (useNoopDistributedLock)
            services.AddSingleton<IDistributedLockProvider>(new NoopDistributedSynchronizationProvider());
        services.AddSingleFireScheduler();

        var runtimeDesc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(runtimeDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowRuntime),
            sp =>
            {
                var inner = (IWorkflowRuntime)(runtimeDesc.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, runtimeDesc.ImplementationType!));
                return new DistributedLockingWorkflowRuntime(
                    inner,
                    useNoopDistributedLock ? sp.GetService<IDistributedLockProvider>() : null,
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromSeconds(10),
                    sp.GetService<IWorkflowScheduler>());
            },
            runtimeDesc.Lifetime));

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-race",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        await using var sp = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(sp, SampleFlowCell.Flows.Concat([flow]).ToArray());

        var caller = new InternalCaller
        {
            TenantId = "tenant-race", SeatId = "seat-race", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
        };
        var caps = new List<string> { BrainCellCapabilities.CallsAndFill, BrainCellCapabilities.TemporaryErrorRetry };

        InternalCellDirectiveResponse start, paused;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-lock-race", Caller = caller, WorkflowId = "sample-lock-race",
                Issue = new IssueContext { Title = "Race" }, ProtocolVersion = "v2",
                RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
                Capabilities = caps,
            }, default)).Value!;
            paused = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-lock-race", Caller = caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = caps,
            }, default)).Value!;
        }
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // Hold the exact local instance lock while the 1-second DelayFor timer fires, and ALSO run ContinueAsync
        // while the lock is held. If ContinueAsync ignores BrainCellInstanceLocks (e.g. via NoopDistributedSynchronizationProvider
        // or a different lock provider than DistributedLockingWorkflowRuntime), ContinueAsync returns immediately
        // instead of waiting for the lock — proving the bridge and timer do not share a lock.
        var localLocks = sp.GetRequiredService<BrainCellInstanceLocks>();
        var lockKey = WorkflowInstanceLock.KeyForInstance(start.ElsaInstanceId);
        Task<BrainCellResult<InternalCellDirectiveResponse>> continueTask;
        using (await localLocks.AcquireAsync(lockKey, CancellationToken.None))
        {
            continueTask = Task.Run(async () =>
            {
                using var scope = sp.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                    new InternalCellContinueRequest
                    {
                        RunId = "run-lock-race", Caller = caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = caps,
                    }, default);
            });

            await Task.Delay(150);
            continueTask.IsCompleted.Should().BeFalse(
                "ContinueAsync must serialize on the same instance lock as DistributedLockingWorkflowRuntime (DelayFor timers)");

            // Keep holding the lock past the 1-second DelayFor timer due time: the timer must also wait
            // on the same lock and must not advance the run to Execute while we hold it.
            await Task.Delay(1100);
            var instWhileLocked = disk.Instances.List().Single(x => x.Id == start.ElsaInstanceId);
            DesktopStepMailbox.Read(instWhileLocked.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .Kind.Should().Be(DesktopDirectiveKinds.RetryWait,
                    "DelayFor retry timer must wait on the same instance lock before advancing the run");
        }

        var contAfterRelease = await continueTask.WaitAsync(TimeSpan.FromSeconds(5));
        contAfterRelease.Ok.Should().BeTrue();

        // Now wait for the retry timer to fire and verify the run reaches Execute cleanly.
        InternalCellDirectiveResponse? ready = null;
        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            using var scope = sp.CreateScope();
            var cont = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                new InternalCellContinueRequest
                {
                    RunId = "run-lock-race", Caller = caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = caps,
                }, default)).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                ready = cont;
                return true;
            }
            return false;
        }, "retry timer to wake up and emit Execute", TimeSpan.FromSeconds(10));
        ready.Should().NotBeNull();
    }

    // ── test doubles ────────────────────────────────────────────────────

    private sealed class CountingProvider : IDistributedLockProvider
    {
        public int Acquired;
        private readonly ConcurrentDictionary<string, int> _byKey = new(StringComparer.Ordinal);
        public int CountFor(string key) => _byKey.TryGetValue(key, out var c) ? c : 0;

        public IDistributedLock CreateLock(string name) => new L(this, name);

        private void Record(string name)
        {
            Interlocked.Increment(ref Acquired);
            _byKey.AddOrUpdate(name, 1, (_, c) => c + 1);
        }

        private sealed class L(CountingProvider p, string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                p.Record(name);
                return new H();
            }
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                p.Record(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle>(new H());
            }
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default) => Acquire();
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                p.Record(name);
                return ValueTask.FromResult<IDistributedSynchronizationHandle?>(new H());
            }
        }

        private sealed class H : IDistributedSynchronizationHandle
        {
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        }
    }
#pragma warning restore CS0618

    [Test]
    public async Task TestHost_Disposal_CancelsScheduledTimersAndWaitsForInFlightCallbacks()
    {
        var clock = new ControlledTimerClock(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
        });

        var host = await ElsaRuntimeHarness.StartHostAsync(services);
        var scheduler = host.GetRequiredService<Elsa.Scheduling.IScheduler>();

        var futureFired = 0;
        var inflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowInflightFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeCreatedWhileDraining = false;

        try
        {
            await scheduler.ScheduleAsync(
                "pending-future",
                new CallbackTask(_ =>
                {
                    Interlocked.Increment(ref futureFired);
                    return ValueTask.CompletedTask;
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(clock.GetUtcNow().AddSeconds(30)),
                CancellationToken.None);

            await scheduler.ScheduleAsync(
                "running-now",
                new CallbackTask(async ctx =>
                {
                    inflightStarted.TrySetResult();
                    await allowInflightFinish.Task.ConfigureAwait(false);
                    using var scope = ctx.ServiceProvider.CreateScope();
                    scopeCreatedWhileDraining = scope.ServiceProvider is not null;
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(clock.GetUtcNow().AddMilliseconds(20)),
                CancellationToken.None);

            clock.Advance(TimeSpan.FromMilliseconds(25));
            await inflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var disposeTask = host.DisposeAsync().AsTask();
            disposeTask.IsCompleted.Should().BeFalse("disposal must wait for an already-running timer callback before disposing the provider");

            allowInflightFinish.TrySetResult();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Advance the controlled clock well past the cancelled pending timer's due time.
            clock.Advance(TimeSpan.FromSeconds(60));
            clock.PendingTimerCount.Should().Be(0, "all scheduled timers must be cleared on host disposal");
            scopeCreatedWhileDraining.Should().BeTrue("provider must stay live until the in-flight callback finishes");
            Volatile.Read(ref futureFired).Should().Be(0, "pending timers must not fire even after their due time passes");
            FluentActions.Invoking(() => host.CreateScope()).Should().Throw<ObjectDisposedException>();
        }
        finally
        {
            allowInflightFinish.TrySetResult();
        }
    }

    [Test]
    public async Task TestHost_Disposal_TimesOutClearlyWhenInFlightTaskDoesNotFinish()
    {
        var clock = new ControlledTimerClock(new DateTimeOffset(2026, 7, 1, 13, 0, 0, TimeSpan.Zero));
        var hostedStopped = false;
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(new TrackingHostedService(() => hostedStopped = true));
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
        });

        var host = await ElsaRuntimeHarness.StartHostAsync(services);
        var scheduler = host.GetRequiredService<Elsa.Scheduling.IScheduler>();
        ((ElsaRuntimeHarness.DrainingTestScheduler)scheduler).DrainTimeout = TimeSpan.FromMilliseconds(150);
        var inflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStuckTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await scheduler.ScheduleAsync(
                "stuck-task",
                new CallbackTask(async _ =>
                {
                    inflightStarted.TrySetResult();
                    await releaseStuckTask.Task.ConfigureAwait(false);
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(clock.GetUtcNow().AddMilliseconds(10)),
                CancellationToken.None);

            clock.Advance(TimeSpan.FromMilliseconds(15));
            await inflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var ex = await FluentActions.Invoking(() => host.DisposeAsync().AsTask())
                .Should().ThrowAsync<TimeoutException>();
            ex.Which.Message.Should().Contain(nameof(CallbackTask),
                "drain timeout must throw a clear TimeoutException naming the in-flight scheduled task type");
            hostedStopped.Should().BeTrue("hosted services must still stop even after a scheduler drain timeout");
            FluentActions.Invoking(() => host.CreateScope()).Should().Throw<ObjectDisposedException>(
                "service provider must still be disposed even after a scheduler drain timeout");
        }
        finally
        {
            releaseStuckTask.TrySetResult();
        }
    }

    private sealed class TrackingHostedService(Action onStop) : Microsoft.Extensions.Hosting.IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) { onStop(); return Task.CompletedTask; }
    }

    private sealed class ControlledTimerClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ControlledTimer> _timers = new();
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public int PendingTimerCount
        {
            get { lock (_gate) return _timers.Count; }
        }

        public void Advance(TimeSpan by)
        {
            var end = GetUtcNow() + by;
            while (true)
            {
                ControlledTimer? next;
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
                var due = dueTime <= TimeSpan.Zero ? _now : _now + dueTime;
                var timer = new ControlledTimer(this, due, () => callback(state));
                _timers.Add(timer);
                return timer;
            }
        }

        private void Remove(ControlledTimer timer)
        {
            lock (_gate) _timers.Remove(timer);
        }

        private sealed class ControlledTimer(ControlledTimerClock owner, DateTimeOffset due, Action tick) : ITimer
        {
            private int _disposed;
            public DateTimeOffset Due => due;
            public void Tick() { if (Volatile.Read(ref _disposed) == 0) tick(); }
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }

    private sealed class CallbackTask(Func<Elsa.Scheduling.TaskExecutionContext, ValueTask> run) : Elsa.Scheduling.ITask
    {
        public ValueTask ExecuteAsync(Elsa.Scheduling.TaskExecutionContext context) => run(context);
    }
}
