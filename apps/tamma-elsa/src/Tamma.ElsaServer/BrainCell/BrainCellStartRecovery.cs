using System.Collections.Concurrent;
using Elsa.Agents.Persistence.EFCore;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Mappers;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.Runtime.Bookmarks;
using Elsa.Workflows.Runtime.Filters;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Tracks workflow instance IDs kept untouched because recovery could not prove they were
/// unstarted initial snapshots. Exposes only a count (never IDs or payloads) to
/// <c>/internal/brain/v1/health</c> so operators and deploys see kept ambiguous runs immediately.
/// </summary>
public sealed class BrainCellAmbiguousRunTracker
{
    private readonly ConcurrentDictionary<string, byte> _ids = new(StringComparer.Ordinal);

    public int Count => _ids.Count;

    public void Record(string workflowInstanceId)
    {
        if (!string.IsNullOrEmpty(workflowInstanceId))
            _ids[workflowInstanceId] = 0;
    }

    public void Clear(string workflowInstanceId)
    {
        if (!string.IsNullOrEmpty(workflowInstanceId))
            _ids.TryRemove(workflowInstanceId, out _);
    }
}

/// <summary>
/// Persists the initial <see cref="WorkflowSubStatus.Pending"/> row before the first activity runs
/// (Elsa 3.11+ <see cref="IWorkflowStartPersistence"/>).
///
/// <para>For BrainCell runs (root or child), stamps <see cref="InitialStartSnapshotPropertyKey"/>
/// on the cloned transient <c>Pending</c> snapshot ONLY (never mutating <c>context.Properties</c>),
/// and does not persist undeclared inputs. As soon as any real commit occurs, that marker vanishes
/// automatically. Note honestly: the marker proves only what was last saved to the database (the
/// pre-activity initial snapshot), not that zero external side effects occurred if the process died
/// mid-first-activity before committing.</para>
///
/// <para>For non-BrainCell child workflows (for example <c>DispatchWorkflow</c> children whose
/// start is never repeated by an external client), copies ONLY IDs and typed control values whose
/// names appear in <see cref="DefaultAllowedChildRecoveryInputs"/> onto the transient <c>Pending</c>
/// snapshot. Free-form text, titles, URLs, prompts, requirements, contexts, JSON blobs, and any
/// undeclared inputs are never copied. When any start input was omitted, ONLY the sorted names of
/// the omitted inputs (never their values) are recorded under
/// <see cref="OmittedStartInputsPropertyKey"/> on the cloned transient snapshot so recovery refuses
/// to restart the child with empty values and instead fails it visibly for its parent.</para>
/// </summary>
public sealed class TammaWorkflowStartPersistence : IWorkflowStartPersistence
{
    /// <summary>
    /// Marker stamped ONLY onto the initial <c>Pending</c> snapshot of a BrainCell run (never on
    /// <see cref="WorkflowExecutionContext.Properties"/>). Proves only that the last saved snapshot
    /// is the pre-activity initial row, not that zero side effects occurred before a crash.
    /// </summary>
    public const string InitialStartSnapshotPropertyKey = "Tamma:BrainCell:InitialStartSnapshot";

    /// <summary>
    /// Comma-separated sorted list of non-BrainCell child input NAMES (never values) that were NOT
    /// persisted on the initial <c>Pending</c> snapshot. Disappears automatically on first commit.
    /// </summary>
    public const string OmittedStartInputsPropertyKey = "Tamma:StartRecovery:OmittedInputs";

