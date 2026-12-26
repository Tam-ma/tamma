using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// <c>POST /internal/brain/v1/seats/erase</c>: verifies database triggers and absence of unowned
/// Brain runs, commits the hashed erasure mark, runs an exclusive transaction barrier on the seat,
/// marks all seat owner rows erased in one transaction (blocking all subsequent writes via the
/// database trigger), deletes all per-instance tables including claims in batches, verifies
/// nothing remains by id, clears tenant and seat ids, and answers erased.
/// </summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger,
    ISeatErasureStore seatStore)
{
    public const string BusyError = "seat_busy";
    public const int BatchSize = 500;

    /// <summary>Lifetime of the hashed erasure mark (65 min, renewed on repeated erase).</summary>
    public static readonly TimeSpan SeatEraseGrace = TimeSpan.FromMinutes(65);

    /// <summary>Retention of erased owner rows after the last erase of a seat before the second pass removes them (24 h).</summary>
    public static readonly TimeSpan ErasedOwnerRetention = TimeSpan.FromHours(24);

    /// <summary>Single request deadline covering all lock waits and database work (fits inside the gateway's 15 s).</summary>
    public static readonly TimeSpan DefaultEraseDeadline = TimeSpan.FromSeconds(12);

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

            if (!await seatStore.VerifyTriggersEnabledAsync(deadlineCt).ConfigureAwait(false))
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

            var brainDefs = await LoadBrainDefinitionIdsAsync(sp, deadlineCt).ConfigureAwait(false);
            var unownedCount = await seatStore.CountUnownedBrainInstancesAsync(brainDefs, deadlineCt, sp).ConfigureAwait(false);
            if (unownedCount > 0)
            {
                logger.LogWarning("Seat erase deferred: {Count} Brain workflow instance(s) have no owner row.", unownedCount);
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            }

            // (a) Commit the short-lived hashed erasure mark before the barrier.
            await seatStore.MarkSeatErasedAsync(
                poolWire, caller.TenantId, caller.SeatId, SeatEraseGrace, deadlineCt).ConfigureAwait(false);

            // (b) Exclusive transaction barrier: every in-flight owner reservation that missed the mark finishes first.
            var remaining = Remaining();
            if (remaining <= TimeSpan.Zero)
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            await seatStore.AcquireAndReleaseExclusiveSeatBarrierAsync(
                poolWire, caller.TenantId, caller.SeatId, remaining, deadlineCt).ConfigureAwait(false);

            // (c) Mark all owner rows of this seat erased in one short transaction (ids ordered,
            // waiting for any in-flight trigger FOR SHARE writers; subsequent writes raise P0410).
            remaining = Remaining();
            if (remaining <= TimeSpan.Zero)
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            var instanceIds = await seatStore.MarkSeatOwnersErasedAndListIdsAsync(
                poolWire, caller.TenantId, caller.SeatId, remaining, deadlineCt).ConfigureAwait(false);

            // (d) Delete across all per-instance tables (claims included) in fixed batches,
            // capturing each batch's bookmark ids before deletion so step (e) verifies bookmark-only queue items too.
            long deleted = 0;
            var batchBookmarks = new List<(string[] Batch, List<string> BookmarkIds)>();
            foreach (var batch in instanceIds.Chunk(BatchSize))
            {
                var bmIds = new List<string>();
                deleted += await seatStore.DeleteInstancesByIdsAsync(
                    batch, deleteClaimRows: true, deleteOwnerRows: false, deadlineCt, sp,
                    preserveErasedOwners: false, deletedBookmarkIds: bmIds).ConfigureAwait(false);
                batchBookmarks.Add((batch, bmIds));
            }

            // (e) Verify by instance id (and bookmark ids) that nothing remains in any table (claims included).
            foreach (var (batch, bmIds) in batchBookmarks)
            {
                if (await seatStore.AnyInstanceRowsExistAsync(batch, deadlineCt, sp, bmIds).ConfigureAwait(false))
                    return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            }

            // (f) Clear tenant and seat ids on erased owner rows (keep instance_id, seat_hash, erased_at for 24 h).
            foreach (var batch in instanceIds.Chunk(BatchSize))
                await seatStore.ClearErasedOwnerIdentifiersAsync(batch, deadlineCt).ConfigureAwait(false);

            // (g) Answer erased.
            logger.LogInformation("Seat erase deleted {Count} workflow instance(s).", deleted);
            return BrainCellResult<EraseSeatResponse>.Success(new EraseSeatResponse { Deleted = deleted });
        }
        catch (SeatBusyException)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
        catch (Exception ex) when (SeatErasureErrors.IsRetryableDbConflict(ex))
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
        }
    }

    internal static async Task<HashSet<string>> LoadBrainDefinitionIdsAsync(IServiceProvider sp, CancellationToken ct)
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
                    ids.Add(d.DefinitionId);
            }
        }

        return ids;
    }
}

