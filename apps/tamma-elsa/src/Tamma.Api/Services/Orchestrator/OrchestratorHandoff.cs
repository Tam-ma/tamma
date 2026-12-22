using System.Text;
using System.Text.Json;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Tasks;
using Tamma.Core.Redaction;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// What a model that takes over the Orchestrator reads before its next turn (port of the Desktop
/// Orchestrator handoff): the context, a snapshot of the relevant events, and each open dispatched
/// workflow and assignment with a snapshot of where it is and the task it started with. The
/// conversation history stays in the session. Nothing is restarted: the text tells the model to
/// continue each open item where it is.
/// </summary>
/// <param name="Text">The handoff for the Orchestrator's own session.</param>
public sealed record OrchestratorHandoff(string Text, int OpenWorkflows, int OpenAssignments)
{
    /// <summary>One open item: its line (name, id, status), its details, and the repository it is in.</summary>
    internal sealed record Entry(bool IsWorkflow, string Head, string Details, string? Repository);

    private string Header { get; init; } = "";
    private IReadOnlyList<Entry> Entries { get; init; } = Array.Empty<Entry>();
    private int MaxChars { get; init; } = 2000;

    /// <summary>
    /// The handoff for one user's chat (a chat user may see less than the tenant): an item in a
    /// repository the user can read gets its full entry (where it is, its initial task, the assignment);
    /// any other item, and one whose repository is not known, only its line (name, id, status). No
    /// tenant events and no context.
    /// </summary>
    public async Task<string> ForChatAsync(Func<string, Task<bool>> canReadRepository)
    {
        var allowed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var budget = MaxChars - Header.Length - BlockChars;
        var sb = new StringBuilder();
        sb.AppendLine($"Open dispatched workflows ({OpenWorkflows}):");
        var assignmentsStarted = false;
        foreach (var e in Entries)
        {
            if (!e.IsWorkflow && !assignmentsStarted)
            {
                sb.AppendLine($"Open assignments ({OpenAssignments}):");
                assignmentsStarted = true;
            }
            var full = false;
            if (e.Repository is { } repo)
            {
                if (!allowed.TryGetValue(repo, out full))
                {
                    try { full = await canReadRepository(repo).ConfigureAwait(false); }
                    catch (Exception) { full = false; }
                    allowed[repo] = full;
                }
            }
            if (!TryAppend(sb, full ? e.Head + e.Details : e.Head, budget)) break;
        }
        if (!assignmentsStarted) sb.AppendLine($"Open assignments ({OpenAssignments}):");
        return Compose(Header, sb.ToString(), MaxChars);
    }

    /// <summary>Every handoff message starts with this, so a newer one replaces it.</summary>
    public const string Marker = "[Handoff]";

    /// <summary>How a handoff message starts, for telling it from other messages.</summary>
    internal const string Start = Marker + " The Orchestrator's model changed";

    /// <summary>More than the lines around the data take.</summary>
    private const int BlockChars = 100;

    /// <summary>The server's own words, then everything read from events and workflows as data.</summary>
    private static string Compose(string header, string data, int maxChars)
        => header + OrchestratorSession.DataBlock("handoff",
            Clip(PromptStoreService.EscapeBlockClosers(data.Trim()), Math.Max(0, maxChars - header.Length - BlockChars)));

    /// <summary>The newest dispatched workflows whose status is read; older ones are not listed.</summary>
    public const int MaxWorkflows = 20;

    /// <summary>How long one workflow's status read may take before it is listed as unknown.</summary>
    public static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(3);

