using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Mappers;
using Elsa.Workflows.Runtime;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Persists the initial <see cref="WorkflowSubStatus.Pending"/> row before the first activity runs
/// (Elsa 3.11+ <see cref="IWorkflowStartPersistence"/>).
///
/// <para>For BrainCell runs (root or child), keeps Elsa's default behaviour (does not persist
/// undeclared inputs): an interrupted start is cleaned up by <see cref="BrainCellWorkflowRestarter"/>
/// or replaced by the caller's retry under the run's lock, so an un-retried start never turns into
/// a phantom active run.</para>
///
/// <para>For non-BrainCell child workflows (for example <c>DispatchWorkflow</c> children whose
/// start is never repeated by an external client), copies <see cref="WorkflowExecutionContext.Input"/>
/// onto the transient <c>Pending</c> snapshot only (never mutating <c>context.Properties</c>). If
/// the process is killed before the child's first commit, Elsa's
/// <c>RestartInterruptedWorkflowsTask</c> restarts the child with its real inputs via
/// <c>WorkflowStateExtractor.ApplyAsync</c>. On any normal commit, Elsa overwrites
/// <c>WorkflowState.Input</c> with its regular persistable subset, so nothing extra is kept.</para>
/// </summary>
public sealed class TammaWorkflowStartPersistence(
    IWorkflowInstanceStore instanceStore,
    IWorkflowStateExtractor stateExtractor,
    WorkflowStateMapper stateMapper) : IWorkflowStartPersistence
{
    public async Task CreateAsync(WorkflowExecutionContext context, CancellationToken cancellationToken)
    {
        var initialState = stateExtractor.Extract(context);
        initialState.IsExecuting = true;

        if (!string.IsNullOrEmpty(context.ParentWorkflowInstanceId)
            && !ElsaBrainCellBridgeService.IsBrainRunProperties(context.Properties)
            && context.Input.Count > 0)
        {
            var input = new Dictionary<string, object>(initialState.Input);
            foreach (var (key, value) in context.Input)
                input.TryAdd(key, value);
            initialState.Input = input;
        }

        var instance = stateMapper.Map(initialState)!;
        await instanceStore.AddAsync(instance, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowRestarter"/> so <c>RestartInterruptedWorkflowsTask</c>
/// never restarts an unstarted BrainCell instance (<c>Running/Pending</c> with no directive) with
/// <c>Input = null</c>.
///
/// <para>Instead, under the shared per-instance lock <c>workflow-instance:{id}</c>, any abandoned
/// unstarted BrainCell instance is deleted cleanly via <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/>:
/// a retrying client creates a fresh run with its real input, a concurrent retry is serialized by
/// the same lock, and a never-retried start does not linger as an active or counted run.</para>
///
/// <para>All other executing instances (including non-BrainCell <c>DispatchWorkflow</c> children,
/// whose start inputs were preserved by <see cref="TammaWorkflowStartPersistence"/>) are forwarded
/// to the inner restarter after releasing the lock.</para>
/// </summary>
public sealed class BrainCellWorkflowRestarter(
    IWorkflowRestarter inner,
    IWorkflowInstanceStore instances,
    IWorkflowInstanceManager instanceManager,
    IDistributedLockProvider? distributedLocks,
    BrainCellInstanceLocks? localLocks,
    TimeSpan lockTimeout,
    ILogger<BrainCellWorkflowRestarter>? logger = null) : IWorkflowRestarter
{
    public async Task RestartWorkflowAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
    {
        var handled = await WorkflowInstanceLock.RunAsync(
            distributedLocks,
            localLocks,
            WorkflowInstanceLock.KeyForInstance(workflowInstanceId),
            lockTimeout,
            cancellationToken,
            async () =>
            {
                var instance = await instances.FindAsync(
                    new WorkflowInstanceFilter { Id = workflowInstanceId },
                    cancellationToken).ConfigureAwait(false);

                // Already deleted, finished, or cleanly suspended while waiting for the lock.
                if (instance is null || instance.Status != WorkflowStatus.Running || !instance.IsExecuting)
                    return true;

                if (!ElsaBrainCellBridgeService.IsUnstartedBrainRun(instance))
                    return false;

                logger?.LogInformation(
                    "Removing abandoned unstarted brain run {WorkflowInstanceId} (Pending without directive) instead of restarting without input.",
                    workflowInstanceId);
                await instanceManager.BulkDeleteAsync(
                    new WorkflowInstanceFilter { Id = workflowInstanceId },
                    cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);

        if (!handled)
            await inner.RestartWorkflowAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false);
    }
}

public static class BrainCellStartRecoveryExtensions
{
    /// <summary>
    /// Wires <see cref="TammaWorkflowStartPersistence"/> and decorates <see cref="IWorkflowRestarter"/>
    /// with <see cref="BrainCellWorkflowRestarter"/>. Call after <c>AddElsa(...)</c>.
    /// </summary>
    public static IServiceCollection AddBrainCellStartRecovery(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        // Replace IWorkflowStartPersistence with TammaWorkflowStartPersistence.
        var startDescriptors = services.Where(d => d.ServiceType == typeof(IWorkflowStartPersistence)).ToList();
        foreach (var d in startDescriptors) services.Remove(d);
        services.AddScoped<IWorkflowStartPersistence, TammaWorkflowStartPersistence>();

        // Decorate IWorkflowRestarter with BrainCellWorkflowRestarter.
        var restarterDescriptor = services.LastOrDefault(d => d.ServiceType == typeof(IWorkflowRestarter));
        if (restarterDescriptor is not null)
        {
            services.Remove(restarterDescriptor);
            services.Add(new ServiceDescriptor(
                typeof(IWorkflowRestarter),
                sp =>
                {
                    IWorkflowRestarter inner = restarterDescriptor switch
                    {
                        { ImplementationInstance: IWorkflowRestarter i } => i,
                        { ImplementationFactory: { } f } => (IWorkflowRestarter)f(sp),
                        { ImplementationType: { } t } => (IWorkflowRestarter)ActivatorUtilities.CreateInstance(sp, t),
                        _ => throw new InvalidOperationException("IWorkflowRestarter descriptor has no resolvable implementation."),
                    };
                    var elsaLockOpts = sp.GetService<IOptions<Elsa.Common.DistributedHosting.DistributedLockingOptions>>()?.Value;
                    var lockTimeout = configuration is not null
                        ? PostgresAdvisoryDistributedLockProvider.ResolveLockAcquisitionTimeout(configuration, elsaLockOpts)
                        : elsaLockOpts?.LockAcquisitionTimeout is { } configuredTimeout && configuredTimeout > TimeSpan.Zero
                            ? configuredTimeout
                            : WorkflowInstanceLock.DefaultTimeout;
                    return new BrainCellWorkflowRestarter(
                        inner,
                        sp.GetRequiredService<IWorkflowInstanceStore>(),
                        sp.GetRequiredService<IWorkflowInstanceManager>(),
                        sp.GetService<IDistributedLockProvider>(),
                        sp.GetService<BrainCellInstanceLocks>(),
                        lockTimeout,
                        sp.GetService<ILogger<BrainCellWorkflowRestarter>>());
                },
                restarterDescriptor.Lifetime));
        }

        return services;
    }
}
