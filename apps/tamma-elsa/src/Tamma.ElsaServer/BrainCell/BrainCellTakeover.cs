using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Metrics and throttled warning state for Brain cell receipt/deadline reconciliation.
/// Exposes unsettled receipt count/oldest age, overdue deadline count/oldest age, and startup
/// backfill unreadable count; logs at most one warning per run per hour (instance id and reason only).
/// </summary>
public sealed class BrainCellTakeoverMetrics : IDisposable
{
    public const string MeterName = "Tamma.BrainCell.Takeover";
    public static readonly TimeSpan WarningCooldown = TimeSpan.FromHours(1);
    private const int MaxTrackedWarnings = 10_000;

    private readonly Meter _meter;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastWarned = new(StringComparer.Ordinal);
    private long _unsettledReceipts;
    private double _oldestUnsettledReceiptAgeSeconds;
    private long _overdueDeadlines;
    private double _oldestOverdueDeadlineAgeSeconds;
    private long _backfillUnreadable;

    public BrainCellTakeoverMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _meter.CreateObservableGauge("tamma.brain_cell.takeover.unsettled_receipts",
            () => Volatile.Read(ref _unsettledReceipts),
            description: "Number of Brain runs currently holding an unsettled pending receipt.");
        _meter.CreateObservableGauge("tamma.brain_cell.takeover.oldest_unsettled_receipt_age_seconds",
            () => Volatile.Read(ref _oldestUnsettledReceiptAgeSeconds),
            unit: "s",
            description: "Age in seconds of the oldest unsettled pending receipt.");
        _meter.CreateObservableGauge("tamma.brain_cell.takeover.overdue_deadlines",
            () => Volatile.Read(ref _overdueDeadlines),
            description: "Number of Brain runs with an overdue deadline.");
        _meter.CreateObservableGauge("tamma.brain_cell.takeover.oldest_overdue_deadline_age_seconds",
            () => Volatile.Read(ref _oldestOverdueDeadlineAgeSeconds),
            unit: "s",
            description: "Age in seconds of the oldest overdue deadline.");
        _meter.CreateObservableGauge("tamma.brain_cell.takeover.backfill_unreadable",
            () => Volatile.Read(ref _backfillUnreadable),
            description: "Number of pre-existing runs that could not be read during startup deadline backfill.");
    }

    public long UnsettledReceipts => Volatile.Read(ref _unsettledReceipts);
    public double OldestUnsettledReceiptAgeSeconds => Volatile.Read(ref _oldestUnsettledReceiptAgeSeconds);
    public long OverdueDeadlines => Volatile.Read(ref _overdueDeadlines);
    public double OldestOverdueDeadlineAgeSeconds => Volatile.Read(ref _oldestOverdueDeadlineAgeSeconds);
    public long BackfillUnreadable => Volatile.Read(ref _backfillUnreadable);

    public void UpdateBacklog(ClaimBacklogSnapshot snapshot, DateTimeOffset? now = null)
    {
        var asOf = snapshot.AsOf ?? now ?? DateTimeOffset.UtcNow;
        Volatile.Write(ref _unsettledReceipts, snapshot.UnsettledReceipts);
        Volatile.Write(ref _oldestUnsettledReceiptAgeSeconds,
            snapshot.OldestReceiptAt is { } r ? Math.Max(0, (asOf - r).TotalSeconds) : 0d);
        Volatile.Write(ref _overdueDeadlines, snapshot.OverdueDeadlines);
        Volatile.Write(ref _oldestOverdueDeadlineAgeSeconds,
            snapshot.OldestDeadlineAt is { } d ? Math.Max(0, (asOf - d).TotalSeconds) : 0d);
    }

    public void IncrementBackfillUnreadable(long count = 1)
        => Interlocked.Add(ref _backfillUnreadable, count);

    public void SetBackfillUnreadable(long count)
        => Volatile.Write(ref _backfillUnreadable, count);

    /// <summary>Logs at most one warning per run per hour carrying only instance id and reason.</summary>
    public bool TryWarnOncePerHour(ILogger logger, string instanceId, string reason, DateTimeOffset now)
    {
        if (_lastWarned.TryGetValue(instanceId, out var prev) && now - prev < WarningCooldown)
            return false;

        if (_lastWarned.Count >= MaxTrackedWarnings)
        {
            var cutoff = now - WarningCooldown;
            foreach (var (k, v) in _lastWarned)
                if (v < cutoff) _lastWarned.TryRemove(k, out _);
        }

        _lastWarned[instanceId] = now;
        logger.LogWarning("Brain cell reconciliation deferred/failed for instance {InstanceId} (reason={Reason})", instanceId, reason);
        return true;
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Indexed, bounded-concurrency reconciler for pending receipts and overdue deadlines.
///
/// <para>Drains both indexed queues (<c>accepted_at</c> and <c>due_at</c> in
/// <see cref="IRunClaimFence"/>) via independent worker slots that claim one item as each slot
/// becomes free (capped to half the advisory-lock pool so live requests keep connections free).
/// Every run enters through <see cref="WorkflowInstanceLock.EnterRunAsync{T}"/>, deletes only the
/// consumed <c>Elsa.Delay</c> row directly without deserializing metadata, and fires directly from
/// the run's own state. Failing or deferred runs back off exponentially using the claim store's
/// clock (only while still holding the lease); only host shutdown stops the sweep.</para>
/// </summary>
internal sealed class BrainCellTakeover(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    BrainCellTakeoverMetrics metrics,
    ILogger logger,
    WorkflowSeedReadiness? readiness = null)
{
    public const int DefaultBatchSize = 64;
    public const int DefaultMaxConcurrency = 8;
    public const int BackfillPageSize = 200;
    public const int DefaultMetricsRefreshEveryItems = 32;
    public static readonly TimeSpan DefaultMetricsRefreshInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultPerRunTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultBackoffBase = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultBackoffMax = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultCleanupTimeout = TimeSpan.FromSeconds(5);

    private enum ItemKind { Receipt, Deadline }

    /// <summary>
    /// Repeatable startup backfill: fills <c>accepted_at</c> for pre-upgrade claims and
    /// <c>due_at</c> from suspended running Brain instances, checking each candidate's current
    /// state under the instance lock before writing <c>due_at</c>. Busy locks are skipped without
    /// aborting subsequent pages and keep backfill incomplete for the next sweep; malformed rows
    /// are isolated and counted; storage outages propagate so the caller retries until every page completes.
    /// </summary>
    public async Task<(int Filled, bool Complete)> BackfillAsync(CancellationToken ct, int pageSize = BackfillPageSize)
    {
        if (!options.Enabled) return (0, true);

        await using var initScope = scopeFactory.CreateAsyncScope();
        var claimFence = initScope.ServiceProvider.GetService<IRunClaimFence>();
        if (claimFence is null || !claimFence.IsReady || !StartupSchemaReadiness.IsReady(initScope.ServiceProvider))
            return (0, false);

        await claimFence.BackfillAcceptedAtAsync(ct).ConfigureAwait(false);

        var effectivePageSize = Math.Max(1, pageSize);
        var filled = 0;
        var skippedBusy = 0;
        long unreadableInPass = 0;
        var managementDbFactory = initScope.ServiceProvider.GetService<IDbContextFactory<ManagementElsaDbContext>>();
        if (managementDbFactory is not null)
        {
            string? afterId = null;
            while (!ct.IsCancellationRequested)
            {
                List<string> pageIds;
                await using (var db = await managementDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
                {
                    var query = db.WorkflowInstances.AsNoTracking()
                        .Where(w => w.Status == WorkflowStatus.Running
                            && w.SubStatus == WorkflowSubStatus.Suspended
                            && w.Id.StartsWith(SeatErasureKeys.BrainInstanceIdPrefix));
                    if (afterId is not null)
                        query = query.Where(w => string.Compare(w.Id, afterId) > 0);
                    pageIds = await query
                        .OrderBy(w => w.Id)
                        .Select(w => w.Id)
                        .Take(effectivePageSize)
                        .ToListAsync(ct)
                        .ConfigureAwait(false);
                }

                if (pageIds.Count == 0) break;
                afterId = pageIds[^1];
                var (batchFilled, batchBusy, batchUnreadable) = await BackfillBatchAsync(claimFence, pageIds, ct).ConfigureAwait(false);
                filled += batchFilled;
                skippedBusy += batchBusy;
                unreadableInPass += batchUnreadable;
                if (batchUnreadable > 0) metrics.SetBackfillUnreadable(unreadableInPass);
                if (pageIds.Count < effectivePageSize) break;
            }
        }
        else
        {
            var store = initScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var filter = new WorkflowInstanceFilter
            {
                WorkflowStatus = WorkflowStatus.Running,
                WorkflowSubStatus = WorkflowSubStatus.Suspended,
            };
            var order = new WorkflowInstanceOrder<string>(x => x.Id, OrderDirection.Ascending);
            for (var offset = 0; !ct.IsCancellationRequested; offset += effectivePageSize)
            {
                var page = await store.SummarizeManyAsync(filter, PageArgs.FromRange(offset, effectivePageSize), order, ct)
                    .ConfigureAwait(false);
                if (page.Items.Count == 0) break;
                var ids = page.Items.Select(s => s.Id).ToList();
                var (batchFilled, batchBusy, batchUnreadable) = await BackfillBatchAsync(claimFence, ids, ct).ConfigureAwait(false);
                filled += batchFilled;
                skippedBusy += batchBusy;
                unreadableInPass += batchUnreadable;
                if (batchUnreadable > 0) metrics.SetBackfillUnreadable(unreadableInPass);
                if (page.Items.Count < effectivePageSize) break;
            }
        }

        metrics.SetBackfillUnreadable(unreadableInPass);
        await RefreshBacklogMetricsAsync(claimFence, ct).ConfigureAwait(false);
        return (filled, skippedBusy == 0 && !ct.IsCancellationRequested);
    }

    private static bool IsOutageException(Exception ex, CancellationToken ct)
        => (ex is OperationCanceledException && ct.IsCancellationRequested)
           || ex is System.Data.Common.DbException
           || ex is IOException
           || ex is TimeoutException
           || ex is System.Net.Sockets.SocketException
           || (ex.InnerException is not null && IsOutageException(ex.InnerException, ct));

    private async Task<(int Filled, int SkippedBusy, int Unreadable)> BackfillBatchAsync(IRunClaimFence claimFence, List<string> ids, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var rawRuntime = sp.GetRequiredService<IWorkflowRuntime>();
        var wrappedRuntime = rawRuntime as DistributedLockingWorkflowRuntime;
        var innerRuntime = wrappedRuntime is not null ? wrappedRuntime.Inner : rawRuntime;
        var localLocks = wrappedRuntime?.LocalLocks ?? sp.GetRequiredService<BrainCellInstanceLocks>();
        var distributedLocks = wrappedRuntime is not null ? wrappedRuntime.DistributedLocks : sp.GetService<IDistributedLockProvider>();
        var bookmarks = sp.GetService<IBookmarkStore>();

        var unreadable = 0;
        List<WorkflowInstance> loaded;
        try
        {
            loaded = (await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (!IsOutageException(ex, ct))
        {
            loaded = new List<WorkflowInstance>(ids.Count);
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var one = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                    if (one is not null) loaded.Add(one);
                }
                catch (Exception rowEx) when (!IsOutageException(rowEx, ct))
                {
                    unreadable++;
                    metrics.TryWarnOncePerHour(logger, id, rowEx.GetType().Name, time.GetUtcNow());
                }
            }
        }

        var filled = 0;
        var skippedBusy = 0;
        foreach (var inst in loaded)
        {
            ct.ThrowIfCancellationRequested();
            if (!SeatErasureKeys.IsBrainInstanceId(inst.Id))
                continue;
            try
            {
                if (inst.WorkflowState is null)
                {
                    unreadable++;
                    metrics.TryWarnOncePerHour(logger, inst.Id, "unreadable_state", time.GetUtcNow());
                    continue;
                }
                if (!ElsaBrainCellBridgeService.IsRunOf(inst.WorkflowState, options.Pool))
                    continue;
                if (ElsaBrainCellBridgeService.CheckUnreadablePending(inst.WorkflowState) is not null)
                {
                    unreadable++;
                    metrics.TryWarnOncePerHour(logger, inst.Id, "unreadable", time.GetUtcNow());
                    continue;
                }
                if (WorkflowDelayDeadline.EarliestDueAt(inst.WorkflowState) is null)
                    continue;

                // Check the live state under the instance lock before writing due_at so a deadline
                // that was just consumed is never restored by a stale backfill read.
                var recorded = await WorkflowInstanceLock.EnterRunAsync(
                    distributedLocks,
                    localLocks,
                    innerRuntime,
                    inst.Id,
                    options.ClaimOperationTimeout,
                    ct,
                    async run =>
                    {
                        var lease = WorkflowRunClaimContext.CurrentLeaseFor(inst.Id);
                        var currentDue = WorkflowDelayDeadline.EarliestDueAt(run.State);
                        if (lease is not null)
                            await claimFence.SyncDueAtAsync(inst.Id, lease.Generation, currentDue, run.LockToken).ConfigureAwait(false);
                        else if (currentDue is { } due)
                            await claimFence.BackfillDueAtAsync(inst.Id, due, run.LockToken).ConfigureAwait(false);
                        return currentDue is not null ? 1 : 0;
                    },
                    claimFence,
                    bookmarks: bookmarks,
                    brainCellOptions: options,
                    readiness: readiness,
                    checkReadiness: false,
                    pruneOrphans: false,
                    instances: store,
                    onRefused: _ => 0).ConfigureAwait(false);
                filled += recorded;
            }
            catch (Exception rowEx) when (SeatErasureErrors.IsInstanceErased(rowEx))
            {
                // Run was erased concurrently; skip cleanly without counting it as unreadable.
            }
            catch (StoredClaimBlockedByCancelException)
            {
                skippedBusy++;
            }
            catch (WorkflowInstanceLockBusyException)
            {
                // A busy lock is neither a storage outage nor an unreadable row: skip this row,
                // keep filling the rest of the page and later pages, and retry on the next sweep.
                skippedBusy++;
            }
            catch (Exception rowEx) when (!IsOutageException(rowEx, ct))
            {
                unreadable++;
                metrics.TryWarnOncePerHour(logger, inst.Id, rowEx.GetType().Name, time.GetUtcNow());
            }
        }
        return (filled, skippedBusy, unreadable);
    }

    /// <summary>
    /// Drains all currently due pending receipts and overdue deadlines continuously via
    /// <paramref name="maxConcurrency"/> independent workers claiming one item at a time
    /// (capped to half of any PostgreSQL advisory-lock pool), then refreshes backlog metrics.
    /// </summary>
    public async Task<int> SweepOnceAsync(
        TimeSpan overdueGrace,
        TimeSpan lockTimeout,
        TimeSpan perRunTimeout,
        int batchSize,
        int maxConcurrency,
        TimeSpan backoffBase,
        TimeSpan backoffMax,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting = null,
        Func<CancellationToken, Task>? onPeriodicMaintenance = null,
        TimeSpan? maintenanceInterval = null)
    {
        if (!options.Enabled || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
            return 0;

        IRunClaimFence? claimFence;
        IDistributedLockProvider? distributedLocks;
        await using (var initScope = scopeFactory.CreateAsyncScope())
        {
            if (!StartupSchemaReadiness.IsReady(initScope.ServiceProvider))
                return 0;
            claimFence = initScope.ServiceProvider.GetService<IRunClaimFence>();
            var rawRuntime = initScope.ServiceProvider.GetService<IWorkflowRuntime>();
            distributedLocks = rawRuntime is DistributedLockingWorkflowRuntime wrapped
                ? wrapped.DistributedLocks
                : initScope.ServiceProvider.GetService<IDistributedLockProvider>();
        }
        if (claimFence is null || !claimFence.IsReady)
            return 0;

        var grace = overdueGrace < TimeSpan.Zero ? TimeSpan.Zero : overdueGrace;
        var effectiveConcurrency = Math.Max(1, maxConcurrency);
        if (distributedLocks is PostgresAdvisoryDistributedLockProvider pgLocks)
            effectiveConcurrency = Math.Min(effectiveConcurrency, Math.Max(1, pgLocks.MaxPoolSize / 2));

        var effectivePerRun = perRunTimeout > TimeSpan.Zero ? perRunTimeout : DefaultPerRunTimeout;
        var leaseDuration = effectivePerRun + lockTimeout + TimeSpan.FromSeconds(15);
        if (leaseDuration < DefaultLeaseDuration) leaseDuration = DefaultLeaseDuration;

        var excludedIneligible = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var totalHandled = 0;
        var itemsProcessed = 0;
        var effectiveRefreshInterval = maintenanceInterval is { } mi && mi > TimeSpan.Zero
            ? mi
            : DefaultMetricsRefreshInterval;
        var lastMetricsRefreshTicks = time.GetUtcNow().UtcTicks;
        var refreshInProgress = 0;

        async Task MaybeRefreshMetricsAsync()
        {
            var processed = Interlocked.Increment(ref itemsProcessed);
            var nowTicks = time.GetUtcNow().UtcTicks;
            var prevTicks = Volatile.Read(ref lastMetricsRefreshTicks);
            var dueByTime = nowTicks - prevTicks >= effectiveRefreshInterval.Ticks;
            var dueByCount = processed % DefaultMetricsRefreshEveryItems == 0;
            if (!dueByTime && !dueByCount)
                return;
            if (Interlocked.CompareExchange(ref refreshInProgress, 1, 0) != 0)
                return;
            try
            {
                Volatile.Write(ref lastMetricsRefreshTicks, time.GetUtcNow().UtcTicks);
                await RefreshBacklogMetricsAsync(claimFence, ct).ConfigureAwait(false);
                if (onPeriodicMaintenance is not null)
                    await onPeriodicMaintenance(ct).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref refreshInProgress, 0);
            }
        }

        async Task RunWorkerAsync(int workerIndex)
        {
            var turn = workerIndex;
            while (!ct.IsCancellationRequested && DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
            {
                var excludeSnapshot = excludedIneligible.IsEmpty ? null : excludedIneligible.Keys.ToArray();
                var preferReceipt = (turn++ & 1) == 0;

                ClaimedSweepItem? claimed = null;
                ItemKind kind = ItemKind.Receipt;
                var sawRejected = false;

                bool TryPick(IReadOnlyList<ClaimedSweepItem> items, ItemKind itemKind)
                {
                    foreach (var item in items)
                    {
                        if (item.Rejected)
                        {
                            excludedIneligible[item.InstanceId] = 0;
                            sawRejected = true;
                            continue;
                        }
                        claimed = item;
                        kind = itemKind;
                        return true;
                    }
                    return false;
                }

                if (preferReceipt)
                {
                    var receiptItems = await claimFence.ClaimBatchDueReceiptsAsync(
                        grace, leaseDuration, limit: 1, excludeSnapshot, ct).ConfigureAwait(false);
                    if (!TryPick(receiptItems, ItemKind.Receipt))
                    {
                        var deadlineItems = await claimFence.ClaimBatchDueDeadlinesAsync(
                            grace, leaseDuration, limit: 1, excludeSnapshot, ct).ConfigureAwait(false);
                        if (!TryPick(deadlineItems, ItemKind.Deadline))
                        {
                            if (sawRejected) continue;
                            break;
                        }
                    }
                }
                else
                {
                    var deadlineItems = await claimFence.ClaimBatchDueDeadlinesAsync(
                        grace, leaseDuration, limit: 1, excludeSnapshot, ct).ConfigureAwait(false);
                    if (!TryPick(deadlineItems, ItemKind.Deadline))
                    {
                        var receiptItems = await claimFence.ClaimBatchDueReceiptsAsync(
                            grace, leaseDuration, limit: 1, excludeSnapshot, ct).ConfigureAwait(false);
                        if (!TryPick(receiptItems, ItemKind.Receipt))
                        {
                            if (sawRejected) continue;
                            break;
                        }
                    }
                }

                if (claimed is null) continue;

                var count = await ProcessOneAsync(
                    claimFence, claimed.InstanceId, kind, grace, lockTimeout, effectivePerRun,
                    claimed.LeaseUntil, backoffBase, backoffMax, excludedIneligible,
                    beforeLockForTesting, stoppingToken: ct, ct).ConfigureAwait(false);
                if (count > 0) Interlocked.Add(ref totalHandled, count);
                await MaybeRefreshMetricsAsync().ConfigureAwait(false);
            }
        }

        if (effectiveConcurrency == 1)
        {
            await RunWorkerAsync(0).ConfigureAwait(false);
        }
        else
        {
            var workers = new Task[effectiveConcurrency];
            for (var i = 0; i < effectiveConcurrency; i++)
            {
                var idx = i;
                workers[i] = RunWorkerAsync(idx);
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        await RefreshBacklogMetricsAsync(claimFence, ct).ConfigureAwait(false);
        return totalHandled;
    }

    private async Task<int> ProcessOneAsync(
        IRunClaimFence claimFence,
        string instanceId,
        ItemKind kind,
        TimeSpan grace,
        TimeSpan lockTimeout,
        TimeSpan perRunTimeout,
        DateTimeOffset leaseUntil,
        TimeSpan backoffBase,
        TimeSpan backoffMax,
        ConcurrentDictionary<string, byte> excludedIneligible,
        Func<string, Task>? beforeLockForTesting,
        CancellationToken stoppingToken,
        CancellationToken workerCt)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(workerCt);
        runCts.CancelAfter(perRunTimeout);
        var runCt = runCts.Token;

        try
        {
            if (beforeLockForTesting is not null)
                await beforeLockForTesting(instanceId).ConfigureAwait(false);

            await using var scope = scopeFactory.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var store = sp.GetService<IWorkflowInstanceStore>();
            var rawRuntime = sp.GetRequiredService<IWorkflowRuntime>();
            var wrappedRuntime = rawRuntime as DistributedLockingWorkflowRuntime;
            var innerRuntime = wrappedRuntime is not null ? wrappedRuntime.Inner : rawRuntime;
            var localLocks = wrappedRuntime?.LocalLocks ?? sp.GetRequiredService<BrainCellInstanceLocks>();
            var distributedLocks = wrappedRuntime is not null ? wrappedRuntime.DistributedLocks : sp.GetService<IDistributedLockProvider>();
            var bookmarks = sp.GetService<IBookmarkStore>();

            Task<int> RunLockedAsync() => WorkflowInstanceLock.EnterRunAsync(
                distributedLocks,
                localLocks,
                innerRuntime,
                instanceId,
                lockTimeout,
                runCt,
                async run =>
                {
                    var lockCt = run.LockToken;
                    var lease = WorkflowRunClaimContext.CurrentLeaseFor(instanceId);

                    if (run.State is null)
                    {
                        // Instance is confirmed missing: clear pending receipt and deadline columns
                        // without renewing updated_at so the row stops re-entering sweeps and ages out into pruning.
                        if (lease is not null)
                            await claimFence.ClearMissingInstanceClaimAsync(instanceId, lease.Generation, CancellationToken.None).ConfigureAwait(false);
                        return 0;
                    }

                    if (run.ReceiptStatus == StoredReceiptStatus.Done)
                    {
                        if (claimFence is InMemoryRunClaimFence && lease is not null)
                            await claimFence.SyncDueAtAsync(instanceId, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(run.State), CancellationToken.None)
                                .ConfigureAwait(false);
                        return 1;
                    }

                    if (kind == ItemKind.Receipt)
                        return 0;

                    if (run.State.Status != WorkflowStatus.Running || run.State.SubStatus != WorkflowSubStatus.Suspended)
                    {
                        if (lease is not null)
                            await claimFence.SyncDueAtAsync(instanceId, lease.Generation, null, CancellationToken.None).ConfigureAwait(false);
                        return 0;
                    }

                    if (store is not null && SeatErasureKeys.IsBrainInstanceId(run.State.Id))
                    {
                        var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(store, run.State, lockCt).ConfigureAwait(false);
                        if (ancestry.Outcome != ElsaBrainCellBridgeService.AncestryOutcome.Clear)
                            throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);
                    }

                    // Final check uses the run scope's anchored database clock so cell clock skew never fires early.
                    var dbNow = Tamma.Activities.BrainCell.BrainCellRunClock.CurrentUtcNow
                        ?? await claimFence.GetCurrentTimeAsync(lockCt).ConfigureAwait(false);
                    var cutoff = dbNow - grace;
                    var ordered = WorkflowDelayDeadline.OrderedDelayBookmarks(run.State);
                    var dueBookmark = ordered.FirstOrDefault(x => x.ResumeAt <= cutoff);
                    if (dueBookmark.Bookmark is null)
                    {
                        // Self-heal stale due_at column when no open delay bookmark is due.
                        if (lease is not null)
                            await claimFence.SyncDueAtAsync(instanceId, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(run.State), CancellationToken.None)
                                .ConfigureAwait(false);
                        return 0;
                    }

                    if (!ResumeGuard.IsResumable(run.State, dueBookmark.Bookmark.Id))
                        throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);

                    // Delete ONLY the consumed Elsa.Delay bookmark row directly without deserializing
                    // its metadata, leaving all other bookmark rows untouched.
                    if (lease is not null)
                        await claimFence.DeleteBookmarkRowDirectAsync(instanceId, dueBookmark.Bookmark.Id, lease.Generation, lockCt).ConfigureAwait(false);

                    // Fire directly using the bookmark id from the run's own state.
                    await run.Client.RunInstanceAsync(new RunWorkflowInstanceRequest
                    {
                        BookmarkId = dueBookmark.Bookmark.Id,
                    }, lockCt).ConfigureAwait(false);

                    if (claimFence is InMemoryRunClaimFence && lease is not null)
                    {
                        var after = await run.Client.ExportStateAsync(lockCt).ConfigureAwait(false);
                        await claimFence.SyncDueAtAsync(instanceId, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(after), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    return 1;
                },
                claimFence,
                bookmarks: bookmarks,
                brainCellOptions: options,
                readiness: readiness,
                pruneOrphans: false,
                instances: store);

            return await (LockPoolAdmission.For(distributedLocks) is { } admission
                ? admission.RunWithSlotsAsync(1, lockTimeout, runCt, RunLockedAsync)
                : RunLockedAsync()).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await SafeReleaseLeaseAsync(claimFence, instanceId, leaseUntil).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            return 0;
        }
        catch (BrainRunDeferredException deferred) when (deferred.Kind == BrainRunDeferKind.Ineligible)
        {
            excludedIneligible[instanceId] = 0;
            await SafeReleaseLeaseAsync(claimFence, instanceId, leaseUntil).ConfigureAwait(false);
            return 0;
        }
        catch (BrainRunDeferredException deferred) when (deferred.Kind == BrainRunDeferKind.NotReady)
        {
            await SafeReleaseLeaseAsync(claimFence, instanceId, leaseUntil).ConfigureAwait(false);
            return 0;
        }
        catch (StoredClaimBlockedByCancelException)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "cancel_pending", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (BrainRunDeferredException)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "deferred", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (WorkflowInstanceLockBusyException)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "lock_busy", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (TimeoutException)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "storage_timeout", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (RunClaimLostException)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "claim_lost", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            // Per-run timeout or database cancellation while the host is NOT shutting down:
            // back off this run only and keep the sweep running for all others.
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, "run_timeout", backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            await RecordFailureAsync(claimFence, instanceId, leaseUntil, ex.GetType().Name, backoffBase, backoffMax).ConfigureAwait(false);
            return 0;
        }
    }

    private async Task RecordFailureAsync(
        IRunClaimFence claimFence, string instanceId, DateTimeOffset leaseUntil, string reason, TimeSpan backoffBase, TimeSpan backoffMax)
    {
        metrics.TryWarnOncePerHour(logger, instanceId, reason, time.GetUtcNow());
        try
        {
            using var cleanupCts = new CancellationTokenSource(DefaultCleanupTimeout);
            await claimFence.RecordSweepBackoffAsync(instanceId, leaseUntil, backoffBase, backoffMax, cleanupCts.Token)
                .ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task SafeReleaseLeaseAsync(IRunClaimFence claimFence, string instanceId, DateTimeOffset leaseUntil)
    {
        try
        {
            using var cleanupCts = new CancellationTokenSource(DefaultCleanupTimeout);
            await claimFence.ReleaseSweepLeaseAsync(instanceId, leaseUntil, cleanupCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task RefreshBacklogMetricsAsync(IRunClaimFence claimFence, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        try
        {
            var snapshot = await claimFence.GetBacklogSnapshotAsync(ct).ConfigureAwait(false);
            metrics.UpdateBacklog(snapshot, snapshot.AsOf ?? time.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }
}
