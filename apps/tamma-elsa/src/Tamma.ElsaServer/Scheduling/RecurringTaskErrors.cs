using System.Collections.Concurrent;
using Elsa.Common;
using Elsa.Common.Multitenancy;

namespace Tamma.ElsaServer.Scheduling;

/// <summary>
/// Retries Elsa's recurring tasks after an error.
///
/// <para>The error of a run of such a task (the clean-up of its bookmark queue every 10 seconds, for example)
/// is logged by its type, and the task runs again at its next interval, for as long as it takes. How often it failed
/// in a row and since when is in the log and, through <see cref="RecurringTaskFailures"/>, in the health answer.
/// Startup and background tasks use the same executor; their errors still reach the caller.</para>
/// </summary>
public sealed class RecurringTaskErrors(ITaskExecutor inner, RecurringTaskFailures failures, ILogger<RecurringTaskErrors> logger) : ITaskExecutor
{
    public async Task ExecuteTaskAsync(ITask task, CancellationToken cancellationToken)
    {
        try
        {
            await inner.ExecuteTaskAsync(task, cancellationToken).ConfigureAwait(false);
            if (task is IRecurringTask && failures.Ended(task.GetType().Name) is { } ended)
                logger.LogWarning("Recurring task {Task} works again after {Failures} failures in a row since {Since:O}", ended.Task, ended.Failures, ended.Since);
        }
        catch (Exception ex) when (task is IRecurringTask && ex is not OperationCanceledException)
        {
            // Not the message: it can hold data of the failed statement.
            var failing = failures.Failed(task.GetType().Name);
            logger.LogError("Recurring task {Task} failed ({ErrorType}), {Failures} times in a row since {Since:O}; it runs again at its next interval",
                failing.Task, ex.GetType().Name, failing.Failures, failing.Since);
        }
    }
}

/// <summary>A recurring task whose last run failed.</summary>
/// <param name="Failures">Failed runs in a row.</param>
/// <param name="Since">When the first of them ended.</param>
public sealed record FailingRecurringTask(string Task, long Failures, DateTimeOffset Since);

/// <summary>The recurring tasks that fail at present.</summary>
public sealed class RecurringTaskFailures(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, FailingRecurringTask> _failing = new(StringComparer.Ordinal);

    public IReadOnlyList<FailingRecurringTask> Now => _failing.Values.OrderBy(f => f.Task, StringComparer.Ordinal).ToList();

    internal FailingRecurringTask Failed(string task)
        => _failing.AddOrUpdate(task, t => new FailingRecurringTask(t, 1, time.GetUtcNow()), (_, f) => f with { Failures = f.Failures + 1 });

    /// <summary>What just ended, or null when the task was not failing.</summary>
    internal FailingRecurringTask? Ended(string task) => _failing.TryRemove(task, out var was) ? was : null;
}

public static class RecurringTaskErrorsExtensions
{
    /// <summary>Wraps Elsa's task executor. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddRecurringTaskErrors(this IServiceCollection services)
    {
        var elsas = services.Last(d => d.ServiceType == typeof(ITaskExecutor));
        services.Remove(elsas);
        services.AddSingleton(sp => new RecurringTaskFailures(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.Add(ServiceDescriptor.Describe(typeof(ITaskExecutor), sp => new RecurringTaskErrors(
            (ITaskExecutor)(elsas.ImplementationInstance
                ?? elsas.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, elsas.ImplementationType!)),
            sp.GetRequiredService<RecurringTaskFailures>(),
            sp.GetRequiredService<ILogger<RecurringTaskErrors>>()), elsas.Lifetime));
        return services;
    }
}
