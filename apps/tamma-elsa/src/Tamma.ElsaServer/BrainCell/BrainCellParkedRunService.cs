using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Enums;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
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
/// never closed here: a question waits until it is answered, or until its own timeout.</para>
///
/// <para>Work is bounded to <see cref="MaxCandidatesPerSweep"/> candidates, oldest first. A run
/// that fails or is busy is left for the next sweep. Logs carry counts only.</para>
/// </summary>
public sealed class BrainCellParkedRunService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellParkedRunService> logger) : BackgroundService
{
    public const int MaxCandidatesPerSweep = 500;

    /// <summary>Elsa definitions of every instance a bridge run can hold (roots and children).</summary>
    public static readonly IReadOnlyList<string> DefinitionIds = ElsaBrainCellBridgeService.RootWorkflows.Values
        .Append(DesktopSubtaskWorkflow.WorkflowDefinitionId)
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>Every enabled cell, whatever its pool.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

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

    /// <summary>Runs one bounded sweep and returns how many runs were closed (0 when off).</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;
        var idleBefore = IdleBefore(time.GetUtcNow(), options.ParkedRunHours);

        IReadOnlyList<string> roots;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var filter = new WorkflowInstanceFilter
            {
                DefinitionIds = DefinitionIds.ToList(),
                WorkflowStatus = WorkflowStatus.Running,
                BeforeLastUpdated = idleBefore,
            };
            var candidates = (await store.SummarizeManyAsync(filter, PageArgs.FromRange(0, MaxCandidatesPerSweep),
                    new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending), ct)
                .ConfigureAwait(false)).Items.Select(s => s.Id).ToList();
            if (candidates.Count == 0) return 0;

            // A child that is parked groups under its root: the root decides for the whole run.
            var found = await store.FindManyAsync(new WorkflowInstanceFilter { Ids = candidates }, ct).ConfigureAwait(false);
            roots = found
                .Select(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId) ? i.Id : i.ParentWorkflowInstanceId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
        }

        int closed = 0, failed = 0;
        foreach (var rootId in roots)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>() is not ElsaBrainCellBridgeService bridge)
                    return closed;
                if (await bridge.ExpireParkedRunAsync(rootId, idleBefore, ct).ConfigureAwait(false))
                    closed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning("Brain cell parked-run sweep could not close a run ({ErrorType}); retrying next sweep.", ex.GetType().Name);
            }
        }

        if (closed > 0 || failed > 0)
            logger.LogInformation("Brain cell parked-run sweep closed {Closed} run(s) run_expired; {Failed} failed, left for the next sweep.",
                closed, failed);
        return closed;
    }
}
