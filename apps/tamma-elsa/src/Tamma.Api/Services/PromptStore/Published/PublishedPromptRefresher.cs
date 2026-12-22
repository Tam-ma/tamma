using Tamma.FlowStore;

namespace Tamma.Api.Services.PromptStore.Published;

/// <summary>Puts the kept prompts in use before the API takes requests, then checks the store on an interval.</summary>
public sealed class PublishedPromptRefresher(PublishedPromptReader reader, ILogger<PublishedPromptRefresher> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryAsync(reader.LoadKeptAsync, cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (reader.Missing.Count > 0)
        {
            reader.State.LastFailure = BrainFlowReasons.NotConfigured;
            logger.LogWarning("The prompt store is not read: {Settings} not set", string.Join(", ", reader.Missing));
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            await TryAsync(reader.RefreshAsync, stoppingToken).ConfigureAwait(false);
            try { await Task.Delay(reader.Refresh, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>A failure leaves the prompts in use. It is logged once, by reason and type: a message could quote a prompt.</summary>
    private async Task TryAsync(Func<CancellationToken, Task> check, CancellationToken ct)
    {
        try
        {
            await check(ct).ConfigureAwait(false);
            reader.State.LastFailure = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var (reason, what) = ex is BrainFlowRefusedException refused ? (refused.Reason, refused.What) : (BrainFlowReasons.CellError, ex.GetType().Name);
            if (reader.State.LastFailure != reason) logger.LogWarning("Prompt store check failed: {Reason} {What}", reason, what);
            reader.State.LastFailure = reason;
        }
    }
}
