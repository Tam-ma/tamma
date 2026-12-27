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

    /// <summary>Offset picker for the initial randomized start after a restart (defaults to <see cref="Random.Shared"/>).</summary>
    internal Func<int, int>? InitialOffsetPicker { get; init; }

    /// <summary>Optional test hook invoked after the first sweep in <see cref="ExecuteAsync"/> completes.</summary>
    internal Action? AfterFirstSweepForTesting { get; set; }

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

    // Where the next idle sweep starts reading: runs that wait for a person stay in front for as long as it takes.
    private int _scanFrom;
    // Keyset (UpdatedAt, Id) cursors for the separate cancel recovery phase.
    private readonly SweepCursorState _cancelRunningCursor = new();
    private readonly SweepCursorState _cancelFinishedCursor = new();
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

        var firstSweepSignaled = false;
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
            finally
            {
                if (!firstSweepSignaled)
                {
                    firstSweepSignaled = true;
                    AfterFirstSweepForTesting?.Invoke();
                }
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

    private async Task LogUnreadableIdlePageAsync(
        IWorkflowInstanceStore store, IReadOnlyList<string> page, Exception pageError, CancellationToken ct)
    {
        var logged = false;
        foreach (var id in page)
        {
            try
            {
                var one = (await store.FindManyAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false)).FirstOrDefault();
                if (one is not null && (one.WorkflowState is null
                    || one.WorkflowState.Properties is null
                    || (!string.IsNullOrEmpty(one.WorkflowState.Id)
                        && !string.Equals(one.WorkflowState.Id, one.Id, StringComparison.Ordinal))))
                {
                    var kind = one.WorkflowState is null ? "NullWorkflowState"
                        : one.WorkflowState.Properties is null ? "NullWorkflowProperties"
                        : "MismatchedWorkflowStateId";
                    logger.LogWarning(
                        "Brain cell parked-run idle sweep stopped on unreadable instance {InstanceId} ({ErrorType}); closing nothing from this idle pass.",
                        id, kind);
                    logged = true;
                    break;
                }
            }
            catch (Exception oneEx) when (oneEx is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Brain cell parked-run idle sweep stopped on unreadable instance {InstanceId} ({ErrorType}); closing nothing from this idle pass.",
                    id, oneEx.GetType().Name);
                logged = true;
                break;
            }
        }
        if (!logged)
        {
            logger.LogWarning(
                "Brain cell parked-run idle sweep stopped on unreadable page ({ErrorType}); closing nothing from this idle pass.",
                pageError.GetType().Name);
        }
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
                    logger.LogWarning("Brain cell parked-run sweep skipped unreadable instance {InstanceId} ({ErrorType}).",
                        id, oneEx.GetType().Name);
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
                    logger.LogWarning("Brain cell parked-run sweep skipped unparseable {Phase} candidate {InstanceId} ({ErrorType}).",
                        phaseLabel, summary.Id, ex.GetType().Name);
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

    /// <summary>Runs one bounded sweep and returns how many runs were closed (0 when off).</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var idleBefore = IdleBefore(time.GetUtcNow(), options.ParkedRunHours);

        int closed = 0, failed = 0;

        // 1. Idle selection runs FIRST on the pre-recovery store state, matching 7b9904a13:
        //    oldest first, offset paging, bounded scan and candidate limits with continuation.
        //    An unreadable page or candidate stops ONLY this idle pass (closing nothing from it)
        //    and logs a warning with failure kind and instance id only.
        var roots = new List<string>();
        var idleSelectionFailed = false;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var filter = new WorkflowInstanceFilter
            {
                WorkflowStatus = WorkflowStatus.Running,
                BeforeLastUpdated = idleBefore,
            };
            var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int offset = _scanFrom, end = _scanFrom + MaxScannedPerSweep;
            _scanFrom = 0;
            for (; offset < end && roots.Count < MaxCandidatesPerSweep; offset += PageSize)
            {
                var page = (await store.SummarizeManyAsync(filter, PageArgs.FromRange(offset, Math.Min(PageSize, end - offset)), order, ct)
                    .ConfigureAwait(false)).Items.Select(s => s.Id).ToList();
                if (page.Count == 0) break;

                List<WorkflowInstance> found;
                try
                {
                    found = (await store.FindManyAsync(new WorkflowInstanceFilter { Ids = page }, ct).ConfigureAwait(false)).ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    await LogUnreadableIdlePageAsync(store, page, ex, ct).ConfigureAwait(false);
                    idleSelectionFailed = true;
                    break;
                }

                // Only an instance parked at a client step can make its run closeable; a child
                // groups under its root, which decides for the whole run.
                foreach (var instance in found.OrderBy(i => i.UpdatedAt))
                {
                    if (instance.WorkflowState is null
                        || instance.WorkflowState.Properties is null
                        || (!string.IsNullOrEmpty(instance.WorkflowState.Id)
                            && !string.Equals(instance.WorkflowState.Id, instance.Id, StringComparison.Ordinal)))
                    {
                        var kind = instance.WorkflowState is null ? "NullWorkflowState"
                            : instance.WorkflowState.Properties is null ? "NullWorkflowProperties"
                            : "MismatchedWorkflowStateId";
                        logger.LogWarning(
                            "Brain cell parked-run idle sweep stopped on unreadable instance {InstanceId} ({ErrorType}); closing nothing from this idle pass.",
                            instance.Id, kind);
                        idleSelectionFailed = true;
                        break;
                    }

                    bool eligible;
                    try
                    {
                        if (!ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool))
                        {
                            eligible = false;
                        }
                        else
                        {
                            var (readable, failureKind) = ElsaBrainCellBridgeService.CheckDirectiveAndStepReadability(instance.WorkflowState);
                            if (!readable)
                            {
                                logger.LogWarning(
                                    "Brain cell parked-run idle sweep stopped on unreadable instance {InstanceId} ({ErrorType}); closing nothing from this idle pass.",
                                    instance.Id, failureKind ?? "UnreadableDirective");
                                idleSelectionFailed = true;
                                break;
                            }
                            eligible = IsParkedAtClientStep(instance, idleBefore)
                                       && ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) <= BrainFlows.BrainEngine.ApiVersion;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            "Brain cell parked-run idle sweep stopped on unreadable instance {InstanceId} ({ErrorType}); closing nothing from this idle pass.",
                            instance.Id, ex.GetType().Name);
                        idleSelectionFailed = true;
                        break;
                    }

                    if (!eligible) continue;
                    var rootId = string.IsNullOrEmpty(instance.ParentWorkflowInstanceId) ? instance.Id : instance.ParentWorkflowInstanceId;
                    if (seen.Add(rootId) && roots.Count < MaxCandidatesPerSweep) roots.Add(rootId);
                }
                if (idleSelectionFailed) break;
                if (page.Count < PageSize) break;
            }
            if (!idleSelectionFailed && offset >= end && roots.Count < MaxCandidatesPerSweep) _scanFrom = end;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            idleSelectionFailed = true;
            logger.LogWarning("Brain cell parked-run idle selection failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
        }

        if (idleSelectionFailed)
        {
            failed++;
            roots.Clear();
        }

        // 2. Separate person-cancel recovery (plus completing missing end records of already
        //    Finished/Cancelled instances with a known PropEndingReason) runs independently
        //    AFTER idle selection, so it cannot shift idle selection slots and an aborted idle
        //    pass never stops cancel recovery.
        var cancelSeen = new HashSet<string>(StringComparer.Ordinal);
        var cancelIds = new List<string>();
        var halfEndedIds = new List<string>();
        var runningQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep / 2);
        var finishedQuota = MaxCandidatesPerSweep <= 1 ? 1 : Math.Max(1, MaxCandidatesPerSweep - runningQuota);

        string? SelectPersonCancelOrHalfEnded(WorkflowInstance instance)
        {
            if (instance.WorkflowState is null
                || !ElsaBrainCellBridgeService.IsRunOf(instance.WorkflowState, options.Pool)
                || ElsaBrainCellBridgeService.RequiresEngineOf(instance.WorkflowState) > BrainFlows.BrainEngine.ApiVersion)
                return null;
            if (ElsaBrainCellBridgeService.HasUnknownMarker(instance.WorkflowState, out var unknownKind))
            {
                logger.LogWarning(
                    "Brain cell parked-run recovery skipped instance {InstanceId} with unknown marker ({ErrorType}); leaving untouched.",
                    instance.Id, unknownKind);
                return null;
            }
            if (ElsaBrainCellBridgeService.IsPersonCancelCandidate(instance.WorkflowState))
                return instance.Id;
            if (ElsaBrainCellBridgeService.IsPendingHalfEndedRecord(instance.WorkflowState))
            {
                halfEndedIds.Add(instance.Id);
                return null;
            }
            return null;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var fence = scope.ServiceProvider.GetService<IRunClaimFence>();
            try
            {
                cancelIds.AddRange(await ScanOrderedAsync(
                    store, fence, WorkflowStatus.Running, subStatus: null, beforeUpdated: null,
                    _cancelRunningCursor, runningQuota, "cancel", SelectPersonCancelOrHalfEnded, cancelSeen, ct).ConfigureAwait(false));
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
                    _cancelFinishedCursor, finishedQuota, "cancel", SelectPersonCancelOrHalfEnded, cancelSeen, ct).ConfigureAwait(false));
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
                logger.LogWarning("Brain cell parked-run sweep could not finish cancel for {InstanceId} ({ErrorType}); retrying next sweep.",
                    instanceId, ex.GetType().Name);
            }
        }

        foreach (var instanceId in halfEndedIds.Distinct(StringComparer.Ordinal))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is not ElsaBrainCellBridgeService bridge)
                    return closed;
                if (await bridge.FinishHalfEndedRecordOnlyAsync(instanceId, ct).ConfigureAwait(false))
                    closed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not write missing end record for {InstanceId} ({ErrorType}); retrying next sweep.",
                    instanceId, ex.GetType().Name);
            }
        }

        // 3. Expire ONLY the idle roots selected in Phase 1 (a root already finished by Phase 2
        //    or spared by the guard returns false without freeing a slot for another run).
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
                logger.LogWarning("Brain cell parked-run sweep could not close run {InstanceId} ({ErrorType}); retrying next sweep.",
                    rootId, ex.GetType().Name);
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
