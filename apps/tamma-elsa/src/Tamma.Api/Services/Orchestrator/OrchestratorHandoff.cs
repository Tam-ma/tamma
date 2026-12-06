using System.Text;
using System.Text.Json;
using Tamma.Api.Services.Tasks;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// What a model that takes over the Orchestrator reads before its next turn (port of the Desktop
/// Orchestrator handoff): the context, a fresh snapshot of the relevant events, and each open
/// dispatched workflow and assignment with a snapshot of where it is and the task it started with.
/// The conversation history stays in the session. Nothing is restarted: the text tells the model to
/// continue each open item where it is.
/// </summary>
public sealed record OrchestratorHandoff(string Text, int OpenWorkflows, int OpenAssignments)
{
    /// <summary>Every handoff message starts with this, so a newer one replaces it.</summary>
    public const string Marker = "[Handoff]";

    private static readonly string[] EventPrefixes = { "ORCHESTRATOR.", "APPROVAL.", "ESCALATION.", "DOCUMENT.", "TASK." };
    private static readonly HashSet<string> FinishedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Finished", "Completed", "Cancelled", "Canceled", "Faulted", "Failed", "Terminated",
    };

    /// <summary>
    /// Builds the handoff, sized to <paramref name="maxChars"/> (the new model's session budget).
    /// A workflow whose status cannot be read is listed as open with an unknown status.
    /// </summary>
    public static async Task<OrchestratorHandoff> BuildAsync(
        Guid tenantId,
        string? context,
        string fromModel,
        string toModel,
        IEventRepository events,
        IElsaWorkflowService elsa,
        int maxChars,
        CancellationToken ct = default)
    {
        maxChars = Math.Max(2000, maxChars);

        var workflows = new List<(string Id, string Name, string? Task, string Snapshot)>();
        foreach (var dispatched in await QueryAsync(events, tenantId, OrchestratorEvents.WorkflowDispatched, false, 100).ConfigureAwait(false))
        {
            var data = Parse(dispatched.Data);
            var id = Str(data, "workflowInstanceId");
            if (id is null || workflows.Any(w => w.Id == id)) continue;
            string snapshot;
            try
            {
                var status = await elsa.GetWorkflowStatusAsync(id).ConfigureAwait(false);
                if (FinishedStatuses.Contains(status.Status)) continue;
                snapshot = JsonSerializer.Serialize(new { status.Status, status.CurrentActivity, status.StartedAt, status.Variables });
            }
            catch (Exception)
            {
                snapshot = "{\"status\":\"unknown (could not be read)\"}";
            }
            workflows.Add((id, Str(data, "workflowName") ?? "?", Str(data, "initialTask"), snapshot));
        }

        var completedDocs = (await QueryAsync(events, tenantId, TaskEvents.Completed, false, 200).ConfigureAwait(false))
            .Select(e => Str(Parse(e.Tags), "documentId"))
            .Where(d => d is not null)
            .ToHashSet();
        var assignments = new List<(string DocumentId, string? IssueId, string Data)>();
        foreach (var assigned in await QueryAsync(events, tenantId, TaskEvents.Assigned, false, 100).ConfigureAwait(false))
        {
            var tags = Parse(assigned.Tags);
            var doc = Str(tags, "documentId");
            if (doc is null || completedDocs.Contains(doc) || assignments.Any(a => a.DocumentId == doc)) continue;
            assignments.Add((doc, Str(tags, "issueId"), assigned.Data ?? "{}"));
        }

        var recent = new List<string>();
        foreach (var prefix in EventPrefixes)
            foreach (var r in await QueryAsync(events, tenantId, prefix, true, 10).ConfigureAwait(false))
                recent.Add($"[{r.CreatedAt:O}] {r.Type}: {Clip(r.Data ?? "{}", 200)}");

        // Each open item gets an equal share of what is left after the fixed parts.
        var items = Math.Max(1, workflows.Count + assignments.Count);
        var perItem = Math.Clamp((maxChars / 2) / items, 300, 4000);

        var sb = new StringBuilder();
        sb.AppendLine($"{Marker} The Orchestrator's model changed from {fromModel} to {toModel}. Read this before you act.");
        sb.AppendLine("Nothing was restarted. Continue each open workflow and assignment where it is; answer any waiting message.");
        sb.AppendLine();
        sb.AppendLine("Context:");
        sb.AppendLine(string.IsNullOrWhiteSpace(context) ? "(none)" : Clip(context, maxChars / 6));
        sb.AppendLine();
        sb.AppendLine("Recent events (fresh):");
        foreach (var line in recent.Take(40)) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine($"Open dispatched workflows ({workflows.Count}):");
        foreach (var w in workflows)
        {
            sb.AppendLine($"- {w.Name} (workflowInstanceId={w.Id})");
            sb.AppendLine($"  where it is: {Clip(w.Snapshot, perItem / 2)}");
            sb.AppendLine($"  initial task: {Clip(w.Task ?? "(not recorded)", perItem / 2)}");
        }
        sb.AppendLine($"Open assignments ({assignments.Count}):");
        foreach (var a in assignments)
        {
            sb.AppendLine($"- documentId={a.DocumentId}{(a.IssueId is null ? "" : $" issue={a.IssueId}")}");
            sb.AppendLine($"  assigned: {Clip(a.Data, perItem)}");
        }

        return new OrchestratorHandoff(Clip(sb.ToString(), maxChars), workflows.Count, assignments.Count);
    }

    private static async Task<IReadOnlyList<DomainEvent>> QueryAsync(
        IEventRepository events, Guid tenantId, string type, bool prefix, int limit)
    {
        var (rows, _) = await events.QueryEventsAsync(
            tenantId, type: type, typeIsPrefix: prefix, correlationId: null, actor: null,
            from: null, to: null, cursor: null, limit: limit, includeTotal: false).ConfigureAwait(false);
        return rows;
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement? obj, string name)
        => obj is { } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..Math.Max(0, max)] + "...";
}
