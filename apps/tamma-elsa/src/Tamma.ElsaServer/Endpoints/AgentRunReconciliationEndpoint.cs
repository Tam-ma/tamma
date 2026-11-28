using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.ElsaServer.Endpoints;

public static class AgentRunReconciliationEndpoint
{
    public static async Task<IResult> GetInventory(
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowInstanceStore workflowInstanceStore,
        CancellationToken ct)
    {
        var bookmarks = (await bookmarkStore.FindManyAsync(new BookmarkFilter(), ct).ConfigureAwait(false))
            .Where(b => b.Name?.StartsWith("agent-run-", StringComparison.Ordinal) == true)
            .Select(b => new AgentRunBookmarkInventoryItem(b.Id, b.Name, b.WorkflowInstanceId))
            .ToArray();
        var workflows = (await workflowInstanceStore.FindManyAsync(
                new WorkflowInstanceFilter { DefinitionId = "single-issue-cycle" }, ct).ConfigureAwait(false))
            .Select(w => new AgentRunWorkflowInventoryItem(
                w.Id, w.DefinitionId, w.Version, w.Status.ToString(), w.SubStatus.ToString()))
            .ToArray();
        return Results.Ok(new AgentRunEngineInventory(bookmarks, workflows));
    }
}
