using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.State;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Per-phase ring cursor state. Starts each cell at a distinct deterministic keyspace pivot derived
/// from its <c>CellId</c>, captures the current highest id at the start of each pass, and wraps once
/// that high-water mark is reached so newly inserted ids do not starve earlier entries.
/// </summary>
internal sealed class PhaseRingCursor(string? startPivot)
{
    public string? StartPivot { get; } = startPivot;
    public string? Cursor { get; set; }
    public string? HighWater { get; set; }
    public bool ActivePass { get; set; }
    public bool Wrapped { get; set; }

    public void BeginPass(string? highWater)
    {
        ActivePass = true;
        HighWater = highWater;
        if (string.IsNullOrEmpty(StartPivot)
            || highWater is null
            || string.CompareOrdinal(StartPivot, highWater) >= 0)
        {
            Cursor = null;
            Wrapped = true;
        }
        else
        {
            Cursor = StartPivot;
            Wrapped = false;
        }
    }

    public string? CurrentUpperBound()
    {
        if (!Wrapped || string.IsNullOrEmpty(StartPivot))
            return HighWater;
        if (HighWater is null)
            return StartPivot;
        return string.CompareOrdinal(StartPivot, HighWater) < 0 ? StartPivot : HighWater;
    }

    /// <summary>Advances after exhausting a page; returns true when the full ring pass is complete.</summary>
    public bool AdvanceOnPageExhausted()
    {
        if (!Wrapped && !string.IsNullOrEmpty(StartPivot))
        {
            Wrapped = true;
            Cursor = null;
            return false;
        }
        ActivePass = false;
        HighWater = null;
        Cursor = null;
        Wrapped = false;
        return true;
    }
}

/// <summary>Moving keyset cursors preserved across sweeps for the three reconciliation phases.</summary>
internal sealed class BrainCellTakeoverCursors
{
    public PhaseRingCursor PendingClaims { get; }
    public PhaseRingCursor DelayBookmarks { get; }
    public PhaseRingCursor MissingDelayRuns { get; }

    public BrainCellTakeoverCursors(string? cellId = null)
    {
        var pivot = ComputePivot(cellId);
        PendingClaims = new PhaseRingCursor(pivot);
        DelayBookmarks = new PhaseRingCursor(pivot);
        MissingDelayRuns = new PhaseRingCursor(pivot);
    }

