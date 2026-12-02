using Tamma.Core.Acceptance;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Documents;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Resumes a clarification wait from a reply on the issue. The questions are posted on the
/// issue; when a person replies there, Tamma.Api's issue-comment webhook handler forwards the
/// comment here (<c>POST /elsa/api/adl/issue-reply/resume</c>). The handler knows the tenant,
/// repository and issue, not the session id, so the wait arms a second bookmark keyed by those
/// (<see cref="LifecycleBookmarks.ForIssueReply"/>) and this endpoint resumes it on the same
/// <c>Received</c> edge as the session-keyed <see cref="DocumentInputResumeEndpoint"/>.
///
/// <para><b>Security.</b> The tenant is the receiver-resolved tenant (never read from the
/// payload) and is folded into the bookmark name, so a reply resolved to tenant A can never
/// resume tenant B's wait; a missing tenant is refused (400). More than one live wait on the
/// same issue is refused (409). Mapped with <c>.RequireAuthorization()</c> (engine service
/// only), like the sibling resume routes.</para>
///
/// <para><b>Exactly once.</b> The bookmark row is claimed (deleted by id) before the instance
/// runs, so a webhook redelivery racing the first one cannot resume twice; a claim whose run
/// fails restores the row so the wait keeps its timeout.</para>
/// </summary>
public static class IssueReplyResumeEndpoint
{
    public sealed record ResumeRequest(
        string? TenantId,
        string? Repository,
        int IssueNumber,
        string? Body,
        string? Author,
        bool AuthoredIssue = false);

    /// <summary>The answers text handed to the wait: who replied, then what they wrote.</summary>
    public static string BuildAnswer(string? author, string body)
        => string.IsNullOrWhiteSpace(author)
            ? $"Answer posted on the issue:\n\n{body}"
            : $"Answer posted on the issue by @{author}:\n\n{body}";

    public static async Task<IResult> Resume(
        [FromBody] ResumeRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.IssueReplyResume");

        if (string.IsNullOrWhiteSpace(request.TenantId))
            return Results.BadRequest(new { error = "tenantId is required" });
        if (string.IsNullOrWhiteSpace(request.Repository) || request.IssueNumber <= 0)
            return Results.BadRequest(new { error = "repository and a positive issueNumber are required" });
        if (string.IsNullOrWhiteSpace(request.Body))
            return Results.BadRequest(new { error = "body is required" });

        var isAcceptance = FinalAcceptance.IsAuthorAccept(request.Body);
        if (isAcceptance && (!request.AuthoredIssue || string.IsNullOrWhiteSpace(request.Author)))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var name = isAcceptance
            ? LifecycleBookmarks.ForIssueAcceptance(request.TenantId, request.Repository, request.IssueNumber)
            : WaitForDocumentInputActivity.IssueReplyBookmarkName(request.TenantId, request.Repository, request.IssueNumber);

        var bookmarks = (await bookmarkStore
            .FindManyAsync(new BookmarkFilter { Name = name }, ct)
            .ConfigureAwait(false)).ToList();

        if (bookmarks.Count == 0)
        {
            // Benign: most issue comments are not answers to a waiting clarification.
            logger.LogDebug("No clarification wait on {Bookmark} — nothing to resume", name);
            return Results.NotFound(new
            {
                error = "bookmark_not_found",
                bookmark = name,
                detail = "No clarification is waiting for a reply on this issue.",
            });
        }

        if (bookmarks.Count > 1)
        {
            logger.LogError(
                "Ambiguous issue-reply bookmark {Bookmark}: {Count} live waits — refusing to resume an arbitrary one",
                name, bookmarks.Count);
            return Results.Conflict(new
            {
                error = "ambiguous_bookmark",
                bookmark = name,
                count = bookmarks.Count,
                detail = "More than one clarification is waiting on this issue; refusing to resume an arbitrary one.",
            });
        }

        var bookmark = bookmarks[0];
        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);

        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(name);

        var claimed = (await bookmarkStore
            .DeleteAsync(new BookmarkFilter { BookmarkId = bookmark.Id }, ct)
            .ConfigureAwait(false)) > 0;
        if (!claimed)
        {
            logger.LogInformation("Issue-reply bookmark {Bookmark} was claimed by a concurrent resume — no-op", name);
            return Results.NotFound(new
            {
                error = "bookmark_not_found",
                bookmark = name,
                detail = "The clarification wait was already resumed.",
            });
        }

        // Same keys the wait's callback reads (WaitForDocumentInputActivity.ReadInput).
        var input = new Dictionary<string, object>
        {
            ["Received"] = true,
            ["InputJson"] = isAcceptance ? request.Body! : BuildAnswer(request.Author, request.Body!),
        };

        try
        {
            await client.RunInstanceAsync(
                new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input },
                ct).ConfigureAwait(false);
        }
        catch
        {
            await bookmarkStore.SaveAsync(bookmark, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        logger.LogInformation(
            "Resumed clarification wait {Bookmark} (instance {InstanceId}) from an issue reply",
            name, bookmark.WorkflowInstanceId);

        return Results.Ok(new
        {
            resumed = true,
            bookmark = name,
            workflowInstanceId = bookmark.WorkflowInstanceId,
        });
    }
}
