using Elsa.Scheduling;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        job.Timer = time.CreateTimer(_ => Tick(job, at), null, TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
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

    private async Task RunAsync(Job job)
    {
        var startedAt = time.GetUtcNow();
        bool retry = false, gone = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await job.Task.ExecuteAsync(new TaskExecutionContext(scope.ServiceProvider, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (WorkflowInstanceNotFoundException)
        {
            gone = true;
            logger.LogInformation("Scheduled task {Name}: its run no longer exists", job.Name);
        }
        catch (Exception ex)
        {
            // Starting a run is not retried: the failed attempt may have left one behind.
            retry = job.Task is ResumeWorkflowTask or SingleFireResumeWorkflowTask;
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

/// <summary>
/// Resumes an existing workflow instance like Elsa's <see cref="ResumeWorkflowTask"/>, without
/// swallowing <see cref="WorkflowInstanceNotFoundException"/> so <see cref="SingleFireScheduler"/>
/// can stop recurring schedules whose run has been deleted.
/// </summary>
public sealed class SingleFireResumeWorkflowTask(ScheduleExistingWorkflowInstanceRequest request) : ITask
{
    public async ValueTask ExecuteAsync(TaskExecutionContext context)
    {
        var cancellationToken = context.CancellationToken;
        var workflowRuntime = context.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var workflowClient = await workflowRuntime.CreateClientAsync(request.WorkflowInstanceId, cancellationToken);
        await workflowClient.RunInstanceAsync(new RunWorkflowInstanceRequest
        {
            Input = request.Input,
            Properties = request.Properties,
            ActivityHandle = request.ActivityHandle,
            BookmarkId = request.BookmarkId,
        }, cancellationToken);
    }
}

/// <summary>
/// Schedules workflow tasks on <see cref="IScheduler"/> using <see cref="SingleFireResumeWorkflowTask"/>
/// for existing-instance resumes so deleted runs propagate <see cref="WorkflowInstanceNotFoundException"/>.
/// </summary>
public sealed class SingleFireWorkflowScheduler(IScheduler scheduler) : IWorkflowScheduler
{
    public ValueTask ScheduleAtAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new RunWorkflowTask(request), new SpecificInstantSchedule(at), cancellationToken);

    public ValueTask ScheduleAtAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new SingleFireResumeWorkflowTask(request), new SpecificInstantSchedule(at), cancellationToken);

    public ValueTask ScheduleRecurringAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new RunWorkflowTask(request), new RecurringSchedule(startAt, interval), cancellationToken);

    public ValueTask ScheduleRecurringAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new SingleFireResumeWorkflowTask(request), new RecurringSchedule(startAt, interval), cancellationToken);

    public ValueTask ScheduleCronAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, string cronExpression, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new RunWorkflowTask(request), new CronSchedule(cronExpression), cancellationToken);

    public ValueTask ScheduleCronAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, string cronExpression, CancellationToken cancellationToken = default)
        => scheduler.ScheduleAsync(taskName, new SingleFireResumeWorkflowTask(request), new CronSchedule(cronExpression), cancellationToken);

    public ValueTask UnscheduleAsync(string taskName, CancellationToken cancellationToken = default)
        => scheduler.ClearScheduleAsync(taskName, cancellationToken);
}

public static class SingleFireSchedulerExtensions
{
    /// <summary>Replaces Elsa's scheduler and workflow scheduler. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddSingleFireScheduler(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<IScheduler, SingleFireScheduler>());
        services.Replace(ServiceDescriptor.Scoped<IWorkflowScheduler, SingleFireWorkflowScheduler>());
        return services;
    }
}
