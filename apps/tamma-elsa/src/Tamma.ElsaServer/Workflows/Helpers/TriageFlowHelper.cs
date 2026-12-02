using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Pure helpers for the triage flows (<c>triage-item-cycle</c>, <c>triage-ambiguity</c>,
/// <c>triage-split</c>). No Elsa runtime dependency, so each rule is unit-tested.
/// </summary>
public static class TriageFlowHelper
{
    // ── triage-ambiguity outcomes ────────────────────────────────────────

    /// <summary>Clear enough: no questions were asked.</summary>
    public const string AmbiguityClear = "clear";

    /// <summary>Questions were asked and answered; the requirement carries the answers.</summary>
    public const string AmbiguityClarified = "clarified";

    /// <summary>Questions were not answered (skip or timeout): carry on as written, noted on the issue.</summary>
    public const string AmbiguityAssumed = "assumed";

    /// <summary>Scoring or clarification failed.</summary>
    public const string AmbiguityFailed = "failed";

    // ── triage-split outcomes ────────────────────────────────────────────

    public const string SplitDone = "split";
    public const string SplitSkipped = "not-split";
    public const string SplitPartial = "partial";

    /// <summary>Fewest and most child issues a split may create.</summary>
    public const int MinChildren = 2;
    public const int MaxChildren = 8;

    /// <summary>The note posted on the issue when nobody answered the clarifying questions.</summary>
    public const string AssumptionNote =
        "ℹ️ Tamma asked clarifying questions, but no answer arrived. Triage carried on with the issue as written. "
        + "If that reading is wrong, reply with the details and re-run triage.";

    /// <summary>
    /// Route the triage-ambiguity flow from the scoring decision and, when questions were
    /// asked, the clarifying-questions route (<see cref="SingleIssueCycleWorkflow.RouteClarification"/>).
    /// </summary>
    public static string RouteAmbiguity(string? scoringDecision, string? clarifyRoute)
    {
        if (!SingleIssueCycleWorkflow.IsAmbiguityDecisionUsable(scoringDecision)) return AmbiguityFailed;
        if (scoringDecision != SingleIssueCycleWorkflow.AmbiguityDecisionClarify) return AmbiguityClear;
        return clarifyRoute switch
        {
            SingleIssueCycleWorkflow.ClarifyRouteClarified => AmbiguityClarified,
            SingleIssueCycleWorkflow.ClarifyRouteHandOff => AmbiguityAssumed,
            _ => AmbiguityFailed,
        };
    }

    /// <summary>The item JSON with an <c>assumption</c> note the decision reads.</summary>
    public static string WithAssumption(string? itemJson)
        => WithField(itemJson, "assumption",
            JsonValue.Create("Clarifying questions were not answered; the issue is taken as written."));

    // ── acceptance criteria ──────────────────────────────────────────────

    /// <summary>
    /// True when the issue already states acceptance criteria: a heading or line naming
    /// them, or a written-out <c>acceptanceCriteria</c> field.
    /// </summary>
    public static bool HasAcceptanceCriteria(string? itemJson)
    {
        if (string.IsNullOrWhiteSpace(itemJson)) return false;
        try
        {
            if (JsonNode.Parse(itemJson) is JsonObject obj)
            {
                if (obj.TryGetPropertyValue("acceptanceCriteria", out var ac) && ac is not null
                    && ac.ToJsonString() is not ("\"\"" or "[]" or "null"))
                    return true;
                var body = obj.TryGetPropertyValue("body", out var b) ? b?.ToString() : null;
                return MentionsCriteria(body);
            }
        }
        catch (JsonException) { /* fall through to a text check */ }
        return MentionsCriteria(itemJson);
    }

    private static bool MentionsCriteria(string? text)
        => !string.IsNullOrWhiteSpace(text)
           && (text.Contains("acceptance criteria", StringComparison.OrdinalIgnoreCase)
               || text.Contains("definition of done", StringComparison.OrdinalIgnoreCase));

    /// <summary>The item JSON with the written criteria under <c>acceptanceCriteria</c>.</summary>
    public static string WithAcceptanceCriteria(string? itemJson, string? criteriaJson)
    {
        JsonNode? criteria;
        try { criteria = JsonNode.Parse(string.IsNullOrWhiteSpace(criteriaJson) ? "[]" : criteriaJson!); }
        catch (JsonException) { criteria = JsonValue.Create(criteriaJson ?? ""); }
        return WithField(itemJson, "acceptanceCriteria", criteria);
    }

    // ── labels ───────────────────────────────────────────────────────────

    /// <summary>
    /// The <c>tamma:</c> labels triage writes for an outcome. An unusable decision
    /// writes <c>tamma:needs-human</c> (fail closed); a failed triage writes
    /// <c>tamma:error</c>.
    /// </summary>
    public static string[] FinalLabels(
        bool decisionUsable, TriageItemCycleHelper.CycleDecision decision, string? splitOutcome)
    {
        if (!decisionUsable) return new[] { TriageLabels.NeedsHuman };
        var labels = TriageLabels.ForDecision(decision.Kind, decision.Priority, decision.Automation).ToList();
        if (splitOutcome == SplitDone) labels.Add(TriageLabels.Split);
        if (splitOutcome == SplitPartial) labels.Add(TriageLabels.Error);
        return labels.ToArray();
    }

    /// <summary>True when the decision asks for a split and the item is an issue that can be a parent.</summary>
    public static bool ShouldSplit(TriageItemCycleHelper.CycleDecision decision, int issueNumber)
        => decision.Split && issueNumber > 0
           && !string.Equals(TriageVocabulary.StripTammaPrefix(decision.Automation), "needs-human", StringComparison.Ordinal);

    // ── split ────────────────────────────────────────────────────────────

    /// <summary>
    /// The create-issues drafts for a decomposition: one child per subtask, in the order
    /// given (the validator guarantees dependsOn only points at earlier or acyclic ids;
    /// children are emitted so blockers come first). Each child inherits
    /// <paramref name="inheritedLabels"/>, links to <paramref name="parentNumber"/>, and
    /// is blocked by the children it depends on. Returns <c>"[]"</c> when the
    /// decomposition is unreadable or the count is outside 2..8.
    /// </summary>
    public static string BuildChildDrafts(string? decompositionJson, int parentNumber, IEnumerable<string> inheritedLabels)
    {
        var subtasks = ReadSubtasks(decompositionJson);
        if (subtasks.Count is < MinChildren or > MaxChildren) return "[]";

        var labels = inheritedLabels.Where(TriageLabels.IsTammaLabel)
            .Where(l => !string.Equals(l, TriageLabels.Split, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!TriageLabels.IsTriaged(labels) || subtasks.Select(t => t.Title.Trim()).Distinct().Count() != subtasks.Count)
            return "[]";

        var drafts = new JsonArray();
        foreach (var t in OrderByDependencies(subtasks))
        {
            var body = t.Description.Trim();
            if (!string.IsNullOrWhiteSpace(t.AcceptanceCriteria))
                body += "\n\n## Acceptance criteria\n\n" + t.AcceptanceCriteria.Trim();
            drafts.Add(new JsonObject
            {
                ["key"] = t.Id,
                ["title"] = t.Title.Trim(),
                ["body"] = body,
                ["labels"] = new JsonArray(labels.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
                ["dependsOn"] = new JsonArray(t.DependsOn.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray()),
                ["parentNumber"] = parentNumber,
            });
        }
        return drafts.ToJsonString();
    }

    /// <summary>Number of subtasks in a decomposition document (0 when unreadable).</summary>
    public static int CountSubtasks(string? decompositionJson) => ReadSubtasks(decompositionJson).Count;

    /// <summary>
    /// The children create-issues reported (<c>[{key,title,number,created}]</c>) as
    /// item JSON the triage context scan reads, one per child with a number.
    /// </summary>
    public static IReadOnlyList<string> ChildItems(string? createdItemsJson, string? draftsJson, string repository)
    {
        var bodies = new Dictionary<string, (string Body, JsonNode? Labels)>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(draftsJson ?? "[]") is JsonArray drafts)
                foreach (var d in drafts.OfType<JsonObject>())
                    if (d["title"]?.ToString() is { } title)
                        bodies[title] = (d["body"]?.ToString() ?? "", d["labels"]?.DeepClone());
        }
        catch (JsonException) { /* no bodies */ }

        var items = new List<string>();
        try
        {
            if (JsonNode.Parse(createdItemsJson ?? "[]") is not JsonArray created) return items;
            foreach (var c in created.OfType<JsonObject>())
            {
                var number = c["number"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
                if (number <= 0) continue;
                var title = c["title"]?.ToString() ?? "";
                bodies.TryGetValue(title, out var draft);
                items.Add(new JsonObject
                {
                    ["type"] = "issue",
                    ["number"] = number,
                    ["title"] = title,
                    ["body"] = draft.Body ?? "",
                    ["labels"] = draft.Labels ?? new JsonArray(),
                    ["source"] = "triage-split",
                    ["repository"] = repository,
                }.ToJsonString());
            }
        }
        catch (JsonException) { /* none */ }
        return items;
    }

    /// <summary>The comment posted on a split parent, listing its children.</summary>
    public static string SplitComment(string? createdItemsJson)
    {
        var lines = new List<string>();
        try
        {
            if (JsonNode.Parse(createdItemsJson ?? "[]") is JsonArray created)
                foreach (var c in created.OfType<JsonObject>())
                    if (c["number"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0)
                        lines.Add($"- #{n} {c["title"]}");
        }
        catch (JsonException) { /* none */ }
        return lines.Count == 0
            ? ""
            : "🧩 Tamma split this issue into smaller issues. It stays open until they are done:\n\n" + string.Join("\n", lines);
    }

    // ── internals ────────────────────────────────────────────────────────

    private static List<DecompositionTask> ReadSubtasks(string? decompositionJson)
    {
        if (string.IsNullOrWhiteSpace(decompositionJson)) return new();
        try
        {
            var d = JsonSerializer.Deserialize<Decomposition>(decompositionJson!, DocumentJson.Options);
            return d?.Subtasks?.Where(t => !string.IsNullOrWhiteSpace(t.Title)).ToList() ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>Stable order where every subtask comes after the ones it depends on.</summary>
    private static IEnumerable<DecompositionTask> OrderByDependencies(List<DecompositionTask> tasks)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var ids = tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var pending = tasks.ToList();
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(t => t.DependsOn.All(d => done.Contains(d) || !ids.Contains(d)))
                       ?? pending[0]; // a cycle (the validator rejects these): keep the given order
            pending.Remove(next);
            done.Add(next.Id);
            yield return next;
        }
    }

    private static string WithField(string? itemJson, string name, JsonNode? value)
    {
        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(string.IsNullOrWhiteSpace(itemJson) ? "{}" : itemJson!) as JsonObject
                  ?? new JsonObject { ["original"] = itemJson };
        }
        catch (JsonException)
        {
            obj = new JsonObject { ["original"] = itemJson };
        }
        obj[name] = value;
        return obj.ToJsonString();
    }
}
