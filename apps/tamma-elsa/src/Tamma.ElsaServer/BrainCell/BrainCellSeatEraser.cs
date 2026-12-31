using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Medallion.Threading;
using Tamma.ElsaServer.BrainCell.Blocks;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Erases one seat's run data from this cell when its Tamma AI account is deleted
/// (<c>POST /internal/brain/v1/seats/erase</c>, called by the gateway's seat erase).
///
/// <para>Deletes every workflow instance, of any definition and status, whose
/// <c>Tamma:BrainCell:TenantId</c>, <c>SeatId</c> and <c>Pool</c> properties match the caller,
/// grouped into runs (a root and its fan-out children). A child whose root is already gone is
/// deleted too. Each run is deleted under the bridge's per-instance locks (root first, then
/// children), re-checked under the lock, and removed through
/// <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/> so bookmarks, activity records and
/// execution logs go too.</para>
///
/// <para>The scan pages instance ids and loads state in batches, so it does not hold every
/// instance in memory. The lock wait is short because this is an HTTP call: when a run is busy
/// the other runs are still deleted and the call answers 503 <c>seat_busy</c>; the gateway
/// retries. A run that cannot be read could be the seat's, so then the call answers 503
/// <c>seat_erase_not_complete</c>, also after the rest is deleted. A repeat call finds nothing and returns 0.</para>
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger)
{
    public const string BusyError = "seat_busy";

    /// <summary>A run could not be read, so nobody can say whether it is the seat's: what can be read is deleted, and the answer is not "complete".</summary>
    public const string NotCompleteError = "seat_erase_not_complete";
    public const int PageSize = 100;

    /// <summary>How long to wait for one run instance's lock before answering busy.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<BrainCellResult<EraseSeatResponse>> EraseAsync(InternalCaller caller, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(caller.TenantId) || string.IsNullOrEmpty(caller.SeatId))
            return BrainCellResult<EraseSeatResponse>.Fail(400, "invalid_caller");

        var (runs, unreadable) = await OwnedRunIdsAsync(caller, ct).ConfigureAwait(false);
        long deleted = 0;
        var busy = 0;
        foreach (var rootId in runs)
        {
            try
            {
                var result = await DeleteRunAsync(rootId, caller, ct).ConfigureAwait(false);
                if (result is null) busy++;
                else deleted += result.Value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A part of this run cannot be read or deleted now. The other runs still go.
                unreadable++;
                logger.LogWarning("Seat erase could not delete a run ({Error}).", ex.GetType().Name);
            }
        }

        var (inBlocks, unclear) = await EraseInBlocksAsync(caller, ct).ConfigureAwait(false);
        deleted += inBlocks;
        unreadable += unclear;

        logger.LogInformation("Seat erase deleted {Count} workflow instance(s); {Busy} run(s) were busy, {Unreadable} could not be read.", deleted, busy, unreadable);
        return busy > 0 ? BrainCellResult<EraseSeatResponse>.Fail(503, BusyError)
            : unreadable > 0 ? BrainCellResult<EraseSeatResponse>.Fail(503, NotCompleteError)
            : BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
    }

    /// <summary>
    /// The seat's runs in the form <c>blocks.v1</c>: record, note and separate end of each go together. What may be the seat's and can't be
    /// told apart from somebody else's stays as it is, its id is logged for whoever runs the server, and the answer is not "complete". It
    /// waits a moment for starts of this seat that are under way; if they take longer, that isn't "complete" either.
    /// </summary>
    private async Task<(int Deleted, int Unclear)> EraseInBlocksAsync(InternalCaller caller, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IBlockTables>() is not { } tables) return default;
        try
        {
            if (tables.State != BlockTablesState.Ready) await tables.EnsureAsync(ct).ConfigureAwait(false);
            // They are not there, as this very look has seen, so nothing in them is the seat's.
            if (tables.State == BlockTablesState.Absent) return default;
            var person = ElsaBrainCellBridgeService.PersonOf(caller);
            var (count, left) = await tables.WorkAsync(BlockReads.Erase(person), t => BlockServer.Erase(t, person) is var (change, stays) ? ((change.RemovedRuns.Count, stays), change) : default, ct).ConfigureAwait(false);
            foreach (var id in left) logger.LogError("Seat erase left run {RunId} as it is: nobody can tell whose it is until it is put right.", id);
            return (count, left.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Seat erase could not look into the runs in blocks ({Error}).", ex.GetType().Name);
            return (0, 1);
        }
    }

    private bool Owns(WorkflowInstance instance, InternalCaller caller)
    {
        var state = instance.WorkflowState;
        return string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant), caller.TenantId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat), caller.SeatId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropPool), options.Pool.ToWire(), StringComparison.Ordinal);
    }

    private static string RootOf(WorkflowInstance i)
        => string.IsNullOrEmpty(i.ParentWorkflowInstanceId) ? i.Id : i.ParentWorkflowInstanceId;

    /// <summary>The root ids of every run that has at least one instance owned by the caller, and how many instances nobody can say that of.</summary>
    private async Task<(List<string> Roots, int Unreadable)> OwnedRunIdsAsync(InternalCaller caller, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var roots = new SortedSet<string>(StringComparer.Ordinal);
        var unreadable = await ReadAllAsync(scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>(),
            i => { if (Owns(i, caller)) roots.Add(RootOf(i)); }, ct).ConfigureAwait(false);
        return (roots.ToList(), unreadable);
    }

    /// <summary>
    /// Shows every instance in the store to <paramref name="each"/> and returns how many could not be read. After a page
    /// that fails its instances are shown one by one, so <paramref name="each"/> may see one twice. The ids are read first and at
    /// once: a run that is deleted meanwhile moves no other one out of the pages.
    /// </summary>
    internal static async Task<int> ReadAllAsync(IWorkflowInstanceStore store, Action<WorkflowInstance> each, CancellationToken ct)
    {
        var unreadable = 0;
        var all = await store.FindManyIdsAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false);
        foreach (var ids in all.Chunk(PageSize))
        {
            try
            {
                foreach (var i in await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false))
                    each(i);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad row must not hide the others: read this page one by one.
                foreach (var id in ids)
                {
                    try
                    {
                        var i = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                        if (i is not null) each(i);
                    }
                    catch (Exception one) when (one is not OperationCanceledException)
                    {
                        unreadable++;
                    }
                }
            }
        }
        return unreadable;
    }

    /// <summary>
    /// Deletes the caller's instances in one run under its locks and durable claims. Returns the
    /// number deleted, or <c>null</c> when a lock was busy or lost. Claim rows remain behind as
    /// tombstones so late writers cannot resurrect erased data before tombstone pruning.
    /// </summary>
    private async Task<long?> DeleteRunAsync(string rootId, InternalCaller caller, CancellationToken ct)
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
            // Root first (it may already be gone; its lock + claim still guard spawning), then children.
            // Push each claim lease directly in this method's ExecutionContext (never inside an async
            // helper) so AsyncLocal flows into BulkDeleteAsync and its EF Core fencing interceptors.
            var rootHandle = await DesktopCellRetentionService.AcquireAsync(
                distributed, local, rootId, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
            held.Push(rootHandle);
            if (rootHandle.Lease is { } rootLease)
                claimScopes.Push(WorkflowRunClaimContext.Push(rootLease));
            effectiveCt = rootHandle.Token;

            foreach (var child in await ChildrenAsync(store, rootId, effectiveCt).ConfigureAwait(false))
            {
                var childHandle = await DesktopCellRetentionService.AcquireAsync(
                    distributed, local, child.Id, effectiveCt, LockTimeout, claimFence).ConfigureAwait(false);
                held.Push(childHandle);
                if (childHandle.Lease is { } childLease)
                    claimScopes.Push(WorkflowRunClaimContext.Push(childLease));
                effectiveCt = childHandle.Token;
            }

            // Re-read under every lock and durable claim: the run cannot change now.
            var root = await store.FindAsync(new WorkflowInstanceFilter { Id = rootId }, effectiveCt).ConfigureAwait(false);
            var children = await ChildrenAsync(store, rootId, effectiveCt).ConfigureAwait(false);
            var ids = children.Where(c => Owns(c, caller)).Select(c => c.Id).ToList();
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

    private static async Task<List<WorkflowInstance>> ChildrenAsync(IWorkflowInstanceStore store, string rootId, CancellationToken ct)
        => (await store.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { rootId } }, ct).ConfigureAwait(false))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .ToList();
}
