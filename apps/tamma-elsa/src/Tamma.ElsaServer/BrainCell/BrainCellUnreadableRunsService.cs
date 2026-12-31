using Elsa.Workflows.Management;
using Tamma.ElsaServer.BrainCell.Blocks;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Says once a day how many of the saved runs this cell cannot read, in every pool. As long as there is one, no seat's
/// erase answers that it is complete (<see cref="BrainCellSeatEraser.NotCompleteError"/>). The log carries the count only.
/// </summary>
public sealed class BrainCellUnreadableRunsService(
    IServiceScopeFactory scopeFactory,
    BrainCellOptions options,
    TimeProvider time,
    ILogger<BrainCellUnreadableRunsService> logger) : BackgroundService
{
    /// <summary>A cell that has just started has other work first.</summary>
    private static readonly TimeSpan FirstAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Every = TimeSpan.FromDays(1);

    /// <summary>Every enabled cell, whatever its pool.</summary>
    public static bool AppliesTo(BrainCellOptions options) => options.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!AppliesTo(options)) return;
        try
        {
            for (var wait = FirstAfter; ; wait = Every)
            {
                await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
                try { await CountAsync(stoppingToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError("The saved runs could not be counted ({Error}).", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var unreadable = await BrainCellSeatEraser.ReadAllAsync(scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>(),
            i => { if (i.WorkflowState is null) throw new InvalidOperationException("no state"); }, ct).ConfigureAwait(false);
        if (scope.ServiceProvider.GetService<IBlockTables>() is { State: BlockTablesState.Ready } tables)
        {
            var damaged = await tables.LookAsync(new BlockReads([], Shop: true, AllRuns: true), t => BlockServer.Damaged(t).Runs, ct).ConfigureAwait(false);
            foreach (var id in damaged) logger.LogError("Brain cell cannot read run {RunId}; its person can still end it.", id);
            unreadable += damaged.Count;
        }
        logger.Log(unreadable > 0 ? LogLevel.Error : LogLevel.Information, "Runs this cell cannot read: {Count}.", unreadable);
        return unreadable;
    }
}
