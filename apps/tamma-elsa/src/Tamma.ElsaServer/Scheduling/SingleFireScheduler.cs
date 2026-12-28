using System.Reflection;
using Elsa.Scheduling;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows.Runtime.Exceptions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.ElsaServer.BrainCell;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.ElsaServer.Scheduling;

/// <summary>
/// Runs Elsa's scheduled tasks (waits with a deadline, timers, cron) in place of Elsa's
/// <c>LocalScheduler</c>.
///
/// <para>Each timer ticks once, a cleared schedule does not cancel a running task, and a resume
/// that fails is retried with exponential backoff. Host shutdown drains running tasks asynchronously
/// in <see cref="StopAsync"/> until they complete or the host shutdown token expires. Brain run
/// readiness and eligibility are decided per run inside <see cref="DistributedLockingWorkflowRuntime"/>
/// so non-Brain scheduled work runs immediately.</para>
/// </summary>
public sealed class SingleFireScheduler : IScheduler, IHostedService, IDisposable
{
    private readonly IServiceScopeFactory scopes;
    private readonly ICronParser? cron;
    private readonly TimeProvider time;
    private readonly ILogger<SingleFireScheduler> logger;

    public SingleFireScheduler(
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<SingleFireScheduler> logger)
        : this(scopes, cron: null, time, logger)
    {
    }

    internal SingleFireScheduler(
        IServiceScopeFactory scopes,
        ICronParser? cron,
        TimeProvider time,
        ILogger<SingleFireScheduler> logger)
    {
        this.scopes = scopes;
        this.cron = cron;
        this.time = time;
        this.logger = logger;
    }
    /// <summary>A .NET timer cannot wait longer than 49 days, so a long wait is split up.</summary>
    private static readonly TimeSpan LongestTimer = TimeSpan.FromDays(1);
    private static readonly TimeSpan LongestRetryDelay = TimeSpan.FromMinutes(5);
    /// <summary>Elsa's pause before a recurring task whose next time has already passed.</summary>
    private static readonly TimeSpan LatePause = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _inflight = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    /// <summary>Wait before the first retry of a failed resume; doubles up to 5 minutes.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Initial pause before retrying a deferred Brain run; doubles up to <see cref="MaxDeferDelay"/>.</summary>
    public TimeSpan DeferBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Maximum pause between retries of a deferred Brain run.</summary>
    public TimeSpan MaxDeferDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum retries for a bookmark resume whose workflow instance cannot be found and is not confirmed erased.</summary>
    public int MaxMissingInstanceRetries { get; init; } = 5;

    private sealed class Job(string name, ITask task, ISchedule schedule, IReadOnlyCollection<string> keys)
    {
        public string Name => name;
        public ITask Task => task;
        public ISchedule Schedule => schedule;
        public IReadOnlyCollection<string> Keys => keys;
        public ITimer? Timer { get; set; }
        public int Failures { get; set; }
        public int MissingFailures { get; set; }
        public int Defers { get; set; }
    }

