using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Db;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Resumes the <c>db</c> flow's approval wait (<see cref="WaitForDbApprovalActivity"/>).
/// Tamma.Api's owner/admin-only <c>POST /api/adl/db-approval/resume</c> forwards here with the
/// caller's own tenant and the server-derived approver. The bookmark name carries tenant +
/// repository + issue + the request's approval id, so a caller can only reach a wait in its own tenant (otherwise 404);
/// more than one live wait on the name is refused (409). Mapped with
/// <c>.RequireAuthorization()</c> (engine service only), like the sibling resume routes.
/// </summary>
public static class DbApprovalResumeEndpoint
{
    public sealed record ResumeRequest(
        string? TenantId,
        string? Repository,
        int IssueNumber,
        string? ApprovalId,
        string Decision,
        string? Feedback,
        string? Approver);

    public static async Task<IResult> Resume(
        [FromBody] ResumeRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.DbApprovalResume");

        if (string.IsNullOrWhiteSpace(request.Decision))
            return Results.BadRequest(new { error = "decision is required" });
        if (string.IsNullOrWhiteSpace(request.Repository) || request.IssueNumber <= 0)
            return Results.BadRequest(new { error = "repository and a positive issueNumber are required" });
        if (string.IsNullOrWhiteSpace(request.ApprovalId))
            return Results.BadRequest(new { error = "approvalId (from the issue comment) is required" });

        var name = WaitForDbApprovalActivity.BookmarkName(request.TenantId, request.Repository, request.IssueNumber, request.ApprovalId);
        var bookmarks = (await bookmarkStore
            .FindManyAsync(new BookmarkFilter { Name = name }, ct)
            .ConfigureAwait(false)).ToList();

        if (bookmarks.Count == 0)
            return Results.NotFound(new
            {
                error = "bookmark_not_found",
                bookmark = name,
                detail = "No database step is waiting for approval on this issue.",
            });
        if (bookmarks.Count > 1)
        {
            logger.LogError("Ambiguous db-approval bookmark {Bookmark}: {Count} live instances; refusing to resume one", name, bookmarks.Count);
            return Results.Conflict(new { error = "ambiguous_bookmark", bookmark = name, count = bookmarks.Count });
        }

        var bookmark = bookmarks[0];
        var input = new Dictionary<string, object> { ["decision"] = request.Decision };
        if (request.Feedback is not null) input["feedback"] = request.Feedback;
        if (request.Approver is not null) input["approver"] = request.Approver;

        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(bookmark.Name ?? bookmark.Id);

        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input }, ct)
            .ConfigureAwait(false);

        logger.LogInformation("Resumed db-approval wait {Bookmark} (instance {InstanceId})", name, bookmark.WorkflowInstanceId);
        return Results.Ok(new { resumed = true, bookmark = name, workflowInstanceId = bookmark.WorkflowInstanceId, decision = request.Decision });
    }
}
