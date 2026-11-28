using System.Net.Http.Json;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.AgentDispatch;

public interface IAgentRunEngineInventoryReader
{
    Task<AgentRunEngineInventory> ReadAsync(CancellationToken ct);
}

public sealed class ElsaAgentRunEngineInventoryReader(IHttpClientFactory httpClientFactory) : IAgentRunEngineInventoryReader
{
    public async Task<AgentRunEngineInventory> ReadAsync(CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("elsa");
        return await client.GetFromJsonAsync<AgentRunEngineInventory>(
                   "/elsa/api/agent-runs/reconciliation-inventory", ct).ConfigureAwait(false)
               ?? throw new InvalidOperationException("Elsa returned an empty agent-run inventory.");
    }
}

public interface IAgentRunWaitReconciliationService
{
    Task<AgentRunWaitReconciliationReport> BuildReportAsync(CancellationToken ct);
}

public sealed class AgentRunWaitReconciliationService(
    IAgentRunWaitRepository waits,
    IAgentRunEngineInventoryReader engine,
    TimeProvider timeProvider) : IAgentRunWaitReconciliationService
{
    public async Task<AgentRunWaitReconciliationReport> BuildReportAsync(CancellationToken ct)
    {
        var pending = await waits.ListPendingForReconciliationAsync(ct).ConfigureAwait(false);
        var inventory = await engine.ReadAsync(ct).ConfigureAwait(false);
        return Build(pending, inventory, timeProvider.GetUtcNow());
    }

    public static AgentRunWaitReconciliationReport Build(
        IReadOnlyList<AgentRunWait> pending,
        AgentRunEngineInventory inventory,
        DateTimeOffset generatedAtUtc)
    {
        var workflows = inventory.WorkflowInstances
            .GroupBy(w => w.WorkflowInstanceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var bookmarks = inventory.Bookmarks
            .Where(b => b.BookmarkName.StartsWith("agent-run-", StringComparison.Ordinal))
            .ToList();
        var matchedBookmarkIds = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<AgentRunWaitReconciliationEntry>(pending.Count);

        foreach (var wait in pending.OrderBy(w => w.DispatchedAt).ThenBy(w => w.Id))
        {
            var legacy = wait.TenantId is null || wait.TenantId == Guid.Empty
                || wait.UserId is not null
                || wait.BookmarkTenantId != wait.TenantId;
            var matches = bookmarks.Where(b =>
                    b.BookmarkName == wait.BookmarkName
                    && b.WorkflowInstanceId == wait.WorkflowInstanceId)
                .ToList();
            foreach (var match in matches) matchedBookmarkIds.Add(match.BookmarkId);

            var workflow = workflows.GetValueOrDefault(wait.WorkflowInstanceId);
            var workflowItem = workflow is { Count: 1 } ? workflow[0] : null;
            var terminal = workflowItem is not null && IsTerminal(workflowItem);
            var ambiguousWorkflow = workflow is { Count: > 1 };

            string disposition;
            var unresolved = false;
            if (ambiguousWorkflow)
            {
                disposition = "unresolved_ambiguous_workflow_instance";
                unresolved = true;
            }
            else if (matches.Count > 1)
            {
                disposition = "unresolved_ambiguous_bookmark";
                unresolved = true;
            }
            else if (matches.Count == 1)
            {
                disposition = legacy
                    ? terminal ? "legacy_terminal_requires_row_resolution" : "legacy_requires_operator_resolution"
                    : terminal ? "drained_terminal" : "ready_for_tenant_resume";
                unresolved = legacy && !terminal;
            }
            else
            {
                disposition = terminal
                    ? legacy ? "legacy_terminal_requires_row_resolution" : "drained_terminal"
                    : workflowItem is null ? "unresolved_missing_bookmark_and_instance" : "unresolved_missing_bookmark";
                unresolved = !terminal;
            }

            entries.Add(new AgentRunWaitReconciliationEntry(
                wait.Id, wait.TenantId, wait.UserId, wait.Repository, wait.BranchName, wait.SessionId,
                wait.BookmarkName, wait.WorkflowInstanceId, wait.WorkflowFile, legacy, disposition, unresolved,
                workflowItem?.DefinitionId, workflowItem?.Version, workflowItem?.Status, workflowItem?.SubStatus));
        }

        var pendingKeys = pending.Select(w => (w.BookmarkName, w.WorkflowInstanceId)).ToHashSet();
        var unmatched = bookmarks.Where(b => !matchedBookmarkIds.Contains(b.BookmarkId))
            .Select(b =>
            {
                var workflow = workflows.GetValueOrDefault(b.WorkflowInstanceId);
                var item = workflow is { Count: 1 } ? workflow[0] : null;
                var terminal = item is not null && IsTerminal(item);
                var duplicatePending = pendingKeys.Contains((b.BookmarkName, b.WorkflowInstanceId));
                var unresolved = !terminal && (workflow is not { Count: 1 } || !duplicatePending);
                return new AgentRunBookmarkReconciliationEntry(
                    b.BookmarkId, b.BookmarkName, b.WorkflowInstanceId,
                    terminal ? "historic_terminal_bookmark" : unresolved ? "unresolved_unmatched_bookmark" : "matched_by_name_requires_review",
                    unresolved, item?.DefinitionId, item?.Version, item?.Status, item?.SubStatus);
            })
            .OrderBy(b => b.BookmarkName).ThenBy(b => b.BookmarkId)
            .ToList();

        var legacyCount = entries.Count(e => e.IsLegacy);
        var unresolvedCount = entries.Count(e => e.RequiresOperatorResolution)
            + unmatched.Count(b => b.RequiresOperatorResolution);
        return new AgentRunWaitReconciliationReport(
            generatedAtUtc,
            legacyCount == 0 && unresolvedCount == 0,
            entries.Count,
            legacyCount,
            unresolvedCount,
            entries,
            unmatched);
    }

    private static bool IsTerminal(AgentRunWorkflowInventoryItem workflow) =>
        string.Equals(workflow.Status, "Finished", StringComparison.OrdinalIgnoreCase)
        || string.Equals(workflow.Status, "Completed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(workflow.SubStatus, "Cancelled", StringComparison.OrdinalIgnoreCase);
}
