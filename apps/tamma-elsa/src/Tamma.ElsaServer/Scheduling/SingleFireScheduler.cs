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
/// <para>Elsa 3.5.3's tasks use a repeating timer. When the time to wait is short (an overdue wait
/// gets 1 ms) it can tick twice before the first tick stops it. The second tick marks the task as not
/// running, so the resume cancels its own token when it unschedules its bookmark: the bookmark row is
/// deleted but the run is not saved, and nothing fires that wait again. The second tick also releases
/// a semaphore it never took, which throws outside any handler and ends the process.</para>
///
/// <para>Here each timer ticks once, a task that has started is never cancelled, and a resume that
/// fails is tried again. Like Elsa's, the schedule is in memory: Elsa fills it from the stored
/// bookmarks and triggers at startup.</para>
/// </summary>
public sealed class SingleFireScheduler(
    IServiceScopeFactory scopes, ICronParser cron, TimeProvider time, ILogger<SingleFireScheduler> logger) : IScheduler, IDisposable
{
    /// <summary>A .NET timer cannot wait longer than 49 days, so a long wait is split up.</summary>
    private static readonly TimeSpan LongestTimer = TimeSpan.FromDays(1);
    private static readonly TimeSpan LongestRetryDelay = TimeSpan.FromMinutes(5);
    /// <summary>Elsa's pause before a recurring task whose next time has already passed.</summary>
    private static readonly TimeSpan LatePause = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    /// <summary>Wait before the first retry of a failed resume; doubles up to 5 minutes.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    private sealed class Job(string name, ITask task, ISchedule schedule, IReadOnlyCollection<string> keys)
    {
        public string Name => name;
        public ITask Task => task;
        public ISchedule Schedule => schedule;
        public IReadOnlyCollection<string> Keys => keys;
        public ITimer? Timer { get; set; }
        public int Failures { get; set; }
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

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var name in _jobs.Keys.ToList()) Remove(name);
        }
        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
    }

    /// <summary>Stops the timer. A task that already started runs to its end.</summary>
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
            // Cleared or replaced while the tick was on its way.
            if (_jobs.GetValueOrDefault(job.Name) != job) return;
            // Part of a long wait, or a timer a moment early (cron would then run the same occurrence twice).
            if (time.GetUtcNow() < at)
            {
                Arm(job, at);
                return;
            }
        }
        _ = RunAsync(job);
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

    private async Task RunAsync(Job job)
    {
        CancellationToken disposeToken;
        lock (_gate)
        {
            if (_disposed) return;
            disposeToken = _disposeCts.Token;
        }
        var startedAt = time.GetUtcNow();
        bool retry = false, gone = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<BrainCellOptions>() is not { Enabled: false })
                await StartupSchemaReadiness.WaitAsync(scope.ServiceProvider, disposeToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || _jobs.GetValueOrDefault(job.Name) != job)
                    return;
                startedAt = time.GetUtcNow();
            }
            try
            {
                await job.Task.ExecuteAsync(new TaskExecutionContext(scope.ServiceProvider, CancellationToken.None)).ConfigureAwait(false);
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
        catch (OperationCanceledException) when (disposeToken.IsCancellationRequested)
        {
            return;
        }
        catch (WorkflowInstanceNotFoundException)
        {
            gone = true;
            logger.LogInformation("Scheduled task stopped: its run no longer exists.");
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
    /// <summary>Replaces Elsa's scheduler. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddSingleFireScheduler(this IServiceCollection services)
        => services.Replace(ServiceDescriptor.Singleton<IScheduler, SingleFireScheduler>());
}
