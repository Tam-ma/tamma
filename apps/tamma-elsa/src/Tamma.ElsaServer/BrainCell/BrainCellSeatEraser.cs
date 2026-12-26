using System.Data.Common;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// <c>POST /internal/brain/v1/seats/erase</c>: commits the hashed erasure mark, runs an
/// exclusive transaction barrier on the seat, deletes every instance owned by the seat across all
/// Elsa tables in fixed batches using the shared delete path, verifies nothing remains by id, and
/// marks the owner rows erased while clearing tenant and seat ids.
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger,
    ISeatErasureStore seatStore,
    SeatErasureMetrics? metrics = null)
{
    public const string BusyError = "seat_busy";
    public const int BatchSize = 500;

    /// <summary>Lifetime of the hashed erasure mark and retention before the post-grace second pass (65 min).</summary>
    public static readonly TimeSpan SeatEraseGrace = TimeSpan.FromMinutes(65);

    /// <summary>Single request deadline covering all lock waits and database work (fits inside the gateway's 15 s).</summary>
    public static readonly TimeSpan DefaultEraseDeadline = TimeSpan.FromSeconds(12);

    /// <summary>Fixed log event id emitted once per workflow instance whose owner cannot be determined.</summary>
    public static readonly EventId UnreadableUnknownOwnerEventId =
        new(9301, "seat_erase.unreadable_instance_unknown_owner");

    internal TimeSpan EraseDeadline { get; init; } = DefaultEraseDeadline;

    public async Task<BrainCellResult<EraseSeatResponse>> EraseAsync(InternalCaller caller, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(caller.TenantId) || string.IsNullOrWhiteSpace(caller.SeatId))
            return BrainCellResult<EraseSeatResponse>.Fail(400, "invalid_caller");

        var poolWire = options.Pool.ToWire();
        var deadlineAt = DateTime.UtcNow + EraseDeadline;
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(EraseDeadline);
        var deadlineCt = deadlineCts.Token;

        TimeSpan Remaining()
        {
            var left = deadlineAt - DateTime.UtcNow;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sp = scope.ServiceProvider;

            // Refuse until owner backfill has completed and while any unknown-owner row exists.
            if (!await seatStore.IsOwnerBackfillDoneAsync(poolWire, deadlineCt).ConfigureAwait(false))
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            if (await seatStore.HasUnresolvedUnknownOwnersAsync(poolWire, deadlineCt, sp).ConfigureAwait(false))
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

            // (a) Commit the short-lived hashed erasure mark before the barrier.
            await seatStore.MarkSeatErasedAsync(
                poolWire, caller.TenantId, caller.SeatId, SeatEraseGrace, deadlineCt).ConfigureAwait(false);

            // (b) Exclusive transaction barrier: every in-flight write that missed the mark finishes first.
            var remaining = Remaining();
            if (remaining <= TimeSpan.Zero)
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            await seatStore.AcquireAndReleaseExclusiveSeatBarrierAsync(
                poolWire, caller.TenantId, caller.SeatId, remaining, deadlineCt).ConfigureAwait(false);

            // (c) All instance ids owned by this seat from tamma_brain_run_owners.
            var instanceIds = await seatStore.ListSeatInstanceIdsAsync(
                poolWire, caller.TenantId, caller.SeatId, deadlineCt).ConfigureAwait(false);

            // (d) Delete across the single canonical list of tables in fixed batches (bumping claims first).
            long deleted = 0;
            foreach (var batch in instanceIds.Chunk(BatchSize))
            {
                deleted += await seatStore.DeleteInstancesByIdsAsync(
                    batch, bumpClaims: true, deleteOwnerRows: false, deadlineCt, sp).ConfigureAwait(false);
            }

            // (e) Verify by instance id that nothing remains in any table.
            foreach (var batch in instanceIds.Chunk(BatchSize))
            {
                if (await seatStore.AnyInstanceRowsExistAsync(batch, deadlineCt, sp).ConfigureAwait(false))
                    return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            }

            if (await seatStore.HasUnresolvedUnknownOwnersAsync(poolWire, deadlineCt, sp).ConfigureAwait(false))
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

            // (f) Mark owner rows erased and clear tenant and seat ids (keep instance_id and seat_hash for the second pass).
            foreach (var batch in instanceIds.Chunk(BatchSize))
                await seatStore.MarkOwnersErasedAsync(batch, deadlineCt).ConfigureAwait(false);

            // (g) Answer erased.
            logger.LogInformation("Seat erase deleted {Count} workflow instance(s).", deleted);
            return BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
        }
        catch (SeatBusyException)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
    }

    internal static (string Pool, string TenantId, string SeatId)? ReadOwnershipFromState(WorkflowInstance instance)
    {
        var state = instance.WorkflowState;
        if (state is null) return null;
        var pool = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropPool);
        var tenant = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant);
        var seat = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat);
        return string.IsNullOrEmpty(pool) || string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(seat)
            ? null
            : (pool, tenant, seat);
    }

    internal void ReportUnknownOwner(string instanceId)
    {
        logger.LogError(
            UnreadableUnknownOwnerEventId,
            "seat_erase.unreadable_instance_unknown_owner instance_id={InstanceId}",
            instanceId);
        metrics?.RecordUnreadableUnknownOwner();
    }
}