/// <summary>
/// Background service for enabled Brain cells: verifies at startup whether any Brain workflow
/// instances exist without an owner row (logging one line with the count if so), runs the
/// post-retention second pass for this pool (deleting once more by id and removing owner rows
/// 24 hours after the last erase), and prunes expired erasure marks.
/// </summary>
public sealed class BrainCellSeatErasureMaintenanceService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ISeatErasureStore seatStore,
    TimeProvider time,
    ILogger<BrainCellSeatErasureMaintenanceService> logger,
    WorkflowSeedReadiness? seedReadiness = null) : BackgroundService
{
    public const int SecondPassBatchSize = 500;
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;

        while (!stoppingToken.IsCancellationRequested
               && (!seatStore.IsReady || (seedReadiness is not null && !seedReadiness.IsReady)))
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        try
        {
            await CheckUnownedBrainInstancesAtStartupAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            logger.LogWarning("Brain cell startup owner check failed ({ErrorType}).", ex.GetType().Name);
        }

        using var timer = new PeriodicTimer(SweepInterval, time);
        do
        {
            try
            {
                await RunSecondPassOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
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

    /// <summary>Checks once at startup for Brain runs lacking an owner row; logs one line with the count if any exist.</summary>
    public async Task<long> CheckUnownedBrainInstancesAtStartupAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var brainDefs = await BrainCellSeatEraser.LoadBrainDefinitionIdsAsync(sp, ct).ConfigureAwait(false);
        var count = await seatStore.CountUnownedBrainInstancesAsync(brainDefs, ct, sp).ConfigureAwait(false);
        if (count > 0)
            logger.LogWarning(
                "Brain cell found {Count} Brain workflow instance(s) without an owner row; seat erasure will answer 503.",
                count);
        return count;
    }

    /// <summary>
    /// Removes erased owner rows of this pool whose <c>erased_at</c> is at least 24 hours old
    /// after deleting all per-instance tables by id once more in the same transaction, then prunes
    /// expired erasure marks.
    /// </summary>
    public async Task<int> RunSecondPassOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var poolWire = options.Pool.ToWire();
        var cutoff = time.GetUtcNow() - BrainCellSeatEraser.ErasedOwnerRetention;
        var removed = 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        while (true)
        {
            var batchCount = await seatStore.RunSecondPassBatchAsync(
                poolWire, cutoff, SecondPassBatchSize, ct, sp).ConfigureAwait(false);
            removed += batchCount;
            if (batchCount < SecondPassBatchSize) break;
        }

        await seatStore.PruneExpiredMarksAsync(ct).ConfigureAwait(false);
        return removed;
    }
}

/// <summary>Live health check verifying seat-erasure schema readiness and enabled database triggers.</summary>
public sealed class SeatErasureHealthCheck(ISeatErasureStore seatStore) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => seatStore.IsReady && await seatStore.VerifyTriggersEnabledAsync(cancellationToken).ConfigureAwait(false)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy(seatStore.FailureReason ?? "Seat erasure schema or triggers are not ready.");
}
