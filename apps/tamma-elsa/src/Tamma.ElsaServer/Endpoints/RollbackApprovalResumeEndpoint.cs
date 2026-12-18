using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.ADL;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Engine half of the emergency-rollback approval (<c>POST /elsa/api/adl/rollback-approval/resume</c>,
/// Story 41-31). <c>Tamma.Api</c>'s owner/admin-only <c>POST /api/adl/rollback-approval/resume</c>
/// forwards here with the caller's tenant and the server-derived approver. This endpoint finds
/// the <c>adl-rollback-approval-{tenant}-{approvalId}</c> bookmark and resumes the waiting run.
///
/// <para>The tenant is folded into the bookmark name, so a caller can only reach a rollback in
/// its own tenant (anything else is 404). More than one match is refused (409). Mapped with
/// <c>.RequireAuthorization()</c>: only the API → engine hop reaches it.</para>
/// </summary>
public static class RollbackApprovalResumeEndpoint
{
    public sealed record ResumeRequest(
        string? TenantId,
        string? ApprovalId,
        string? Decision,
        string? Feedback,
        string? Approver);

    public static async Task<IResult> Resume(
        [FromBody] ResumeRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.RollbackApprovalResume");
        if (string.IsNullOrWhiteSpace(request.ApprovalId) || string.IsNullOrWhiteSpace(request.Decision))
            return Results.BadRequest(new { error = "approvalId and decision are required" });

        var name = WaitForRollbackApprovalActivity.BookmarkName(request.TenantId, request.ApprovalId);
        var bookmarks = (await bookmarkStore.FindManyAsync(new BookmarkFilter { Name = name }, ct).ConfigureAwait(false)).ToList();
        if (bookmarks.Count == 0)
            return Results.NotFound(new { error = "rollback_not_waiting", detail = "No rollback with this id is waiting for a decision." });
        if (bookmarks.Count > 1)
        {
            logger.LogError("Ambiguous rollback-approval bookmark {Bookmark}: {Count} live instances; refusing", name, bookmarks.Count);
            return Results.Conflict(new { error = "ambiguous_rollback" });
        }

        var bookmark = bookmarks[0];
        var input = new Dictionary<string, object>
        {
            ["decision"] = request.Decision,
            ["feedback"] = request.Feedback ?? "",
            ["approver"] = request.Approver ?? "",
        };

        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(bookmark.Name ?? bookmark.Id);

        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input }, ct)
            .ConfigureAwait(false);

        logger.LogInformation("Resumed rollback approval {Bookmark} (instance {InstanceId})", name, bookmark.WorkflowInstanceId);
        return Results.Ok(new { resumed = true, approvalId = request.ApprovalId, workflowInstanceId = bookmark.WorkflowInstanceId });
    }
}
