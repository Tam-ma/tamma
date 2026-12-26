using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Periodically picks up interrupted work left behind by a dead peer cell:
/// <list type="bullet">
///   <item>Pending accepted stored bookmark claims (client steps, questions without deadlines,
///     and child runs — no timer or client call needed).</item>
///   <item>Overdue <c>Elsa.Delay</c> waits (retry pauses and person-wait deadlines) whose owning
///     cell's in-memory <see cref="SingleFireScheduler"/> job died with it.</item>
///   <item>Suspended runs whose <c>Elsa.Delay</c> bookmark row was lost between bookmark deletion
///     and workflow state persistence.</item>
/// </list>
///
/// <para>Does nothing until the cell passes its readiness check (seeded definitions + active flow
/// set) and stops cleanly at shutdown. Under light load (when open rows fit within one sweep page),
/// default timing of <see cref="DefaultOverdueGrace"/> (15 s) + <see cref="DefaultSweepInterval"/>
/// (30 s) gives pick-up within about 45 seconds; under heavier load, moving keyset cursors advance
/// in bounded batches across sweeps so skipped or damaged rows never starve newer entries.</para>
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
    public const int DefaultMaxPerSweep = 200;

    private readonly BrainCellTakeoverCursors _cursors = new();

    /// <summary>Interval between bounded takeover sweeps.</summary>
    public TimeSpan SweepInterval { get; init; } = DefaultSweepInterval;

    /// <summary>How long past due / claim update before a peer takes over without peer contention.</summary>
    public TimeSpan OverdueGrace { get; init; } = DefaultOverdueGrace;

    /// <summary>Maximum number of runs/timers handled per phase in a single sweep.</summary>
    public int MaxPerSweep { get; init; } = DefaultMaxPerSweep;

    /// <summary>Short lock acquisition timeout so busy runs driven by a healthy peer are skipped.</summary>
    public TimeSpan LockTimeout { get; init; } = DefaultLockTimeout;

    /// <summary>Test seam invoked right before acquiring each candidate's instance lock.</summary>
    internal Func<string, Task>? BeforeLockForTesting { get; set; }

    /// <summary>Every enabled brain cell, in both Desktop and SaaS pools.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell takeover service on: grace={GraceSeconds}s, sweeping every {IntervalSeconds}s (max {MaxPerSweep}/sweep).",
            (int)OverdueGrace.TotalSeconds, (int)SweepInterval.TotalSeconds, MaxPerSweep);

        using var timer = new PeriodicTimer(SweepInterval, time);
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false))
        {
            if (stoppingToken.IsCancellationRequested)
                return;
            if (!SingleFireScheduler.IsCellReady(options, readiness, flowState))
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
                logger.LogWarning("Brain cell takeover sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
    }

    /// <summary>Runs one bounded takeover sweep and returns how many timers/claims were handled.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options) || !SingleFireScheduler.IsCellReady(options, readiness, flowState))
            return 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var takeover = new BrainCellTakeover(scope.ServiceProvider, logger);
        return await takeover.SweepOnceAsync(
            _cursors, OverdueGrace, MaxPerSweep, LockTimeout, ct, BeforeLockForTesting).ConfigureAwait(false);
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }
}