/// <summary>
/// Background service for repeatable startup backfill of existing Brain runs into
/// <c>tamma_brain_run_owners</c> and second-pass deletion after the 65-minute grace window
/// plus pruning of expired erasure marks). Registered only when the Brain cell is enabled.
/// </summary>
public sealed class BrainCellSeatErasureMaintenanceService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ISeatErasureStore seatStore,
    SeatErasureMetrics metrics,
    TimeProvider time,
    ILogger<BrainCellSeatErasureMaintenanceService> logger,
    WorkflowSeedReadiness? seedReadiness = null) : BackgroundService
{
    public const int BackfillBatchSize = 200;
    public const int SecondPassBatchSize = 500;
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan BackfillRetryInterval = TimeSpan.FromSeconds(2);

    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;

        // Wait until schema initialization / seeding has run before touching tables.
        while (!stoppingToken.IsCancellationRequested && !seatStore.IsReady)
        {
            if (seedReadiness is { HasFailed: true })
            {
                try { await Task.Delay(BackfillRetryInterval, time, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        // Run owner backfill until complete (retrying transient DB/timeout errors).
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await RunOwnerBackfillOnceAsync(stoppingToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Brain cell owner backfill attempt failed ({ErrorType}); retrying.", ex.GetType().Name);
            }

            try { await Task.Delay(BackfillRetryInterval, time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        using var timer = new PeriodicTimer(SweepInterval, time);
        do
        {
            try
            {
                await RunSecondPassOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Brain cell seat-erasure maintenance sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// Scans existing Brain workflow instances that lack an owner row, writes each owner row
    /// from that instance's own state (never inheriting blindly from a parent), reports unreadable
    /// or ownerless Brain instances once across all cells, and skips non-Brain definitions.
    /// Returns <c>true</c> once complete, or <c>false</c> on transient database/timeout error.
    /// </summary>
    public async Task<bool> RunOwnerBackfillOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return true;
        var poolWire = options.Pool.ToWire();
        if (await seatStore.IsOwnerBackfillDoneAsync(poolWire, ct).ConfigureAwait(false))
            return true;

        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var brainDefs = await LoadBrainDefinitionIdsAsync(sp, ct).ConfigureAwait(false);

        string? afterId = null;
        while (true)
        {
            var batch = await seatStore.ListUnownedInstancesBatchAsync(afterId, BackfillBatchSize, ct, sp)
                .ConfigureAwait(false);
            if (batch.Count == 0) break;

            foreach (var row in batch)
            {
                afterId = row.InstanceId;
                if (!IsBrainDefinition(row.DefinitionId, brainDefs))
                    continue;

                WorkflowInstance? inst;
                try
                {
                    inst = await store.FindAsync(new WorkflowInstanceFilter { Id = row.InstanceId }, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransientDatabaseFailure(ex, ct))
                {
                    logger.LogWarning("Brain cell owner backfill hit transient error ({ErrorType}); retrying.", ex.GetType().Name);
                    return false;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    await ReportUnknownOnceAsync(row.InstanceId, poolWire, ct).ConfigureAwait(false);
                    continue;
                }

                if (inst is null) continue;

                var ownership = BrainCellSeatEraser.ReadOwnershipFromState(inst);
                if (ownership is null)
                {
                    await ReportUnknownOnceAsync(row.InstanceId, poolWire, ct).ConfigureAwait(false);
                    continue;
                }

                if (!string.Equals(ownership.Value.Pool, poolWire, StringComparison.Ordinal))
                    continue;

                var rootId = await ResolveRootIdForBackfillAsync(row, inst, ct).ConfigureAwait(false);
                await seatStore.BackfillOwnerRowAsync(
                    row.InstanceId, rootId, ownership.Value.Pool, ownership.Value.TenantId, ownership.Value.SeatId, ct)
                    .ConfigureAwait(false);
            }
        }

        await seatStore.MarkOwnerBackfillDoneAsync(poolWire, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// After the 65-minute grace period, deletes once more by the ids of erased owner rows
    /// across all Elsa tables, then removes those owner rows and prunes expired erasure marks.
    /// </summary>
    public async Task<long> RunSecondPassOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var poolWire = options.Pool.ToWire();
        var cutoff = time.GetUtcNow() - BrainCellSeatEraser.SeatEraseGrace;
        long totalDeleted = 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        while (true)
        {
            var expiredOwnerIds = await seatStore.ListErasedOwnerIdsBeforeAsync(cutoff, SecondPassBatchSize, ct)
                .ConfigureAwait(false);
            if (expiredOwnerIds.Count == 0) break;

            totalDeleted += await seatStore.DeleteInstancesByIdsAsync(
                expiredOwnerIds, bumpClaims: true, deleteOwnerRows: true, ct, sp).ConfigureAwait(false);
        }

        await seatStore.PruneExpiredMarksAsync(ct).ConfigureAwait(false);
        await seatStore.PruneResolvedUnknownOwnersAsync(poolWire, ct, sp).ConfigureAwait(false);
        return totalDeleted;
    }

    private async Task ReportUnknownOnceAsync(string instanceId, string poolWire, CancellationToken ct)
    {
        if (await seatStore.RecordUnknownOwnerOnceAsync(instanceId, poolWire, ct).ConfigureAwait(false))
        {
            logger.LogError(
                BrainCellSeatEraser.UnreadableUnknownOwnerEventId,
                "seat_erase.unreadable_instance_unknown_owner instance_id={InstanceId}",
                instanceId);
            metrics.RecordUnreadableUnknownOwner();
        }
    }

    private async Task<string> ResolveRootIdForBackfillAsync(
        UnownedInstanceRow row, WorkflowInstance inst, CancellationToken ct)
    {
        var parentId = inst.ParentWorkflowInstanceId ?? row.ParentWorkflowInstanceId;
        if (string.IsNullOrEmpty(parentId))
            return row.InstanceId;
        var parentRoot = await seatStore.TryGetRootIdAsync(parentId, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(parentRoot) ? parentId : parentRoot;
    }

    private static async Task<HashSet<string>> LoadBrainDefinitionIdsAsync(IServiceProvider sp, CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in ElsaBrainCellBridgeService.RootWorkflows.Keys) ids.Add(k);
        foreach (var k in ElsaBrainCellBridgeService.ChildWorkflows.Keys) ids.Add(k);

        if (sp.GetService<BrainFlowStoreState>()?.Active is { } active)
        {
            foreach (var id in active.Index.FlowIds) ids.Add(id);
            foreach (var f in active.Files) ids.Add(f.FlowId);
        }

        if (sp.GetService<IWorkflowDefinitionStore>() is { } defStore)
        {
            var defs = await defStore.FindManyAsync(new WorkflowDefinitionFilter(), ct).ConfigureAwait(false);
            foreach (var d in defs)
            {
                if (d.CustomProperties.ContainsKey(BrainFlowKeys.FlowVersion)
                    || d.CustomProperties.ContainsKey(BrainFlowKeys.CatalogSpec))
                {
                    ids.Add(d.DefinitionId);
                }
            }
        }

        return ids;
    }

    private static bool IsBrainDefinition(string definitionId, HashSet<string> brainDefinitions)
        => !string.IsNullOrEmpty(definitionId) && brainDefinitions.Contains(definitionId);

    private static bool IsTransientDatabaseFailure(Exception ex, CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested) return true;
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is TimeoutException or NpgsqlException or DbException or SeatBusyException or IOException)
                return true;
        }
        return false;
    }
}
