using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Mappers;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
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
/// <para>For BrainCell runs (root or child), stamps <see cref="InitialStartSnapshotPropertyKey"/>
/// on the cloned transient <c>Pending</c> snapshot ONLY (never mutating <c>context.Properties</c>),
/// and does not persist undeclared inputs. As soon as any real commit occurs, that marker vanishes
/// automatically; combined with zero execution progress, it proves a <c>Pending</c> row is the
/// untouched initial snapshot written before any activity ran.</para>
///
/// <para>For non-BrainCell child workflows (for example <c>DispatchWorkflow</c> children whose
/// start is never repeated by an external client), copies ONLY inputs whose names appear in the
/// explicit non-secret allowlist <see cref="DefaultAllowedChildRecoveryInputs"/> onto the transient
/// <c>Pending</c> snapshot. Arbitrary or undeclared inputs (including any secrets/tokens) are never
/// written to <c>WorkflowState.Input</c>, WAL, or backups. On any normal commit, Elsa overwrites
/// <c>WorkflowState.Input</c> with its standard persistable subset.</para>
/// </summary>
public sealed class TammaWorkflowStartPersistence : IWorkflowStartPersistence
{
    /// <summary>
    /// Marker stamped ONLY onto the initial <c>Pending</c> snapshot of a BrainCell run (never on
    /// <see cref="WorkflowExecutionContext.Properties"/>), proving no activity commit has occurred yet.
    /// </summary>
    public const string InitialStartSnapshotPropertyKey = "Tamma:BrainCell:InitialStartSnapshot";

    /// <summary>
    /// Fixed allowlist of non-secret input names that non-BrainCell child workflows (e.g.
    /// <c>DispatchWorkflow</c> children) need on recovery if killed before their first commit.
    /// Undeclared keys and secrets/tokens/credentials are never copied.
    /// </summary>
    public static readonly IReadOnlySet<string> DefaultAllowedChildRecoveryInputs = new HashSet<string>(StringComparer.Ordinal)
    {
        // Elsa parent linkage
        "ParentInstanceId",
        // Scoping & routing identifiers (non-secret)
        "tenantId", "repository", "Repository", "repositoryUrl", "RepositoryUrl",
        "issueId", "issueNumber", "issueTitle", "storyId", "StoryId",
        "sessionId", "SessionId", "correlationId", "incidentId", "juniorId", "JuniorId",
        "branchName", "BranchName", "Branch", "baseBranch", "BaseBranch",
        "prNumber", "prUrl", "mergeSha", "expectedHeadSha", "reviewedSha", "regressionCommitSha",
        "releaseTag", "lastTag", "environment",
        "documentType", "documentTypeKey", "documentRepository",
        "parentDocumentId", "findingsDocumentId", "tasksDocumentId",
        "priorDiagnosisDocumentId", "supersedesDocumentId", "deliveryWorkflowDefinitionId",
        // Typed non-secret controls, roles, labels, and flags
        "role", "agentRole", "reviewerRole", "producerRole",
        "action", "producerAction", "mode", "debugContextMode",
        "conflictStrategy", "workItemType", "skillLevel", "SkillLevel", "Purpose",
        "avoidProvider", "authorModel", "feedbackVariableName", "audience",
        "ruleBump", "topic", "version",
        "maxRetries", "MaxContextSize", "round", "revisionNumber",
        "taskIndex", "questionCount", "decisionExpiryMinutes", "ambiguityScore",
        "enableTools", "producerEnableTools", "draft",
        "closeIssue", "closeAssociatedIssue", "callerRetestsSync",
        "skipContextGathering", "skipRelease", "canRevise", "reTest", "requestAnswers",
        "requireDevApproval", "requireStagingApproval", "requireProdApproval",
        "addLabels", "removeLabels", "labels", "message",
    };

    private readonly IWorkflowInstanceStore _instanceStore;
    private readonly IWorkflowStateExtractor _stateExtractor;
    private readonly WorkflowStateMapper _stateMapper;
    private readonly IReadOnlySet<string> _allowedChildRecoveryInputs;

    [ActivatorUtilitiesConstructor]
    public TammaWorkflowStartPersistence(
        IWorkflowInstanceStore instanceStore,
        IWorkflowStateExtractor stateExtractor,
        WorkflowStateMapper stateMapper)
        : this(instanceStore, stateExtractor, stateMapper, DefaultAllowedChildRecoveryInputs)
    {
    }

