using System.Diagnostics.Metrics;
using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>One Desktop workflow instance as the retention rules see it.</summary>
public sealed record RetentionInstance(string Id, string? CorrelationId, DateTimeOffset LastUpdated)
{
    public static RetentionInstance From(WorkflowInstanceSummary s)
        => new(s.Id, s.CorrelationId, s.UpdatedAt ?? s.CreatedAt);
}

/// <summary>
/// The pure rules of Desktop-cell run retention. A <b>run</b> is every Desktop instance that
/// shares a correlation id (the root and its fan-out children all carry the run id); an
/// instance without one is a run on its own. A run expires only when <b>every</b> instance in
/// it was last updated before the cutoff, so a parent parked at fan-in is never deleted while a
/// child is still progressing. Running and suspended instances are included: a Desktop run
/// that has not moved for the retention window is abandoned.
/// </summary>
public static class DesktopRunRetention
{
    /// <summary>Elsa definitions whose instances hold Desktop (Tamma AI) run data.</summary>
    public static readonly IReadOnlyList<string> DefinitionIds = new[]
    {
        DesktopIssueCycleWorkflow.WorkflowDefinitionId,
        DesktopSubtaskWorkflow.WorkflowDefinitionId,
    };

    /// <summary>Instances last updated strictly before this instant are past retention.</summary>
    public static DateTimeOffset Cutoff(DateTimeOffset now, int retentionHours)
    {
        if (retentionHours < 1)
            throw new ArgumentOutOfRangeException(nameof(retentionHours), "Retention must be at least 1 hour.");
        return now - TimeSpan.FromHours(retentionHours);
    }

