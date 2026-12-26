using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Periodically reconciles pending work across cells sharing one pool database:
/// <list type="bullet">
///   <item>Pending accepted stored bookmark claims (client steps, questions without deadlines,
///     and child runs).</item>
///   <item>Overdue <c>Elsa.Delay</c> waits (retry pauses and person-wait deadlines).</item>
///   <item>Suspended runs whose <c>Elsa.Delay</c> bookmark row is absent.</item>
/// </list>
///
/// <para>Waits until the cell passes its readiness check (seeded definitions and active flow set),
/// runs its first pass right away, then sweeps periodically until shutdown. Each phase uses a
/// moving ring cursor with a high-water mark, a row cap, and a time budget, with distinct starting
/// offsets per cell id.</para>
/// </summary>
public sealed class BrainCellOverdueTimerService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellOverdueTimerService> logger,
    WorkflowSeedReadiness? readiness = null,
    BrainFlowStoreState? flowState = null) : BackgroundService
{
    public static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultOverdueGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultPhaseTimeBudget = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(100);
    public const int DefaultMaxPerSweep = 200;

    private readonly BrainCellTakeoverCursors _cursors = new(options.CellId);

    /// <summary>Interval between bounded reconciliation sweeps.</summary>
    public TimeSpan SweepInterval { get; init; } = DefaultSweepInterval;

    /// <summary>Grace period past due / claim update before a peer reconciles a wait.</summary>
    public TimeSpan OverdueGrace { get; init; } = DefaultOverdueGrace;

    /// <summary>Maximum number of runs or timers handled per phase in a single sweep.</summary>
    public int MaxPerSweep { get; init; } = DefaultMaxPerSweep;

    /// <summary>Maximum wall-clock time spent per phase in a single sweep.</summary>
    public TimeSpan PhaseTimeBudget { get; init; } = DefaultPhaseTimeBudget;

    /// <summary>Short lock acquisition timeout so busy runs are skipped promptly.</summary>
    public TimeSpan LockTimeout { get; init; } = DefaultLockTimeout;

    /// <summary>Test seam invoked right before acquiring each candidate's instance lock.</summary>
    internal Func<string, Task>? BeforeLockForTesting { get; set; }

    /// <summary>Exposes cursors for cursor-offset and wrap-around tests.</summary>
    internal BrainCellTakeoverCursors Cursors => _cursors;

    /// <summary>Every enabled Brain cell, in both Desktop and SaaS pools.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell reconciliation service on: grace={GraceSeconds}s, sweeping every {IntervalSeconds}s (max {MaxPerSweep}/phase).",
            (int)OverdueGrace.TotalSeconds, (int)SweepInterval.TotalSeconds, MaxPerSweep);

        // Wait until the cell is ready, then run the first pass immediately.
        while (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness, flowState))
        {
            if (stoppingToken.IsCancellationRequested) return;
            try { await Task.Delay(ReadyPollInterval, time, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        using var timer = new PeriodicTimer(SweepInterval, time);
        do
        {
            if (stoppingToken.IsCancellationRequested) return;
            if (!DistributedLockingWorkflowRuntime.IsCellReady(options, readiness, flowState))
                continue;

            try
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Brain cell reconciliation sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs one bounded sweep across all three phases and returns how many items were handled.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options) || !DistributedLockingWorkflowRuntime.IsCellReady(options, readiness, flowState))
            return 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var takeover = new BrainCellTakeover(scope.ServiceProvider, logger);
        return await takeover.SweepOnceAsync(
            _cursors, OverdueGrace, MaxPerSweep, PhaseTimeBudget, LockTimeout, ct, BeforeLockForTesting)
            .ConfigureAwait(false);
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }
}
