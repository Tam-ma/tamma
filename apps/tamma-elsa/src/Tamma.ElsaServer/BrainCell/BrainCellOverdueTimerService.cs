using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Periodically reconciles unsettled pending receipts and overdue <c>Elsa.Delay</c> deadlines
/// across cells sharing one pool database via indexed queries on <see cref="IRunClaimFence"/>.
///
/// <para>Waits until the cell passes its readiness check (seeded definitions and active flow set),
/// runs the repeatable startup backfill of <c>due_at</c>/<c>accepted_at</c>, runs its first drain
/// pass right away, and then sweeps periodically until host shutdown.</para>
/// </summary>
public sealed class BrainCellOverdueTimerService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellOverdueTimerService> logger,
    WorkflowSeedReadiness? readiness = null,
    BrainFlowStoreState? flowState = null,
    BrainCellTakeoverMetrics? metrics = null) : BackgroundService
{
    public static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultOverdueGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultPerRunTimeout = BrainCellTakeover.DefaultPerRunTimeout;
    public static readonly TimeSpan DefaultBackoffBase = BrainCellTakeover.DefaultBackoffBase;
    public static readonly TimeSpan DefaultBackoffMax = BrainCellTakeover.DefaultBackoffMax;
    public static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan DefaultBackfillInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultTombstonePruneInterval = TimeSpan.FromMinutes(30);
    public const int DefaultBatchSize = BrainCellTakeover.DefaultBatchSize;
    public const int DefaultMaxConcurrency = BrainCellTakeover.DefaultMaxConcurrency;

    private readonly BrainCellTakeoverMetrics _metrics = metrics ?? new BrainCellTakeoverMetrics();
    private readonly bool _ownsMetrics = metrics is null;
    private volatile bool _backfillComplete;
    private DateTimeOffset _lastBackfillAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBackfillAttemptAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTombstonePruneAt = DateTimeOffset.MinValue;
    private int _maintenanceRunning;

    /// <summary>Whether startup backfill has completed across all pages.</summary>
    public bool BackfillComplete => _backfillComplete;

    /// <summary>Page size used by startup backfill (overridable in tests).</summary>
    internal int BackfillPageSize { get; init; } = BrainCellTakeover.BackfillPageSize;

    /// <summary>Interval between sweeps when the queues are empty.</summary>
    public TimeSpan SweepInterval { get; init; } = DefaultSweepInterval;

    /// <summary>Grace period past due / receipt acceptance before a peer reconciles a run.</summary>
    public TimeSpan OverdueGrace { get; init; } = DefaultOverdueGrace;

    /// <summary>Batch size claimed per indexed query.</summary>
    public int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>Maximum number of runs processed concurrently during a drain.</summary>
    public int MaxConcurrency { get; init; } = DefaultMaxConcurrency;

    /// <summary>Short lock acquisition timeout so busy runs are skipped promptly.</summary>
    public TimeSpan LockTimeout { get; init; } = DefaultLockTimeout;

    /// <summary>Per-run timeout so one slow read/execution never blocks other runs.</summary>
    public TimeSpan PerRunTimeout { get; init; } = DefaultPerRunTimeout;

    /// <summary>Base exponential backoff for failing or deferred runs.</summary>
    public TimeSpan BackoffBase { get; init; } = DefaultBackoffBase;

    /// <summary>Maximum backoff between retries of a failing or deferred run.</summary>
    public TimeSpan BackoffMax { get; init; } = DefaultBackoffMax;

    /// <summary>Interval between periodic deadline backfill passes (also runs while due work keeps arriving).</summary>
    public TimeSpan BackfillInterval { get; init; } = DefaultBackfillInterval;

    /// <summary>Interval between periodic cleanup passes for expired orphan claim rows (both Desktop and SaaS pools).</summary>
    public TimeSpan TombstonePruneInterval { get; init; } = DefaultTombstonePruneInterval;

    /// <summary>How often a continuous drain checks whether backfill or orphan claim cleanup is due.</summary>
    public TimeSpan MaintenanceCheckInterval { get; init; } = BrainCellTakeover.DefaultMetricsRefreshInterval;

    /// <summary>Retention window for orphan claim rows without a workflow instance.</summary>
    public TimeSpan TombstoneRetention { get; init; } = PostgresRunClaimFence.DefaultTombstoneRetention;

    /// <summary>Metrics instance tracking unsettled receipts, overdue deadlines, and backfill unreadable count.</summary>
    public BrainCellTakeoverMetrics Metrics => _metrics;

    /// <summary>Test seam invoked right before acquiring each candidate's instance lock.</summary>
    internal Func<string, Task>? BeforeLockForTesting { get; set; }

    /// <summary>Every enabled Brain cell, in both Desktop and SaaS pools.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell reconciliation service on: grace={GraceSeconds}s, interval={IntervalSeconds}s, concurrency={Concurrency}.",
            (int)OverdueGrace.TotalSeconds, (int)SweepInterval.TotalSeconds, MaxConcurrency);

        await using (var waitScope = scopeFactory.CreateAsyncScope())
        {
            try
            {
                await StartupSchemaReadiness.WaitAsync(waitScope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }

        while (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
        {
            if (stoppingToken.IsCancellationRequested) return;
            try { await Task.Delay(ReadyPollInterval, time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
        }

        using var timer = new PeriodicTimer(SweepInterval, time);
        do
        {
            if (stoppingToken.IsCancellationRequested) return;
            if (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness) || !IsSchemaReady())
                continue;

            await RunMaintenanceIfDueAsync(stoppingToken).ConfigureAwait(false);

            try
            {
                await SweepOnceCoreAsync(stoppingToken, onPeriodicMaintenance: RunMaintenanceIfDueAsync).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Brain cell reconciliation sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }

            await RunMaintenanceIfDueAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private async Task RunMaintenanceIfDueAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness) || !IsSchemaReady())
            return;
        if (Interlocked.CompareExchange(ref _maintenanceRunning, 1, 0) != 0)
            return;
        try
        {
            var now = time.GetUtcNow();
            var retryInterval = SweepInterval < BackfillInterval ? SweepInterval : BackfillInterval;
            var backfillDue = (!_backfillComplete && now - _lastBackfillAttemptAt >= retryInterval)
                || now - _lastBackfillAt >= BackfillInterval;
            if (backfillDue)
            {
                _lastBackfillAttemptAt = now;
                try
                {
                    var filled = await BackfillAsync(ct).ConfigureAwait(false);
                    if (filled > 0)
                        logger.LogInformation("Brain cell deadline backfill recorded {Count} open deadline(s).", filled);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Brain cell deadline backfill failed ({ErrorType}); retrying later.", ex.GetType().Name);
                }
            }

            now = time.GetUtcNow();
            if (now - _lastTombstonePruneAt >= TombstonePruneInterval)
            {
                try
                {
                    await PruneExpiredClaimsAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Brain cell expired claim cleanup failed ({ErrorType}); retrying later.", ex.GetType().Name);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _maintenanceRunning, 0);
        }
    }

    /// <summary>Runs the repeatable deadline backfill and returns how many open deadlines were recorded.</summary>
    public async Task<int> BackfillAsync(CancellationToken ct)
    {
        if (!AppliesTo(options) || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness) || !IsSchemaReady())
            return 0;
        _lastBackfillAttemptAt = time.GetUtcNow();
        var (filled, complete) = await CreateTakeover().BackfillAsync(ct, BackfillPageSize).ConfigureAwait(false);
        _backfillComplete = complete;
        if (complete) _lastBackfillAt = time.GetUtcNow();
        return filled;
    }

    /// <summary>Prunes expired orphan claim rows without a workflow instance using the claim store's clock (both Desktop and SaaS pools).</summary>
    public async Task<int> PruneExpiredClaimsAsync(CancellationToken ct)
    {
        if (!AppliesTo(options) || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness))
            return 0;
        await using var scope = scopeFactory.CreateAsyncScope();
        if (!StartupSchemaReadiness.IsReady(scope.ServiceProvider))
            return 0;
        var claimFence = scope.ServiceProvider.GetService<IRunClaimFence>();
        if (claimFence is null || !claimFence.IsReady)
            return 0;
        var dbNow = await claimFence.GetCurrentTimeAsync(ct).ConfigureAwait(false);
        var pruned = await claimFence.PruneExpiredTombstonesAsync(dbNow - TombstoneRetention, ct).ConfigureAwait(false);
        _lastTombstonePruneAt = time.GetUtcNow();
        return pruned;
    }

    /// <summary>Drains all currently due pending receipts and overdue deadlines and returns how many were handled.</summary>
    public Task<int> SweepOnceAsync(CancellationToken ct)
        => SweepOnceCoreAsync(ct, onPeriodicMaintenance: null);

    private Task<int> SweepOnceCoreAsync(CancellationToken ct, Func<CancellationToken, Task>? onPeriodicMaintenance)
    {
        if (!AppliesTo(options) || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness) || !IsSchemaReady())
            return Task.FromResult(0);
        return CreateTakeover().SweepOnceAsync(
            OverdueGrace, LockTimeout, PerRunTimeout, BatchSize, MaxConcurrency, BackoffBase, BackoffMax, ct,
            BeforeLockForTesting,
            onPeriodicMaintenance: onPeriodicMaintenance,
            maintenanceInterval: MaintenanceCheckInterval);
    }

    private bool IsSchemaReady()
    {
        using var scope = scopeFactory.CreateScope();
        return StartupSchemaReadiness.IsReady(scope.ServiceProvider);
    }

    private BrainCellTakeover CreateTakeover()
        => new(scopeFactory, options, time, _metrics, logger, readiness);

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_ownsMetrics) _metrics.Dispose();
    }
}