    /// <summary>
    /// Ids to delete: every instance of each expired run that appears in <paramref name="candidates"/>.
    /// <paramref name="runMembers"/> is every Desktop instance sharing a candidate's correlation id
    /// (old or new); it may overlap <paramref name="candidates"/>.
    /// </summary>
    public static IReadOnlyList<string> SelectExpired(
        IEnumerable<RetentionInstance> candidates,
        IEnumerable<RetentionInstance> runMembers,
        DateTimeOffset cutoff)
    {
        static string RunKey(RetentionInstance i) => string.IsNullOrEmpty(i.CorrelationId) ? "id:" + i.Id : "run:" + i.CorrelationId;

        var byId = new Dictionary<string, RetentionInstance>(StringComparer.Ordinal);
        foreach (var i in candidates.Concat(runMembers)) byId[i.Id] = i;

        var candidateRuns = candidates.Select(RunKey).ToHashSet(StringComparer.Ordinal);
        return byId.Values
            .GroupBy(RunKey, StringComparer.Ordinal)
            .Where(run => candidateRuns.Contains(run.Key) && run.All(i => i.LastUpdated < cutoff))
            .SelectMany(run => run.Select(i => i.Id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// Counters for Desktop-cell retention. Self-registering meter (the
/// <c>DimensionalProjectionMetrics</c> pattern): registering the singleton makes it discoverable.
/// </summary>
public sealed class DesktopCellRetentionMetrics : IDisposable
{
    public const string MeterName = "Tamma.BrainCell.Retention";

    private readonly Meter _meter;
    private readonly Counter<long> _deleted;
    private readonly Counter<long> _sweeps;
    private readonly Counter<long> _failures;

    public DesktopCellRetentionMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _deleted = _meter.CreateCounter<long>("tamma.brain_cell.retention.instances_deleted",
            description: "Desktop workflow instances deleted because their run passed the retention window.");
        _sweeps = _meter.CreateCounter<long>("tamma.brain_cell.retention.sweeps",
            description: "Completed Desktop retention sweeps.");
        _failures = _meter.CreateCounter<long>("tamma.brain_cell.retention.failures",
            description: "Desktop retention sweeps that failed.");
    }

    public void RecordSweep(long deleted)
    {
        _sweeps.Add(1);
        if (deleted > 0) _deleted.Add(deleted);
    }

    public void RecordFailure() => _failures.Add(1);

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Deletes Tamma AI run data from a <b>Desktop-pool</b> cell once a run has not been updated for
/// <see cref="BrainCellOptions.RunRetentionHours"/> (default 48, the privacy policy's promise).
///
/// <para>Deletion goes through <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/>, which
/// publishes Elsa's <c>WorkflowInstancesDeleting</c> notification; Elsa 3.5's runtime handlers
/// then delete the instances' bookmarks, activity execution records and workflow execution log
/// records before the instance rows go. Everything the Desktop bridge keeps per run (issue
/// JSON, tenant/seat properties, step mailbox, event ledger) lives in the instance's
/// <c>WorkflowState</c> and goes with it.</para>
///
/// <para>Work is bounded: at most <see cref="MaxBatchesPerSweep"/> batches of
/// <see cref="BatchSize"/> candidates per sweep; anything left is picked up by the next sweep.
/// Logs carry counts only. In any other pool (or with the bridge off) the service does nothing.</para>
/// </summary>
public sealed class DesktopCellRetentionService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    DesktopCellRetentionMetrics metrics,
    ILogger<DesktopCellRetentionService> logger) : BackgroundService
{
    public const int BatchSize = 100;
    public const int MaxBatchesPerSweep = 50;

    /// <summary>Whether this cell keeps Desktop run data and so must enforce retention.</summary>
    public static bool AppliesTo(BrainCellOptions options)
        => options.Enabled && options.Pool == CellPool.Desktop;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options))
        {
            logger.LogDebug("Desktop run retention is off: this is not a Desktop-pool cell.");
            return;
        }

        logger.LogInformation(
            "Desktop run retention on: deleting runs idle for {RetentionHours}h, sweeping every {SweepMinutes} min.",
            options.RunRetentionHours, options.RetentionSweepMinutes);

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
                metrics.RecordFailure();
                logger.LogError("Desktop run retention sweep failed ({ErrorType}); retrying next sweep.", ex.GetType().Name);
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
    /// Runs one bounded sweep and returns how many workflow instances were deleted. A no-op
    /// (returns 0) when <see cref="AppliesTo"/> is false.
    /// </summary>
    public async Task<long> SweepOnceAsync(CancellationToken ct)
    {
        if (!AppliesTo(options)) return 0;

        var cutoff = DesktopRunRetention.Cutoff(time.GetUtcNow(), options.RunRetentionHours);
        var order = new WorkflowInstanceOrder<DateTimeOffset>(x => x.UpdatedAt, OrderDirection.Ascending);
        long deleted = 0;
        var skip = 0;

        for (var batch = 0; batch < MaxBatchesPerSweep; batch++)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var manager = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>();

            var page = await store.SummarizeManyAsync(
                new WorkflowInstanceFilter
                {
                    DefinitionIds = DesktopRunRetention.DefinitionIds.ToList(),
                    BeforeLastUpdated = cutoff,
                },
                PageArgs.FromRange(skip, BatchSize), order, ct).ConfigureAwait(false);
            var candidates = page.Items.Select(RetentionInstance.From).ToList();
            if (candidates.Count == 0) break;

            var correlationIds = candidates
                .Select(c => c.CorrelationId)
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.Ordinal)
                .Cast<string>()
                .ToList();
            var members = correlationIds.Count == 0
                ? new List<RetentionInstance>()
                : (await store.SummarizeManyAsync(
                    new WorkflowInstanceFilter
                    {
                        DefinitionIds = DesktopRunRetention.DefinitionIds.ToList(),
                        CorrelationIds = correlationIds,
                    }, ct).ConfigureAwait(false)).Select(RetentionInstance.From).ToList();

            var expired = DesktopRunRetention.SelectExpired(candidates, members, cutoff);
            if (expired.Count > 0)
            {
                // BeforeLastUpdated again: an instance touched since the page was read is spared.
                deleted += await manager.BulkDeleteAsync(new WorkflowInstanceFilter
                {
                    Ids = expired.ToList(),
                    DefinitionIds = DesktopRunRetention.DefinitionIds.ToList(),
                    BeforeLastUpdated = cutoff,
                }, ct).ConfigureAwait(false);
            }

            // Candidates kept (their run is still active) stay at the head of the ordered result;
            // step past them so the next page reaches new candidates.
            var expiredSet = expired.ToHashSet(StringComparer.Ordinal);
            skip += candidates.Count(c => !expiredSet.Contains(c.Id));

            if (candidates.Count < BatchSize) break;
        }

        metrics.RecordSweep(deleted);
        if (deleted > 0)
            logger.LogInformation("Desktop run retention deleted {Count} workflow instance(s).", deleted);
        return deleted;
    }
}