    /// <summary>
    /// Fixed allowlist of IDs and typed control values for non-BrainCell child recovery.
    /// Free-form text, titles, URLs, prompts, requirements, contexts, JSON payloads, and undeclared
    /// keys are intentionally excluded; if a child receives any excluded key and dies before its
    /// first commit, recovery faults it visibly (naming only the missing keys) instead of running
    /// it with empty inputs.
    /// </summary>
    public static readonly IReadOnlySet<string> DefaultAllowedChildRecoveryInputs = new HashSet<string>(StringComparer.Ordinal)
    {
        // Elsa parent linkage
        "ParentInstanceId",
        // Identifiers & refs (no free-form text, titles, or URLs)
        "tenantId", "repository", "Repository",
        "issueId", "issueNumber", "storyId", "StoryId",
        "sessionId", "SessionId", "correlationId", "incidentId", "juniorId", "JuniorId",
        "branchName", "BranchName", "Branch", "baseBranch", "BaseBranch",
        "prNumber", "mergeSha", "expectedHeadSha", "reviewedSha", "regressionCommitSha",
        "releaseTag", "lastTag", "environment",
        "documentType", "documentTypeKey", "documentRepository",
        "parentDocumentId", "findingsDocumentId", "tasksDocumentId",
        "priorDiagnosisDocumentId", "supersedesDocumentId", "deliveryWorkflowDefinitionId",
        // Typed control values: enums, roles, flags, numeric bounds, label tags
        "role", "agentRole", "reviewerRole", "producerRole",
        "action", "producerAction", "mode", "debugContextMode",
        "conflictStrategy", "workItemType", "skillLevel", "SkillLevel", "Purpose",
        "avoidProvider", "authorModel", "feedbackVariableName", "audience",
        "ruleBump", "version",
        "maxRetries", "MaxContextSize", "round", "revisionNumber",
        "taskIndex", "questionCount", "decisionExpiryMinutes", "ambiguityScore",
        "enableTools", "producerEnableTools", "draft",
        "closeIssue", "closeAssociatedIssue", "callerRetestsSync",
        "skipContextGathering", "skipRelease", "canRevise", "reTest", "requestAnswers",
        "requireDevApproval", "requireStagingApproval", "requireProdApproval",
        "addLabels", "removeLabels", "labels",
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
            var omitted = new List<string>();
            foreach (var (key, value) in context.Input)
            {
                if (_allowedChildRecoveryInputs.Contains(key))
                    input.TryAdd(key, value);
                else if (!input.ContainsKey(key))
                    omitted.Add(key);
            }
            initialState.Input = input;

            if (omitted.Count > 0)
            {
                omitted.Sort(StringComparer.Ordinal);
                initialState.Properties = new Dictionary<string, object>(initialState.Properties)
                {
                    [OmittedStartInputsPropertyKey] = string.Join(",", omitted),
                };
            }
        }