    /// <summary>Maps a cell id deterministically to a single hex nibble (<c>"0".."f"</c>).</summary>
    internal static string? ComputePivot(string? cellId)
    {
        if (string.IsNullOrWhiteSpace(cellId)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(cellId));
        var nibble = hash[0] & 0x0F;
        return nibble == 0 ? null : nibble.ToString("x", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Bounded, cursor-advancing reconciliation across three isolated phases:
/// <list type="number">
///   <item>Pending accepted stored bookmark claims in <see cref="IRunClaimFence"/>. Finishing a
///     child's pending claim advances the child itself; its parent advances on the client's next
///     <c>/continue</c>.</item>
///   <item>Overdue <c>Elsa.Delay</c> bookmark rows (retry pauses and person-wait deadlines),
///     keyset-paged by stable <c>Id</c>.</item>
///   <item>Suspended runs whose <c>Elsa.Delay</c> bookmark row is absent, keyset-paged by instance
///     <c>Id</c> using lightweight id-only bookmark checks.</item>
/// </list>
///
/// <para>Every candidate checks pool, engine version, and readability (<see cref="ElsaBrainCellBridgeService.CheckUnreadablePending"/>)
/// under the advisory lock BEFORE acquiring the durable claim, and checks
/// <see cref="StoredClaimFinisher"/> / <see cref="ResumeGuard.IsResumable"/> before mutating.
/// A deferred pending answer blocks restoring, arming, or firing any deadline on that run.</para>
/// </summary>
internal sealed class BrainCellTakeover
{
    private const int DelayPageSize = 500;
    private const int InstancePageSize = 200;
    private const int PendingClaimPageSize = 200;

    private readonly IWorkflowRuntime _runtime;
    private readonly IBookmarkStore _bookmarks;
    private readonly IWorkflowInstanceStore _instances;
    private readonly BrainCellOptions _options;
    private readonly TimeProvider _time;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks _localLocks;
    private readonly IRunClaimFence? _claimFence;
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly IDbContextFactory<RuntimeElsaDbContext>? _runtimeDbFactory;
    private readonly IDbContextFactory<ManagementElsaDbContext>? _managementDbFactory;
    private readonly ILogger _logger;

    private sealed record DelayRowCandidate(string Id, string WorkflowInstanceId, DateTimeOffset? ResumeAt);

    public BrainCellTakeover(IServiceProvider sp, ILogger logger)
    {
        var rawRuntime = sp.GetRequiredService<IWorkflowRuntime>();
        var wrappedRuntime = rawRuntime as DistributedLockingWorkflowRuntime;
        _runtime = wrappedRuntime is not null ? wrappedRuntime.Inner : rawRuntime;
        _bookmarks = sp.GetRequiredService<IBookmarkStore>();
        _instances = sp.GetRequiredService<IWorkflowInstanceStore>();
        _options = sp.GetRequiredService<BrainCellOptions>();
        _time = sp.GetService<TimeProvider>() ?? TimeProvider.System;
        _localLocks = wrappedRuntime?.LocalLocks ?? sp.GetRequiredService<BrainCellInstanceLocks>();
        _distributedLocks = wrappedRuntime is not null ? wrappedRuntime.DistributedLocks : sp.GetService<IDistributedLockProvider>();
        _claimFence = sp.GetService<IRunClaimFence>();
        _workflowScheduler = sp.GetService<IWorkflowScheduler>();
        _runtimeDbFactory = sp.GetService<IDbContextFactory<RuntimeElsaDbContext>>();
        _managementDbFactory = sp.GetService<IDbContextFactory<ManagementElsaDbContext>>();
        _logger = logger;
    }

    public async Task<int> SweepOnceAsync(
        BrainCellTakeoverCursors cursors,
        TimeSpan overdueGrace,
        int maxPerSweep,
        TimeSpan phaseTimeBudget,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting = null)
    {
        if (!_options.Enabled || maxPerSweep <= 0)
            return 0;

        var grace = overdueGrace < TimeSpan.Zero ? TimeSpan.Zero : overdueGrace;
        var budget = phaseTimeBudget > TimeSpan.Zero ? phaseTimeBudget : BrainCellOverdueTimerService.DefaultPhaseTimeBudget;
        var total = 0;

        // Isolate each phase so a failure in one never stops the other two.
        try
        {
            total += await SweepPendingClaimsAsync(cursors.PendingClaims, grace, maxPerSweep, budget, lockTimeout, ct, beforeLockForTesting)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Brain cell pending-claim sweep failed ({Error}); continuing other phases", ex.GetType().Name);
        }

        if (_workflowScheduler is not null)
        {
            try
            {
                total += await SweepOverdueDelayRowsAsync(cursors.DelayBookmarks, grace, maxPerSweep, budget, lockTimeout, ct, beforeLockForTesting)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell overdue-delay sweep failed ({Error}); continuing other phases", ex.GetType().Name);
            }

            try
            {
                total += await SweepMissingDelayRowsAsync(cursors.MissingDelayRuns, maxPerSweep, budget, lockTimeout, ct, beforeLockForTesting)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell missing-delay sweep failed ({Error}); retrying next sweep", ex.GetType().Name);
            }
        }

        return total;
    }

    /// <summary>
    /// Single hook for checking whether cancellation has been requested for this run or an ancestor
    /// and finishing that cancel before advancing or arming timers.
    /// </summary>
    private static Task<bool> TryFinishRequestedCancelAsync(WorkflowState state, CancellationToken ct)
        => Task.FromResult(false);

    // ── Phase 1: Pending stored claims ──────────────────────────────────

    private async Task<int> SweepPendingClaimsAsync(
        PhaseRingCursor ring,
        TimeSpan grace,
        int maxPerSweep,
        TimeSpan phaseBudget,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        if (_claimFence is null || !_claimFence.IsReady)
            return 0;

        var deadline = _time.GetUtcNow() + phaseBudget;
        if (!ring.ActivePass)
        {
            var high = await _claimFence.FindMaxPendingClaimInstanceIdAsync(ct).ConfigureAwait(false);
            if (high is null) return 0;
            ring.BeginPass(high);
        }

        var pageSize = Math.Min(PendingClaimPageSize, Math.Max(maxPerSweep, 1));
        var finished = 0;

        while (finished < maxPerSweep && _time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var cutoff = _time.GetUtcNow() - grace;
            var upper = ring.CurrentUpperBound();
            var page = await _claimFence.FindPendingClaimsAsync(ring.Cursor, cutoff, pageSize, ct, upper)
                .ConfigureAwait(false);

            if (page.Count == 0)
            {
                if (ring.AdvanceOnPageExhausted()) break;
                continue;
            }

            var completedPage = true;
            foreach (var instanceId in page)
            {
                if (finished >= maxPerSweep || _time.GetUtcNow() >= deadline)
                {
                    completedPage = false;
                    break;
                }
                ct.ThrowIfCancellationRequested();
                ring.Cursor = instanceId;

                try
                {
                    if (beforeLockForTesting is not null)
                        await beforeLockForTesting(instanceId).ConfigureAwait(false);

                    var didFinish = await WorkflowInstanceLock.RunIfEligibleAsync(
                        _distributedLocks,
                        _localLocks,
                        WorkflowInstanceLock.KeyForInstance(instanceId),
                        lockTimeout,
                        ct,
                        preCheckBeforeClaim: async lockCt =>
                        {
                            var pre = await TryExportStateAsync(instanceId, lockCt).ConfigureAwait(false);
                            if (pre is null || pre.Status == WorkflowStatus.Finished || !IsEligibleAndReadable(pre))
                                return (false, false);
                            return (true, false);
                        },
                        action: async lockCt =>
                        {
                            var client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
                            var fresh = await TryExportStateAsync(client, lockCt).ConfigureAwait(false);
                            if (fresh is null || fresh.Status == WorkflowStatus.Finished || !IsEligibleAndReadable(fresh))
                                return false;

                            if (await TryFinishRequestedCancelAsync(fresh, lockCt).ConfigureAwait(false))
                                return true;

                            var finish = await StoredClaimFinisher.FinishIfPendingAsync(
                                client, fresh, bookmarks: null, lockCt, pruneOrphans: false).ConfigureAwait(false);
                            return finish.Status == StoredClaimFinishStatus.Consumed;
                        },
                        _claimFence).ConfigureAwait(false);

                    if (didFinish) finished++;
                }
                catch (TimeoutException)
                {
                    _logger.LogDebug("Pending-claim sweep skipped busy instance {InstanceId} (lock timeout)", instanceId);
                }
                catch (RunClaimLostException)
                {
                    _logger.LogDebug("Pending-claim sweep skipped instance {InstanceId} (claim changed)", instanceId);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug("Pending-claim sweep skipped instance {InstanceId} (lock lost)", instanceId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Pending-claim sweep error for instance {InstanceId} ({Error})",
                        instanceId, ex.GetType().Name);
                }
            }

            if (completedPage && page.Count < pageSize && ring.AdvanceOnPageExhausted())
                break;
        }

        if (finished > 0)
            _logger.LogInformation("Brain cell reconciled {Count} pending stored claim(s)", finished);
        return finished;
    }

    // ── Phase 2: Overdue Elsa.Delay bookmark rows ───────────────────────

    private async Task<int> SweepOverdueDelayRowsAsync(
        PhaseRingCursor ring,
        TimeSpan grace,
        int maxPerSweep,
        TimeSpan phaseBudget,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        var deadline = _time.GetUtcNow() + phaseBudget;
        if (!ring.ActivePass)
        {
            var high = await FetchMaxDelayBookmarkIdAsync(ct).ConfigureAwait(false);
            if (high is null) return 0;
            ring.BeginPass(high);
        }

        var pageSize = Math.Min(DelayPageSize, Math.Max(maxPerSweep * 4, 16));
        var takenOver = 0;

        while (takenOver < maxPerSweep && _time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var upper = ring.CurrentUpperBound();
            var page = await FetchDelayBookmarkPageAsync(ring.Cursor, upper, pageSize, ct).ConfigureAwait(false);

            if (page.Count == 0)
            {
                if (ring.AdvanceOnPageExhausted()) break;
                continue;
            }

            var cutoff = _time.GetUtcNow() - grace;
            var completedPage = true;
            var index = 0;

            while (index < page.Count)
            {
                if (takenOver >= maxPerSweep || _time.GetUtcNow() >= deadline)
                {
                    completedPage = false;
                    break;
                }
                ct.ThrowIfCancellationRequested();

                var row = page[index++];
                ring.Cursor = row.Id;

                if (row.ResumeAt is not { } storedResumeAt || storedResumeAt > cutoff)
                    continue;

                var instanceId = row.WorkflowInstanceId;
                var group = new List<DelayRowCandidate> { row };
                while (index < page.Count
                       && string.Equals(page[index].WorkflowInstanceId, instanceId, StringComparison.Ordinal))
                {
                    var next = page[index++];
                    ring.Cursor = next.Id;
                    if (next.ResumeAt is { } nextAt && nextAt <= cutoff)
                        group.Add(next);
                }

                var remainingBudget = maxPerSweep - takenOver;
                try
                {
                    if (beforeLockForTesting is not null)
                        await beforeLockForTesting(instanceId).ConfigureAwait(false);

                    var armed = await WorkflowInstanceLock.RunIfEligibleAsync(
                        _distributedLocks,
                        _localLocks,
                        WorkflowInstanceLock.KeyForInstance(instanceId),
                        lockTimeout,
                        ct,
                        preCheckBeforeClaim: async lockCt =>
                        {
                            var pre = await TryExportStateAsync(instanceId, lockCt).ConfigureAwait(false);
                            if (pre is null
                                || pre.Status != WorkflowStatus.Running
                                || pre.SubStatus != WorkflowSubStatus.Suspended
                                || !IsEligibleAndReadable(pre))
                            {
                                return (false, 0);
                            }
                            return (true, 0);
                        },
                        action: async lockCt =>
                        {
                            var client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
                            var fresh = await TryExportStateAsync(client, lockCt).ConfigureAwait(false);
                            if (fresh is null
                                || fresh.Status != WorkflowStatus.Running
                                || fresh.SubStatus != WorkflowSubStatus.Suspended
                                || !IsEligibleAndReadable(fresh))
                            {
                                return 0;
                            }

                            if (await TryFinishRequestedCancelAsync(fresh, lockCt).ConfigureAwait(false))
                                return 0;

                            // Finish any accepted stored claim first; if deferred, block all deadlines for this run.
                            var finish = await StoredClaimFinisher.FinishIfPendingAsync(
                                client, fresh, bookmarks: null, lockCt, pruneOrphans: false).ConfigureAwait(false);
                            if (finish.Status == StoredClaimFinishStatus.Deferred)
                                return 0;
                            fresh = finish.State;

                            if (fresh.Status != WorkflowStatus.Running
                                || fresh.SubStatus != WorkflowSubStatus.Suspended
                                || !IsEligibleAndReadable(fresh))
                            {
                                return 0;
                            }

                            var directive = DesktopStepMailbox.Read(
                                fresh.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var rawDir) ? rawDir : null);
                            var nowUnderLock = _time.GetUtcNow();
                            var armedHere = 0;

                            foreach (var candidate in group)
                            {
                                if (armedHere >= remainingBudget)
                                {
                                    completedPage = false;
                                    break;
                                }
                                ring.Cursor = candidate.Id;

                                var liveBm = fresh.Bookmarks.FirstOrDefault(b =>
                                    string.Equals(b.Id, candidate.Id, StringComparison.Ordinal)
                                    && string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal));
                                if (liveBm is null || !ResumeGuard.IsResumable(fresh, liveBm.Id))
                                    continue;

                                if (!await DelayBookmarkExistsAsync(candidate.Id, lockCt).ConfigureAwait(false))
                                    continue;

                                var effectiveResumeAt = TryReadDelayResumeAt(liveBm.Payload)
                                    ?? candidate.ResumeAt
                                    ?? (directive?.ExpiresAtMs is > 0
                                        ? DateTimeOffset.FromUnixTimeMilliseconds(directive.ExpiresAtMs.Value)
                                        : directive?.RetryAtMs is > 0
                                            ? DateTimeOffset.FromUnixTimeMilliseconds(directive.RetryAtMs.Value)
                                            : (DateTimeOffset?)null);

                                if (effectiveResumeAt is null || effectiveResumeAt.Value > nowUnderLock - grace)
                                    continue;

                                await _workflowScheduler!.ScheduleAtAsync(
                                    $"tamma-delay-takeover:{fresh.Id}:{liveBm.Id}",
                                    new ScheduleExistingWorkflowInstanceRequest
                                    {
                                        WorkflowInstanceId = fresh.Id,
                                        BookmarkId = liveBm.Id,
                                    },
                                    effectiveResumeAt.Value,
                                    lockCt).ConfigureAwait(false);
                                armedHere++;
                            }

                            return armedHere;
                        },
                        _claimFence).ConfigureAwait(false);

                    takenOver += armed;
                }
                catch (TimeoutException)
                {
                    _logger.LogDebug("Overdue-delay sweep skipped busy instance {InstanceId} (lock timeout)", instanceId);
                }
                catch (RunClaimLostException)
                {
                    _logger.LogDebug("Overdue-delay sweep skipped instance {InstanceId} (claim changed)", instanceId);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug("Overdue-delay sweep skipped instance {InstanceId} (lock lost)", instanceId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Overdue-delay sweep error for instance {InstanceId} ({Error})",
                        instanceId, ex.GetType().Name);
                }
            }

            if (completedPage && page.Count < pageSize && ring.AdvanceOnPageExhausted())
                break;
        }

        if (takenOver > 0)
            _logger.LogInformation("Brain cell scheduled {Count} overdue Elsa.Delay timer(s)", takenOver);
        return takenOver;
    }

    // ── Phase 3: Suspended runs missing their Elsa.Delay bookmark row ───

    private async Task<int> SweepMissingDelayRowsAsync(
        PhaseRingCursor ring,
        int maxPerSweep,
        TimeSpan phaseBudget,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        var deadline = _time.GetUtcNow() + phaseBudget;
        if (!ring.ActivePass)
        {
            var high = await FetchMaxSuspendedInstanceIdAsync(ct).ConfigureAwait(false);
            if (high is null) return 0;
            ring.BeginPass(high);
        }

        var pageSize = Math.Min(InstancePageSize, Math.Max(maxPerSweep * 4, 16));
        var repairedTotal = 0;

        while (repairedTotal < maxPerSweep && _time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var upper = ring.CurrentUpperBound();
            var idPage = await FetchSuspendedInstanceIdPageAsync(ring.Cursor, upper, pageSize, ct).ConfigureAwait(false);

            if (idPage.Count == 0)
            {
                if (ring.AdvanceOnPageExhausted()) break;
                continue;
            }

            // Load batch with per-ID fallback and check each row individually so damaged rows never stall the cursor.
            var loaded = await LoadInstancesSafelyAsync(idPage, ct).ConfigureAwait(false);
            var timed = new List<WorkflowInstance>();
            foreach (var inst in loaded)
            {
                try
                {
                    if (inst is null
                        || inst.Status != WorkflowStatus.Running
                        || inst.SubStatus != WorkflowSubStatus.Suspended
                        || inst.WorkflowState is not { Properties: not null, Bookmarks: not null } st
                        || !ElsaBrainCellBridgeService.IsRunOf(st, _options.Pool)
                        || ElsaBrainCellBridgeService.RequiresEngineOf(st) > BrainEngine.ApiVersion)
                        continue;

                    if (st.Bookmarks.Any(b => b is not null && string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal)))
                        timed.Add(inst);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Missing-delay sweep skipped unreadable instance {InstanceId} ({Error})",
                        inst?.Id ?? "<unknown>", ex.GetType().Name);
                }
            }

            timed.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            var completedPage = true;

            if (timed.Count > 0)
            {
                // Lightweight id-only existence query (never deserializes bookmark payloads).
                var existingByInstance = await FetchExistingDelayBookmarkIdsAsync(
                    timed.Select(i => i.Id).ToList(), ct).ConfigureAwait(false);

                foreach (var instance in timed)
                {
                    if (repairedTotal >= maxPerSweep || _time.GetUtcNow() >= deadline)
                    {
                        completedPage = false;
                        break;
                    }
                    ct.ThrowIfCancellationRequested();

                    existingByInstance.TryGetValue(instance.Id, out var rowIds);
                    var hasMissing = instance.WorkflowState.Bookmarks
                        .Where(b => b is not null && string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal))
                        .Any(b => rowIds is null || !rowIds.Contains(b.Id));
                    if (!hasMissing) continue;

                    ring.Cursor = instance.Id;
                    var remainingBudget = maxPerSweep - repairedTotal;

                    try
                    {
                        if (beforeLockForTesting is not null)
                            await beforeLockForTesting(instance.Id).ConfigureAwait(false);

                        var repairedHere = await WorkflowInstanceLock.RunIfEligibleAsync(
                            _distributedLocks,
                            _localLocks,
                            WorkflowInstanceLock.KeyForInstance(instance.Id),
                            lockTimeout,
                            ct,
                            preCheckBeforeClaim: async lockCt =>
                            {
                                var pre = await TryExportStateAsync(instance.Id, lockCt).ConfigureAwait(false);
                                if (pre is null
                                    || pre.Status != WorkflowStatus.Running
                                    || pre.SubStatus != WorkflowSubStatus.Suspended
                                    || !IsEligibleAndReadable(pre))
                                {
                                    return (false, 0);
                                }
                                return (true, 0);
                            },
                            action: async lockCt =>
                            {
                                var client = await _runtime.CreateClientAsync(instance.Id, lockCt).ConfigureAwait(false);
                                var fresh = await TryExportStateAsync(client, lockCt).ConfigureAwait(false);
                                if (fresh is null
                                    || fresh.Status != WorkflowStatus.Running
                                    || fresh.SubStatus != WorkflowSubStatus.Suspended
                                    || !IsEligibleAndReadable(fresh))
                                {
                                    return 0;
                                }

                                if (await TryFinishRequestedCancelAsync(fresh, lockCt).ConfigureAwait(false))
                                    return 0;

                                // Finish any accepted stored claim first; if deferred, block restoring/arming deadlines.
                                var finish = await StoredClaimFinisher.FinishIfPendingAsync(
                                    client, fresh, bookmarks: null, lockCt, pruneOrphans: false).ConfigureAwait(false);
                                if (finish.Status == StoredClaimFinishStatus.Deferred)
                                    return 0;
                                fresh = finish.State;

                                if (fresh.Status != WorkflowStatus.Running
                                    || fresh.SubStatus != WorkflowSubStatus.Suspended
                                    || !IsEligibleAndReadable(fresh))
                                {
                                    return 0;
                                }

                                return await RestoreMissingDelayBookmarksAsync(fresh, remainingBudget, lockCt)
                                    .ConfigureAwait(false);
                            },
                            _claimFence).ConfigureAwait(false);

                        repairedTotal += repairedHere;
                    }
                    catch (TimeoutException)
                    {
                        _logger.LogDebug("Missing-delay sweep skipped busy instance {InstanceId} (lock timeout)", instance.Id);
                    }
                    catch (RunClaimLostException)
                    {
                        _logger.LogDebug("Missing-delay sweep skipped instance {InstanceId} (claim changed)", instance.Id);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogDebug("Missing-delay sweep skipped instance {InstanceId} (lock lost)", instance.Id);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("Missing-delay sweep error for instance {InstanceId} ({Error})",
                            instance.Id, ex.GetType().Name);
                    }
                }
            }