    internal TammaWorkflowStartPersistence(
        IWorkflowInstanceStore instanceStore,
        IWorkflowStateExtractor stateExtractor,
        WorkflowStateMapper stateMapper,
        IReadOnlySet<string> allowedChildRecoveryInputs)
    {
        _instanceStore = instanceStore;
        _stateExtractor = stateExtractor;
        _stateMapper = stateMapper;
        _allowedChildRecoveryInputs = allowedChildRecoveryInputs;
    }

    public async Task CreateAsync(WorkflowExecutionContext context, CancellationToken cancellationToken)
    {
        var initialState = _stateExtractor.Extract(context);
        initialState.IsExecuting = true;

        if (ElsaBrainCellBridgeService.IsBrainRunProperties(context.Properties))
        {
            // Clone Properties so context.Properties is untouched and the marker disappears on first commit.
            initialState.Properties = new Dictionary<string, object>(initialState.Properties)
            {
                [InitialStartSnapshotPropertyKey] = "true",
            };
        }
        else if (!string.IsNullOrEmpty(context.ParentWorkflowInstanceId) && context.Input.Count > 0)
        {
            var input = new Dictionary<string, object>(initialState.Input);
            foreach (var (key, value) in context.Input)
            {
                if (_allowedChildRecoveryInputs.Contains(key))
                    input.TryAdd(key, value);
            }
            initialState.Input = input;
        }

        var instance = _stateMapper.Map(initialState)!;
        await _instanceStore.AddAsync(instance, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowRestarter"/> so <c>RestartInterruptedWorkflowsTask</c>
/// and <c>InterruptedRecoveryScanner</c> never restart an unstarted BrainCell initial snapshot
/// with <c>Input = null</c>, while passing all genuinely interrupted runs (including
/// <see cref="WorkflowSubStatus.Interrupted"/> with <c>IsExecuting == false</c> from an orderly
/// shutdown drain deadline breach) straight through to the inner restarter.
/// </summary>
public sealed class BrainCellWorkflowRestarter(
    IWorkflowRestarter inner,
    IWorkflowInstanceStore instances,
    IWorkflowInstanceManager instanceManager,
    IBookmarkStore bookmarks,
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

                // Already deleted or finished while waiting for the lock.
                if (instance is null || instance.Status != WorkflowStatus.Running)
                    return true;

                // Cleanly suspended while waiting on the lock (neither Interrupted nor Executing):
                // do not forward, because dispatching without a bookmark would re-schedule from start.
                if (instance.SubStatus == WorkflowSubStatus.Suspended && !instance.IsExecuting)
                    return true;

                // Handle BrainCell Pending instances exclusively: delete ONLY when demonstrably the
                // untouched initial snapshot before any work and with zero stored bookmarks; in doubt,
                // keep the row untouched and log an error rather than deleting or restarting with null input.
                if (instance.SubStatus == WorkflowSubStatus.Pending
                    && ElsaBrainCellBridgeService.IsBrainRunProperties(instance.WorkflowState?.Properties))
                {
                    if (ElsaBrainCellBridgeService.IsProvenUnstartedFirstSnapshot(instance))
                    {
                        var storedBookmarks = await bookmarks.FindManyAsync(
                            new BookmarkFilter { WorkflowInstanceId = workflowInstanceId },
                            cancellationToken).ConfigureAwait(false);
                        if (!storedBookmarks.Any())
                        {
                            logger?.LogInformation(
                                "Removing abandoned unstarted brain run {WorkflowInstanceId} (Pending initial snapshot before any work) instead of restarting without input.",
                                workflowInstanceId);
                            await instanceManager.BulkDeleteAsync(
                                new WorkflowInstanceFilter { Id = workflowInstanceId },
                                cancellationToken).ConfigureAwait(false);
                            return true;
                        }
                    }

                    logger?.LogError(
                        "Keeping ambiguous Pending brain run {WorkflowInstanceId} (IsExecuting={IsExecuting}, LogSeq={LogSeq}, Contexts={Contexts}): cannot prove no work ran; refusing to delete or restart without input.",
                        workflowInstanceId,
                        instance.IsExecuting,
                        instance.WorkflowState?.ExecutionLogSequence ?? -1,
                        instance.WorkflowState?.ActivityExecutionContexts.Count ?? -1);
                    return true;
                }

                // Every other Running instance — including SubStatus == Interrupted (IsExecuting == false)
                // from an orderly drain deadline breach, Executing crashes, and non-BrainCell Pending child
                // runs — is passed on to the inner restarter after releasing this lock.
                return false;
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
                        sp.GetRequiredService<IBookmarkStore>(),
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
