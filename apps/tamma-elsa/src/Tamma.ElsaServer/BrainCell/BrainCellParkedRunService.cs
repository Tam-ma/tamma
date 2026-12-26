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

    // Where each sweep starts reading: runs that wait for a person stay in front for as long as it takes.
    private int _scanFrom;
    private int _cancelRunningFrom;
    private int _cancelFinishedFrom;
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

    private async Task ScanPendingCancelsAsync(
        IWorkflowInstanceStore store,
        WorkflowInstanceFilter cancelFilter,
        WorkflowInstanceOrder<DateTimeOffset> order,
        int startFrom,
        Action<int> setCursor,
        HashSet<string> cancelSeen,
        List<string> cancelIds,
        CancellationToken ct)
    {
        int offset = startFrom, end = startFrom + MaxScannedPerSweep;
        setCursor(0);
        for (; offset < end && cancelIds.Count < MaxCandidatesPerSweep; offset += PageSize)
        {
            var page = (await store.SummarizeManyAsync(cancelFilter, PageArgs.FromRange(offset, Math.Min(PageSize, end - offset)), order, ct)
                .ConfigureAwait(false)).Items.Select(s => s.Id).ToList();
            if (page.Count == 0) break;

            var found = await FindPageResilientAsync(store, page, ct).ConfigureAwait(false);
            foreach (var instance in found.OrderBy(i => i.UpdatedAt))
            {
                if (instance.WorkflowState is null
                    || !ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool)
                    || ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) > BrainFlows.BrainEngine.ApiVersion
                    || !ElsaBrainCellBridgeService.IsCancelRequested(instance.WorkflowState))
                    continue;
                if (cancelSeen.Add(instance.Id) && cancelIds.Count < MaxCandidatesPerSweep)
                    cancelIds.Add(instance.Id);
            }
            if (page.Count < PageSize) break;
        }
        if (offset >= end && cancelIds.Count < MaxCandidatesPerSweep) setCursor(end);
    }

    /// <summary>Runs one bounded sweep and returns how many runs were closed (0 when off).</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var idleBefore = IdleBefore(time.GetUtcNow(), options.ParkedRunHours);

        var cancelIds = new List<string>();
        var roots = new List<string>();
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
            var cancelSeen = new HashSet<string>(StringComparer.Ordinal);

            // 1. Select any run (root or directly-marked child) in this pool whose cancel was requested
            //    or half-cancelled, regardless of age, using a rotating cursor per status so older waiting
            //    runs never starve newer cancels.
            await ScanPendingCancelsAsync(
                store, new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Running },
                order, _cancelRunningFrom, v => _cancelRunningFrom = v, cancelSeen, cancelIds, ct).ConfigureAwait(false);
            await ScanPendingCancelsAsync(
                store, new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Finished, WorkflowSubStatus = WorkflowSubStatus.Cancelled },
                order, _cancelFinishedFrom, v => _cancelFinishedFrom = v, cancelSeen, cancelIds, ct).ConfigureAwait(false);

            // 2. Select idle runs parked at a client step past the parked-run deadline.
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
                foreach (var instance in found.OrderBy(i => i.UpdatedAt))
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
                if (page.Count < PageSize) break;
            }
            if (idleOffset >= end && roots.Count < MaxCandidatesPerSweep) _scanFrom = end;
            if (cancelIds.Count == 0 && roots.Count == 0) return 0;
        }

        int closed = 0, failed = 0;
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