            if (completedPage)
            {
                // Always advance cursor to the end of this page, even if all rows were skipped or damaged.
                ring.Cursor = idPage[^1];
                if (idPage.Count < pageSize && ring.AdvanceOnPageExhausted())
                    break;
            }
        }

        if (repairedTotal > 0)
            _logger.LogInformation("Brain cell restored {Count} missing Elsa.Delay bookmark(s)", repairedTotal);
        return repairedTotal;
    }

    private async Task<int> RestoreMissingDelayBookmarksAsync(WorkflowState state, int maxToRestore, CancellationToken ct)
    {
        if (maxToRestore <= 0) return 0;
        var delayBookmarks = state.Bookmarks
            .Where(b => b is not null && string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal))
            .ToList();
        if (delayBookmarks.Count == 0) return 0;

        var existingMap = await FetchExistingDelayBookmarkIdsAsync(new[] { state.Id }, ct).ConfigureAwait(false);
        existingMap.TryGetValue(state.Id, out var existingIds);
        var directive = DesktopStepMailbox.Read(
            state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var rawDir) ? rawDir : null);
        var repaired = 0;

        foreach (var bm in delayBookmarks)
        {
            if (repaired >= maxToRestore) break;
            if (existingIds is not null && existingIds.Contains(bm.Id)) continue;
            if (!ResumeGuard.IsResumable(state, bm.Id)) continue;

            var resumeAt = TryReadDelayResumeAt(bm.Payload)
                ?? (directive?.ExpiresAtMs is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(directive.ExpiresAtMs.Value)
                    : directive?.RetryAtMs is > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(directive.RetryAtMs.Value)
                        : (DateTimeOffset?)null);
            if (resumeAt is null) continue;

            var payload = bm.Payload as DelayPayload ?? new DelayPayload(resumeAt.Value);
            await _bookmarks.SaveAsync(new StoredBookmark
            {
                Id = bm.Id,
                Name = bm.Name,
                ActivityTypeName = bm.Name,
                Hash = bm.Hash,
                WorkflowInstanceId = state.Id,
                ActivityInstanceId = bm.ActivityInstanceId,
                CorrelationId = state.CorrelationId,
                Payload = payload,
                Metadata = bm.Metadata,
                CreatedAt = bm.CreatedAt,
            }, ct).ConfigureAwait(false);

            try
            {
                await _workflowScheduler!.ScheduleAtAsync(
                    $"tamma-delay-repair:{state.Id}:{bm.Id}",
                    new ScheduleExistingWorkflowInstanceRequest
                    {
                        WorkflowInstanceId = state.Id,
                        BookmarkId = bm.Id,
                    },
                    resumeAt.Value,
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not RunClaimLostException)
            {
                try
                {
                    await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkId = bm.Id }, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogWarning(
                        "Failed to roll back restored delay bookmark {BookmarkId} for instance {InstanceId} ({Error})",
                        bm.Id, state.Id, rollbackEx.GetType().Name);
                }
                throw;
            }
            repaired++;
        }

        return repaired;
    }

    // ── Bounded keyset page readers (id-only where payload is unneeded) ─

    private async Task<string?> FetchMaxDelayBookmarkIdAsync(CancellationToken ct)
    {
        if (_runtimeDbFactory is not null)
        {
            await using var db = await _runtimeDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.Bookmarks.AsNoTracking()
                .Where(b => b.Name == ElsaBrainCellBridgeService.DelayBookmarkName)
                .OrderByDescending(b => b.Id)
                .Select(b => b.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var all = await _bookmarks.FindManyAsync(new BookmarkFilter { Name = ElsaBrainCellBridgeService.DelayBookmarkName }, ct)
            .ConfigureAwait(false);
        return all.Select(b => b.Id).OrderByDescending(id => id, StringComparer.Ordinal).FirstOrDefault();
    }

    private async Task<List<DelayRowCandidate>> FetchDelayBookmarkPageAsync(
        string? afterBookmarkId, string? highWaterId, int pageSize, CancellationToken ct)
    {
        if (_runtimeDbFactory is not null)
        {
            await using var db = await _runtimeDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var query = db.Bookmarks.AsNoTracking()
                .Where(b => b.Name == ElsaBrainCellBridgeService.DelayBookmarkName);
            if (!string.IsNullOrEmpty(afterBookmarkId))
                query = query.Where(b => string.Compare(b.Id, afterBookmarkId) > 0);
            if (!string.IsNullOrEmpty(highWaterId))
                query = query.Where(b => string.Compare(b.Id, highWaterId) <= 0);

            var rawRows = await query
                .OrderBy(b => b.Id)
                .Select(b => new
                {
                    b.Id,
                    b.WorkflowInstanceId,
                    SerializedPayload = EF.Property<string?>(b, "SerializedPayload"),
                })
                .Take(pageSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var result = new List<DelayRowCandidate>(rawRows.Count);
            foreach (var r in rawRows)
                result.Add(new DelayRowCandidate(r.Id, r.WorkflowInstanceId, TryReadDelayResumeAtJson(r.SerializedPayload)));
            return result;
        }

        var all = await _bookmarks.FindManyAsync(new BookmarkFilter { Name = ElsaBrainCellBridgeService.DelayBookmarkName }, ct)
            .ConfigureAwait(false);
        return all
            .Where(b => (string.IsNullOrEmpty(afterBookmarkId) || string.CompareOrdinal(b.Id, afterBookmarkId) > 0)
                        && (string.IsNullOrEmpty(highWaterId) || string.CompareOrdinal(b.Id, highWaterId) <= 0))
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .Take(pageSize)
            .Select(b => new DelayRowCandidate(b.Id, b.WorkflowInstanceId, TryReadDelayResumeAt(b)))
            .ToList();
    }

    private async Task<bool> DelayBookmarkExistsAsync(string bookmarkId, CancellationToken ct)
    {
        if (_runtimeDbFactory is not null)
        {
            await using var db = await _runtimeDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.Bookmarks.AsNoTracking()
                .AnyAsync(b => b.Id == bookmarkId && b.Name == ElsaBrainCellBridgeService.DelayBookmarkName, ct)
                .ConfigureAwait(false);
        }

        return await _bookmarks.FindAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct).ConfigureAwait(false) is not null;
    }

    private async Task<Dictionary<string, HashSet<string>>> FetchExistingDelayBookmarkIdsAsync(
        IReadOnlyList<string> instanceIds, CancellationToken ct)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (instanceIds.Count == 0) return map;

        if (_runtimeDbFactory is not null)
        {
            await using var db = await _runtimeDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var pairs = await db.Bookmarks.AsNoTracking()
                .Where(b => b.Name == ElsaBrainCellBridgeService.DelayBookmarkName
                            && instanceIds.Contains(b.WorkflowInstanceId))
                .Select(b => new { b.WorkflowInstanceId, b.Id })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var p in pairs)
            {
                if (!map.TryGetValue(p.WorkflowInstanceId, out var set))
                    map[p.WorkflowInstanceId] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(p.Id);
            }
            return map;
        }

        var rows = await _bookmarks.FindManyAsync(new BookmarkFilter
        {
            Name = ElsaBrainCellBridgeService.DelayBookmarkName,
            WorkflowInstanceIds = instanceIds.ToList(),
        }, ct).ConfigureAwait(false);

        foreach (var b in rows)
        {
            if (b is null || string.IsNullOrEmpty(b.WorkflowInstanceId) || string.IsNullOrEmpty(b.Id))
                continue;
            if (!map.TryGetValue(b.WorkflowInstanceId, out var set))
                map[b.WorkflowInstanceId] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(b.Id);
        }
        return map;
    }

    private async Task<string?> FetchMaxSuspendedInstanceIdAsync(CancellationToken ct)
    {
        if (_managementDbFactory is not null)
        {
            await using var db = await _managementDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.WorkflowInstances.AsNoTracking()
                .Where(w => w.Status == WorkflowStatus.Running && w.SubStatus == WorkflowSubStatus.Suspended)
                .OrderByDescending(w => w.Id)
                .Select(w => w.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Running,
            WorkflowSubStatus = WorkflowSubStatus.Suspended,
        };
        return (await _instances.FindManyIdsAsync(filter, ct).ConfigureAwait(false))
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private async Task<List<string>> FetchSuspendedInstanceIdPageAsync(
        string? afterInstanceId, string? highWaterId, int pageSize, CancellationToken ct)
    {
        if (_managementDbFactory is not null)
        {
            await using var db = await _managementDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var query = db.WorkflowInstances.AsNoTracking()
                .Where(w => w.Status == WorkflowStatus.Running && w.SubStatus == WorkflowSubStatus.Suspended);
            if (!string.IsNullOrEmpty(afterInstanceId))
                query = query.Where(w => string.Compare(w.Id, afterInstanceId) > 0);
            if (!string.IsNullOrEmpty(highWaterId))
                query = query.Where(w => string.Compare(w.Id, highWaterId) <= 0);

            return await query
                .OrderBy(w => w.Id)
                .Select(w => w.Id)
                .Take(pageSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Running,
            WorkflowSubStatus = WorkflowSubStatus.Suspended,
        };
        return (await _instances.FindManyIdsAsync(filter, ct).ConfigureAwait(false))
            .Where(id => (string.IsNullOrEmpty(afterInstanceId) || string.CompareOrdinal(id, afterInstanceId) > 0)
                         && (string.IsNullOrEmpty(highWaterId) || string.CompareOrdinal(id, highWaterId) <= 0))
            .OrderBy(id => id, StringComparer.Ordinal)
            .Take(pageSize)
            .ToList();
    }

    private async Task<List<WorkflowInstance>> LoadInstancesSafelyAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        try
        {
            return (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = ids.ToList() }, ct).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var results = new List<WorkflowInstance>(ids.Count);
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var one = await _instances.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                    if (one is not null) results.Add(one);
                }
                catch (Exception oneEx) when (oneEx is not OperationCanceledException)
                {
                    _logger.LogWarning("Brain cell sweep skipped unreadable instance row {InstanceId} ({Error})",
                        id, oneEx.GetType().Name);
                }
            }
            return results;
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private bool IsEligibleAndReadable(WorkflowState? state)
        => state is not null
           && ElsaBrainCellBridgeService.IsRunOf(state, _options.Pool)
           && ElsaBrainCellBridgeService.RequiresEngineOf(state) <= BrainEngine.ApiVersion
           && ElsaBrainCellBridgeService.CheckUnreadablePending(state, _logger, "takeover") is null;

    private async Task<WorkflowState?> TryExportStateAsync(string instanceId, CancellationToken ct)
    {
        try
        {
            var client = await _runtime.CreateClientAsync(instanceId, ct).ConfigureAwait(false);
            return await client.ExportStateAsync(ct).ConfigureAwait(false);
        }
        catch (WorkflowInstanceNotFoundException)
        {
            return null;
        }
    }

    private static async Task<WorkflowState?> TryExportStateAsync(IWorkflowClient client, CancellationToken ct)
    {
        try
        {
            return await client.ExportStateAsync(ct).ConfigureAwait(false);
        }
        catch (WorkflowInstanceNotFoundException)
        {
            return null;
        }
    }

    internal static DateTimeOffset? TryReadDelayResumeAt(StoredBookmark bookmark)
    {
        try
        {
            if (TryReadDelayResumeAt(bookmark.Payload) is { } direct)
                return direct;
            return Elsa.Extensions.StoredBookmarkExtensions.GetPayload<DelayPayload>(bookmark)?.ResumeAt;
        }
        catch
        {
            return null;
        }
    }

    internal static DateTimeOffset? TryReadDelayResumeAtJson(string? serializedPayload)
    {
        if (string.IsNullOrWhiteSpace(serializedPayload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(serializedPayload);
            return TryReadDelayResumeAt(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    internal static DateTimeOffset? TryReadDelayResumeAt(object? payload) => payload switch
    {
        DelayPayload dp => dp.ResumeAt,
        JsonElement { ValueKind: JsonValueKind.Object } el
            when (el.TryGetProperty("ResumeAt", out var p) || el.TryGetProperty("resumeAt", out p))
                 && p.ValueKind == JsonValueKind.String
                 && DateTimeOffset.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) => dto,
        _ => null,
    };
}
