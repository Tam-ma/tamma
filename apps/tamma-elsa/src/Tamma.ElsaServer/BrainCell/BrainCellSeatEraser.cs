using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Medallion.Threading;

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
/// retries. A repeat call finds nothing and returns 0.</para>
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger)
{
    public const string BusyError = "seat_busy";
    public const int PageSize = 100;

    /// <summary>How long to wait for one run instance's lock before answering busy.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<BrainCellResult<EraseSeatResponse>> EraseAsync(InternalCaller caller, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(caller.TenantId) || string.IsNullOrEmpty(caller.SeatId))
            return BrainCellResult<EraseSeatResponse>.Fail(400, "invalid_caller");

        IAsyncDisposable? seatHandle = null;
        try
        {
            await using (var lockScope = scopeFactory.CreateAsyncScope())
            {
                if (lockScope.ServiceProvider.GetService<IBrainCellSeatLock>() is { } seatLock)
                {
                    seatHandle = await seatLock.AcquireExclusiveAsync(
                        options.Pool, caller.TenantId, caller.SeatId, LockTimeout, ct).ConfigureAwait(false);
                }
            }

            var runs = await OwnedRunIdsAsync(caller, ct).ConfigureAwait(false);
            long deleted = 0;
            var busy = 0;
            foreach (var rootId in runs)
            {
                var result = await DeleteRunAsync(rootId, caller, ct).ConfigureAwait(false);
                if (result is null) busy++;
                else deleted += result.Value;
            }

            if (busy == 0)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<IWorkflowStartLedger>() is { } startLedger)
                    await startLedger.EraseSeatRecordsAsync(options.Pool.ToWire(), caller.TenantId, caller.SeatId, ct)
                        .ConfigureAwait(false);
            }

            logger.LogInformation("Seat erase deleted {Count} workflow instance(s); {Busy} run(s) were busy.", deleted, busy);
            return busy > 0
                ? BrainCellResult<EraseSeatResponse>.Fail(503, BusyError)
                : BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
        }
        catch (TimeoutException)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
        finally
        {
            if (seatHandle is not null)
                await seatHandle.DisposeAsync().ConfigureAwait(false);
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

    /// <summary>The root ids of every run that has at least one instance owned by the caller.</summary>
    private async Task<List<string>> OwnedRunIdsAsync(InternalCaller caller, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var roots = new SortedSet<string>(StringComparer.Ordinal);
        var unreadable = 0;
        for (var offset = 0; ; offset += PageSize)
        {
            var page = await store.SummarizeManyAsync(new WorkflowInstanceFilter(), PageArgs.FromRange(offset, PageSize),
                new WorkflowInstanceOrder<string>(x => x.Id, OrderDirection.Ascending), ct).ConfigureAwait(false);
            if (page.Items.Count == 0) break;

            var ids = page.Items.Select(s => s.Id).ToList();
            try
            {
                foreach (var i in await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false))
                    if (Owns(i, caller)) roots.Add(RootOf(i));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad row must not block every seat's erase: read this page one by one.
                foreach (var id in ids)
                {
                    try
                    {
                        var i = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                        if (i is not null && Owns(i, caller)) roots.Add(RootOf(i));
                    }
                    catch (Exception one) when (one is not OperationCanceledException)
                    {
                        unreadable++;
                    }
                }
            }
            if (page.Items.Count < PageSize) break;
        }
        if (unreadable > 0)
            logger.LogWarning("Seat erase could not read {Count} workflow instance(s); they were skipped.", unreadable);
        return roots.ToList();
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

            // Keep start records permanently as 'ended' with seat and start_device emptied, durably marked
            // (and adopting pre-ledger roots) BEFORE deletion. If marking fails, do not delete this time.
            if (sp.GetService<IWorkflowStartLedger>() is { } startLedger)
            {
                try
                {
                    if (root is not null && Owns(root, caller))
                    {
                        var rootRunId = ElsaBrainCellBridgeService.PropString(root.WorkflowState, ElsaBrainCellBridgeService.PropRunId)
                            ?? root.CorrelationId;
                        if (!string.IsNullOrEmpty(rootRunId))
                        {
                            await startLedger.AdoptOrEraseSeatRecordAsync(
                                options.Pool.ToWire(), caller.TenantId, rootRunId, root.Id,
                                root.CreatedAt, root.DefinitionVersionId, effectiveCt).ConfigureAwait(false);
                        }
                    }
                    await startLedger.EraseSeatRecordsByInstanceIdsAsync(ids, effectiveCt).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Seat erase could not mark start ledger ended for run {RootId} ({Error}); skipping delete.",
                        rootId, ex.GetType().Name);
                    return null;
                }
            }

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
