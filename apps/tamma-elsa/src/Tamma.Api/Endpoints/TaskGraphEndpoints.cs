using System.Security.Claims;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Services.Access;
using Tamma.Core.Tasks;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story 2-15 (#138) — the task dependency graph over HTTP (<c>MemberAccess</c>).
/// <list type="bullet">
///   <item><c>GET /api/v1/task-graph?repository=owner/repo&amp;issueNumber=N</c> — the graph of the
///     issue's accepted task list (the plan document <c>task-creation</c> produced), scoped to the
///     caller's tenant. 404 when the tenant has no accepted task list for that issue, or the
///     caller may not read its repository.</item>
/// </list>
/// A graph that cannot be ordered (cycle, unknown or self dependency, duplicate id) is a
/// <c>422 invalid_task_graph</c> whose <c>message</c> names the problem, e.g.
/// <c>Cyclic dependsOn: A -&gt; B -&gt; A</c>.
/// </summary>
public static class TaskGraphEndpoints
{
    public static async Task<IResult> GetForIssue(
        string? repository,
        int? issueNumber,
        IDocumentInstanceRepository documents,
        ITenantContext tenant,
        DocumentAccess access,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        if (string.IsNullOrWhiteSpace(repository) || issueNumber is not int issue || issue <= 0)
            return Results.BadRequest(new { error = "repository_and_issue_number_required" });

        return await DocumentAccess.AnswerAsync(async () =>
        {
            var accepted = await documents
                .GetLatestAcceptedAsync(tenantId, TaskBreakdownDocument.IssueIdFor(repository.Trim(), issue), ct)
                .ConfigureAwait(false);
            var plan = accepted.FirstOrDefault(d =>
                d.TenantId == tenantId
                && string.Equals(d.DocumentType, TaskBreakdownDocument.DocumentType, StringComparison.Ordinal));
            if (plan is null || !await access.CanReadAsync(DocumentAccess.Viewer(principal), plan).ConfigureAwait(false))
                return Results.NotFound(new { error = "task_list_not_found" });

            return ToResult(TaskDependencyGraph.BuildFromJson(plan.BodyJson), plan.Id);
        }).ConfigureAwait(false);
    }

    private static IResult ToResult(TaskGraph graph, Guid documentId)
    {
        if (!graph.IsValid)
        {
            return Results.UnprocessableEntity(new
            {
                error = "invalid_task_graph",
                message = graph.Violations
                    .FirstOrDefault(v => v.Code == TaskDependencyGraph.Cycle)?.Message
                    ?? TaskDependencyGraph.Describe(graph),
                violations = graph.Violations,
            });
        }

        return Results.Ok(new { documentId, graph });
    }
}
