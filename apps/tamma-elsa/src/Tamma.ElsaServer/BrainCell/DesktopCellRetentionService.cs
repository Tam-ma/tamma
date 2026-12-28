using System.Diagnostics.Metrics;
using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Enums;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Runtime;
using Medallion.Threading;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>One Desktop workflow instance as the retention rules see it.</summary>
/// <param name="RootId">The run's root instance: itself, or the one at the top of its parents.</param>
/// <param name="OpenEndedWait">Waits for as long as it takes: for a person or for a pull request's checks, without a deadline.</param>
/// <param name="AnsweredAt">When such a wait last ended, or when the deadline of the wait for checks it is at is or was over; the later of the two.</param>
public sealed record RetentionInstance(
    string Id, string RootId, DateTimeOffset CreatedAt, DateTimeOffset LastUpdated, int RequiresEngine = 1,
    bool OpenEndedWait = false, DateTimeOffset? AnsweredAt = null, bool IsFinished = true,
    bool UnfinishedCancel = false, string? ParentId = null)
{
    public static RetentionInstance From(WorkflowInstance i, string rootId)
    {
        var waitEnds = ElsaBrainCellBridgeService.OpenWaitEndsAt(i.WorkflowState);
        var forever = waitEnds == DateTimeOffset.MaxValue;
        return new(
            i.Id,
            rootId,
            i.CreatedAt,
            i.UpdatedAt,
            ElsaBrainCellBridgeService.RequiresEngineOf(i.WorkflowState),
            forever,
            // A run at a wait with a deadline is no older than that deadline, or than the end of a person's card at that step.
            forever ? null : new[] { waitEnds, ElsaBrainCellBridgeService.AnsweredAtOf(i.WorkflowState) }.Max(),
            IsFinished: i.Status == WorkflowStatus.Finished && !ElsaBrainCellBridgeService.IsHalfCancelled(i.WorkflowState),
            UnfinishedCancel: ElsaBrainCellBridgeService.IsCancelRequested(i.WorkflowState),
            ParentId: i.ParentWorkflowInstanceId);
    }
}

/// <summary>The two instants a sweep compares against.</summary>
/// <param name="Idle">A run whose instances were all last updated strictly before this is idle.</param>
/// <param name="MaxAge">A run created strictly before this is past the hard cap, however fresh.</param>
public sealed record RetentionCutoffs(DateTimeOffset Idle, DateTimeOffset MaxAge);

/// <summary>A run to delete: its root id and every instance id in it.</summary>
public sealed record ExpiredRun(string RootId, IReadOnlyList<string> InstanceIds);

/// <summary>
/// The pure rules of Desktop-cell run retention. A <b>run</b> is a root
/// instance of any flow plus every child below it. Runs are keyed by the root's instance id, never by correlation id: the bridge
/// scopes a run id per tenant, so two tenants may share one.
///
/// <para>A run expires when either holds:</para>
/// <list type="bullet">
///   <item><b>Idle</b>: every instance in it was last updated before <see cref="RetentionCutoffs.Idle"/>.
///   A parent parked at fan-in is kept while a child is still progressing.</item>
///   <item><b>Hard cap</b>: the run was created before <see cref="RetentionCutoffs.MaxAge"/>. Elsa's
///   interrupted-workflow restarts and heartbeats can keep a stuck instance looking fresh forever,
///   so freshness alone is not enough.</item>
/// </list>
/// <para>Only finished runs are deleted; running and suspended runs are never deleted by
/// retention, regardless of age or inactivity.</para>
/// </summary>
public static class DesktopRunRetention
{
    /// <summary>Both cutoffs for a sweep at <paramref name="now"/>.</summary>
    public static RetentionCutoffs Cutoffs(DateTimeOffset now, int retentionHours, int maxAgeHours)
    {
        if (retentionHours < 1)
            throw new ArgumentOutOfRangeException(nameof(retentionHours), "Retention must be at least 1 hour.");
        if (maxAgeHours < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAgeHours), "Maximum run age must be at least 1 hour.");
        return new RetentionCutoffs(now - TimeSpan.FromHours(retentionHours), now - TimeSpan.FromHours(maxAgeHours));
    }

    /// <summary>Whether one cleanly finished run (all its instances finished, no unfinished cancel) is past retention.</summary>
    public static bool IsExpired(IReadOnlyCollection<RetentionInstance> run, RetentionCutoffs cutoffs)
    {
        if (run.Count == 0 || run.Any(i => !i.IsFinished || i.OpenEndedWait || i.UnfinishedCancel)) return false;
        var answered = run.Max(i => i.AnsweredAt) ?? DateTimeOffset.MinValue;
        return (run.All(i => i.LastUpdated < cutoffs.Idle) && answered < cutoffs.Idle)
               || (run.Min(i => i.CreatedAt) < cutoffs.MaxAge && answered < cutoffs.MaxAge);
    }

    /// <summary>
    /// Groups <paramref name="members"/> (every instance of the runs being judged) by root and
    /// returns the expired runs, ordered by root id.
    /// </summary>
    public static IReadOnlyList<ExpiredRun> SelectExpired(IEnumerable<RetentionInstance> members, RetentionCutoffs cutoffs)
        => members
            .DistinctBy(i => i.Id, StringComparer.Ordinal)
            .GroupBy(i => i.RootId, StringComparer.Ordinal)
            .Select(run => run.ToList())
            .Where(run => IsExpired(run, cutoffs))
            .Select(run => new ExpiredRun(run[0].RootId, run.Select(i => i.Id).Order(StringComparer.Ordinal).ToList()))
            .OrderBy(r => r.RootId, StringComparer.Ordinal)
            .ToList();
}

