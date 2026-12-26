using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Enums;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Closes bridge runs no client came back to, in <b>every</b> pool. A step or fan-in bookmark
/// has no deadline of its own: expiry otherwise comes only when the gateway resumes the run with
/// <c>expired: true</c>, so a client that disappears leaves the instance parked, and the SaaS
/// pool has no retention sweep to remove it.
///
/// <para>Each sweep (every <see cref="BrainCellOptions.RetentionSweepMinutes"/>) finds runs whose
/// root waits at a client step (<c>execute</c> or fan-in) and in which no instance was updated for
/// <see cref="BrainCellOptions.ParkedRunHours"/>. The bridge closes each one under the run's locks
/// (<see cref="ElsaBrainCellBridgeService.ExpireParkedRunAsync"/>): its children end
/// (<c>parent_expired</c>), then the root ends <c>run_expired</c>. A run waiting on a person is
/// never closed here: a question waits until it is answered, or until its own timeout. Neither is a
/// run waiting for a pull request's checks (<c>forge.pr.checks.wait</c>); with <c>deadline_minutes</c> that
/// holds until the deadline, and <see cref="BrainCellOptions.ParkedRunHours"/> then counts from there.</para>
///
/// <para>Work is bounded: at most <see cref="MaxCandidatesPerSweep"/> runs are tried per sweep,
/// oldest first. The store cannot filter on what a run waits for, so the sweep pages through the
/// idle instances (<see cref="PageSize"/> at a time, at most <see cref="MaxScannedPerSweep"/>) and
/// skips those that can never be closed here (a run waiting on a person or for checks). When they fill a sweep,
/// the next one goes on behind them, so they never hide a parked run. A run that fails or is busy is left for the next
/// sweep. Logs carry counts only.</para>
///
/// <para>The cell sees only its own state. A client that keeps a step open for longer than
/// <see cref="BrainCellOptions.ParkedRunHours"/> (for example, an approval prompt on the
/// computer nobody answers) looks parked to the cell, and its run is closed <c>run_expired</c>.</para>
/// </summary>
public sealed class BrainCellParkedRunService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellParkedRunService> logger) : BackgroundService
{
    public const int DefaultMaxCandidatesPerSweep = 500;
    public const int DefaultPageSize = 500;
    public const int DefaultMaxScannedPerSweep = 20_000;

    /// <summary>Most runs tried per sweep.</summary>
    public int MaxCandidatesPerSweep { get; init; } = DefaultMaxCandidatesPerSweep;

    /// <summary>Idle instances read per page.</summary>
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>Most idle instances read per sweep, eligible or not.</summary>
    public int MaxScannedPerSweep { get; init; } = DefaultMaxScannedPerSweep;

    // Where the next sweep starts reading: runs that wait for a person stay in front for as long as it takes.
    private int _scanFrom;

    /// <summary>Disabled: running runs are never ended automatically by age or inactivity.</summary>
    public static bool AppliesTo(BrainCellOptions options) => false;

    /// <summary>A run with nothing updated strictly before this is parked too long.</summary>
    public static DateTimeOffset IdleBefore(DateTimeOffset now, int parkedRunHours)
    {
        if (parkedRunHours < 1)
            throw new ArgumentOutOfRangeException(nameof(parkedRunHours), "The parked-run deadline must be at least 1 hour.");
        return now - TimeSpan.FromHours(parkedRunHours);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        logger.LogInformation(
            "Brain cell parked-run deadline on: closing runs parked at a client step for {Hours}h, sweeping every {SweepMinutes} min.",
            options.ParkedRunHours, options.RetentionSweepMinutes);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.RetentionSweepMinutes), time);
        do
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
                logger.LogError("Brain cell parked-run sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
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
    /// The instance waits on its client (an <c>execute</c> step or a fan-in). A run waiting on a
    /// person or for a pull request's checks, or with no directive, is never closed here, so it is
    /// skipped before it takes a slot.
    /// </summary>
    private static bool IsParkedAtClientStep(WorkflowInstance instance, DateTimeOffset idleBefore)
        => instance.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
           && ElsaBrainCellBridgeService.IsAtClientStep(DesktopStepMailbox.Read(raw))
           && !ElsaBrainCellBridgeService.IsOpenEndedWait(instance.WorkflowState, idleBefore);

    /// <summary>No-op: running runs are never ended automatically by age or inactivity.</summary>
    public Task<int> SweepOnceAsync(CancellationToken ct) => Task.FromResult(0);
}
