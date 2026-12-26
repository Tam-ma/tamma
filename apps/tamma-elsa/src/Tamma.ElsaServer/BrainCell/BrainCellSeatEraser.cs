using Elsa.Common.Entities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Medallion.Threading;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Erases one seat's run data from this cell (<c>POST /internal/brain/v1/seats/erase</c>).
///
/// <para>Takes an exclusive per-seat lock (excluding concurrent <c>StartAsync</c> calls for the
/// same seat across all cells sharing the database), commits a short-lived hashed seat-erasure
/// mark before scanning, snapshots instance ids (without offset paging), deletes every run owned
/// by the seat under parent-before-child instance locks and durable claims, and performs a second
/// verification scan before answering <c>erased: true</c>.</para>
///
/// <para>For an unreadable instance row, ownership is determined strictly from structured metadata
/// stored outside the workflow state (or from a readable parent/child). An unreadable row owned by
/// another seat is ignored; an unreadable row confirmed to belong to this seat returns retryable
/// <c>503 seat_busy</c> while counting attempts durably in the database and is deleted by id after
/// <see cref="UnreadableForceDeleteAfterFailures"/> failed erasure calls; an unreadable row whose
/// owner cannot be determined is never deleted, returns <c>503 seat_busy</c>, emits an error log
/// with <see cref="UnreadableUnknownOwnerEventId"/> and the instance id only, and increments
/// <see cref="SeatErasureMetrics.UnreadableUnknownOwnerCounterName"/>.</para>
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger,
    ISeatErasureStore? seatErasureStore = null,
    SeatErasureMetrics? metrics = null)
{
    public const string BusyError = "seat_busy";
    public const int PageSize = 100;
    public const int UnreadableForceDeleteAfterFailures = 5;

    /// <summary>
    /// Lifetime of the hashed seat-erasure mark (1 h 5 min, matching gateway <c>SEAT_ERASE_GRACE_MS</c>).
    /// </summary>
    public static readonly TimeSpan SeatEraseGrace = TimeSpan.FromMinutes(65);

    /// <summary>Fixed event id logged when an unreadable instance's owner cannot be determined.</summary>
    public static readonly EventId UnreadableUnknownOwnerEventId =
        new(9301, "seat_erase.unreadable_instance_unknown_owner");

    /// <summary>How long to wait for the seat lock or one run instance's lock before answering busy.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Optional test hook called between snapshot batches during the scan.</summary>
    internal Func<int, CancellationToken, Task>? OnScanBatchForTesting { get; set; }

    public async Task<BrainCellResult<EraseSeatResponse>> EraseAsync(InternalCaller caller, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(caller.TenantId) || string.IsNullOrEmpty(caller.SeatId))
            return BrainCellResult<EraseSeatResponse>.Fail(400, "invalid_caller");

        var poolWire = options.Pool.ToWire();
        var seatStore = seatErasureStore;
        ISeatLockHandle? seatLock = null;
        CancellationTokenSource? linkedCts = null;
        var effectiveCt = ct;

        try
        {
            if (seatStore is not null)
            {
                seatLock = await seatStore.TryAcquireExclusiveSeatLockAsync(
                    poolWire, caller.TenantId, caller.SeatId, LockTimeout, ct).ConfigureAwait(false);
                if (seatLock is null)
                    return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

                if (seatLock.HandleLostToken.CanBeCanceled)
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, seatLock.HandleLostToken);
                    effectiveCt = linkedCts.Token;
                }

                await seatStore.MarkSeatErasedAsync(
                    poolWire, caller.TenantId, caller.SeatId, SeatEraseGrace, effectiveCt).ConfigureAwait(false);
            }

            long deleted = 0;
            var (passDeleted, passBusy) = await RunErasePassAsync(caller, seatStore, effectiveCt).ConfigureAwait(false);
            deleted += passDeleted;
            var busy = passBusy;

            // Second verification scan under the exclusive seat lock before answering erased: true.
            if (busy == 0)
            {
                var verify = await ScanAsync(caller, seatStore, effectiveCt).ConfigureAwait(false);
                if (verify.OwnedRoots.Count > 0 || verify.UnreadableOwned.Count > 0 || verify.UnreadableUnknown.Count > 0)
                {
                    var (extraDeleted, extraBusy) = await ExecuteErasePlanAsync(verify, caller, seatStore, effectiveCt).ConfigureAwait(false);
                    deleted += extraDeleted;
                    busy += extraBusy;

                    if (busy == 0)
                    {
                        var finalCheck = await ScanAsync(caller, seatStore, effectiveCt).ConfigureAwait(false);
                        if (finalCheck.OwnedRoots.Count > 0 || finalCheck.UnreadableOwned.Count > 0 || finalCheck.UnreadableUnknown.Count > 0)
                            busy++;
                    }
                }
            }

            if (busy == 0)
            {
                await using var clearScope = scopeFactory.CreateAsyncScope();
                if (clearScope.ServiceProvider.GetService<IRunClaimFence>() is { } claimFence)
                {
                    await claimFence.ClearOrphanedSeatOwnershipAsync(
                        poolWire, caller.TenantId, caller.SeatId, effectiveCt).ConfigureAwait(false);
                }
            }

            if (seatLock is not null && seatLock.HandleLostToken.IsCancellationRequested)
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

            logger.LogInformation("Seat erase deleted {Count} workflow instance(s); {Busy} run(s) were busy.", deleted, busy);
            return busy > 0
                ? BrainCellResult<EraseSeatResponse>.Fail(503, BusyError)
                : BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
        }
        catch (OperationCanceledException) when (seatLock is not null && seatLock.HandleLostToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
        finally
        {
            linkedCts?.Dispose();
            if (seatLock is not null)
                await seatLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record UnreadableOwnedEntry(string InstanceId, string RootId);

    private sealed record ScanResult(
        List<string> OwnedRoots,
        List<UnreadableOwnedEntry> UnreadableOwned,
        List<string> UnreadableUnknown);

    private async Task<(long Deleted, int Busy)> RunErasePassAsync(
        InternalCaller caller, ISeatErasureStore? seatStore, CancellationToken ct)
    {
        var plan = await ScanAsync(caller, seatStore, ct).ConfigureAwait(false);
        return await ExecuteErasePlanAsync(plan, caller, seatStore, ct).ConfigureAwait(false);
    }

    private async Task<(long Deleted, int Busy)> ExecuteErasePlanAsync(
        ScanResult plan, InternalCaller caller, ISeatErasureStore? seatStore, CancellationToken ct)
    {
        long deleted = 0;
        var busy = 0;

        foreach (var rootId in plan.OwnedRoots)
        {
            var result = await DeleteRunAsync(rootId, caller, seatStore, ct).ConfigureAwait(false);
            if (result is null) busy++;
            else deleted += result.Value;
        }

        // Group unreadable owned instances by root so each run's failure count is tracked per run.
        var byRoot = plan.UnreadableOwned
            .GroupBy(e => e.RootId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in byRoot)
        {
            var rootId = group.Key;
            var attempts = seatStore is not null
                ? await seatStore.IncrementUnreadableAttemptAsync(rootId, ct).ConfigureAwait(false)
                : 1;

            if (attempts <= UnreadableForceDeleteAfterFailures)
            {
                busy++;
                continue;
            }

            var forceDeleted = await ForceDeleteUnreadableRunAsync(
                rootId, group.Select(g => g.InstanceId).ToList(), caller, seatStore, ct).ConfigureAwait(false);
            if (forceDeleted is null) busy++;
            else deleted += forceDeleted.Value;
        }

        foreach (var unknownId in plan.UnreadableUnknown)
        {
            logger.LogError(
                UnreadableUnknownOwnerEventId,
                "seat_erase.unreadable_instance_unknown_owner instance_id={InstanceId}",
                unknownId);
            metrics?.RecordUnreadableUnknownOwner();
            busy++;
        }

        return (deleted, busy);
    }

    private bool Owns(WorkflowInstance instance, InternalCaller caller)
    {
        var state = instance.WorkflowState;
        if (state is null) return false;
        return string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant), caller.TenantId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat), caller.SeatId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropPool), options.Pool.ToWire(), StringComparison.Ordinal);
    }

    private RunInstanceOwnership? OwnershipOf(WorkflowInstance instance)
    {
        var state = instance.WorkflowState;
        if (state is null) return null;
        var pool = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropPool);
        var tenant = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant);
        var seat = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat);
        return string.IsNullOrEmpty(pool) || string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(seat)
            ? null
            : new RunInstanceOwnership(pool, tenant, seat);
    }

    private bool MatchesCaller(RunInstanceOwnership ownership, InternalCaller caller)
        => string.Equals(ownership.Pool, options.Pool.ToWire(), StringComparison.Ordinal)
           && string.Equals(ownership.TenantId, caller.TenantId, StringComparison.Ordinal)
           && string.Equals(ownership.SeatId, caller.SeatId, StringComparison.Ordinal);

    /// <summary>
    /// Snapshots all workflow instance ids once (no offset paging) and classifies owned runs,
    /// unreadable rows confirmed to belong to this seat, and unreadable rows with unknown ownership.
    /// </summary>
    private async Task<ScanResult> ScanAsync(
        InternalCaller caller, ISeatErasureStore? seatStore, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var claimFence = sp.GetService<IRunClaimFence>();

        var summaries = (await store.SummarizeManyAsync(
                new WorkflowInstanceFilter(),
                new WorkflowInstanceOrder<string>(x => x.Id, OrderDirection.Ascending),
                ct).ConfigureAwait(false))
            .ToList();

        var allIds = summaries.Select(s => s.Id).Distinct(StringComparer.Ordinal).ToList();
        var readableById = new Dictionary<string, WorkflowInstance>(StringComparer.Ordinal);
        var unreadableIds = new List<string>();
        var batchIndex = 0;

        for (var i = 0; i < allIds.Count; i += PageSize)
        {
            if (OnScanBatchForTesting is { } hook)
                await hook(batchIndex, ct).ConfigureAwait(false);
            batchIndex++;

            var batch = allIds.GetRange(i, Math.Min(PageSize, allIds.Count - i));
            try
            {
                var found = await store.FindManyAsync(new WorkflowInstanceFilter { Ids = batch }, ct).ConfigureAwait(false);
                foreach (var inst in found)
                {
                    if (inst.WorkflowState is null)
                        unreadableIds.Add(inst.Id);
                    else
                        readableById[inst.Id] = inst;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var id in batch)
                {
                    try
                    {
                        var inst = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                        if (inst is null) continue;
                        if (inst.WorkflowState is null)
                            unreadableIds.Add(inst.Id);
                        else
                            readableById[inst.Id] = inst;
                    }
                    catch (Exception one) when (one is not OperationCanceledException)
                    {
                        unreadableIds.Add(id);
                    }
                }
            }
        }

        // Resolve true ancestor root for every owned readable instance (supports multi-level sub-flows).
        var ownedRoots = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var inst in readableById.Values)
        {
            if (!Owns(inst, caller)) continue;
            ownedRoots.Add(ResolveRootId(inst, readableById));
        }

        var unreadableOwned = new List<UnreadableOwnedEntry>();
        var unreadableUnknown = new List<string>();
        foreach (var id in unreadableIds.OrderBy(x => x, StringComparer.Ordinal))
        {
            var (ownership, rootId) = await ResolveUnreadableOwnershipAsync(
                id, store, claimFence, seatStore, readableById, ct).ConfigureAwait(false);

            if (ownership is null)
            {
                unreadableUnknown.Add(id);
            }
            else if (MatchesCaller(ownership, caller))
            {
                unreadableOwned.Add(new UnreadableOwnedEntry(id, rootId));
            }
            // Confirmed different seat/tenant/pool: ignore so another seat's row never blocks this erasure.
        }

        // Remove any readable root that is already handled in unreadableOwned so each run is processed once.
        foreach (var u in unreadableOwned)
            ownedRoots.Remove(u.RootId);

        return new ScanResult(ownedRoots.ToList(), unreadableOwned, unreadableUnknown);
    }

    private static string ResolveRootId(WorkflowInstance instance, IReadOnlyDictionary<string, WorkflowInstance> readableById)
    {
        var current = instance.Id;
        var parent = instance.ParentWorkflowInstanceId;
        var visited = new HashSet<string>(StringComparer.Ordinal) { current };
        while (!string.IsNullOrEmpty(parent) && visited.Add(parent))
        {
            current = parent;
            parent = readableById.TryGetValue(current, out var parentInst)
                ? parentInst.ParentWorkflowInstanceId
                : null;
        }
        return current;
    }

    private async Task<(RunInstanceOwnership? Ownership, string RootId)> ResolveUnreadableOwnershipAsync(
        string instanceId,
        IWorkflowInstanceStore store,
        IRunClaimFence? claimFence,
        ISeatErasureStore? seatStore,
        IReadOnlyDictionary<string, WorkflowInstance> readableById,
        CancellationToken ct)
    {
        var rootId = instanceId;
        RunInstanceOwnership? ownership = null;

        if (claimFence is not null)
            ownership = await claimFence.TryGetOwnershipAsync(instanceId, ct).ConfigureAwait(false);

        // Walk up ParentWorkflowInstanceId (without deserializing broken Data) to find root and/or parent ownership.
        if (seatStore is not null)
        {
            var current = instanceId;
            var visited = new HashSet<string>(StringComparer.Ordinal) { current };
            while (true)
            {
                string? parentId = readableById.TryGetValue(current, out var curInst)
                    ? curInst.ParentWorkflowInstanceId
                    : await seatStore.TryGetParentInstanceIdAsync(current, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(parentId) || !visited.Add(parentId))
                    break;
                rootId = parentId;
                if (ownership is null)
                {
                    if (readableById.TryGetValue(parentId, out var pInst))
                        ownership = OwnershipOf(pInst);
                    else if (claimFence is not null)
                        ownership = await claimFence.TryGetOwnershipAsync(parentId, ct).ConfigureAwait(false);
                }
                current = parentId;
            }
        }

        // If still unknown, check any direct children (readable or via claim ownership).
        if (ownership is null)
        {
            var readableChild = readableById.Values.FirstOrDefault(
                c => string.Equals(c.ParentWorkflowInstanceId, instanceId, StringComparison.Ordinal));
            if (readableChild is not null)
                ownership = OwnershipOf(readableChild);

            if (ownership is null && seatStore is not null)
            {
                var childIds = await seatStore.GetChildInstanceIdsAsync(instanceId, ct).ConfigureAwait(false);
                foreach (var childId in childIds)
                {
                    if (readableById.TryGetValue(childId, out var cInst) && OwnershipOf(cInst) is { } fromChild)
                    {
                        ownership = fromChild;
                        break;
                    }
                    if (claimFence is not null && await claimFence.TryGetOwnershipAsync(childId, ct).ConfigureAwait(false) is { } fromClaim)
                    {
                        ownership = fromClaim;
                        break;
                    }
                    try
                    {
                        var loaded = await store.FindAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false);
                        if (loaded is not null && OwnershipOf(loaded) is { } fromLoaded)
                        {
                            ownership = fromLoaded;
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Child is unreadable too; keep checking siblings.
                    }
                }
            }
        }

        return (ownership, rootId);
    }

    /// <summary>
    /// Deletes the caller's instances in one run under its locks and durable claims (parent before
    /// descendants, ascending by id). Returns the number deleted, or <c>null</c> when a lock was
    /// busy or lost. Claim tombstones remain behind with ownership and input fields cleared.
    /// </summary>
    private async Task<long?> DeleteRunAsync(
        string rootId, InternalCaller caller, ISeatErasureStore? seatStore, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var distributed = sp.GetService<IDistributedLockProvider>();
        var local = sp.GetService<BrainCellInstanceLocks>();
        var claimFence = sp.GetService<IRunClaimFence>();

        var held = new Stack<DesktopCellRetentionService.ClaimedLockHandle>();
        var claimScopes = new Stack<IDisposable>();
        var effectiveCt = ct;
        try
        {
            // Root first (even if already gone; its lock + claim guard spawning), then descendants BFS ascending.
            var rootHandle = await DesktopCellRetentionService.AcquireAsync(
                distributed, local, rootId, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
            held.Push(rootHandle);
            if (rootHandle.Lease is { } rootLease)
                claimScopes.Push(WorkflowRunClaimContext.Push(rootLease));
            effectiveCt = rootHandle.Token;

            var lockedIds = new HashSet<string>(StringComparer.Ordinal) { rootId };
            var frontier = new List<string> { rootId };
            while (frontier.Count > 0)
            {
                var nextLevel = await ChildrenOfManyAsync(store, frontier, effectiveCt).ConfigureAwait(false);
                frontier.Clear();
                foreach (var child in nextLevel)
                {
                    if (!lockedIds.Add(child.Id)) continue;
                    var childHandle = await DesktopCellRetentionService.AcquireAsync(
                        distributed, local, child.Id, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
                    held.Push(childHandle);
                    if (childHandle.Lease is { } childLease)
                        claimScopes.Push(WorkflowRunClaimContext.Push(childLease));
                    effectiveCt = childHandle.Token;
                    frontier.Add(child.Id);
                }
            }

            // Re-read under every lock and durable claim: the run cannot change now.
            var root = await store.FindAsync(new WorkflowInstanceFilter { Id = rootId }, effectiveCt).ConfigureAwait(false);
            var descendants = await AllDescendantsAsync(store, rootId, effectiveCt).ConfigureAwait(false);
            var ids = descendants.Where(c => Owns(c, caller)).Select(c => c.Id).ToList();
            if (root is not null && Owns(root, caller)) ids.Add(root.Id);
            if (ids.Count == 0) return 0;

            var manager = sp.GetRequiredService<IWorkflowInstanceManager>();
            var deleted = await manager.BulkDeleteAsync(new WorkflowInstanceFilter { Ids = ids }, effectiveCt).ConfigureAwait(false);
            if (claimFence is InMemoryRunClaimFence)
            {
                var deletedIds = ids.ToHashSet(StringComparer.Ordinal);
                foreach (var h in held)
                    if (h.Lease is { } l && deletedIds.Contains(l.InstanceId))
                        await claimFence.ClearBookmarkClaimAsync(l.InstanceId, l.Generation, CancellationToken.None).ConfigureAwait(false);
                await claimFence.ClearOwnershipAsync(ids, CancellationToken.None).ConfigureAwait(false);
            }
            if (seatStore is not null)
                await seatStore.ClearUnreadableAttemptsAsync(ids, CancellationToken.None).ConfigureAwait(false);
            return deleted;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (RunClaimLostException)
        {
            return null;
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            while (claimScopes.Count > 0)
                claimScopes.Pop().Dispose();
            while (held.Count > 0)
                await held.Pop().DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Force-deletes an unreadable run (after exceeding <see cref="UnreadableForceDeleteAfterFailures"/>)
    /// under parent-before-child locks and durable claims, verifying exact structured ownership under lock.
    /// </summary>
    private async Task<long?> ForceDeleteUnreadableRunAsync(
        string rootId,
        IReadOnlyCollection<string> knownUnreadableIds,
        InternalCaller caller,
        ISeatErasureStore? seatStore,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var distributed = sp.GetService<IDistributedLockProvider>();
        var local = sp.GetService<BrainCellInstanceLocks>();
        var claimFence = sp.GetService<IRunClaimFence>();
        var manager = sp.GetRequiredService<IWorkflowInstanceManager>();

        var held = new Stack<DesktopCellRetentionService.ClaimedLockHandle>();
        var claimScopes = new Stack<IDisposable>();
        var effectiveCt = ct;
        try
        {
            var rootHandle = await DesktopCellRetentionService.AcquireAsync(
                distributed, local, rootId, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
            held.Push(rootHandle);
            if (rootHandle.Lease is { } rootLease)
                claimScopes.Push(WorkflowRunClaimContext.Push(rootLease));
            effectiveCt = rootHandle.Token;

            var treeIds = new List<string> { rootId };
            var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
            var frontier = new List<string> { rootId };
            while (frontier.Count > 0 && seatStore is not null)
            {
                var next = new List<string>();
                foreach (var parentId in frontier)
                {
                    foreach (var childId in await seatStore.GetChildInstanceIdsAsync(parentId, effectiveCt).ConfigureAwait(false))
                    {
                        if (seen.Add(childId)) next.Add(childId);
                    }
                }
                next.Sort(StringComparer.Ordinal);
                frontier = next;
                foreach (var childId in next)
                {
                    var childHandle = await DesktopCellRetentionService.AcquireAsync(
                        distributed, local, childId, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
                    held.Push(childHandle);
                    if (childHandle.Lease is { } childLease)
                        claimScopes.Push(WorkflowRunClaimContext.Push(childLease));
                    effectiveCt = childHandle.Token;
                    treeIds.Add(childId);
                }
            }
            foreach (var extra in knownUnreadableIds.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!seen.Add(extra)) continue;
                var extraHandle = await DesktopCellRetentionService.AcquireAsync(
                    distributed, local, extra, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
                held.Push(extraHandle);
                if (extraHandle.Lease is { } extraLease)
                    claimScopes.Push(WorkflowRunClaimContext.Push(extraLease));
                effectiveCt = extraHandle.Token;
                treeIds.Add(extra);
            }

            // Re-verify structured ownership under the locks before deleting anything.
            var store = sp.GetRequiredService<IWorkflowInstanceStore>();
            var verifiedOwner = false;
            foreach (var id in treeIds)
            {
                if (claimFence is not null
                    && await claimFence.TryGetOwnershipAsync(id, effectiveCt).ConfigureAwait(false) is { } own
                    && MatchesCaller(own, caller))
                {
                    verifiedOwner = true;
                    break;
                }
                try
                {
                    var loaded = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, effectiveCt).ConfigureAwait(false);
                    if (loaded is not null && Owns(loaded, caller))
                    {
                        verifiedOwner = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Row itself is unreadable; keep checking claim ownership and other members of the run.
                }
            }
            if (!verifiedOwner)
                return null;

            long deleted;
            if (seatStore is PostgresSeatErasureStore)
            {
                deleted = await seatStore.ForceDeleteInstanceRowsAsync(treeIds, effectiveCt).ConfigureAwait(false);
            }
            else
            {
                deleted = await manager.BulkDeleteAsync(new WorkflowInstanceFilter { Ids = treeIds }, effectiveCt).ConfigureAwait(false);
                if (claimFence is not null)
                {
                    if (claimFence is InMemoryRunClaimFence)
                    {
                        var deletedSet = treeIds.ToHashSet(StringComparer.Ordinal);
                        foreach (var h in held)
                            if (h.Lease is { } l && deletedSet.Contains(l.InstanceId))
                                await claimFence.ClearBookmarkClaimAsync(l.InstanceId, l.Generation, CancellationToken.None).ConfigureAwait(false);
                    }
                    await claimFence.ClearOwnershipAsync(treeIds, CancellationToken.None).ConfigureAwait(false);
                }
                if (seatStore is not null)
                    await seatStore.ClearUnreadableAttemptsAsync(treeIds, CancellationToken.None).ConfigureAwait(false);
            }

            return deleted;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (RunClaimLostException)
        {
            return null;
        }
        catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            while (claimScopes.Count > 0)
                claimScopes.Pop().Dispose();
            while (held.Count > 0)
                await held.Pop().DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<WorkflowInstance>> ChildrenOfManyAsync(
        IWorkflowInstanceStore store, ICollection<string> parentIds, CancellationToken ct)
        => (await store.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = parentIds }, ct).ConfigureAwait(false))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

    private static async Task<List<WorkflowInstance>> AllDescendantsAsync(
        IWorkflowInstanceStore store, string rootId, CancellationToken ct)
    {
        var result = new List<WorkflowInstance>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var frontier = new List<string> { rootId };
        while (frontier.Count > 0)
        {
            var level = await ChildrenOfManyAsync(store, frontier, ct).ConfigureAwait(false);
            frontier.Clear();
            foreach (var child in level)
            {
                if (!seen.Add(child.Id)) continue;
                result.Add(child);
                frontier.Add(child.Id);
            }
        }
        return result;
    }
}
