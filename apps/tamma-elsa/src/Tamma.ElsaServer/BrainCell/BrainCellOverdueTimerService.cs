using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Periodically finds overdue <c>Elsa.Delay</c> waits (retry pauses and person-wait deadlines)
/// whose owning cell died and took its in-memory <c>SingleFireScheduler</c> job down with it,
/// re-checks each run under its instance lock, and re-arms it on this cell's scheduler so a
/// healthy peer completes the wait without requiring a restart.
///
/// <para>Default timing: <see cref="DefaultOverdueGrace"/> (15 s past <c>ResumeAt</c>) +
/// <see cref="DefaultSweepInterval"/> (30 s between sweeps) ⇒ worst-case pick-up lateness is
/// at most 45 seconds (under 1 minute), while healthy cells get 15 seconds of headroom to fire
/// their own timers with zero peer contention.</para>
/// </summary>
public sealed class BrainCellOverdueTimerService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellOverdueTimerService> logger) : BackgroundService
{
    public static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultOverdueGrace = TimeSpan.FromSeconds(15);
    public const int DefaultMaxPerSweep = 200;

    /// <summary>Interval between bounded overdue-timer sweeps.</summary>
    public TimeSpan SweepInterval { get; init; } = DefaultSweepInterval;

    /// <summary>How long past <c>ResumeAt</c> a timer must remain unconsumed before a peer takes it over.</summary>
    public TimeSpan OverdueGrace { get; init; } = DefaultOverdueGrace;

    /// <summary>Maximum number of overdue runs inspected and re-armed per sweep.</summary>
    public int MaxPerSweep { get; init; } = DefaultMaxPerSweep;

    /// <summary>Every enabled brain cell, in both Desktop and SaaS pools.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell overdue-timer takeover on: grace={GraceSeconds}s, sweeping every {IntervalSeconds}s (max {MaxPerSweep}/sweep).",
            (int)OverdueGrace.TotalSeconds, (int)SweepInterval.TotalSeconds, MaxPerSweep);

        using var timer = new PeriodicTimer(SweepInterval, time);
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false))
        {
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
                logger.LogWarning("Brain cell overdue-timer takeover sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }
    }

    /// <summary>Runs one bounded takeover sweep and returns how many overdue timers were re-armed.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        await using var scope = scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is not ElsaBrainCellBridgeService bridge)
            return 0;
        return await bridge.TakeOverOverdueTimersAsync(ct, OverdueGrace, MaxPerSweep).ConfigureAwait(false);
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }
}
