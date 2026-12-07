using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Medallion.Threading;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Erases one seat's run data from this cell when its Tamma AI account is deleted
/// (<c>POST /internal/brain/v1/seats/erase</c>, called by the gateway's seat erase).
///
/// <para>Deletes every root run whose <c>Tamma:BrainCell:TenantId</c>, <c>SeatId</c> and
/// <c>Pool</c> properties match the caller, in any status, plus its fan-out children. Each run is
/// deleted under the bridge's per-instance locks (root first, then children), the same way
/// retention deletes it, through <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/> so
/// bookmarks, activity records and execution logs go too.</para>
///
/// <para>Idempotent: a second call finds nothing and returns 0. When a run's lock is busy the
/// other runs are still deleted and the call answers 503 <c>seat_busy</c>, so the gateway retries.</para>
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger)
{
    public const string BusyError = "seat_busy";

    /// <summary>How long to wait for one run instance's lock before answering busy.</summary>
    public TimeSpan LockTimeout { get; init; } = DesktopCellRetentionService.LockTimeout;

    public async Task<BrainCellResult<EraseSeatResponse>> EraseAsync(InternalCaller caller, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(caller.TenantId) || string.IsNullOrEmpty(caller.SeatId))
            return BrainCellResult<EraseSeatResponse>.Fail(400, "invalid_caller");

        var roots = await OwnedRootIdsAsync(caller, ct).ConfigureAwait(false);
        long deleted = 0;
        var busy = 0;
        foreach (var rootId in roots)
        {
            var result = await DeleteRunAsync(rootId, caller, ct).ConfigureAwait(false);
            if (result is null) busy++;
            else deleted += result.Value;
        }

        logger.LogInformation("Seat erase deleted {Count} workflow instance(s); {Busy} run(s) were busy.", deleted, busy);
        return busy > 0
            ? BrainCellResult<EraseSeatResponse>.Fail(503, BusyError)
            : BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
    }

    private bool Owns(Elsa.Workflows.Management.Entities.WorkflowInstance instance, InternalCaller caller)
    {
        var state = instance.WorkflowState;
        return string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant), caller.TenantId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat), caller.SeatId, StringComparison.Ordinal)
            && string.Equals(ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropPool), options.Pool.ToWire(), StringComparison.Ordinal);
    }

    private async Task<List<string>> OwnedRootIdsAsync(InternalCaller caller, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var found = await store.FindManyAsync(new WorkflowInstanceFilter
        {
            DefinitionIds = ElsaBrainCellBridgeService.RootWorkflows.Values.Distinct(StringComparer.Ordinal).ToList(),
        }, ct).ConfigureAwait(false);
        return found
            .Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId) && Owns(i, caller))
            .Select(i => i.Id)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Deletes one run under its locks. Returns the instances deleted (0 when it is gone or no
    /// longer the caller's), or <c>null</c> when a lock was busy.
    /// </summary>
    private async Task<long?> DeleteRunAsync(string rootId, InternalCaller caller, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var distributed = sp.GetService<IDistributedLockProvider>();
        var local = sp.GetService<BrainCellInstanceLocks>();

        var held = new Stack<IAsyncDisposable>();
        try
        {
            held.Push(await DesktopCellRetentionService.AcquireAsync(distributed, local, rootId, ct, LockTimeout).ConfigureAwait(false));
            var children = await ChildIdsAsync(store, rootId, ct).ConfigureAwait(false);
            foreach (var childId in children)
                held.Push(await DesktopCellRetentionService.AcquireAsync(distributed, local, childId, ct, LockTimeout).ConfigureAwait(false));

            // Re-read under every lock: the run cannot change now.
            var root = await store.FindAsync(new WorkflowInstanceFilter { Id = rootId }, ct).ConfigureAwait(false);
            if (root is null || !Owns(root, caller)) return 0;
            var ids = (await ChildIdsAsync(store, rootId, ct).ConfigureAwait(false)).Prepend(rootId).ToList();

            var manager = sp.GetRequiredService<IWorkflowInstanceManager>();
            return await manager.BulkDeleteAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            while (held.Count > 0)
                await held.Pop().DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> ChildIdsAsync(IWorkflowInstanceStore store, string rootId, CancellationToken ct)
        => (await store.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { rootId } }, ct).ConfigureAwait(false))
            .Select(i => i.Id)
            .Order(StringComparer.Ordinal)
            .ToList();
}
