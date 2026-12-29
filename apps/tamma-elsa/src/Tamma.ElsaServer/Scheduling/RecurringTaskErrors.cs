using Elsa.Common;
using Elsa.Common.Multitenancy;

namespace Tamma.ElsaServer.Scheduling;

/// <summary>
/// Retries Elsa's recurring tasks after an error.
///
/// <para>The error of a run of such a task (the clean-up of its bookmark queue every 10 seconds, for example)
/// is logged by its type, and the task runs again at its next interval. Startup and background
/// tasks use the same executor; their errors still reach the caller.</para>
/// </summary>
public sealed class RecurringTaskErrors(ITaskExecutor inner, ILogger<RecurringTaskErrors> logger) : ITaskExecutor
{
    public async Task ExecuteTaskAsync(ITask task, CancellationToken cancellationToken)
    {
        try
        {
            await inner.ExecuteTaskAsync(task, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (task is IRecurringTask && ex is not OperationCanceledException)
        {
            // Not the message: it can hold data of the failed statement.
            logger.LogError("Recurring task {Task} failed ({ErrorType}); it runs again at its next interval",
                task.GetType().Name, ex.GetType().Name);
        }
    }
}

public static class RecurringTaskErrorsExtensions
{
    /// <summary>Wraps Elsa's task executor. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddRecurringTaskErrors(this IServiceCollection services)
    {
        var elsas = services.Last(d => d.ServiceType == typeof(ITaskExecutor));
        services.Remove(elsas);
        services.Add(ServiceDescriptor.Describe(typeof(ITaskExecutor), sp => new RecurringTaskErrors(
            (ITaskExecutor)(elsas.ImplementationInstance
                ?? elsas.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, elsas.ImplementationType!)),
            sp.GetRequiredService<ILogger<RecurringTaskErrors>>()), elsas.Lifetime));
        return services;
    }
}
