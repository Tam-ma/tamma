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
/// Background cancel-recovery sweep in <b>every</b> enabled pool: finishes runs whose explicit
/// cancellation was interrupted mid-flight (marked with cancel-in-progress or left half-cancelled),
/// and prunes expired claim tombstones.
///
/// <para>Running runs are never ended automatically by age or inactivity: explicit cancellation,
/// flow-defined deadlines, seat erasure, and pool reset remain active.</para>
///
/// <para>Work is bounded with independent database-ordered <c>(UpdatedAt, Id)</c> keyset cursors
/// for running-marked and finished-half-cancelled runs so busy rows never starve later candidates.
/// Logs carry counts and error types only.</para>
/// </summary>
public sealed class BrainCellParkedRunService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellParkedRunService> logger,
    WorkflowSeedReadiness? readiness = null) : BackgroundService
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

    /// <summary>Offset picker for the initial randomized start after a restart (defaults to <see cref="Random.Shared"/>).</summary>
    internal Func<int, int>? InitialOffsetPicker { get; init; }

    private readonly record struct KeysetCursor(DateTimeOffset UpdatedAt, string Id);

    private sealed class SweepCursorState
    {
        public bool Initialized;
        public KeysetCursor? Cursor;
        public KeysetCursor? UpperBound;
        public KeysetCursor? WrapStopAt;
        public bool Wrapped;

        public void ResetRound()
        {
            Cursor = null;
            UpperBound = null;
            WrapStopAt = null;
            Wrapped = false;
        }
    }

    // Keyset (UpdatedAt, Id) cursors for interrupted-cancel recovery so busy rows never starve later candidates.
    private readonly SweepCursorState _cancelRunningCursor = new();
    private readonly SweepCursorState _cancelFinishedCursor = new();

    /// <summary>Every enabled cell, whatever its pool (runs interrupted-cancel recovery; never ends running runs by age).</summary>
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
            "Brain cell cancel-recovery sweep on: sweeping every {SweepMinutes} min.",
            options.RetentionSweepMinutes);

        try
        {
            await using var readyScope = scopeFactory.CreateAsyncScope();
            await StartupSchemaReadiness.WaitAsync(readyScope.ServiceProvider, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(200), time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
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
                logger.LogError("Brain cell cancel-recovery sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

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
                    logger.LogWarning("Brain cell parked-run sweep skipped an unreadable instance ({ErrorType}).",
                        oneEx.GetType().Name);
                }
            }
            return loaded;
        }
    }

    private static int CompareKeyset(DateTimeOffset updatedAt, string id, KeysetCursor cursor)
    {
        var cmp = updatedAt.CompareTo(cursor.UpdatedAt);
        return cmp != 0 ? cmp : string.CompareOrdinal(id, cursor.Id);
    }

    private int PickInitialOffset(int count)
        => count <= 1 ? 0 : (InitialOffsetPicker ?? (n => Random.Shared.Next(n)))(count);

    private async Task<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>> ReadOrderedPageAsync(
        IWorkflowInstanceStore store,
        IRunClaimFence? fence,
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        DateTimeOffset? beforeUpdated,
        KeysetCursor? after,
        KeysetCursor? atMost,
        int take,
        CancellationToken ct)
    {
        if (fence is not null)
        {
            var sqlPage = await fence.ReadOrderedSweepPageAsync(
                status, subStatus, beforeUpdated,
                after is { } c ? (c.UpdatedAt, c.Id) : null,
                atMost is { } u ? (u.UpdatedAt, u.Id) : null,
                take, ct).ConfigureAwait(false);
            if (sqlPage is not null)
                return sqlPage;
        }

        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = status,
            WorkflowSubStatus = subStatus,
            BeforeLastUpdated = beforeUpdated,
        };
        var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
        var summaries = await store.SummarizeManyAsync(filter, order, ct).ConfigureAwait(false);
        return summaries
            .Select(s => (s.Id, UpdatedAt: s.UpdatedAt ?? s.CreatedAt))
            .OrderBy(s => s.UpdatedAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .Where(s => (after is not { } c || CompareKeyset(s.UpdatedAt, s.Id, c) > 0)
                        && (atMost is not { } u || CompareKeyset(s.UpdatedAt, s.Id, u) <= 0))
            .Take(take)
            .ToList();
    }

    private async Task<(KeysetCursor? UpperBound, KeysetCursor? StartAfter)> ReadRoundBoundsAsync(
        IWorkflowInstanceStore store,
        IRunClaimFence? fence,
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        DateTimeOffset? beforeUpdated,
        bool pickRandomStart,
        CancellationToken ct)
    {
        Func<int, int>? picker = pickRandomStart ? PickInitialOffset : null;
        if (fence is not null)
        {
            var (supported, sqlUpper, sqlStart) = await fence.ReadSweepRoundBoundsAsync(
                status, subStatus, beforeUpdated, picker, ct).ConfigureAwait(false);
            if (supported)
                return (
                    sqlUpper is { } u ? new KeysetCursor(u.UpdatedAt, u.Id) : null,
                    sqlStart is { } s ? new KeysetCursor(s.UpdatedAt, s.Id) : null);
        }

        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = status,
            WorkflowSubStatus = subStatus,
            BeforeLastUpdated = beforeUpdated,
        };
        var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
        var ordered = (await store.SummarizeManyAsync(filter, order, ct).ConfigureAwait(false))
            .Select(s => (s.Id, UpdatedAt: s.UpdatedAt ?? s.CreatedAt))
            .OrderBy(s => s.UpdatedAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0) return (null, null);

        var upper = new KeysetCursor(ordered[^1].UpdatedAt, ordered[^1].Id);
        if (!pickRandomStart || ordered.Count <= 1) return (upper, null);

        var startIndex = PickInitialOffset(ordered.Count);
        var startAfter = startIndex <= 0
            ? (KeysetCursor?)null
            : new KeysetCursor(ordered[startIndex - 1].UpdatedAt, ordered[startIndex - 1].Id);
        return (upper, startAfter);
    }

    private async Task<List<string>> ScanOrderedAsync(
        IWorkflowInstanceStore store,
        IRunClaimFence? fence,
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        DateTimeOffset? beforeUpdated,
        SweepCursorState state,
        int quota,
        string phaseLabel,
        Func<WorkflowInstance, string?> selectCandidate,
        HashSet<string> seen,
        CancellationToken ct)
    {
        if (state.UpperBound is null)
        {
            var pickRandomStart = !state.Initialized;
            var (upperBound, startAfter) = await ReadRoundBoundsAsync(
                store, fence, status, subStatus, beforeUpdated, pickRandomStart, ct).ConfigureAwait(false);
            if (upperBound is null)
                return new List<string>();

            state.Initialized = true;
            state.UpperBound = upperBound;
            state.Cursor = startAfter;
            state.WrapStopAt = startAfter;
            state.Wrapped = false;
        }

        var selected = new List<string>();
        var scanned = 0;
        var lastAdvanced = state.Cursor;
        var roundComplete = false;

        while (scanned < MaxScannedPerSweep && selected.Count < quota)
        {
            var ceiling = state.Wrapped ? state.WrapStopAt : state.UpperBound;
            var take = Math.Min(PageSize, MaxScannedPerSweep - scanned);
            var page = await ReadOrderedPageAsync(
                store, fence, status, subStatus, beforeUpdated, lastAdvanced, ceiling, take, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                if (!state.Wrapped && state.WrapStopAt is not null)
                {
                    state.Wrapped = true;
                    lastAdvanced = null;
                    continue;
                }
                roundComplete = true;
                break;
            }

            scanned += page.Count;
            var found = await FindPageResilientAsync(store, page.Select(p => p.Id).ToList(), ct).ConfigureAwait(false);
            var foundById = new Dictionary<string, WorkflowInstance>(found.Count, StringComparer.Ordinal);
            foreach (var inst in found)
                foundById[inst.Id] = inst;

            var reachedEndOfPage = true;
            for (var idx = 0; idx < page.Count; idx++)
            {
                var summary = page[idx];
                lastAdvanced = new KeysetCursor(summary.UpdatedAt, summary.Id);
                if (!foundById.TryGetValue(summary.Id, out var instance))
                    continue;

                try
                {
                    if (selectCandidate(instance) is { } candidateId && seen.Add(candidateId))
                    {
                        selected.Add(candidateId);
                        if (selected.Count >= quota)
                        {
                            reachedEndOfPage = idx == page.Count - 1;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Brain cell parked-run sweep skipped unparseable {Phase} candidate ({ErrorType}).", phaseLabel, ex.GetType().Name);
                }
            }

            // Compare against the round ceiling by exact key equality rather than .NET ordinal ordering
            // so the comparison stays consistent with PostgreSQL's native collation and index order.
            var reachedCeiling = reachedEndOfPage
                && (page.Count < take
                    || (ceiling is { } ceil && lastAdvanced is { } cur
                        && cur.UpdatedAt == ceil.UpdatedAt
                        && string.Equals(cur.Id, ceil.Id, StringComparison.Ordinal)));
            if (reachedCeiling)
            {
                if (!state.Wrapped && state.WrapStopAt is not null)
                {
                    state.Wrapped = true;
                    lastAdvanced = null;
                    if (scanned < MaxScannedPerSweep && selected.Count < quota)
                        continue;
                    break;
                }
                roundComplete = true;
                break;
            }
        }

        // Advance past every tried candidate even when the per-sweep quota is used up;
        // reset the round only once the scan finishes the round's bounded range.
        if (roundComplete)
            state.ResetRound();
        else
            state.Cursor = lastAdvanced;
        return selected;
    }

    /// <summary>Runs one bounded cancel-recovery sweep and returns how many interrupted cancels were finished (0 when off).</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options) || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness)) return 0;
        await using (var readyScope = scopeFactory.CreateAsyncScope())
        {
            if (!StartupSchemaReadiness.IsReady(readyScope.ServiceProvider))
                return 0;
        }

        var cancelSeen = new HashSet<string>(StringComparer.Ordinal);
        var cancelIds = new List<string>();
        int closed = 0, failed = 0;

        // Interrupted-cancel recovery runs with separate per-status shares and database-ordered
        // (UpdatedAt, Id) keyset cursors. Running runs are never closed by age or inactivity.
        var runningQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep / 2);
        var finishedQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep - runningQuota);

        string? SelectCancelCandidate(WorkflowInstance instance)
            => SeatErasureKeys.IsBrainInstanceId(instance.Id)
               && instance.WorkflowState is not null
               && ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool)
               && ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) <= BrainFlows.BrainEngine.ApiVersion
               && ElsaBrainCellBridgeService.IsCancelRequested(instance.WorkflowState)
                ? instance.Id
                : null;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var fence = scope.ServiceProvider.GetService<IRunClaimFence>();
            try
            {
                cancelIds.AddRange(await ScanOrderedAsync(
                    store, fence, WorkflowStatus.Running, subStatus: null, beforeUpdated: null,
                    _cancelRunningCursor, runningQuota, "cancel", SelectCancelCandidate, cancelSeen, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not scan running cancels ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }

            try
            {
                cancelIds.AddRange(await ScanOrderedAsync(
                    store, fence, WorkflowStatus.Finished, WorkflowSubStatus.Cancelled, beforeUpdated: null,
                    _cancelFinishedCursor, finishedQuota, "cancel", SelectCancelCandidate, cancelSeen, ct).ConfigureAwait(false));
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
            catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
            {
                // Run was erased concurrently; treat as gone without failing the sweep.
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not finish a cancel ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }

        if (closed > 0 || failed > 0)
            logger.LogInformation("Brain cell cancel-recovery sweep finished {Closed} interrupted cancel(s); {Failed} failed, left for the next sweep.",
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
