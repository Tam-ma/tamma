using System.Collections.Concurrent;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Core;
using Tamma.Activities.ProjectSetup;
using Tamma.Core.ProjectSetup;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// The engine half of the <c>project-setup</c> routes. Tamma.Api's owner/admin-only
/// <c>POST /api/project-setup/start</c> and <c>POST /api/project-setup/conventions</c> forward
/// here with the caller's tenant (and, for an answer, the server-derived approver). Mapped with
/// <c>.RequireAuthorization()</c> (engine service only), like the sibling start and resume routes.
/// </summary>
public static class ProjectSetupEndpoints
{
    public sealed record StartRequest(string? TenantId, string? Repository);

    public sealed record ConventionsRequest(
        string? TenantId,
        string? Repository,
        string? RequestId,
        string? Decision,
        string? TemplateKey,
        string? Conventions,
        List<string>? Environments,
        string? Approver);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RecentStarts = new();
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(2);

    /// <summary>Starts <c>project-setup</c> for a repository. One run per repository: a run
    /// already going (or started in the last two minutes) is left alone.</summary>
    public static async Task<IResult> Start(
        [FromBody] StartRequest request,
        [FromServices] IWorkflowInstanceStore instances,
        [FromServices] IWorkflowDefinitionService definitions,
        [FromServices] IWorkflowDispatcher dispatcher,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.ProjectSetupStart");
        if (ProjectSetupWork.InputsValid(request.Repository, request.TenantId) is { } invalid)
            return Results.BadRequest(new { error = invalid });

        var repository = request.Repository!.Trim();
        var correlationId = ProjectSetupWork.CorrelationId(request.TenantId, repository);

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (RecentStarts.TryGetValue(correlationId, out var at) && now - at < RecentWindow)
                return Results.Ok(new { started = false, reason = "already_running", correlationId });

            var running = await instances.CountAsync(
                new WorkflowInstanceFilter { CorrelationId = correlationId, WorkflowStatus = WorkflowStatus.Running }, ct).ConfigureAwait(false);
            if (running > 0)
                return Results.Ok(new { started = false, reason = "already_running", correlationId });

            var versionId = await PublishedWorkflowDispatch
                .ResolvePublishedVersionIdAsync(definitions, ProjectSetupWorkflow.DefinitionId, ct).ConfigureAwait(false);
            var instanceId = Guid.NewGuid().ToString("N");
            await dispatcher.DispatchAsync(new DispatchWorkflowDefinitionRequest(versionId)
            {
                InstanceId = instanceId,
                CorrelationId = correlationId,
                Input = new Dictionary<string, object>
                {
                    ["tenantId"] = request.TenantId!.Trim(),
                    ["repository"] = repository,
                },
            }, new DispatchWorkflowOptions(), ct).ConfigureAwait(false);
            RecentStarts[correlationId] = now;

            logger.LogInformation("Started project-setup {InstanceId} for {Correlation}", instanceId, correlationId);
            return Results.Ok(new { started = true, workflowInstanceId = instanceId, correlationId });
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Resumes the conventions wait (<see cref="WaitForProjectConventionsActivity"/>).
    /// The bookmark carries tenant + repository + request id, so a caller only reaches a wait in
    /// its own tenant (otherwise 404); more than one live wait on the name is refused (409).</summary>
    public static async Task<IResult> AnswerConventions(
        [FromBody] ConventionsRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.ProjectSetupConventions");
        if (ProjectSetupWork.InputsValid(request.Repository, request.TenantId) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        if (string.IsNullOrWhiteSpace(request.RequestId))
            return Results.BadRequest(new { error = "requestId is required" });
        if (string.IsNullOrWhiteSpace(request.Decision))
            return Results.BadRequest(new { error = "decision is required" });

        var name = WaitForProjectConventionsActivity.BookmarkName(request.TenantId, request.Repository, request.RequestId);
        var bookmarks = (await bookmarkStore.FindManyAsync(new BookmarkFilter { Name = name }, ct).ConfigureAwait(false)).ToList();
        if (bookmarks.Count == 0)
            return Results.NotFound(new { error = "bookmark_not_found", bookmark = name, detail = "No project setup is waiting for conventions with this request id." });
        if (bookmarks.Count > 1)
        {
            logger.LogError("Ambiguous project-conventions bookmark {Bookmark}: {Count} live instances; refusing to resume one", name, bookmarks.Count);
            return Results.Conflict(new { error = "ambiguous_bookmark", bookmark = name, count = bookmarks.Count });
        }

        var bookmark = bookmarks[0];
        var input = new Dictionary<string, object>
        {
            ["decision"] = request.Decision,
            ["templateKey"] = request.TemplateKey ?? "",
            ["conventions"] = request.Conventions ?? "",
            ["environments"] = request.Environments ?? [],
        };
        if (request.Approver is not null) input["approver"] = request.Approver;

        var client = await workflowRuntime.CreateClientAsync(bookmark.WorkflowInstanceId, ct).ConfigureAwait(false);
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(bookmark.Name ?? bookmark.Id);

        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark.Id, Input = input }, ct).ConfigureAwait(false);
        logger.LogInformation("Resumed project-conventions wait {Bookmark} (instance {InstanceId})", name, bookmark.WorkflowInstanceId);
        return Results.Ok(new { resumed = true, bookmark = name, workflowInstanceId = bookmark.WorkflowInstanceId, decision = request.Decision });
    }
}