/// <summary>
/// Counters for Desktop-cell retention. Self-registering meter (the
/// <c>DimensionalProjectionMetrics</c> pattern): registering the singleton makes it discoverable.
/// </summary>
public sealed class DesktopCellRetentionMetrics : IDisposable
{
    public const string MeterName = "Tamma.BrainCell.Retention";

    private readonly Meter _meter;
    private readonly Counter<long> _deleted;
    private readonly Counter<long> _sweeps;
    private readonly Counter<long> _failures;
    private readonly Counter<long> _busy;

    public DesktopCellRetentionMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _deleted = _meter.CreateCounter<long>("tamma.brain_cell.retention.instances_deleted",
            description: "Desktop workflow instances deleted because their run passed the retention window.");
        _sweeps = _meter.CreateCounter<long>("tamma.brain_cell.retention.sweeps",
            description: "Completed Desktop retention sweeps.");
        _failures = _meter.CreateCounter<long>("tamma.brain_cell.retention.failures",
            description: "Desktop retention failures: a sweep that failed or was stopped, or a run that could not be read or deleted. "
                + "Non-zero means some run data may be kept past the retention promise; alert on it.");
        _busy = _meter.CreateCounter<long>("tamma.brain_cell.retention.runs_busy",
            description: "Expired Desktop runs left for the next sweep because a run instance was locked.");
    }

    public void RecordSweep(long deleted)
    {
        _sweeps.Add(1);
        if (deleted > 0) _deleted.Add(deleted);
    }

    public void RecordFailure() => _failures.Add(1);

    public void RecordBusy(long runs)
    {
        if (runs > 0) _busy.Add(runs);
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Deletes Tamma AI run data from a <b>Desktop-pool</b> cell (see <see cref="DesktopRunRetention"/>
/// for when a run expires). With the defaults (46 h idle window, 166 h cap, 30-minute sweep) a
/// run's data is gone within 47 hours of its last update and 167 hours of its start, even if it
/// is busy at one sweep: inside the policy's 48 hours and 7 days.
///
/// <para>Deletion goes through <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/>, which
/// publishes Elsa's <c>WorkflowInstancesDeleting</c> notification; Elsa 3.5's runtime handlers
/// then delete the instances' bookmarks, activity execution records and workflow execution log
/// records before the instance rows go. Everything the Desktop bridge keeps per run (issue
/// JSON, tenant/seat properties, step mailbox, event ledger) lives in the instance's
/// <c>WorkflowState</c> and goes with it.</para>
///
/// <para>A run is deleted all or nothing. The sweep takes the bridge's per-instance lock
/// (<c>workflow-instance:{id}</c>) on the root first (a child can only be spawned under it),
/// then on every child, re-reads the run under those locks, re-checks that it is still expired,
/// and deletes exactly the instance ids it read. A run whose lock is busy is left for the next
/// sweep.</para>
///
/// <para>Work is bounded: each sweep takes a fixed snapshot of the candidates' ids (oldest first,
/// ties broken by id), works through it in batches of <see cref="BatchSize"/>, and stops after
/// <see cref="MaxCandidatesPerSweep"/> runs that it deleted, or could not read or delete. Runs it
/// keeps, such as one that waits for a person, do not count, so they never block the ones behind them. Logs carry counts only. In any other pool
/// (or with the bridge off) the service does nothing.</para>
/// </summary>
public sealed class DesktopCellRetentionService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    DesktopCellRetentionMetrics metrics,
    ILogger<DesktopCellRetentionService> logger) : BackgroundService
{
    public const int BatchSize = 100;

    /// <summary>
    /// A sweep stops after this many batches in a row in which not one candidate could be read:
    /// the store itself is then failing. A single unreadable batch (for example 100 runs whose
    /// state no longer deserializes) is skipped, so it cannot block the runs behind it.
    /// </summary>
    public const int MaxUnreadableBatchesInARow = 2;
    public const int MaxCandidatesPerSweep = 5000;

    /// <summary><see cref="MaxCandidatesPerSweep"/>, unless a test sets a smaller one.</summary>
    internal int MaxPerSweep { get; init; } = MaxCandidatesPerSweep;

    /// <summary>How long a sweep waits for a run instance's lock before leaving the run for later.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The privacy policy's bound: run data is gone within this many hours of the last update.</summary>
    public const int PromisedHours = 48;

    /// <summary>The privacy policy's cap: run data is never kept more than this many hours after the run starts.</summary>
    public const int PromisedMaxAgeHours = 24 * 7;

    /// <summary>Whether this cell keeps Desktop run data and so must enforce retention.</summary>
    public static bool AppliesTo(BrainCellOptions options)
        => options.Enabled && options.Pool == CellPool.Desktop;

    /// <summary>
    /// Worst case from a run's last update to its deletion: the idle window plus two sweep
    /// intervals (the sweep that first sees it expired can start up to one interval late, and a
    /// run busy at that sweep waits for the next).
    /// </summary>
    public static TimeSpan EffectiveBound(BrainCellOptions options)
        => TimeSpan.FromHours(options.RunRetentionHours) + 2 * TimeSpan.FromMinutes(options.RetentionSweepMinutes);

    /// <summary>Worst case from a run's start to its deletion under the hard cap, on the same terms.</summary>
    public static TimeSpan EffectiveMaxAge(BrainCellOptions options)
        => TimeSpan.FromHours(options.RunMaxAgeHours) + 2 * TimeSpan.FromMinutes(options.RetentionSweepMinutes);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options))
        {
            logger.LogDebug("Desktop run retention is off: this is not a Desktop-pool cell.");
            return;
        }

        logger.LogInformation(
            "Desktop run retention on: deleting runs idle for {RetentionHours}h or started over {MaxAgeHours}h ago, sweeping every {SweepMinutes} min.",
            options.RunRetentionHours, options.RunMaxAgeHours, options.RetentionSweepMinutes);
        if (EffectiveBound(options) > TimeSpan.FromHours(PromisedHours))
        {
            logger.LogWarning(
                "Desktop run retention can keep run data up to {BoundHours:0.##}h after its last update "
                + "(RunRetentionHours {RetentionHours} + 2 × RetentionSweepMinutes {SweepMinutes}); the privacy policy promises {PromisedHours}h.",
                EffectiveBound(options).TotalHours, options.RunRetentionHours, options.RetentionSweepMinutes, PromisedHours);
        }
        if (EffectiveMaxAge(options) > TimeSpan.FromHours(PromisedMaxAgeHours))
        {
            logger.LogWarning(
                "Desktop run retention can keep run data up to {BoundHours:0.##}h after the run starts "
                + "(RunMaxAgeHours {MaxAgeHours} + 2 × RetentionSweepMinutes {SweepMinutes}); the privacy policy promises {PromisedHours}h.",
                EffectiveMaxAge(options).TotalHours, options.RunMaxAgeHours, options.RetentionSweepMinutes, PromisedMaxAgeHours);
        }

        WorkflowSeedReadiness? readiness;
        try
        {
            await using var readyScope = scopeFactory.CreateAsyncScope();
            await StartupSchemaReadiness.WaitAsync(readyScope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            readiness = readyScope.ServiceProvider.GetService<WorkflowSeedReadiness>();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(200), time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.RetentionSweepMinutes), time);
        do
        {
            try
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                metrics.RecordFailure();
                logger.LogError("Desktop run retention sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// Runs one bounded sweep and returns how many workflow instances were deleted. A no-op
    /// (returns 0) when <see cref="AppliesTo"/> is false.
    /// </summary>
    public async Task<long> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        await using (var readyScope = scopeFactory.CreateAsyncScope())
        {
            if (!StartupSchemaReadiness.IsReady(readyScope.ServiceProvider)
                || !DistributedLockingWorkflowRuntime.IsCellReady(options, readyScope.ServiceProvider.GetService<WorkflowSeedReadiness>()))
                return 0;
        }

        var cutoffs = DesktopRunRetention.Cutoffs(time.GetUtcNow(), options.RunRetentionHours, options.RunMaxAgeHours);
        var candidateIds = await SnapshotCandidatesAsync(cutoffs, ct).ConfigureAwait(false);

        long deleted = 0, busy = 0, failed = 0, skippedLarge = 0;
        var unreadableInARow = 0;
        var judgedRoots = new HashSet<string>(StringComparer.Ordinal);
        var handled = 0;
        foreach (var batch in candidateIds.Chunk(BatchSize))
        {
            if (handled + failed >= MaxPerSweep) break;
            // One unreadable or undeletable run must not block the runs after it: candidates are
            // sorted oldest first, so a run that always fails would otherwise stop every sweep at
            // the same place. A batch that fails is retried one id at a time; a run that fails is
            // counted and skipped.
            var expired = await SelectExpiredAsync(batch, judgedRoots, cutoffs, ct).ConfigureAwait(false);
            if (expired is null)
            {
                expired = new List<ExpiredRun>();
                var readable = 0;
                foreach (var id in batch)
                {
                    var one = await SelectExpiredAsync(new[] { id }, judgedRoots, cutoffs, ct).ConfigureAwait(false);
                    if (one is null) failed++;
                    else { readable++; expired.AddRange(one); }
                }
                // Not one id of the batch could be read. Skip it so it cannot block the runs
                // behind it, but if that keeps happening the store itself is failing: stop this
                // sweep instead of sending one failing query per remaining candidate.
                if (readable == 0 && ++unreadableInARow >= MaxUnreadableBatchesInARow)
                {
                    failed++;
                    logger.LogWarning("Desktop run retention stopped this sweep: {Batches} batches in a row could not be read; retrying next sweep.", unreadableInARow);
                    break;
                }
                if (readable > 0) unreadableInARow = 0;
            }
            else
            {
                unreadableInARow = 0;
            }

            foreach (var run in expired)
            {
                if (handled + failed >= MaxPerSweep) break;
                DeleteRunResult result;
                try
                {
                    result = await DeleteRunAsync(run.RootId, cutoffs, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed++;
                    logger.LogWarning("Desktop run retention could not delete a run ({ErrorType}); retrying next sweep.", ex.GetType().Name);
                    continue;
                }
                if (result.ExceededLockLimit) skippedLarge++;
                else if (result.Busy) busy++;
                else deleted += result.Deleted;
                if (result.Busy || result.Deleted > 0) handled++;
            }
        }
        if (handled + failed >= MaxPerSweep)
            logger.LogWarning("Desktop run retention reached its limit of {Max} runs; the rest wait for the next sweep.", MaxPerSweep);

        metrics.RecordSweep(deleted);
        metrics.RecordBusy(busy);
        for (var i = 0; i < failed; i++) metrics.RecordFailure();
        if (deleted > 0 || busy > 0 || failed > 0)
            logger.LogInformation(
                "Desktop run retention deleted {Count} workflow instance(s); {Busy} expired run(s) were busy and {Failed} failed, left for the next sweep.",
                deleted, busy, failed);
        if (skippedLarge > 0)
            logger.LogWarning(
                "Desktop run retention skipped {Count} expired active run(s) exceeding the single-sweep lock limit of {MaxLocks}; left untouched.",
                skippedLarge, PostgresAdvisoryDistributedLockProvider.MaxTreeLocks);

        try
        {
            await using var pruneScope = scopeFactory.CreateAsyncScope();
            if (pruneScope.ServiceProvider.GetService<IRunClaimFence>() is { } claimFence)
                await claimFence.PruneExpiredTombstonesAsync(
                    time.GetUtcNow() - PostgresRunClaimFence.DefaultTombstoneRetention, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Desktop run retention could not prune expired claim tombstones ({ErrorType}).", ex.GetType().Name);
        }

        return deleted;
    }

    /// <summary>
    /// The expired runs among the candidate ids whose root has not been judged yet this sweep, or
    /// <c>null</c> when they could not be read (the roots are then not marked judged).
    /// </summary>
    private async Task<List<ExpiredRun>?> SelectExpiredAsync(
        IReadOnlyCollection<string> ids, HashSet<string> judgedRoots, RetentionCutoffs cutoffs, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var roots = (await RootsOfAsync(store, ids, ct).ConfigureAwait(false)).Except(judgedRoots, StringComparer.Ordinal).ToList();
            if (roots.Count == 0) return new List<ExpiredRun>();

            var expired = DesktopRunRetention.SelectExpired(await LoadRunsAsync(store, roots, ct).ConfigureAwait(false), cutoffs).ToList();
            judgedRoots.UnionWith(roots);
            return expired;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Desktop run retention could not read {Count} candidate(s) ({ErrorType}).", ids.Count, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Candidate instance ids for this sweep: idle instances (oldest update first) and instances
    /// started before the hard cap (oldest first). Read once, sorted by (timestamp, id), so batching
    /// does not drift as runs are deleted. There is no cap here: runs that wait for a person stay in
    /// front, and would hide the ones behind them. Only ids and times are read; whether an instance is a brain
    /// run is in its state, so that is checked when it is loaded.
    /// </summary>
    private async Task<IReadOnlyList<string>> SnapshotCandidatesAsync(RetentionCutoffs cutoffs, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var idleFilter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Finished,
            BeforeLastUpdated = cutoffs.Idle,
        };
        var idle = await store.SummarizeManyAsync(idleFilter,
            new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending), ct).ConfigureAwait(false);

        var oldFilter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Finished,
            TimestampFilters = new List<TimestampFilter>
            {
                // Elsa treats a midnight timestamp as "the whole day"; step one tick off midnight so
                // LessThan stays a plain "CreatedAt < cutoff".
                new() { Column = nameof(WorkflowInstance.CreatedAt), Operator = TimestampFilterOperator.LessThan, Timestamp = OffMidnight(cutoffs.MaxAge) },
            },
        };
        var old = await store.SummarizeManyAsync(oldFilter,
            new WorkflowInstanceOrder<DateTimeOffset>(x => x.CreatedAt, OrderDirection.Ascending), ct).ConfigureAwait(false);

        return old.Select(s => (At: s.CreatedAt, s.Id))
            .Concat(idle.Select(s => (At: s.UpdatedAt ?? s.CreatedAt, s.Id)))
            .Where(c => SeatErasureKeys.IsBrainInstanceId(c.Id))
            .OrderBy(c => c.At)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Select(c => c.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static DateTimeOffset OffMidnight(DateTimeOffset t) => t.TimeOfDay == TimeSpan.Zero ? t.AddTicks(-1) : t;

    private async Task<List<WorkflowInstance>> FindAsync(IWorkflowInstanceStore store, WorkflowInstanceFilter filter, CancellationToken ct)
        => (await store.FindManyAsync(filter, ct).ConfigureAwait(false))
            .Where(i => SeatErasureKeys.IsBrainInstanceId(i.Id) && ElsaBrainCellBridgeService.IsRunOf(i.WorkflowState, options.Pool)).ToList();

    /// <summary>The roots of the runs these instances are in. When a parent is gone, its id still names the run.</summary>
    private async Task<HashSet<string>> RootsOfAsync(IWorkflowInstanceStore store, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var level = await FindAsync(store, new WorkflowInstanceFilter { Ids = ids.ToList() }, ct).ConfigureAwait(false);
        while (level.Count > 0)
        {
            roots.UnionWith(level.Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId)).Select(i => i.Id));
            var parentIds = level.Select(i => i.ParentWorkflowInstanceId)
                .OfType<string>()
                .Where(p => p.Length > 0 && SeatErasureKeys.IsBrainInstanceId(p))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (parentIds.Count == 0) break;
            level = await FindAsync(store, new WorkflowInstanceFilter { Ids = parentIds }, ct).ConfigureAwait(false);
            roots.UnionWith(parentIds.Except(level.Select(i => i.Id), StringComparer.Ordinal));
        }
        return roots;
    }

    /// <summary>
    /// Every instance of the given runs: the roots themselves and all levels below them. A wait below an instance that ended or
    /// is gone does not count: nobody can get to it.
    /// </summary>
    private async Task<List<RetentionInstance>> LoadRunsAsync(
        IWorkflowInstanceStore store, IReadOnlyCollection<string> rootIds, CancellationToken ct)
    {
        var rootOf = rootIds.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        var roots = await FindAsync(store, new WorkflowInstanceFilter { Ids = rootIds.ToList() }, ct).ConfigureAwait(false);
        var open = roots.Where(i => i.Status == WorkflowStatus.Running).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var run = roots.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => RetentionInstance.From(i, i.Id)).ToList();
        for (var parents = rootIds.ToList(); parents.Count > 0;)
        {
            var level = (await FindAsync(store, new WorkflowInstanceFilter { ParentWorkflowInstanceIds = parents }, ct).ConfigureAwait(false))
                .OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
            foreach (var child in level) rootOf[child.Id] = rootOf[child.ParentWorkflowInstanceId!];
            foreach (var child in level)
            {
                var reachable = open.Contains(child.ParentWorkflowInstanceId!);
                if (reachable && child.Status == WorkflowStatus.Running) open.Add(child.Id);
                var instance = RetentionInstance.From(child, rootOf[child.Id]);
                run.Add(reachable ? instance : instance with { OpenEndedWait = false });
            }
            parents = level.Select(i => i.Id).ToList();
        }
        return run;
    }

    private readonly record struct DeleteRunResult(long Deleted, bool Busy, bool ExceededLockLimit);

    /// <summary>
    /// Deletes one finished run through the shared lock+load+settle entry point
    /// (<see cref="WorkflowInstanceLock.EnterRunAsync{T}"/>), locking root first and then
    /// descendants level-by-level (parent before child, sorted by id within each level). A cleanly
    /// finished tree exceeding <see cref="PostgresAdvisoryDistributedLockProvider.MaxTreeLocks"/> is
    /// deleted leaf-first in bounded groups under the root lock. Claim rows stay behind as tombstones
    /// until pruned after the tombstone window.
    /// </summary>
    private async Task<DeleteRunResult> DeleteRunAsync(string rootId, RetentionCutoffs cutoffs, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var distributed = sp.GetService<IDistributedLockProvider>();
        var local = sp.GetService<BrainCellInstanceLocks>();
        var claimFence = sp.GetService<IRunClaimFence>();
        var rawRuntime = sp.GetService<IWorkflowRuntime>();
        var innerRuntime = rawRuntime is DistributedLockingWorkflowRuntime wrapped ? wrapped.Inner : rawRuntime;
        var bookmarkStore = sp.GetService<IBookmarkStore>();
        var readiness = sp.GetService<WorkflowSeedReadiness>();
        var manager = sp.GetRequiredService<IWorkflowInstanceManager>();
        var seatStore = sp.GetService<ISeatErasureStore>();

        if (innerRuntime is null)
            return new DeleteRunResult(0, Busy: false, ExceededLockLimit: false);

        var maxLocks = PostgresAdvisoryDistributedLockProvider.MaxTreeLocks;
        long totalDeleted = 0;

        try
        {
            Task<DeleteRunResult> RunDeleteAsync() => WorkflowInstanceLock.EnterRunAsync(
                distributed,
                local,
                innerRuntime,
                rootId,
                LockTimeout,
                ct,
                action: async rootRun =>
                {
                    var effectiveCt = rootRun.LockToken;
                    (string Pool, string TenantId, string SeatId)? seatBarrier = null;
                    if (seatStore is not null)
                    {
                        var rootInst = await store.FindAsync(new WorkflowInstanceFilter { Id = rootId }, effectiveCt).ConfigureAwait(false);
                        if (rootInst?.WorkflowState is { } rootState)
                        {
                            var tenantId = ElsaBrainCellBridgeService.PropString(rootState, ElsaBrainCellBridgeService.PropTenant);
                            var seatId = ElsaBrainCellBridgeService.PropString(rootState, ElsaBrainCellBridgeService.PropSeat);
                            if (!string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(seatId))
                                seatBarrier = (options.Pool.ToWire(), tenantId, seatId);
                        }
                    }

                    async Task<long> DeleteBatchAsync(List<string> ids, CancellationToken opCt)
                    {
                        if (seatStore is not null)
                        {
                            return await seatStore.DeleteInstancesByIdsAsync(
                                ids, deleteOwnerRows: true, opCt, sp,
                                preserveErasedOwners: true, seatBarrier: seatBarrier).ConfigureAwait(false);
                        }
                        var count = await manager.BulkDeleteAsync(
                            new WorkflowInstanceFilter { Ids = ids }, opCt).ConfigureAwait(false);
                        await ClearInMemoryClaimsAsync(claimFence, ids).ConfigureAwait(false);
                        return count;
                    }

                    while (true)
                    {
                        var run = await LoadRunsAsync(store, new[] { rootId }, effectiveCt).ConfigureAwait(false);
                        if (run.Count == 0)
                            return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false);
                        if (!DesktopRunRetention.IsExpired(run, cutoffs))
                            return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false);
                        if (run.Any(i => i.RequiresEngine > BrainFlows.BrainEngine.ApiVersion))
                            return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false);

                        if (run.Count <= maxLocks)
                        {
                            // Preserve LoadRunsAsync's level-by-level (parent-before-child) order.
                            var childIds = run.Select(i => i.Id)
                                .Where(id => !string.Equals(id, rootId, StringComparison.Ordinal))
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            var locked = childIds.Append(rootId).ToHashSet(StringComparer.Ordinal);

                            return await EnterChildrenAndDeleteAsync(childIds, 0, effectiveCt, async childLockCt =>
                            {
                                var freshRun = await LoadRunsAsync(store, new[] { rootId }, childLockCt).ConfigureAwait(false);
                                // A child started a child of its own before its lock was ours: the next sweep takes the run.
                                if (freshRun.Any(i => !locked.Contains(i.Id)))
                                    return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
                                if (!DesktopRunRetention.IsExpired(freshRun, cutoffs))
                                    return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false);
                                if (freshRun.Any(i => i.RequiresEngine > BrainFlows.BrainEngine.ApiVersion))
                                    return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false);

                                var idsToDelete = freshRun.Select(i => i.Id).ToList();
                                var deleted = await DeleteBatchAsync(idsToDelete, childLockCt).ConfigureAwait(false);
                                return new DeleteRunResult(totalDeleted + deleted, Busy: false, ExceededLockLimit: false);
                            }).ConfigureAwait(false);
                        }

                        // A tree exceeding the lock bound is deleted in bounded leaf groups ONLY when the root
                        // and every descendant have cleanly ended; an active oversized tree is left whole.
                        if (!run.All(i => i.IsFinished && !i.UnfinishedCancel))
                            return new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: totalDeleted == 0);

                        var parentIds = run.Select(i => i.ParentId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                        var finishedLeaves = run
                            .Where(i => !string.Equals(i.Id, rootId, StringComparison.Ordinal)
                                        && i.IsFinished
                                        && !i.UnfinishedCancel
                                        && !parentIds.Contains(i.Id))
                            .Take(maxLocks - 1)
                            .Select(i => i.Id)
                            .ToList();
                        if (finishedLeaves.Count == 0)
                            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);

                        var batchResult = await EnterChildrenAndDeleteAsync(finishedLeaves, 0, effectiveCt, async batchLockCt =>
                        {
                            var verify = await FindAsync(store, new WorkflowInstanceFilter { Ids = finishedLeaves }, batchLockCt).ConfigureAwait(false);
                            var anyChildUnderLeaf = (await FindAsync(store, new WorkflowInstanceFilter { ParentWorkflowInstanceIds = finishedLeaves }, batchLockCt).ConfigureAwait(false)).Count > 0;
                            if (anyChildUnderLeaf || verify.Any(i => i.Status != WorkflowStatus.Finished
                                    || ElsaBrainCellBridgeService.IsHalfCancelled(i.WorkflowState)
                                    || ElsaBrainCellBridgeService.IsCancelRequested(i.WorkflowState)))
                                return new DeleteRunResult(0, Busy: true, ExceededLockLimit: false);

                            var verifiedIds = verify.Select(i => i.Id).ToList();
                            var batchDeleted = await DeleteBatchAsync(verifiedIds, batchLockCt).ConfigureAwait(false);
                            return new DeleteRunResult(batchDeleted, Busy: batchDeleted == 0, ExceededLockLimit: false);
                        }).ConfigureAwait(false);

                        if (batchResult.Busy || batchResult.Deleted == 0)
                            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
                        totalDeleted += batchResult.Deleted;
                    }
                },
                claimFence: claimFence,
                bookmarks: bookmarkStore,
                brainCellOptions: options,
                readiness: readiness,
                checkReadiness: true,
                allowUnreadable: true,
                pruneOrphans: true,
                instances: store,
                onRefused: kind => kind == BrainRunDeferKind.Ineligible
                    ? new DeleteRunResult(0, Busy: false, ExceededLockLimit: false)
                    : new DeleteRunResult(0, Busy: true, ExceededLockLimit: false));

            return await (LockPoolAdmission.For(distributed) is { } admission
                ? admission.RunWithSlotsAsync(maxLocks, LockTimeout, ct, RunDeleteAsync)
                : RunDeleteAsync()).ConfigureAwait(false);
        }
        catch (WorkflowInstanceLockBusyException)
        {
            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            return new DeleteRunResult(0, Busy: false, ExceededLockLimit: false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsSeatBusy(ex) || SeatErasureErrors.IsRetryableDbConflict(ex))
        {
            return new DeleteRunResult(0, Busy: true, ExceededLockLimit: false);
        }
        catch (TimeoutException)
        {
            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
        }
        catch (RunClaimLostException)
        {
            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
        }
        catch (BrainRunDeferredException)
        {
            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
        }
        catch (StoredClaimBlockedByCancelException)
        {
            return new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false);
        }

        Task<DeleteRunResult> EnterChildrenAndDeleteAsync(
            IReadOnlyList<string> childIds, int index, CancellationToken lockCt, Func<CancellationToken, Task<DeleteRunResult>> deleteAction)
        {
            if (index >= childIds.Count)
                return deleteAction(lockCt);

            return WorkflowInstanceLock.EnterRunAsync(
                distributed,
                local,
                innerRuntime,
                childIds[index],
                LockTimeout,
                lockCt,
                childRun => EnterChildrenAndDeleteAsync(childIds, index + 1, childRun.LockToken, deleteAction),
                claimFence: claimFence,
                bookmarks: bookmarkStore,
                brainCellOptions: options,
                readiness: readiness,
                checkReadiness: true,
                allowUnreadable: true,
                pruneOrphans: true,
                instances: store,
                onRefused: kind => kind == BrainRunDeferKind.Ineligible
                    ? new DeleteRunResult(totalDeleted, Busy: false, ExceededLockLimit: false)
                    : new DeleteRunResult(totalDeleted, Busy: totalDeleted == 0, ExceededLockLimit: false));
        }

        static async Task ClearInMemoryClaimsAsync(IRunClaimFence? fence, IReadOnlyList<string> ids)
        {
            if (fence is not InMemoryRunClaimFence mem) return;
            foreach (var id in ids)
            {
                var lease = WorkflowRunClaimContext.CurrentLeaseFor(id);
                if (lease is not null)
                    await fence.ClearBookmarkClaimAsync(id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
                mem.SyncStateFromStore(id, null);
            }
        }
    }

    internal sealed class ClaimedLockHandle(
        IAsyncDisposable lockHandle,
        CancellationTokenSource? linkedCts,
        CancellationToken token,
        RunClaimLease? lease) : IAsyncDisposable
    {
        public CancellationToken Token { get; } = token;
        public RunClaimLease? Lease { get; } = lease;

        public async ValueTask DisposeAsync()
        {
            linkedCts?.Dispose();
            await lockHandle.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Acquires the bridge's per-instance lock and durable claim generation, returning the
    /// <see cref="RunClaimLease"/> for the caller to push onto <see cref="WorkflowRunClaimContext"/>
    /// in its own <see cref="ExecutionContext"/>. Does not create claim rows for unknown instance ids.
    /// </summary>
    internal static async Task<ClaimedLockHandle> AcquireAsync(
        IDistributedLockProvider? distributed, BrainCellInstanceLocks? local, string instanceId, CancellationToken ct,
        TimeSpan? lockTimeout = null, IRunClaimFence? claimFence = null)
    {
        var wait = lockTimeout ?? LockTimeout;
        var key = WorkflowInstanceLock.KeyForInstance(instanceId);
        IAsyncDisposable lockHandle;
        var handleLost = CancellationToken.None;
        if (WorkflowInstanceLock.IsEffectiveDistributedLock(distributed))
        {
            var distHandle = await distributed!.AcquireLockAsync(key, wait, ct).ConfigureAwait(false);
            lockHandle = distHandle;
            handleLost = distHandle.HandleLostToken;
        }
        else if (local is null)
        {
            lockHandle = NoLock.Instance;
        }
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(wait);
            try
            {
                var handle = await local.AcquireAsync(key, timeout.Token).ConfigureAwait(false);
                lockHandle = new LocalLock(handle);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for {key}.");
            }
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            var effectiveCt = ct;
            if (handleLost.CanBeCanceled)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, handleLost);
                effectiveCt = linkedCts.Token;
            }

            RunClaimLease? lease = null;
            if (claimFence is not null)
            {
                var acq = await claimFence.AcquireAsync(instanceId, createIfMissing: false, effectiveCt)
                    .ConfigureAwait(false);
                if (acq is not null)
                {
                    lease = new RunClaimLease(
                        instanceId, acq.Generation, handleLost, claimFence,
                        acq.PreviousClaimedBookmarkId, acq.PreviousClaimedInputJson);
                }
            }

            return new ClaimedLockHandle(lockHandle, linkedCts, effectiveCt, lease);
        }
        catch
        {
            linkedCts?.Dispose();
            await lockHandle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class LocalLock(IDisposable inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
