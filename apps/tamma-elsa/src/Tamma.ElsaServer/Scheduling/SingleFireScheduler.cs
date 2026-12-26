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
/// that fails is retried with exponential backoff. Running tasks receive a shutdown token tied to
/// host shutdown (<see cref="IHostApplicationLifetime.ApplicationStopping"/>) and
/// <see cref="Dispose"/>. Brain run readiness and eligibility are decided per run inside
/// <see cref="DistributedLockingWorkflowRuntime"/> so non-Brain scheduled work runs immediately.</para>
/// </summary>
public sealed class SingleFireScheduler : IScheduler, IDisposable
{
    private readonly IServiceScopeFactory scopes;
    private readonly ICronParser cron;
    private readonly TimeProvider time;
    private readonly ILogger<SingleFireScheduler> logger;
    private readonly CancellationTokenRegistration _stoppingReg;

    public SingleFireScheduler(
        IServiceScopeFactory scopes,
        ICronParser cron,
        TimeProvider time,
        ILogger<SingleFireScheduler> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        this.scopes = scopes;
        this.cron = cron;
        this.time = time;
        this.logger = logger;
        _stoppingReg = lifetime is not null
            ? lifetime.ApplicationStopping.Register(StopAndDrain)
            : default;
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

    private sealed class Job(string name, ITask task, ISchedule schedule, IReadOnlyCollection<string> keys)
    {
        public string Name => name;
        public ITask Task => task;
        public ISchedule Schedule => schedule;
        public IReadOnlyCollection<string> Keys => keys;
        public ITimer? Timer { get; set; }
        public int Failures { get; set; }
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

    private void StopAndDrain()
    {
        Task[] running;
        lock (_gate)
        {
            _disposed = true;
            foreach (var name in _jobs.Keys.ToList()) Remove(name);
            running = _inflight.ToArray();
        }
        try { _shutdown.Cancel(); } catch { }
        if (running.Length > 0)
        {
            try { Task.WhenAll(running).Wait(TimeSpan.FromSeconds(5)); }
            catch { }
        }
    }

    public void Dispose()
    {
        _stoppingReg.Dispose();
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
        try { _shutdown.Cancel(); } catch { }
        if (noInflight)
            try { _shutdown.Dispose(); } catch { }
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
        lock (_gate)
        {
            if (_disposed || _jobs.GetValueOrDefault(job.Name) != job) return;
            // Part of a long wait, or a timer a moment early (cron would then run the same occurrence twice).
            if (time.GetUtcNow() < at)
            {
                Arm(job, at);
                return;
            }
            var task = RunAsync(job);
            if (!task.IsCompleted)
            {
                _inflight.Add(task);
                _ = task.ContinueWith(t =>
                {
                    lock (_gate) _inflight.Remove(t);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async Task RunAsync(Job job)
    {
        CancellationToken shutdownToken;
        lock (_gate)
        {
            if (_disposed || _jobs.GetValueOrDefault(job.Name) != job)
                return;
            shutdownToken = _shutdown.Token;
        }

        var startedAt = time.GetUtcNow();
        bool retry = false, defer = false, drop = false, gone = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await job.Task.ExecuteAsync(new TaskExecutionContext(scope.ServiceProvider, shutdownToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return;
        }
        catch (WorkflowInstanceNotFoundException)
        {
            gone = true;
            logger.LogInformation("Scheduled task {Name}: its run no longer exists", job.Name);
        }
        catch (BrainRunDeferredException deferred)
        {
            if (deferred.Kind == BrainRunDeferKind.Ineligible)
                drop = true;
            else
                defer = true;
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
                var delay = DeferBaseDelay * Math.Pow(2, Math.Min(job.Defers++, 6));
                Arm(job, time.GetUtcNow() + (delay < MaxDeferDelay ? delay : MaxDeferDelay));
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
        => cron.GetNextOccurrence(schedule.CronExpression) is var next && next == default ? null : next;
}

public static class SingleFireSchedulerExtensions
{
    /// <summary>Replaces Elsa's scheduler and registers graceful stop on host shutdown. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddSingleFireScheduler(this IServiceCollection services)
    {
        services.AddSingleton<SingleFireScheduler>();
        services.Replace(ServiceDescriptor.Singleton<IScheduler>(sp => sp.GetRequiredService<SingleFireScheduler>()));
        return services;
    }
}