    private static readonly string[] EventPrefixes = { "ORCHESTRATOR.", "APPROVAL.", "ESCALATION.", "DOCUMENT.", "TASK." };
    private static readonly HashSet<string> FinishedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Finished", "Completed", "Cancelled", "Canceled", "Faulted", "Failed", "Terminated",
    };

    /// <summary>Whether a workflow status names an ended workflow.</summary>
    internal static bool IsFinished(string? status) => status is not null && FinishedStatuses.Contains(status);

    private sealed record OpenWorkflow(string Id, string Name, string Status, string Snapshot, string? Task, string? Repository);
    private sealed record OpenAssignment(string Key, string? DocumentId, string? IssueId, string Data, string? Repository);

    /// <summary>
    /// Builds the handoff within <paramref name="maxChars"/> (the new model's session budget). The open
    /// items get their share first, so a small budget cuts the context and the events, never an open item
    /// unlisted. A workflow whose status cannot be read in time is listed as open with an unknown status.
    /// </summary>
    public static async Task<OrchestratorHandoff> BuildAsync(
        Guid tenantId,
        string? context,
        string fromModel,
        string toModel,
        IEventRepository events,
        IElsaWorkflowService elsa,
        int maxChars,
        DateTimeOffset asOf,
        CancellationToken ct = default)
    {
        maxChars = Math.Max(2000, maxChars);

        var workflows = await OpenWorkflowsAsync(tenantId, events, elsa, ct).ConfigureAwait(false);
        var assignments = await OpenAssignmentsAsync(tenantId, events).ConfigureAwait(false);

        var header = new StringBuilder()
            .AppendLine($"{Start} from {fromModel} to {toModel}. Read this before you act. (as of {asOf:O})")
            .AppendLine("Nothing was restarted. Continue each open workflow and assignment where it is; answer any waiting message.")
            .ToString();

        // 1. The open items, within 3/5 of the budget: every item's line (name, id, status) first, then
        //    an equal share of what is left for each one's details (where it is, its task).
        var itemsBudget = maxChars * 3 / 5;
        var heads = workflows.Select(w => $"- {Clip(w.Name, 80)} (workflowInstanceId={w.Id}): {Clip(w.Status, 40)}\n")
            .Concat(assignments.Select(a => $"- {Describe(a)}\n")).ToList();
        var itemCount = Math.Max(1, heads.Count);
        var perItem = Math.Clamp((itemsBudget - heads.Sum(h => h.Length) - 200) / itemCount, 0, 4000);
        var details = workflows
            .Select(w => perItem < 80 ? "" :
                $"  where it is: {Clip(w.Snapshot, perItem / 2 - 20)}\n  initial task: {Clip(w.Task ?? "(not recorded)", perItem / 2 - 20)}\n")
            .Concat(assignments.Select(a => perItem < 40 ? "" : $"  assigned: {Clip(a.Data, perItem - 20)}\n"))
            .ToList();
        var items = new StringBuilder();
        var shown = 0;
        items.AppendLine($"Open dispatched workflows ({workflows.Count}):");
        for (var i = 0; i < heads.Count; i++)
        {
            if (i == workflows.Count) items.AppendLine($"Open assignments ({assignments.Count}):");
            if (!TryAppend(items, heads[i], itemsBudget)) break;
            TryAppend(items, details[i], itemsBudget);
            shown++;
        }
        if (workflows.Count == heads.Count) items.AppendLine($"Open assignments ({assignments.Count}):");
        if (shown < heads.Count)
            items.AppendLine($"... and {heads.Count - shown} more open items not shown here (find them by their ORCHESTRATOR.WORKFLOW.DISPATCHED and TASK.ASSIGNED events).");

        // 2. What is left: a third to the context, the rest to the recent events.
        var left = Math.Max(0, maxChars - header.Length - items.Length - 64 - BlockChars);
        var contextText = string.IsNullOrWhiteSpace(context) ? "(none)" : Clip(context, left / 3);
        var eventsBudget = Math.Max(0, left - contextText.Length);
        var recent = new StringBuilder();
        foreach (var line in await RecentEventLinesAsync(tenantId, events).ConfigureAwait(false))
            if (!TryAppend(recent, line + "\n", eventsBudget)) break;

        var text = new StringBuilder()
            .AppendLine("Context:").AppendLine(contextText)
            .AppendLine()
            .AppendLine("Recent events:").Append(recent)
            .AppendLine()
            .Append(items)
            .ToString();

        var entries = workflows.Select((w, i) => new Entry(true, heads[i], details[i], w.Repository))
            .Concat(assignments.Select((a, i) => new Entry(false, heads[workflows.Count + i], details[workflows.Count + i], a.Repository)))
            .ToList();
        return new OrchestratorHandoff(Compose(header, text, maxChars), workflows.Count, assignments.Count)
        {
            Header = header,
            Entries = entries,
            MaxChars = maxChars,
        };
    }

    private static async Task<List<OpenWorkflow>> OpenWorkflowsAsync(
        Guid tenantId, IEventRepository events, IElsaWorkflowService elsa, CancellationToken ct)
    {
        var dispatched = new List<(string Id, string Name, string? Task, string? Repository)>();
        foreach (var row in await QueryAsync(events, tenantId, OrchestratorEvents.WorkflowDispatched, false, 100).ConfigureAwait(false))
        {
            var data = Parse(row.Data);
            if (Str(data, "workflowInstanceId") is not { } id || dispatched.Any(d => d.Id == id)) continue;
            dispatched.Add((id, Str(data, "workflowName") ?? "?", Str(data, "initialTask"), Str(data, "repository")));
            if (dispatched.Count == MaxWorkflows) break;
        }

        // In parallel, each bounded: a slow or missing instance never holds the turn for long.
        var read = await Task.WhenAll(dispatched.Select(async d =>
        {
            try
            {
                var status = await elsa.GetWorkflowStatusAsync(d.Id).WaitAsync(StatusTimeout, ct).ConfigureAwait(false);
                if (FinishedStatuses.Contains(status.Status)) return null;
                var snapshot = JsonSerializer.Serialize(new { status.Status, status.CurrentActivity, status.StartedAt, status.Variables });
                return new OpenWorkflow(d.Id, d.Name, status.Status, CredentialRedactor.RedactJsonStrings(snapshot) ?? "{}", d.Task, d.Repository);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new OpenWorkflow(d.Id, d.Name, "unknown", "{\"status\":\"unknown (could not be read)\"}", d.Task, d.Repository);
            }
        })).ConfigureAwait(false);
        return read.Where(w => w is not null).Select(w => w!).ToList();
    }

    /// <summary>
    /// An assignment is open when its latest TASK.ASSIGNED is newer than the latest TASK.COMPLETED for
    /// the same document (or, when it has none, the same issue): a document completed and then routed
    /// again is open again.
    /// </summary>
    private static async Task<List<OpenAssignment>> OpenAssignmentsAsync(Guid tenantId, IEventRepository events)
    {
        var completedAt = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in await QueryAsync(events, tenantId, TaskEvents.Completed, false, 200).ConfigureAwait(false))
            if (Key(Parse(row.Tags)) is { } key && (!completedAt.TryGetValue(key, out var seq) || row.SequenceNumber > seq))
                completedAt[key] = row.SequenceNumber;

        var open = new List<OpenAssignment>();
        foreach (var row in await QueryAsync(events, tenantId, TaskEvents.Assigned, false, 200).ConfigureAwait(false))
        {
            var tags = Parse(row.Tags);
            if (Key(tags) is not { } key || open.Any(a => a.Key == key)) continue;
            if (completedAt.TryGetValue(key, out var done) && done > row.SequenceNumber) continue;
            var issueId = Str(tags, "issueId");
            open.Add(new OpenAssignment(key, Str(tags, "documentId"), issueId,
                CredentialRedactor.RedactJsonStrings(row.Data) ?? "{}",
                Str(tags, "repo") ?? Str(Parse(row.Data), "repoKey") ?? RepoOf(issueId)));
        }
        return open;
    }

    private static async Task<List<string>> RecentEventLinesAsync(Guid tenantId, IEventRepository events)
    {
        var rows = new List<DomainEvent>();
        foreach (var prefix in EventPrefixes)
            rows.AddRange(await QueryAsync(events, tenantId, prefix, true, 10).ConfigureAwait(false));
        return rows
            .OrderByDescending(r => r.SequenceNumber)
            .Select(r => $"[{r.CreatedAt:O}] {r.Type}: {Clip(CredentialRedactor.RedactJsonStrings(r.Data) ?? "{}", 200)}")
            .ToList();
    }

    /// <summary>The <c>owner/repo</c> of an issue id like <c>owner/repo#12</c>; null otherwise.</summary>
    internal static string? RepoOf(string? issueId)
    {
        if (string.IsNullOrWhiteSpace(issueId)) return null;
        var hash = issueId.IndexOf('#');
        return hash > 0 && issueId[..hash].Contains('/') ? issueId[..hash] : null;
    }

    private static string? Key(JsonElement? tags)
        => Str(tags, "documentId") is { } doc ? $"document:{doc}" : Str(tags, "issueId") is { } issue ? $"issue:{issue}" : null;

    private static string Describe(OpenAssignment a)
        => (a.DocumentId is null ? "" : $"documentId={a.DocumentId} ") + (a.IssueId is null ? "" : $"issue={a.IssueId}");

    private static bool TryAppend(StringBuilder sb, string text, int budget)
    {
        if (sb.Length + text.Length > budget) return false;
        sb.Append(text);
        return true;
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

    private static string Clip(string text, int max) => OrchestratorToolRefs.Clip(text, max);
}
