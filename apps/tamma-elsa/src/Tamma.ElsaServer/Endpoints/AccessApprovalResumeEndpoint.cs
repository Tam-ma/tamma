using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Access;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Engine half of the access approval (<c>POST /elsa/api/adl/access-approval/resume</c>).
/// <c>Tamma.Api</c>'s tenant-scoped, owner/admin-only
/// <c>POST /api/access/requests/{requestId}/decision</c> forwards here with the caller's
/// tenant, the server-derived approver and the org's member count. This endpoint finds the
/// <c>access-approval-{tenant}-{requestId}</c> bookmark and resumes the waiting
/// <c>server-access</c> or <c>user-data-access</c> run with that payload.
///
/// <para>The tenant is folded into the bookmark name, so a caller can only reach a request in
/// its own tenant (anything else is 404). More than one match is refused (409). The route
/// is mapped with <c>.RequireAuthorization()</c>, so only the API → engine hop reaches it.</para>
/// </summary>
public static class AccessApprovalResumeEndpoint
{
    public sealed record ResumeRequest(
        string? TenantId,
        string? RequestId,
        string? Decision,
        string? Approver,
        string? ApproverUserId,
        int MemberCount);

    public static async Task<IResult> Resume(
        [FromBody] ResumeRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.AccessApprovalResume");
        if (string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.Decision))
            return Results.BadRequest(new { error = "requestId and decision are required" });

        var name = WaitForAccessApprovalActivity.BookmarkName(request.TenantId, request.RequestId);
        var bookmarks = (await bookmarkStore.FindManyAsync(new BookmarkFilter { Name = name }, ct).ConfigureAwait(false)).ToList();
        if (bookmarks.Count == 0)
            return Results.NotFound(new { error = "request_not_waiting", detail = "No access request with this id is waiting for a decision." });
        if (bookmarks.Count > 1)
        {
            logger.LogError("Ambiguous access-approval bookmark {Bookmark}: {Count} live instances; refusing", name, bookmarks.Count);
            return Results.Conflict(new { error = "ambiguous_request" });
        }

        var bookmark = bookmarks[0];
        var input = new Dictionary<string, object>
        {
            ["decision"] = request.Decision,
            ["approver"] = request.Approver ?? "",
            ["approverUserId"] = request.ApproverUserId ?? "",
            ["memberCount"] = request.MemberCount,
        };

        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(bookmark.Name ?? bookmark.Id);

        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input }, ct)
            .ConfigureAwait(false);

        logger.LogInformation("Resumed access request {Bookmark} (instance {InstanceId})", name, bookmark.WorkflowInstanceId);
        return Results.Ok(new { resumed = true, requestId = request.RequestId, workflowInstanceId = bookmark.WorkflowInstanceId });
    }
}
