using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Enums;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Closes bridge runs no client came back to, in <b>every</b> pool. A step or fan-in bookmark
/// has no deadline of its own: expiry otherwise comes only when the gateway resumes the run with
/// <c>expired: true</c>, so a client that disappears leaves the instance parked, and the SaaS
/// pool has no retention sweep to remove it.
///
/// <para>Each sweep (every <see cref="BrainCellOptions.RetentionSweepMinutes"/>) finds runs whose
/// root waits at a client step (<c>execute</c> or fan-in) and in which no instance was updated for
/// <see cref="BrainCellOptions.ParkedRunHours"/>. The bridge closes each one under the run's locks
/// (<see cref="ElsaBrainCellBridgeService.ExpireParkedRunAsync"/>): its children end
/// (<c>parent_expired</c>), then the root ends <c>run_expired</c>. A run waiting on a person is
/// never closed here: a question waits until it is answered, or until its own timeout. Neither is a
/// run waiting for a pull request's checks (<c>forge.pr.checks.wait</c>); with <c>deadline_minutes</c> that
/// holds until the deadline, and <see cref="BrainCellOptions.ParkedRunHours"/> then counts from there.</para>
///
/// <para>Work is bounded: at most <see cref="MaxCandidatesPerSweep"/> runs are tried per sweep,
/// oldest first. The store cannot filter on what a run waits for, so the sweep pages through the
/// idle instances (<see cref="PageSize"/> at a time, at most <see cref="MaxScannedPerSweep"/>) and
/// skips those that can never be closed here (a run waiting on a person or for checks). When they fill a sweep,
/// the next one goes on behind them, so they never hide a parked run. A run that fails or is busy is left for the next
/// sweep. Logs carry counts only.</para>
///
/// <para>The cell sees only its own state. A client that keeps a step open for longer than
/// <see cref="BrainCellOptions.ParkedRunHours"/> (for example, an approval prompt on the
/// computer nobody answers) looks parked to the cell, and its run is closed <c>run_expired</c>.</para>
/// </summary>
public sealed class BrainCellParkedRunService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellParkedRunService> logger) : BackgroundService
{
    public const int DefaultMaxCandidatesPerSweep = 500;
    public const int DefaultPageSize = 500;
    public const int DefaultMaxScannedPerSweep = 20_000;

    /// <summary>Most runs tried per sweep.</summary>
    public int MaxCandidatesPerSweep { get; init; } = DefaultMaxCandidatesPerSweep;

    /// <summary>Idle instances read per page.</summary>
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>Most idle instances read per sweep, eligible or not.</summary>
    public int MaxScannedPerSweep { get; init; } = DefaultMaxScannedPerSweep;

    private sealed record ScanCursor(DateTimeOffset UpdatedAt, HashSet<string> SeenAtTimestamp);

    // Keyset cursors so waiting or busy runs at the front never starve later candidates.
    private int _scanFrom;
    private ScanCursor? _cancelRunningCursor;
    private ScanCursor? _cancelFinishedCursor;
    private bool _delayRepairPending = true;

