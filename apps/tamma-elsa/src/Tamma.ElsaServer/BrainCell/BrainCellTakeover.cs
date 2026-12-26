using System.Globalization;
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
/// Moving keyset cursors preserved between takeover sweeps so permanently skipped, unsuitable,
/// busy, or damaged rows never block newer timers or pending claims behind them.
/// </summary>
internal sealed class BrainCellTakeoverCursors
{
    public string? DelayBookmarkId { get; set; }
    public string? MissingDelayInstanceId { get; set; }
    public string? PendingClaimInstanceId { get; set; }
}

/// <summary>
/// Bounded, cursor-advancing takeover for runs whose owning cell died:
/// <list type="number">
///   <item>Overdue <c>Elsa.Delay</c> bookmark rows (retry pauses and person-wait deadlines),
///     keyset-paged by stable <c>Id</c> (without deleting mismatched rows).</item>
///   <item>Suspended runs whose <c>Elsa.Delay</c> bookmark row was lost between bookmark deletion
///     and workflow state save, keyset-paged by instance <c>Id</c>.</item>
///   <item>Pending accepted stored bookmark claims in <see cref="IRunClaimFence"/> (client steps,
///     questions without deadlines, and child runs — no timer or client call needed), keyset-paged
///     by <c>instance_id</c>.</item>
/// </list>
///
/// <para>Every candidate follows the strict guard order: advisory lock → read and verify pool,
/// engine version, and readability (<see cref="ElsaBrainCellBridgeService.UnreadablePending"/>)
/// BEFORE acquiring the durable claim → acquire durable claim → re-read and re-check → check
/// <see cref="ResumeGuard.IsResumable"/> → finish stored claim / restore and arm timer. Unsuitable
/// or unreadable runs keep their claim generation, bookmarks, and state untouched.</para>
/// </summary>
internal sealed class BrainCellTakeover
{
    private readonly IWorkflowRuntime _runtime;
    private readonly IBookmarkStore _bookmarks;
    private readonly IWorkflowInstanceStore _instances;
    private readonly BrainCellOptions _options;
    private readonly TimeProvider _time;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks _localLocks;
    private readonly IRunClaimFence? _claimFence;
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly ElsaBrainCellBridgeService? _bridge;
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
        _bridge = sp.GetService<IBrainCellBridgeService>() as ElsaBrainCellBridgeService;
        _runtimeDbFactory = sp.GetService<IDbContextFactory<RuntimeElsaDbContext>>();
        _managementDbFactory = sp.GetService<IDbContextFactory<ManagementElsaDbContext>>();
        _logger = logger;
    }

    public async Task<int> SweepOnceAsync(
        BrainCellTakeoverCursors cursors,
        TimeSpan overdueGrace,
        int maxPerSweep,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting = null)
    {
        if (!_options.Enabled || maxPerSweep <= 0)
            return 0;

        var grace = overdueGrace < TimeSpan.Zero ? TimeSpan.Zero : overdueGrace;
        var total = 0;

        // 1. Pending stored claims (step receipts, no-deadline answers, child runs — no timer required).
        total += await SweepPendingClaimsAsync(cursors, grace, maxPerSweep, lockTimeout, ct, beforeLockForTesting)
            .ConfigureAwait(false);

        // 2. Overdue Elsa.Delay bookmark rows (retry pauses and person-wait deadlines).
        if (_workflowScheduler is not null)
        {
            total += await SweepOverdueDelayRowsAsync(cursors, grace, maxPerSweep, lockTimeout, ct, beforeLockForTesting)
                .ConfigureAwait(false);

            // 3. Suspended runs missing their Elsa.Delay bookmark row (crash between bookmark delete and state save).
            total += await SweepMissingDelayRowsAsync(cursors, maxPerSweep, lockTimeout, ct, beforeLockForTesting)
                .ConfigureAwait(false);
        }

        return total;
    }

    // ── Sweep 1: Pending stored claims of dead cells ────────────────────

    private async Task<int> SweepPendingClaimsAsync(
        BrainCellTakeoverCursors cursors,
        TimeSpan grace,
        int maxPerSweep,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        if (_claimFence is null || !_claimFence.IsReady)
            return 0;

        var pageSize = Math.Max(maxPerSweep, 1);
        var cutoff = _time.GetUtcNow() - grace;
        IReadOnlyList<string> page;
        try
        {
            page = await _claimFence.FindPendingClaimsAsync(cursors.PendingClaimInstanceId, cutoff, pageSize, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Brain cell pending-claim takeover query failed ({Error}); retrying next sweep", ex.GetType().Name);
            return 0;
        }

        if (page.Count == 0)
        {
            cursors.PendingClaimInstanceId = null;
            return 0;
        }

        var finished = 0;
        string? lastVisited = null;
        foreach (var instanceId in page)
        {
            if (finished >= maxPerSweep)
                break;
            ct.ThrowIfCancellationRequested();
            lastVisited = instanceId;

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

                        var lease = WorkflowRunClaimContext.CurrentLeaseFor(instanceId);
                        if (lease is not { PreviousClaimedBookmarkId: { Length: > 0 } claimedBm, PreviousClaimedInputJson.Length: > 0 })
                            return false;

                        // Only replay if the claimed bookmark is genuinely resumable on this state.
                        if (fresh.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal))
                            && !ResumeGuard.IsResumable(fresh, claimedBm))
                        {
                            return false;
                        }

                        var (_, completed) = await StoredClaimFinisher.FinishIfPendingAsync(client, fresh, _bookmarks, lockCt)
                            .ConfigureAwait(false);
                        return completed is not null;
                    },
                    _claimFence).ConfigureAwait(false);

                if (didFinish) finished++;
            }
            catch (TimeoutException)
            {
                // Run is actively held by another cell; advance cursor and revisit on a later sweep.
            }
            catch (RunClaimLostException)
            {
                // Another cell took the claim; leave it alone.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Local lock/handle loss; leave for next sweep.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell pending-claim takeover skipped instance {InstanceId} ({Error})",
                    instanceId, ex.GetType().Name);
            }
        }

        cursors.PendingClaimInstanceId = page.Count < pageSize && lastVisited == page[^1] ? null : lastVisited;
        if (finished > 0)
            _logger.LogInformation("Brain cell finished {Count} pending stored claim(s) from dead peer(s)", finished);
        return finished;
    }

    // ── Sweep 2: Overdue Elsa.Delay bookmark rows (keyset-paged by Id) ──

    private async Task<int> SweepOverdueDelayRowsAsync(
        BrainCellTakeoverCursors cursors,
        TimeSpan grace,
        int maxPerSweep,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        var scanPageSize = Math.Max(maxPerSweep, Math.Min(maxPerSweep * 4, 800));
        var (page, hitEnd) = await FetchDelayBookmarkPageAsync(cursors.DelayBookmarkId, scanPageSize, ct)
            .ConfigureAwait(false);

        if (page.Count == 0)
        {
            cursors.DelayBookmarkId = null;
            return 0;
        }

        var cutoff = _time.GetUtcNow() - grace;
        var takenOver = 0;
        string? lastVisitedBookmarkId = null;
        var exhaustedPage = true;

        // Walk the page in strict Id order so the moving cursor never skips or re-scans rows.
        var index = 0;
        while (index < page.Count)
        {
            if (takenOver >= maxPerSweep)
            {
                exhaustedPage = false;
                break;
            }
            ct.ThrowIfCancellationRequested();

            var row = page[index++];
            lastVisitedBookmarkId = row.Id;

            if (row.ResumeAt is not { } storedResumeAt || storedResumeAt > cutoff)
                continue;

            var instanceId = row.WorkflowInstanceId;
            // Coalesce consecutive overdue rows for the same instance within this page.
            var group = new List<DelayRowCandidate> { row };
            while (index < page.Count
                   && string.Equals(page[index].WorkflowInstanceId, instanceId, StringComparison.Ordinal))
            {
                var next = page[index++];
                lastVisitedBookmarkId = next.Id;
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

                        // Finish any accepted stored claim first (guarded by ResumeGuard when bookmark is still present).
                        var lease = WorkflowRunClaimContext.CurrentLeaseFor(instanceId);
                        if (lease is { PreviousClaimedBookmarkId: { Length: > 0 } claimedBm, PreviousClaimedInputJson.Length: > 0 })
                        {
                            if (!fresh.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal))
                                || ResumeGuard.IsResumable(fresh, claimedBm))
                            {
                                (fresh, _) = await StoredClaimFinisher.FinishIfPendingAsync(client, fresh, _bookmarks, lockCt)
                                    .ConfigureAwait(false);
                            }
                        }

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
                                exhaustedPage = false;
                                break;
                            }
                            lastVisitedBookmarkId = candidate.Id;

                            var liveBm = fresh.Bookmarks.FirstOrDefault(b =>
                                string.Equals(b.Id, candidate.Id, StringComparison.Ordinal)
                                && string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal));
                            if (liveBm is null || !ResumeGuard.IsResumable(fresh, liveBm.Id))
                                continue; // Never delete mismatched rows in the sweep; moving cursor advances past them.

                            var currentRow = await _bookmarks.FindAsync(new BookmarkFilter { BookmarkId = candidate.Id }, lockCt)
                                .ConfigureAwait(false);
                            if (currentRow is null)
                                continue;

                            var effectiveResumeAt = TryReadDelayResumeAt(liveBm.Payload)
                                ?? TryReadDelayResumeAt(currentRow)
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
                // Run is actively held by another cell; leave it alone and check on a later sweep.
            }
            catch (RunClaimLostException)
            {
                // Another cell took the claim; leave it alone.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Local lock/handle loss; leave for next sweep.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell overdue-timer takeover skipped instance {InstanceId} ({Error})",
                    instanceId, ex.GetType().Name);
            }
        }

        cursors.DelayBookmarkId = exhaustedPage && hitEnd ? null : lastVisitedBookmarkId;
        if (takenOver > 0)
            _logger.LogInformation("Brain cell took over {Count} overdue Elsa.Delay timer(s)", takenOver);
        return takenOver;
    }

    // ── Sweep 3: Suspended runs missing their Elsa.Delay bookmark row ───

    private async Task<int> SweepMissingDelayRowsAsync(
        BrainCellTakeoverCursors cursors,
        int maxPerSweep,
        TimeSpan lockTimeout,
        CancellationToken ct,
        Func<string, Task>? beforeLockForTesting)
    {
        var scanPageSize = Math.Max(maxPerSweep, Math.Min(maxPerSweep * 4, 200));
        var (idPage, hitEnd) = await FetchSuspendedInstanceIdPageAsync(cursors.MissingDelayInstanceId, scanPageSize, ct)
            .ConfigureAwait(false);

        if (idPage.Count == 0)
        {
            cursors.MissingDelayInstanceId = null;
            return 0;
        }

        // Load batch with per-ID fallback so a single damaged instance row never fails the sweep.
        var loaded = await LoadInstancesSafelyAsync(idPage, ct).ConfigureAwait(false);

        var timed = loaded
            .Where(i => i.Status == WorkflowStatus.Running
                        && i.SubStatus == WorkflowSubStatus.Suspended
                        && ElsaBrainCellBridgeService.IsRunOf(i.WorkflowState, _options.Pool)
                        && ElsaBrainCellBridgeService.RequiresEngineOf(i.WorkflowState) <= BrainEngine.ApiVersion
                        && i.WorkflowState.Bookmarks.Any(b => string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal)))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

        var repairedTotal = 0;
        string? lastProcessedId = idPage[^1];
        var hitBudgetEarly = false;

        if (timed.Count > 0)
        {
            var existingByInstance = (await _bookmarks.FindManyAsync(new BookmarkFilter
                {
                    Name = ElsaBrainCellBridgeService.DelayBookmarkName,
                    WorkflowInstanceIds = timed.Select(i => i.Id).ToList(),
                }, ct).ConfigureAwait(false))
                .GroupBy(b => b.WorkflowInstanceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(b => b.Id).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

            foreach (var instance in timed)
            {
                if (repairedTotal >= maxPerSweep)
                {
                    hitBudgetEarly = true;
                    break;
                }
                ct.ThrowIfCancellationRequested();

                existingByInstance.TryGetValue(instance.Id, out var rowIds);
                var hasMissing = instance.WorkflowState.Bookmarks
                    .Where(b => string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal))
                    .Any(b => rowIds is null || !rowIds.Contains(b.Id));
                if (!hasMissing) continue;

                lastProcessedId = instance.Id;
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

                            // Finish any accepted stored claim first.
                            var lease = WorkflowRunClaimContext.CurrentLeaseFor(instance.Id);
                            if (lease is { PreviousClaimedBookmarkId: { Length: > 0 } claimedBm, PreviousClaimedInputJson.Length: > 0 })
                            {
                                if (!fresh.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal))
                                    || ResumeGuard.IsResumable(fresh, claimedBm))
                                {
                                    (fresh, _) = await StoredClaimFinisher.FinishIfPendingAsync(client, fresh, _bookmarks, lockCt)
                                        .ConfigureAwait(false);
                                }
                            }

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
                    // Busy on another cell; revisit on a later sweep.
                }
                catch (RunClaimLostException)
                {
                    // Another cell took the claim.
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Local lock/handle loss.
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Brain cell missing-delay repair skipped instance {InstanceId} ({Error})",
                        instance.Id, ex.GetType().Name);
                }
            }
        }

        cursors.MissingDelayInstanceId = hitBudgetEarly ? lastProcessedId : (hitEnd ? null : idPage[^1]);
        if (repairedTotal > 0)
            _logger.LogInformation("Brain cell restored {Count} missing Elsa.Delay bookmark(s) during takeover sweep", repairedTotal);
        return repairedTotal;
    }

    private async Task<int> RestoreMissingDelayBookmarksAsync(WorkflowState state, int maxToRestore, CancellationToken ct)
    {
        if (maxToRestore <= 0) return 0;
        var delayBookmarks = state.Bookmarks
            .Where(b => string.Equals(b.Name, ElsaBrainCellBridgeService.DelayBookmarkName, StringComparison.Ordinal))
            .ToList();
        if (delayBookmarks.Count == 0) return 0;

        var existingIds = (await _bookmarks.FindManyAsync(
                new BookmarkFilter { WorkflowInstanceId = state.Id, Name = ElsaBrainCellBridgeService.DelayBookmarkName }, ct)
            .ConfigureAwait(false)).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var directive = DesktopStepMailbox.Read(
            state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var rawDir) ? rawDir : null);
        var repaired = 0;

        foreach (var bm in delayBookmarks)
        {
            if (repaired >= maxToRestore) break;
            if (existingIds.Contains(bm.Id)) continue;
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
                catch { }
                throw;
            }
            repaired++;
        }

        return repaired;
    }

    // ── Bounded keyset page readers (EF Core on Postgres, ordered slice in-memory) ──

    private async Task<(List<DelayRowCandidate> Page, bool HitEnd)> FetchDelayBookmarkPageAsync(
        string? afterBookmarkId, int pageSize, CancellationToken ct)
    {
        if (_runtimeDbFactory is not null)
        {
            await using var db = await _runtimeDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var query = db.Bookmarks.AsNoTracking()
                .Where(b => b.Name == ElsaBrainCellBridgeService.DelayBookmarkName);
            if (!string.IsNullOrEmpty(afterBookmarkId))
                query = query.Where(b => string.Compare(b.Id, afterBookmarkId) > 0);

            // Project raw columns via EF shadow property so one row with corrupt SerializedPayload never fails the batch query.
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
            return (result, rawRows.Count < pageSize);
        }

        // In-memory store fallback (unit tests): exact same keyset-ordered slice semantics.
        var all = await _bookmarks.FindManyAsync(new BookmarkFilter { Name = ElsaBrainCellBridgeService.DelayBookmarkName }, ct)
            .ConfigureAwait(false);
        var slice = all
            .Where(b => string.IsNullOrEmpty(afterBookmarkId) || string.CompareOrdinal(b.Id, afterBookmarkId) > 0)
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .Take(pageSize)
            .Select(b => new DelayRowCandidate(b.Id, b.WorkflowInstanceId, TryReadDelayResumeAt(b)))
            .ToList();
        return (slice, slice.Count < pageSize);
    }

    private async Task<(List<string> Page, bool HitEnd)> FetchSuspendedInstanceIdPageAsync(
        string? afterInstanceId, int pageSize, CancellationToken ct)
    {
        if (_managementDbFactory is not null)
        {
            await using var db = await _managementDbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var query = db.WorkflowInstances.AsNoTracking()
                .Where(w => w.Status == WorkflowStatus.Running && w.SubStatus == WorkflowSubStatus.Suspended);
            if (!string.IsNullOrEmpty(afterInstanceId))
                query = query.Where(w => string.Compare(w.Id, afterInstanceId) > 0);

            var ids = await query
                .OrderBy(w => w.Id)
                .Select(w => w.Id)
                .Take(pageSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return (ids, ids.Count < pageSize);
        }

        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Running,
            WorkflowSubStatus = WorkflowSubStatus.Suspended,
        };
        var allIds = (await _instances.FindManyIdsAsync(filter, ct).ConfigureAwait(false))
            .Where(id => string.IsNullOrEmpty(afterInstanceId) || string.CompareOrdinal(id, afterInstanceId) > 0)
            .OrderBy(id => id, StringComparer.Ordinal)
            .Take(pageSize)
            .ToList();
        return (allIds, allIds.Count < pageSize);
    }

    private async Task<List<WorkflowInstance>> LoadInstancesSafelyAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        try
        {
            return (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = ids.ToList() }, ct).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One damaged instance row must not fail the whole sweep: fall back to per-ID reads.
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
                    _logger.LogWarning("Brain cell takeover skipped unreadable instance row {InstanceId} ({Error})",
                        id, oneEx.GetType().Name);
                }
            }
            return results;
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private bool IsEligibleAndReadable(WorkflowState state)
    {
        if (!ElsaBrainCellBridgeService.IsRunOf(state, _options.Pool))
            return false;
        if (ElsaBrainCellBridgeService.RequiresEngineOf(state) > BrainEngine.ApiVersion)
            return false;
        if (_bridge is not null)
            return _bridge.UnreadablePending(state, "takeover") is null;
        return !ElsaBrainCellBridgeService.IsDirectiveUnreadable(state);
    }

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