    public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default)
        => ScheduleAsync(name, task, schedule, null, cancellationToken);

    public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys, CancellationToken cancellationToken = default)
    {
        var first = schedule switch
        {
            SpecificInstantSchedule once => once.StartAt,
            RecurringSchedule recurring => recurring.StartAt,
            CronSchedule c => NextOccurrence(c),
            _ => throw new NotSupportedException($"Unknown schedule {schedule.GetType().Name}."),
        };
        lock (_gate)
        {
            Remove(name);
            if (first is not { } at || _disposed) return ValueTask.CompletedTask;
            var job = new Job(name, task, schedule, keys?.ToList() ?? []);
            _jobs[name] = job;
            Arm(job, at);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_gate) Remove(name);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        var cleared = keys.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(j => j.Keys.Any(cleared.Contains)).ToList())
                Remove(job.Name);
        }
        return ValueTask.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task[] running;
        lock (_gate)
        {
            _disposed = true;
            foreach (var name in _jobs.Keys.ToList()) Remove(name);
            running = _inflight.ToArray();
        }
        // Dispatch cancellation off the caller thread so synchronous CancellationToken callbacks
        // are bounded by cancellationToken alongside in-flight task drain.
        var cancelTask = Task.Run(() =>
        {
            try { _shutdown.Cancel(); } catch { }
        });
        var waitAll = running.Length == 0
            ? cancelTask
            : Task.WhenAll(running.Append(cancelTask));
        await waitAll.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        bool noInflight;
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                foreach (var name in _jobs.Keys.ToList()) Remove(name);
            }
            noInflight = _inflight.Count == 0;
        }
        if (noInflight)
        {
            try { _shutdown.Cancel(); } catch { }
            try { _shutdown.Dispose(); } catch { }
        }
        else
        {
            _ = Task.Run(() => { try { _shutdown.Cancel(); } catch { } });
        }
    }

    /// <summary>Stops the timer. A task that already started runs to its end (linked to host shutdown).</summary>
    private void Remove(string name)
    {
        if (_jobs.Remove(name, out var job)) job.Timer?.Dispose();
    }

    private void Arm(Job job, DateTimeOffset at)
    {
        var wait = at - time.GetUtcNow();
        if (wait > LongestTimer) wait = LongestTimer;
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;

        job.Timer?.Dispose();
        // Never capture caller AsyncLocals (e.g. RunClaimLease / FlushFence) into future timer ticks.
        var restoreFlow = !ExecutionContext.IsFlowSuppressed();
        if (restoreFlow) ExecutionContext.SuppressFlow();
        try
        {
            job.Timer = time.CreateTimer(_ => Tick(job, at), null, TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (restoreFlow) ExecutionContext.RestoreFlow();
        }
    }

    private void Tick(Job job, DateTimeOffset at)
    {
        TaskCompletionSource tcs;
        CancellationToken shutdownToken;
        lock (_gate)
        {
            if (_disposed || _jobs.GetValueOrDefault(job.Name) != job) return;
            // Part of a long wait, or a timer a moment early (cron would then run the same occurrence twice).
            if (time.GetUtcNow() < at)
            {
                Arm(job, at);
                return;
            }
            // Register the in-flight entry under _gate only; run the task outside _gate so a
            // callback that blocks synchronously never stalls ScheduleAsync, ClearScheduleAsync, or StopAsync.
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inflight.Add(tcs.Task);
            shutdownToken = _shutdown.Token;
        }

        _ = RunTrackedAsync(job, shutdownToken, tcs);
    }

    private static readonly FieldInfo? ResumeRequestField =
        typeof(ResumeWorkflowTask).GetField("_request", BindingFlags.Instance | BindingFlags.NonPublic);

    private static string? TryGetResumeInstanceId(ITask task)
        => task is ResumeWorkflowTask
            && ResumeRequestField?.GetValue(task) is ScheduleExistingWorkflowInstanceRequest req
                ? req.WorkflowInstanceId
                : null;

    private static async Task<bool> IsPositivelyErasedBrainRunAsync(IServiceProvider sp, ITask task)
    {
        var instanceId = TryGetResumeInstanceId(task);
        if (!SeatErasureKeys.IsBrainInstanceId(instanceId))
            return false;
        var seatStore = sp.GetService<ISeatErasureStore>();
        if (seatStore is null)
            return false;
        try
        {
            return await seatStore.IsInstanceErasedAsync(instanceId!, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private async Task RunTrackedAsync(Job job, CancellationToken shutdownToken, TaskCompletionSource tcs)
    {
        try
        {
            await RunAsync(job, shutdownToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _inflight.Remove(tcs.Task);
            tcs.TrySetResult();
        }
    }

    private async Task RunAsync(Job job, CancellationToken shutdownToken)
    {
        var startedAt = time.GetUtcNow();
        bool retry = false, defer = false, drop = false, gone = false;
        TimeSpan? deferRetryAfter = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await StartupSchemaReadiness.WaitAsync(scope.ServiceProvider, shutdownToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || _jobs.GetValueOrDefault(job.Name) != job)
                    return;
                startedAt = time.GetUtcNow();
            }
            try
            {
                await job.Task.ExecuteAsync(new TaskExecutionContext(scope.ServiceProvider, shutdownToken)).ConfigureAwait(false);
            }
            catch (MissingWorkflowInstanceStateException ex)
            {
                if (!SeatErasureKeys.IsBrainInstanceId(ex.InstanceId))
                {
                    // Non-Brain workflows have no Brain deadline index to recover them: preserve
                    // their former uncapped retry behavior when state is temporarily missing.
                    retry = true;
                    logger.LogError("Scheduled task {Name} failed ({ErrorType}); it will be tried again\n{Stack}",
                        job.Name, ex.GetType().Name, ex.StackTrace);
                }
                else if (await IsPositivelyErasedBrainRunAsync(scope.ServiceProvider, job.Task).ConfigureAwait(false))
                {
                    gone = true;
                    logger.LogInformation("Scheduled task stopped: its run no longer exists.");
                }
                else if (job.Task is ResumeWorkflowTask && job.MissingFailures < MaxMissingInstanceRetries)
                {
                    job.MissingFailures++;
                    retry = true;
                    logger.LogError("Scheduled task {Name} failed ({ErrorType}); it will be tried again\n{Stack}",
                        job.Name, ex.GetType().Name, ex.StackTrace);
                }
                else
                {
                    drop = true;
                    logger.LogWarning("Scheduled task {Name} stopped after {Attempts} missing-instance attempt(s).",
                        job.Name, job.MissingFailures + 1);
                }
            }
            catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
            {
                if (await IsPositivelyErasedBrainRunAsync(scope.ServiceProvider, job.Task).ConfigureAwait(false))
                {
                    gone = true;
                    logger.LogInformation("Scheduled task stopped: its run no longer exists.");
                }
                else
                {
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return;
        }
        catch (WorkflowInstanceNotFoundException)
        {
            gone = true;
            logger.LogInformation("Scheduled task stopped: its run no longer exists.");
        }
        catch (BrainRunDeferredException deferred)
        {
            if (deferred.Kind == BrainRunDeferKind.Ineligible)
                drop = true;
            else
            {
                defer = true;
                deferRetryAfter = deferred.RetryAfter;
            }
        }
        catch (Exception ex)
        {
            // Starting a run is not retried: the failed attempt may have left one behind.
            retry = job.Task is ResumeWorkflowTask;
            // Not the message: it can hold workflow input.
            logger.LogError("Scheduled task {Name} failed ({ErrorType}){Retry}\n{Stack}",
                job.Name, ex.GetType().Name, retry ? "; it will be tried again" : string.Empty, ex.StackTrace);
        }

        lock (_gate)
        {
            var current = _jobs.GetValueOrDefault(job.Name);
            if (_disposed || (current is not null && current != job)) return;
            if (drop)
            {
                Remove(job.Name);
                return;
            }
            if (defer)
            {
                _jobs[job.Name] = job;
                TimeSpan delay;
                if (deferRetryAfter is { } explicitWait && explicitWait > TimeSpan.Zero)
                {
                    job.Defers = 0;
                    delay = explicitWait;
                }
                else
                {
                    delay = DeferBaseDelay * Math.Pow(2, Math.Min(job.Defers++, 6));
                    if (delay > MaxDeferDelay) delay = MaxDeferDelay;
                }
                Arm(job, time.GetUtcNow() + delay);
                return;
            }
            if (retry)
            {
                // A resume unschedules its bookmark before it saves the run, so put the job back.
                // If the wait was settled some other way, the retry finds no bookmark and does nothing.
                _jobs[job.Name] = job;
                var delay = RetryDelay * Math.Pow(2, Math.Min(job.Failures++, 10));
                Arm(job, time.GetUtcNow() + (delay < LongestRetryDelay ? delay : LongestRetryDelay));
                return;
            }
            if (current is null) return;
            job.Failures = 0;
            job.MissingFailures = 0;
            job.Defers = 0;
            // As with Elsa's scheduler, a cron wait another cell settled keeps ticking here, doing nothing, until a restart.
            if (!gone && NextAfter(job.Schedule, startedAt) is { } next) Arm(job, next);
            else Remove(job.Name);
        }
    }

    private DateTimeOffset? NextAfter(ISchedule schedule, DateTimeOffset startedAt)
    {
        if (schedule is CronSchedule c) return NextOccurrence(c);
        if (schedule is not RecurringSchedule recurring) return null;
        var now = time.GetUtcNow();
        var next = startedAt + recurring.Interval;
        return next > now ? next : now + LatePause;
    }

    /// <summary>Null when the expression has no occurrence left.</summary>
    private DateTimeOffset? NextOccurrence(CronSchedule schedule)
    {
        DateTimeOffset next;
        if (cron is not null)
        {
            next = cron.GetNextOccurrence(schedule.CronExpression);
        }
        else
        {
            using var scope = scopes.CreateScope();
            next = scope.ServiceProvider.GetRequiredService<ICronParser>().GetNextOccurrence(schedule.CronExpression);
        }
        return next == default ? null : next;
    }
}

public static class SingleFireSchedulerExtensions
{
    /// <summary>Replaces Elsa's scheduler and registers awaited drain on host shutdown. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddSingleFireScheduler(this IServiceCollection services)
    {
        services.AddSingleton<SingleFireScheduler>();
        services.Replace(ServiceDescriptor.Singleton<IScheduler>(sp => sp.GetRequiredService<SingleFireScheduler>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SingleFireScheduler>(sp => sp.GetRequiredService<SingleFireScheduler>()));
        return services;
    }
}