        var instance = _stateMapper.Map(initialState)!;
        await _instanceStore.AddAsync(instance, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowRestarter"/> so:
/// <list type="bullet">
///   <item>Marked initial-snapshot BrainCell runs — whether <see cref="WorkflowSubStatus.Pending"/>
///   (hard kill) or <see cref="WorkflowSubStatus.Interrupted"/> (orderly shutdown drain deadline
///   calling <c>TryMarkInterruptedAsync</c>) — are deleted when proven unstarted with zero stored
///   bookmarks instead of restarted with <c>Input = null</c>. Ambiguous ones are kept untouched,
///   counted in <see cref="BrainCellAmbiguousRunTracker"/>, and logged as errors.</item>
///   <item>Non-BrainCell child runs killed before their first commit with omitted start inputs
///   (<see cref="TammaWorkflowStartPersistence.OmittedStartInputsPropertyKey"/>) are NOT restarted
///   with empty values: they are marked <see cref="WorkflowSubStatus.Faulted"/> with an incident
///   listing only the missing input names, and their waiting <see cref="DispatchWorkflow"/> parent
///   is resumed with that failure output.</item>
///   <item>Every other genuinely interrupted <see cref="WorkflowStatus.Running"/> instance —
///   including post-first-commit <see cref="WorkflowSubStatus.Interrupted"/> (<c>IsExecuting=false</c>)
///   and <see cref="WorkflowSubStatus.Executing"/> runs — is passed straight through to the inner
///   restarter after releasing the instance lock.</item>
/// </list>
/// </summary>
public sealed class BrainCellWorkflowRestarter(
    IWorkflowRestarter inner,
    IWorkflowInstanceStore instances,
    IWorkflowInstanceManager instanceManager,
    IBookmarkStore bookmarks,
    IDistributedLockProvider? distributedLocks,
    BrainCellInstanceLocks? localLocks,
    TimeSpan lockTimeout,
    ILogger<BrainCellWorkflowRestarter>? logger = null,
    BrainCellAmbiguousRunTracker? ambiguousRuns = null,
    IStimulusSender? stimulusSender = null,
    TimeProvider? time = null) : IWorkflowRestarter
{
    public const string OmittedStartInputsErrorCode = "interrupted_before_start_omitted_inputs";

    public async Task RestartWorkflowAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
    {
        (string ParentId, IDictionary<string, object> Output)? notifyParent = null;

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

                var state = instance.WorkflowState;
                var isBrainRun = ElsaBrainCellBridgeService.IsBrainRunProperties(state?.Properties);
                var isMarkedInitialBrainSnapshot =
                    isBrainRun
                    && (instance.SubStatus == WorkflowSubStatus.Pending
                        || (instance.SubStatus == WorkflowSubStatus.Interrupted
                            && ElsaBrainCellBridgeService.HasInitialStartSnapshotMarker(instance)));

                // Handle BrainCell initial-snapshot rows (both Pending from hard kill and
                // Interrupted from orderly shutdown drain deadline): delete ONLY when the last
                // saved snapshot is proven to be the untouched initial row with zero stored
                // bookmarks; in doubt, keep untouched, track in health, and log an error.
                if (isMarkedInitialBrainSnapshot)
                {
                    if (ElsaBrainCellBridgeService.IsProvenUnstartedFirstSnapshot(instance))
                    {
                        var storedBookmarks = await bookmarks.FindManyAsync(
                            new BookmarkFilter { WorkflowInstanceId = workflowInstanceId },
                            cancellationToken).ConfigureAwait(false);
                        if (!storedBookmarks.Any())
                        {
                            logger?.LogInformation(
                                "Removing abandoned unstarted brain run {WorkflowInstanceId} (SubStatus={SubStatus}, initial snapshot before first commit) instead of restarting without input.",
                                workflowInstanceId,
                                instance.SubStatus);
                            await instanceManager.BulkDeleteAsync(
                                new WorkflowInstanceFilter { Id = workflowInstanceId },
                                cancellationToken).ConfigureAwait(false);
                            ambiguousRuns?.Clear(workflowInstanceId);
                            return true;
                        }
                    }

                    ambiguousRuns?.Record(workflowInstanceId);
                    logger?.LogError(
                        "Brain cell cannot start ambiguous instance {WorkflowInstanceId} (SubStatus={SubStatus}, IsExecuting={IsExecuting}, LogSeq={LogSeq}, Contexts={Contexts}): last saved state is unclear; keeping row untouched instead of deleting or restarting without input.",
                        workflowInstanceId,
                        instance.SubStatus,
                        instance.IsExecuting,
                        state?.ExecutionLogSequence ?? -1,
                        state?.ActivityExecutionContexts.Count ?? -1);
                    return true;
                }

                // Non-BrainCell child killed before first commit with omitted start inputs:
                // refuse to restart with empty values; fault it visibly (naming ONLY the omitted
                // input keys) and notify any waiting DispatchWorkflow parent after releasing the lock.
                if (!isBrainRun
                    && (instance.SubStatus == WorkflowSubStatus.Pending || instance.SubStatus == WorkflowSubStatus.Interrupted)
                    && state is not null
                    && state.ActivityExecutionContexts.Count == 0
                    && state.ExecutionLogSequence == 0
                    && state.Properties.TryGetValue(TammaWorkflowStartPersistence.OmittedStartInputsPropertyKey, out var rawOmitted)
                    && Tamma.Activities.BrainCell.DesktopStepMailbox.ExtractString(rawOmitted) is { Length: > 0 } omittedNames)
                {
                    var now = (time ?? TimeProvider.System).GetUtcNow();
                    var reason = $"Interrupted before first commit; cannot restart because unpersisted start inputs were omitted: {omittedNames}";
                    var incident = new ActivityIncident
                    {
                        ActivityId = instance.DefinitionId,
                        ActivityNodeId = instance.DefinitionId,
                        ActivityInstanceId = workflowInstanceId,
                        ActivityType = "Tamma.StartRecovery",
                        Message = reason,
                        Timestamp = now,
                    };

                    state.Status = WorkflowStatus.Finished;
                    state.SubStatus = WorkflowSubStatus.Faulted;
                    state.IsExecuting = false;
                    state.UpdatedAt = now;
                    state.FinishedAt = now;
                    state.Incidents.Add(incident);
                    state.Output["status"] = "failed";
                    state.Output["error"] = OmittedStartInputsErrorCode;
                    state.Output["reason"] = reason;
                    state.Output["omittedStartInputs"] = omittedNames;

                    instance.Status = WorkflowStatus.Finished;
                    instance.SubStatus = WorkflowSubStatus.Faulted;
                    instance.IsExecuting = false;
                    instance.UpdatedAt = now;
                    instance.FinishedAt = now;
                    instance.IncidentCount = state.Incidents.Count;

                    await instances.SaveAsync(instance, cancellationToken).ConfigureAwait(false);
                    logger?.LogError(
                        "Faulting interrupted non-brain child {WorkflowInstanceId} ({DefinitionId}) instead of restarting with missing start inputs [{OmittedInputs}].",
                        workflowInstanceId,
                        instance.DefinitionId,
                        omittedNames);

                    if (!string.IsNullOrEmpty(instance.ParentWorkflowInstanceId))
                        notifyParent = (instance.ParentWorkflowInstanceId, new Dictionary<string, object>(state.Output));

                    return true;
                }

                // Every other Running instance — including post-commit SubStatus == Interrupted
                // (IsExecuting == false) from an orderly drain deadline breach, Executing crashes,
                // and non-BrainCell child runs whose full start inputs were persisted — is passed
                // on to the inner restarter after releasing this lock.
                return false;
            }).ConfigureAwait(false);

        if (notifyParent is { } parent && stimulusSender is not null)
        {
            // Matches Elsa 3.11.3's internal DispatchWorkflow.ChildWorkflowSubStatusInputKey so
            // DispatchWorkflow strips it before exposing parent.Output as Result and sees Faulted.
            const string childSubStatusKey = "Elsa:DispatchWorkflow:ChildWorkflowSubStatus";
            var resumeInput = new Dictionary<string, object>(parent.Output)
            {
                [childSubStatusKey] = WorkflowSubStatus.Faulted,
            };
            await stimulusSender.SendAsync<DispatchWorkflow>(
                new DispatchWorkflowBookmark(workflowInstanceId),
                new StimulusMetadata
                {
                    WorkflowInstanceId = parent.ParentId,
                    Input = resumeInput,
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!handled)
            await inner.RestartWorkflowAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Summary returned by <see cref="TammaMigrateOnlyRunner.RunAsync"/>.</summary>
public sealed record MigrateOnlyReport(
    int DefinitionsCount,
    long? FlowsSeq,
    int RunningInstancesCount,
    int AmbiguousRunsCount,
    IReadOnlyDictionary<string, IReadOnlyList<string>> AppliedMigrationsByContext);

/// <summary>
/// Internal seam for executing/verifying EF Core migrations per context in <see cref="TammaMigrateOnlyRunner"/>.
/// Production uses <see cref="EfCoreMigrateOnlyDatabaseMigrator"/> directly against the three required
/// <see cref="IDbContextFactory{TContext}"/> registrations.
/// </summary>
internal interface IMigrateOnlyDatabaseMigrator
{
    Task<IReadOnlyList<string>> MigrateAndVerifyAsync<TContext>(
        IDbContextFactory<TContext> factory,
        IReadOnlyCollection<string> expectedMigrationIds,
        ILogger? logger,
        CancellationToken ct) where TContext : DbContext;
}

internal sealed class EfCoreMigrateOnlyDatabaseMigrator : IMigrateOnlyDatabaseMigrator
{
    public static readonly EfCoreMigrateOnlyDatabaseMigrator Instance = new();

    public async Task<IReadOnlyList<string>> MigrateAndVerifyAsync<TContext>(
        IDbContextFactory<TContext> factory,
        IReadOnlyCollection<string> expectedMigrationIds,
        ILogger? logger,
        CancellationToken ct) where TContext : DbContext
    {
        var name = typeof(TContext).Name;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);

        var pending = (await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        if (pending.Count > 0)
            throw new InvalidOperationException(
                $"TAMMA_MIGRATE_ONLY: {name} still has {pending.Count} pending migration(s): {string.Join(", ", pending)}");

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        var appliedSet = new HashSet<string>(applied, StringComparer.Ordinal);
        var missing = expectedMigrationIds.Where(id => !appliedSet.Contains(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"TAMMA_MIGRATE_ONLY: {name} is missing expected applied migration(s): {string.Join(", ", missing)}");

        logger?.LogInformation("TAMMA_MIGRATE_ONLY: {DbContext} migrated ({Count} applied, 0 pending).", name, applied.Count);
        return applied;
    }
}

/// <summary>
/// Implements <c>TAMMA_MIGRATE_ONLY=true</c>: applies and verifies Elsa's EF Core migrations across
/// all three required contexts (<see cref="ManagementElsaDbContext"/>, <see cref="RuntimeElsaDbContext"/>,
/// <see cref="AgentsDbContext"/>), asserts zero pending migrations and all expected 3.11.3 migration IDs,
/// populates the in-memory activity registry, runs one synchronous offline <see cref="WorkflowSeeder"/> pass
/// (no remote flow fetch; usable flows must already be kept in the DB), and prints read-only sanity counts —
/// WITHOUT calling <c>app.Run()</c> or starting Kestrel, OpenSearch, <c>SingleFireScheduler</c>,
/// interrupted-run recovery, retention/parked-run sweeps, watchdogs, or any outbound sender.
/// </summary>
public static class TammaMigrateOnlyRunner
{
    public const string EnvVarName = "TAMMA_MIGRATE_ONLY";

    /// <summary>Expected Elsa 3.11.3 migrations on <see cref="ManagementElsaDbContext"/>.</summary>
    public static readonly IReadOnlyList<string> ExpectedManagementMigrations =
    [
        "20251116182753_V3_6",
        "20260924222104_WorkflowDefinitionRegistryGeneration",
        "20261101100004_TenantScopedDefinitionIds",
    ];

    /// <summary>Expected Elsa 3.11.3 migrations on <see cref="RuntimeElsaDbContext"/>.</summary>
    public static readonly IReadOnlyList<string> ExpectedRuntimeMigrations =
    [
        "20251204150341_V3_6",
        "20260122123049_V3_7",
        "20260520121653_V3_8",
    ];

    /// <summary>Expected Elsa 3.11.3 migrations on <see cref="AgentsDbContext"/>.</summary>
    public static readonly IReadOnlyList<string> ExpectedAgentsMigrations =
    [
        "20251213195607_V3_6",
    ];

    public static bool IsEnabled(IConfiguration configuration)
        => configuration.GetValue<bool>(EnvVarName, false);

    public static Task<MigrateOnlyReport> RunAsync(IServiceProvider services, CancellationToken ct = default)
        => RunAsync(services, EfCoreMigrateOnlyDatabaseMigrator.Instance, ct);

    internal static async Task<MigrateOnlyReport> RunAsync(
        IServiceProvider services,
        IMigrateOnlyDatabaseMigrator migrator,
        CancellationToken ct = default)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Tamma.MigrateOnly");
        logger?.LogInformation("TAMMA_MIGRATE_ONLY=true: running EF migrations and offline flow-seed check without OpenSearch, remote relay fetch, timers, recovery, sweeps, or HTTP.");

        // 1. Require ALL three production EF Core factories; a missing factory is a hard error.
        var appliedByContext = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        appliedByContext[nameof(ManagementElsaDbContext)] = await MigrateRequiredAsync<ManagementElsaDbContext>(
            services, migrator, ExpectedManagementMigrations, logger, ct).ConfigureAwait(false);
        appliedByContext[nameof(RuntimeElsaDbContext)] = await MigrateRequiredAsync<RuntimeElsaDbContext>(
            services, migrator, ExpectedRuntimeMigrations, logger, ct).ConfigureAwait(false);
        appliedByContext[nameof(AgentsDbContext)] = await MigrateRequiredAsync<AgentsDbContext>(
            services, migrator, ExpectedAgentsMigrations, logger, ct).ConfigureAwait(false);

        // 2. Populate in-memory activity descriptors only (no triggers, no scheduling, no recovery).
        using (var scope = services.CreateScope())
        {
            var activityPopulator = scope.ServiceProvider.GetService<IActivityRegistryPopulator>();
            if (activityPopulator is not null)
                await activityPopulator.PopulateRegistryAsync(ct).ConfigureAwait(false);
        }

        // 3. Run one synchronous offline WorkflowSeeder pass (remote flow fetching disabled) and verify readiness.
        var seeder = services.GetRequiredService<WorkflowSeeder>();
        await seeder.RunMigrateOnlySeedAsync(ct).ConfigureAwait(false);

        var readiness = services.GetRequiredService<WorkflowSeedReadiness>();
        if (!readiness.IsReady)
            throw new InvalidOperationException("TAMMA_MIGRATE_ONLY: workflow seeding did not reach ready state.");

        var brainCell = services.GetService<BrainCellOptions>();
        var flowState = services.GetService<BrainFlowStoreState>();
        if (brainCell is { Enabled: true } && (flowState?.Active is null || flowState.Unavailable is not null))
            throw new InvalidOperationException(
                $"TAMMA_MIGRATE_ONLY: usable flows must already be in the database (unavailable={flowState?.Unavailable ?? "no_active_set"}).");

        // 4. Read-only sanity counts (zero mutations to instances or bookmarks).
        using var checkScope = services.CreateScope();
        var defStore = checkScope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        var instStore = checkScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var defsCount = (await defStore.FindManyAsync(new WorkflowDefinitionFilter(), ct).ConfigureAwait(false)).Count();
        var running = (await instStore.FindManyAsync(new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Running }, ct).ConfigureAwait(false)).ToList();
        var ambiguousCount = running.Count(ElsaBrainCellBridgeService.IsAmbiguousPendingOrInterruptedBrainRun);
        var flowsSeq = flowState?.Active?.Index.Seq;

        logger?.LogInformation(
            "TAMMA_MIGRATE_ONLY complete: migrations=ok, seeding=ok, definitions={Definitions}, flows_seq={FlowsSeq}, running_instances={Running}, ambiguous_runs={Ambiguous}. Exiting 0 without starting timers, recovery, sweeps, or HTTP.",
            defsCount, flowsSeq, running.Count, ambiguousCount);

        return new MigrateOnlyReport(defsCount, flowsSeq, running.Count, ambiguousCount, appliedByContext);
    }

    private static Task<IReadOnlyList<string>> MigrateRequiredAsync<TContext>(
        IServiceProvider services,
        IMigrateOnlyDatabaseMigrator migrator,
        IReadOnlyCollection<string> expectedMigrationIds,
        ILogger? logger,
        CancellationToken ct) where TContext : DbContext
    {
        var factory = services.GetService<IDbContextFactory<TContext>>()
            ?? throw new InvalidOperationException(
                $"TAMMA_MIGRATE_ONLY: required EF Core factory IDbContextFactory<{typeof(TContext).Name}> is not registered.");
        return migrator.MigrateAndVerifyAsync(factory, expectedMigrationIds, logger, ct);
    }
}

public static class BrainCellStartRecoveryExtensions
{
    /// <summary>
    /// Wires <see cref="BrainCellAmbiguousRunTracker"/>, <see cref="TammaWorkflowStartPersistence"/>,
    /// and decorates <see cref="IWorkflowRestarter"/> with <see cref="BrainCellWorkflowRestarter"/>.
    /// Call after <c>AddElsa(...)</c>.
    /// </summary>
    public static IServiceCollection AddBrainCellStartRecovery(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        if (!services.Any(d => d.ServiceType == typeof(BrainCellAmbiguousRunTracker)))
            services.AddSingleton<BrainCellAmbiguousRunTracker>();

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
                        sp.GetService<ILogger<BrainCellWorkflowRestarter>>(),
                        sp.GetService<BrainCellAmbiguousRunTracker>(),
                        sp.GetService<IStimulusSender>(),
                        sp.GetService<TimeProvider>());
                },
                restarterDescriptor.Lifetime));
        }

        return services;
    }
}
