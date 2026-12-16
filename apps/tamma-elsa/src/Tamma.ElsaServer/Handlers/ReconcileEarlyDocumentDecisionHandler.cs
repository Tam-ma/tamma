using Elsa.KeyValues.Contracts;
using Elsa.Mediator.Contracts;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Notifications;
using Medallion.Threading;
using Tamma.Activities.Documents;

namespace Tamma.ElsaServer.Handlers;

/// <summary>
/// Review of #758 (rounds 2 and 3) — delivers a document decision that was saved before its gate was
/// stored (see <see cref="EarlyDocumentDecisions"/>), once the gate is stored.
/// <para>
/// Elsa publishes <see cref="WorkflowBookmarksPersisted"/> right after the bookmarks are saved, so the
/// gate exists when this runs. The resume goes through Elsa's bookmark queue, which runs after the
/// commit releases the instance and burns the bookmark (the <see cref="ReconcileBufferedAgentRunHandler"/>
/// pattern). The saved answer is not removed here: it stays until the gate is answered, so if this
/// process stops before the queue item is written, <see cref="EarlyDocumentDecisionSweep"/> delivers it
/// later. A second delivery finds the bookmark already burnt and does nothing.
/// </para>
/// </summary>
public sealed class ReconcileEarlyDocumentDecisionHandler(
    IKeyValueStore keyValues,
    IBookmarkQueue bookmarkQueue,
    IServiceProvider services,
    ILogger<ReconcileEarlyDocumentDecisionHandler> logger) : INotificationHandler<WorkflowBookmarksPersisted>
{
    // LifecycleBookmarks.ForDecisionSession: "document-decision-{tenant}-{session}".
    internal const string BookmarkPrefix = "document-decision-";

    public async Task HandleAsync(WorkflowBookmarksPersisted notification, CancellationToken cancellationToken)
    {
        var early = new EarlyDocumentDecisions(keyValues, services.GetService<IDistributedLockProvider>());
        foreach (var bookmark in notification.Diff.Added)
        {
            var name = bookmark.Name;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(BookmarkPrefix, StringComparison.Ordinal))
                continue;
            if (await DeliverSavedAnswerAsync(early, bookmarkQueue, name, bookmark.Id, cancellationToken).ConfigureAwait(false))
                logger.LogInformation(
                    "A decision saved before gate {Bookmark} was stored is now queued for it (bookmark {BookmarkId})",
                    name, bookmark.Id);
        }
    }

    /// <summary>Queue the resume of <paramref name="bookmarkId"/> with the gate's saved answer, if it has one.</summary>
    internal static async Task<bool> DeliverSavedAnswerAsync(
        EarlyDocumentDecisions early, IBookmarkQueue bookmarkQueue, string name, string bookmarkId, CancellationToken ct)
    {
        await using var held = await early.LockAsync(name, ct).ConfigureAwait(false);
        var answer = await early.FindAnswerAsync(name, ct).ConfigureAwait(false);
        if (answer is null)
            return false;
        await bookmarkQueue.EnqueueAsync(new NewBookmarkQueueItem
        {
            BookmarkId = bookmarkId,
            Options = new() { Input = EarlyDocumentDecisions.AsInput(answer) },
        }, ct).ConfigureAwait(false);
        return true;
    }
}

/// <summary>
/// Review of #758 round 3 (finding 2) — the restart-safe half of early-decision delivery. Every
/// <see cref="Interval"/> (and once at start) it looks at each saved answer whose gate is stored and
/// still waiting, and queues the resume again. This covers a process that stopped after an answer was
/// saved but before its resume was queued or run. Repeating a delivery is harmless: the gate's bookmark
/// burns on the first resume, and the gate clears the saved answer when it is answered.
/// </summary>
public sealed class EarlyDocumentDecisionSweep(
    IServiceScopeFactory scopes,
    ILogger<EarlyDocumentDecisionSweep> logger) : BackgroundService
{
    /// <summary>Time between sweeps.</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await SweepOnceAsync(scope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The early document-decision sweep failed; it runs again in {Interval}", Interval);
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: queue the saved answer of every stored, single-instance gate. Returns how many were queued.</summary>
    public static async Task<int> SweepOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var early = new EarlyDocumentDecisions(
            services.GetRequiredService<IKeyValueStore>(), services.GetService<IDistributedLockProvider>());
        var bookmarkStore = services.GetRequiredService<IBookmarkStore>();
        var queue = services.GetRequiredService<IBookmarkQueue>();
        var queued = 0;
        foreach (var name in await early.ListAnsweredAsync(ct).ConfigureAwait(false))
        {
            var gates = (await bookmarkStore.FindManyAsync(new BookmarkFilter { Name = name }, ct).ConfigureAwait(false)).ToList();
            if (gates.Count != 1)
                continue; // not stored yet (the handler delivers it then), already answered, or ambiguous.
            if (await ReconcileEarlyDocumentDecisionHandler.DeliverSavedAnswerAsync(early, queue, name, gates[0].Id, ct).ConfigureAwait(false))
                queued++;
        }
        return queued;
    }
}
