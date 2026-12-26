using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Coordinate erasure, process batches and verify completion.</summary>
public sealed class BrainCellSeatEraser(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ILogger<BrainCellSeatEraser> logger,
    ISeatErasureStore seatStore)
{
    public const string BusyError = "seat_busy";
    public const int BatchSize = 500;

    private static readonly Meter SeatErasureMeter = new("Tamma.BrainCell.SeatErasure");
    private static readonly Counter<long> UnownedBlockedCounter =
        SeatErasureMeter.CreateCounter<long>("tamma.brain_cell.seat_erase.unowned_blocked");

    /// <summary>Start exclusion interval.</summary>
    public static readonly TimeSpan SeatEraseGrace = TimeSpan.FromMinutes(65);

    /// <summary>Delay before the second cleanup pass.</summary>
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

            if (!StartupSchemaReadiness.IsReady(sp)
                || !seatStore.IsReady
                || !await seatStore.VerifyTriggersEnabledAsync(deadlineCt).ConfigureAwait(false))
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);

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
                    batch, deleteOwnerRows: false, deadlineCt, sp,
                    preserveErasedOwners: false, deletedBookmarkIds: bmIds).ConfigureAwait(false);
                batchBookmarks.Add((batch, bmIds));
            }

            // (e) Verify by instance id (and bookmark ids) that nothing remains in any table (claims included).
            foreach (var (batch, bmIds) in batchBookmarks)
            {
                if (await seatStore.AnyInstanceRowsExistAsync(batch, deadlineCt, sp, bmIds).ConfigureAwait(false))
                    return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            }

            // Verify no prefixed instance or claim lacks an owner row.
            // Any unowned prefixed row blocks every erase in this pool until it is cleared.
            var unowned = await seatStore.CountUnownedBrainRowsAsync(BatchSize, deadlineCt, sp).ConfigureAwait(false);
            if (unowned > 0)
            {
                UnownedBlockedCounter.Add(unowned);
                logger.LogError(
                    "Seat erase blocked across pool: {Count} prefixed run row(s) lack an owner record; pool erases stay blocked until cleared.",
                    unowned);
                return BrainCellResult<EraseSeatResponse>.Fail(503, BusyError);
            }

            // Complete first-pass cleanup.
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
}

/// <summary>Run the scheduled second cleanup pass.</summary>
public sealed class BrainCellSeatErasureMaintenanceService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    ISeatErasureStore seatStore,
    TimeProvider time,
    ILogger<BrainCellSeatErasureMaintenanceService> logger) : BackgroundService
{
    public const int SecondPassBatchSize = 500;
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HealthyRecheckInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan UnhealthyRecheckInterval = TimeSpan.FromSeconds(5);

    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;

        try
        {
            await using var readyScope = scopeFactory.CreateAsyncScope();
            await StartupSchemaReadiness.WaitAsync(readyScope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            if (!seatStore.IsReady)
                await seatStore.WaitUntilReadyAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        DateTimeOffset? lastSweepAt = null;
        var lastTriggerCheckAt = time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            var healthy = seatStore.TriggersHealthy;
            if (!healthy || time.GetUtcNow() - lastTriggerCheckAt >= HealthyRecheckInterval)
            {
                try
                {
                    healthy = await seatStore.VerifyTriggersEnabledAsync(stoppingToken).ConfigureAwait(false);
                    lastTriggerCheckAt = time.GetUtcNow();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogWarning("Brain cell seat-erasure trigger recheck failed ({ErrorType}); retrying.", ex.GetType().Name);
                }
            }

            if (healthy && (lastSweepAt is null || time.GetUtcNow() - lastSweepAt.Value >= SweepInterval))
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
                lastSweepAt = time.GetUtcNow();
            }

            try { await Task.Delay(UnhealthyRecheckInterval, time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Run scheduled cleanup and expire completed marks.</summary>
    public async Task<int> RunSecondPassOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var poolWire = options.Pool.ToWire();
        var cutoff = time.GetUtcNow() - BrainCellSeatEraser.ErasedOwnerRetention;
        var removed = 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        if (!StartupSchemaReadiness.IsReady(sp) || !seatStore.IsReady || !seatStore.TriggersHealthy)
            return 0;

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
