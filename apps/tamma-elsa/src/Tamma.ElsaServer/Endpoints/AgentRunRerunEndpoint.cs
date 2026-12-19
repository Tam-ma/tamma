using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Documents;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// The engine side of a person's re-run of an agent run held after a <c>model_unavailable</c>
/// stop (<c>WaitForAgentRunActivity</c>'s hold). Tamma.Api's
/// <c>POST /api/adl/agent-run/rerun</c> forwards here with the caller's own tenant; the
/// bookmark name is recomputed from tenant/repository/branch/session via
/// <see cref="LifecycleBookmarks.ForAgentRunRerun"/>, so a caller can only reach a held run
/// in its own tenant. Same auth model as the agent-run resume seam
/// (<c>RequireAuthorization()</c>).
/// <list type="bullet">
///   <item>400 when repository, branch or session is missing.</item>
///   <item>404 when no run is held for that name (never held, already re-run, or ended).</item>
///   <item>409 when the name matches more than one held run.</item>
///   <item>200 after the held run was claimed and dispatched again.</item>
/// </list>
/// </summary>
public static class AgentRunRerunEndpoint
{
    public sealed record RerunRequest(
        string? TenantId,
        string? Repository,
        string? BranchName,
        string? SessionId,
        // The person who asked, derived by Tamma.Api from the caller. Recorded, never trusted.
        string? RequestedBy,
        // The answer to a missing-program question (skip | alternative | stop) or to the agent's
        // question (reply | stop; Tamma.Api checks it), and the person's words for an
        // alternative or a reply. A plain re-run sends neither.
        string? Answer = null,
        string? Note = null);

    public static async Task<IResult> Rerun(
        [FromBody] RerunRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.AgentRunRerun");

        if (string.IsNullOrWhiteSpace(request.Repository)
            || string.IsNullOrWhiteSpace(request.BranchName)
            || string.IsNullOrWhiteSpace(request.SessionId))
            return Results.BadRequest(new { error = "repository, branchName and sessionId are required" });

        var name = LifecycleBookmarks.ForAgentRunRerun(
            request.TenantId, request.Repository, request.BranchName, request.SessionId);

        var bookmarks = (await bookmarkStore
            .FindManyAsync(new BookmarkFilter { Name = name }, ct)
            .ConfigureAwait(false)).ToList();
        if (bookmarks.Count == 0)
            return Results.NotFound(new { error = "run_not_held", bookmark = name });
        if (bookmarks.Count > 1)
        {
            logger.LogError("Ambiguous held agent run {Bookmark}: {Count} live instances — refusing", name, bookmarks.Count);
            return Results.Conflict(new { error = "ambiguous_bookmark", bookmark = name, count = bookmarks.Count });
        }

        var bookmark = bookmarks[0];
        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(name);

        // Which hold the re-run answers (one bookmark name serves all three), read from the
        // held bookmark's callback before it is claimed: the API lifts the tenant's provider
        // refusal holds only for a run held for its provider (tamma-desktop #897).
        var heldFor = await HeldForAsync(client, bookmark.Id, ct).ConfigureAwait(false);

        // Atomic claim: two re-run requests at once dispatch once.
        var claimed = (await bookmarkStore
            .DeleteAsync(new BookmarkFilter { BookmarkId = bookmark.Id }, ct)
            .ConfigureAwait(false)) > 0;
        if (!claimed)
            return Results.NotFound(new { error = "run_not_held", bookmark = name });

        var input = new Dictionary<string, object>();
        // Elsa persists the input with the instance: the person's user id, never an email (an
        // older API sent one; it is recorded as "unknown").
        if (!string.IsNullOrWhiteSpace(request.RequestedBy))
            input["requestedBy"] = Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.Actor(request.RequestedBy)!;
        if (!string.IsNullOrWhiteSpace(request.Answer)) input["answer"] = request.Answer!;
        if (!string.IsNullOrWhiteSpace(request.Note)) input["note"] = request.Note!;
        try
        {
            await client.RunInstanceAsync(
                new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input },
                ct).ConfigureAwait(false);
        }
        catch
        {
            // Claimed but the continuation never committed: restore it so the person can ask again.
            await bookmarkStore.SaveAsync(bookmark, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        logger.LogInformation("Re-ran held agent run {Bookmark} (instance {InstanceId})", name, bookmark.WorkflowInstanceId);
        return Results.Ok(new { resumed = true, bookmark = name, workflowInstanceId = bookmark.WorkflowInstanceId, heldFor });
    }

    /// <summary>The hold the bookmark resumes, by its callback; null when it can't be told.</summary>
    private static async Task<string?> HeldForAsync(IWorkflowClient client, string bookmarkId, CancellationToken ct)
    {
        try
        {
            var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
            return state.Bookmarks.FirstOrDefault(b => b.Id == bookmarkId)?.CallbackMethodName switch
            {
                Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.ProviderHoldCallback => Tamma.Core.AgentDispatch.AgentRunHolds.ProviderLimit,
                Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.MissingToolCallback => Tamma.Core.AgentDispatch.AgentRunHolds.MissingTool,
                Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.QuestionCallback => Tamma.Core.AgentDispatch.AgentRunHolds.Question,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
