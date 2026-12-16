using Elsa.KeyValues.Contracts;
using Elsa.Mediator.Contracts;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Notifications;
using Tamma.Activities.Documents;

namespace Tamma.ElsaServer.Handlers;

/// <summary>
/// Review of #758 round 2 (finding 1) — delivers a decision that arrived before its gate was stored
/// (see <see cref="EarlyDocumentDecisions"/>), once the gate is stored.
/// <para>
/// Elsa publishes <see cref="WorkflowBookmarksPersisted"/> right after the bookmarks are saved, so an
/// early decision taken here always has a stored gate to resume. The resume goes through Elsa's bookmark
/// queue, which runs after the commit releases the instance and burns the bookmark (the
/// <see cref="ReconcileBufferedAgentRunHandler"/> pattern). The other order — the gate stored after the
/// endpoint's miss but before it saved the decision — is covered by the endpoint, which looks for the
/// gate again after saving. Both take the entry through <see cref="EarlyDocumentDecisions.TakeAsync"/>,
/// which deletes it, and the bookmark is burnt by whichever resume runs first.
/// </para>
/// </summary>
public sealed class ReconcileEarlyDocumentDecisionHandler(
    IKeyValueStore keyValues,
    IBookmarkQueue bookmarkQueue,
    ILogger<ReconcileEarlyDocumentDecisionHandler> logger) : INotificationHandler<WorkflowBookmarksPersisted>
{
    // LifecycleBookmarks.ForDecisionSession: "document-decision-{tenant}-{session}".
    private const string BookmarkPrefix = "document-decision-";

    public async Task HandleAsync(WorkflowBookmarksPersisted notification, CancellationToken cancellationToken)
    {
        var early = new EarlyDocumentDecisions(keyValues);
        foreach (var bookmark in notification.Diff.Added)
        {
            var name = bookmark.Name;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(BookmarkPrefix, StringComparison.Ordinal))
                continue;

            var input = await early.TakeAsync(name, cancellationToken).ConfigureAwait(false);
            if (input is null)
                continue;

            await bookmarkQueue.EnqueueAsync(new NewBookmarkQueueItem
            {
                BookmarkId = bookmark.Id,
                Options = new() { Input = input },
            }, cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "A decision that arrived before gate {Bookmark} was stored is now delivered (bookmark {BookmarkId})",
                name, bookmark.Id);
        }
    }
}