    /// <summary>Every enabled cell, whatever its pool.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    /// <summary>A run with nothing updated strictly before this is parked too long.</summary>
    public static DateTimeOffset IdleBefore(DateTimeOffset now, int parkedRunHours)
    {
        if (parkedRunHours < 1)
            throw new ArgumentOutOfRangeException(nameof(parkedRunHours), "The parked-run deadline must be at least 1 hour.");
        return now - TimeSpan.FromHours(parkedRunHours);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell parked-run deadline on: closing runs parked at a client step for {Hours}h, sweeping every {SweepMinutes} min.",
            options.ParkedRunHours, options.RetentionSweepMinutes);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.RetentionSweepMinutes), time);
        await TryRepairMissingDelayBookmarksAsync(stoppingToken).ConfigureAwait(false);
        if (_delayRepairPending)
        {
            // If scheduling failed at startup (e.g. transient scheduler error), retry shortly
            // without waiting for a restart or a full 30-minute sweep interval.
            try { await Task.Delay(TimeSpan.FromSeconds(5), time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            await TryRepairMissingDelayBookmarksAsync(stoppingToken).ConfigureAwait(false);
        }

        do
        {
            try
            {
                if (_delayRepairPending)
                    await TryRepairMissingDelayBookmarksAsync(stoppingToken).ConfigureAwait(false);
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError("Brain cell parked-run sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private async Task TryRepairMissingDelayBookmarksAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is ElsaBrainCellBridgeService bridge)
            {
                var (_, repairFailed) = await bridge.RepairMissingDelayBookmarksWithStatusAsync(ct).ConfigureAwait(false);
                _delayRepairPending = repairFailed > 0;
            }
            else
            {
                _delayRepairPending = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _delayRepairPending = true;
            logger.LogWarning("Brain cell delay-bookmark repair failed ({ErrorType}); will retry without restart.", ex.GetType().Name);
        }
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// The instance waits on its client (an <c>execute</c> step or a fan-in). A run waiting on a
    /// person or for a pull request's checks, or with no directive, is never closed here, so it is
    /// skipped before it takes a slot.
    /// </summary>
    private static bool IsParkedAtClientStep(WorkflowInstance instance, DateTimeOffset idleBefore)
        => instance.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
           && ElsaBrainCellBridgeService.IsAtClientStep(DesktopStepMailbox.Read(raw))
           && !ElsaBrainCellBridgeService.IsOpenEndedWait(instance.WorkflowState, idleBefore);

    private async Task<List<WorkflowInstance>> FindPageResilientAsync(
        IWorkflowInstanceStore store, IReadOnlyList<string> ids, CancellationToken ct)
    {
        try
        {
            return (await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids.ToList() }, ct).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Brain cell parked-run sweep could not load page of {Count} instance(s) ({ErrorType}); isolating unreadable rows.",
                ids.Count, ex.GetType().Name);
            var loaded = new List<WorkflowInstance>(ids.Count);
            foreach (var id in ids)
            {
                try
                {
                    var one = await store.FindManyAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                    loaded.AddRange(one);
                }
                catch (Exception oneEx) when (oneEx is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Brain cell parked-run sweep skipped unreadable instance {InstanceId} ({ErrorType}).",
                        id, oneEx.GetType().Name);
                }
            }
            return loaded;
        }
    }

    private static bool IsAtOrBeforeCursor(DateTimeOffset updatedAt, string id, ScanCursor cursor)
        => updatedAt < cursor.UpdatedAt
           || (updatedAt == cursor.UpdatedAt && cursor.SeenAtTimestamp.Contains(id));

    private static ScanCursor AdvanceCursor(ScanCursor? current, DateTimeOffset updatedAt, string id)
    {
        if (current is null || updatedAt > current.UpdatedAt)
            return new ScanCursor(updatedAt, new HashSet<string>(StringComparer.Ordinal) { id });
        if (updatedAt == current.UpdatedAt)
        {
            var seen = new HashSet<string>(current.SeenAtTimestamp, StringComparer.Ordinal) { id };
            return new ScanCursor(updatedAt, seen);
        }
        return current;
    }

    private static DateTimeOffset OffMidnightFloor(DateTimeOffset t)
        => t.TimeOfDay == TimeSpan.Zero ? t.AddTicks(-1) : t;

    private async Task<List<string>> ScanPendingCancelsAsync(
        IWorkflowInstanceStore store,
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        ScanCursor? cursor,
        Action<ScanCursor?> setCursor,
        int quota,
        HashSet<string> cancelSeen,
        CancellationToken ct)
    {
        var selected = new List<string>();
        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = status,
            WorkflowSubStatus = subStatus,
        };
        if (cursor is { } from)
        {
            filter.TimestampFilters = new List<TimestampFilter>
            {
                new()
                {
                    Column = nameof(WorkflowInstance.UpdatedAt),
                    Operator = TimestampFilterOperator.GreaterThanOrEqual,
                    Timestamp = OffMidnightFloor(from.UpdatedAt),
                },
            };
        }

        var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
        var scanned = 0;
        var rawOffset = 0;
        var maxRawOffset = Math.Max(MaxScannedPerSweep * 4, PageSize * 4);
        var lastAdvanced = cursor;
        var exhausted = false;

        while (scanned < MaxScannedPerSweep && selected.Count < quota && rawOffset < maxRawOffset)
        {
            var take = PageSize;
            var page = (await store.SummarizeManyAsync(filter, PageArgs.FromRange(rawOffset, take), order, ct)
                .ConfigureAwait(false)).Items.ToList();
            if (page.Count == 0)
            {
                exhausted = true;
                break;
            }

            rawOffset += page.Count;

            var orderedSummaries = page
                .Select(s => (s.Id, At: s.UpdatedAt ?? s.CreatedAt))
                .OrderBy(s => s.At)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList();

            var newSummaries = new List<(string Id, DateTimeOffset At)>(orderedSummaries.Count);
            foreach (var item in orderedSummaries)
            {
                if (lastAdvanced is { } c && IsAtOrBeforeCursor(item.At, item.Id, c))
                    continue;
                newSummaries.Add(item);
            }

            var remaining = MaxScannedPerSweep - scanned;
            var truncatedToScanBudget = newSummaries.Count > remaining;
            var batch = truncatedToScanBudget ? newSummaries.GetRange(0, remaining) : newSummaries;

            if (batch.Count > 0)
            {
                scanned += batch.Count;
                var found = await FindPageResilientAsync(store, batch.Select(b => b.Id).ToList(), ct).ConfigureAwait(false);
                var foundById = new Dictionary<string, WorkflowInstance>(found.Count, StringComparer.Ordinal);
                foreach (var inst in found)
                    foundById[inst.Id] = inst;

                var reachedEndOfBatch = true;
                for (var idx = 0; idx < batch.Count; idx++)
                {
                    var summary = batch[idx];
                    lastAdvanced = AdvanceCursor(lastAdvanced, summary.At, summary.Id);
                    if (!foundById.TryGetValue(summary.Id, out var instance))
                        continue;

                    try
                    {
                        if (instance.WorkflowState is null
                            || !ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool)
                            || ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) > BrainFlows.BrainEngine.ApiVersion
                            || !ElsaBrainCellBridgeService.IsCancelRequested(instance.WorkflowState))
                        {
                            continue;
                        }

                        if (cancelSeen.Add(instance.Id))
                        {
                            selected.Add(instance.Id);
                            if (selected.Count >= quota)
                            {
                                reachedEndOfBatch = idx == batch.Count - 1;
                                break;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        logger.LogWarning("Brain cell parked-run sweep skipped unparseable cancel candidate ({ErrorType}).", ex.GetType().Name);
                    }
                }

                if (selected.Count >= quota)
                {
                    if (reachedEndOfBatch && !truncatedToScanBudget && page.Count < take)
                        exhausted = true;
                    break;
                }
            }

            if (!truncatedToScanBudget && page.Count < take)
            {
                exhausted = true;
                break;
            }
        }

        if (rawOffset >= maxRawOffset && scanned == 0)
            exhausted = true;

        // Advance past every candidate tried even when the per-sweep quota was reached;
        // wrap to the start only once the scan reaches the end of the store.
        setCursor(exhausted ? null : lastAdvanced);
        return selected;
    }

    /// <summary>Runs one bounded sweep and returns how many runs were closed (0 when off).</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var idleBefore = IdleBefore(time.GetUtcNow(), options.ParkedRunHours);

        var cancelSeen = new HashSet<string>(StringComparer.Ordinal);
        var cancelIds = new List<string>();
        int closed = 0, failed = 0;

        // 1. Cancel recovery runs independently of idle selection, with separate per-status shares
        //    and keyset (UpdatedAt, Id) cursors so running marks and finished half-cancellations
        //    never starve each other or get stuck behind busy candidates.
        var runningQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep / 2);
        var finishedQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep - runningQuota);

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            try
            {
                cancelIds.AddRange(await ScanPendingCancelsAsync(
                    store, WorkflowStatus.Running, subStatus: null,
                    _cancelRunningCursor, c => _cancelRunningCursor = c,
                    runningQuota, cancelSeen, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not scan running cancels ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }

            try
            {
                cancelIds.AddRange(await ScanPendingCancelsAsync(
                    store, WorkflowStatus.Finished, WorkflowSubStatus.Cancelled,
                    _cancelFinishedCursor, c => _cancelFinishedCursor = c,
                    finishedQuota, cancelSeen, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not scan finished half-cancellations ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            failed++;
            logger.LogWarning("Brain cell parked-run cancel scan failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
        }

        foreach (var instanceId in cancelIds)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is not ElsaBrainCellBridgeService bridge)
                    return closed;
                if (await bridge.FinishInterruptedCancelAsync(instanceId, ct).ConfigureAwait(false))
                    closed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not finish a cancel ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }

        // 2. Idle selection and expiry run independently so a failure here never stops cancel recovery.
        var roots = new List<string>();
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
            var filter = new WorkflowInstanceFilter
            {
                WorkflowStatus = WorkflowStatus.Running,
                BeforeLastUpdated = idleBefore,
            };
            var seen = new HashSet<string>(cancelSeen, StringComparer.Ordinal);
            int idleOffset = _scanFrom, end = _scanFrom + MaxScannedPerSweep;
            _scanFrom = 0;
            for (; idleOffset < end && roots.Count < MaxCandidatesPerSweep; idleOffset += PageSize)
            {
                var page = (await store.SummarizeManyAsync(filter, PageArgs.FromRange(idleOffset, Math.Min(PageSize, end - idleOffset)), order, ct)
                    .ConfigureAwait(false)).Items.Select(s => s.Id).ToList();
                if (page.Count == 0) break;

                // Only an instance parked at a client step can make its run closeable; a child
                // groups under its root, which decides for the whole run.
                var found = await FindPageResilientAsync(store, page, ct).ConfigureAwait(false);
                foreach (var instance in found.OrderBy(i => i.UpdatedAt).ThenBy(i => i.Id, StringComparer.Ordinal))
                {
                    try
                    {
                        if (instance.WorkflowState is null
                            || !ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool)
                            || !IsParkedAtClientStep(instance, idleBefore))
                            continue;
                        // A run pinned to a flow version this cell cannot run waits for a newer cell, untouched.
                        if (ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) > BrainFlows.BrainEngine.ApiVersion) continue;
                        var rootId = string.IsNullOrEmpty(instance.ParentWorkflowInstanceId) ? instance.Id : instance.ParentWorkflowInstanceId;
                        if (seen.Add(rootId) && roots.Count < MaxCandidatesPerSweep) roots.Add(rootId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        logger.LogWarning("Brain cell parked-run sweep skipped unparseable idle candidate ({ErrorType}).", ex.GetType().Name);
                    }
                }
                if (page.Count < PageSize) break;
            }
            if (idleOffset >= end && roots.Count < MaxCandidatesPerSweep) _scanFrom = end;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            failed++;
            logger.LogWarning("Brain cell parked-run idle selection failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
        }

        foreach (var rootId in roots)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is not ElsaBrainCellBridgeService bridge)
                    return closed;
                if (await bridge.ExpireParkedRunAsync(rootId, idleBefore, ct).ConfigureAwait(false))
                    closed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not close a run ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }

        if (closed > 0 || failed > 0)
            logger.LogInformation("Brain cell parked-run sweep closed {Closed} run(s) run_expired; {Failed} failed, left for the next sweep.",
                closed, failed);

        try
        {
            await using var pruneScope = scopeFactory.CreateAsyncScope();
            if (pruneScope.ServiceProvider.GetService<IRunClaimFence>() is { } claimFence)
                await claimFence.PruneExpiredTombstonesAsync(
                    time.GetUtcNow() - PostgresRunClaimFence.DefaultTombstoneRetention, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Brain cell parked-run sweep could not prune expired claim tombstones ({ErrorType}).", ex.GetType().Name);
        }

        return closed;
    }
}
