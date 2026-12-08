using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tasks;

/// <summary>One task as the graph sees it. <see cref="DependsOn"/> lists blocking prerequisites.</summary>
public sealed record TaskGraphInput(
    string Id,
    IReadOnlyList<string> DependsOn,
    string? Description = null,
    string? Kind = null,
    decimal Weight = 1);

/// <summary>One task in a built graph, with its schedule numbers.</summary>
public sealed record TaskGraphNode
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("weight")] public decimal Weight { get; init; }
    [JsonPropertyName("dependsOn")] public IReadOnlyList<string> DependsOn { get; init; } = [];
    [JsonPropertyName("dependents")] public IReadOnlyList<string> Dependents { get; init; } = [];

    /// <summary>Every task that waits on this one, directly or through others (impact of a delay).</summary>
    [JsonPropertyName("downstream")] public IReadOnlyList<string> Downstream { get; init; } = [];

    /// <summary>0 for tasks with no prerequisites; tasks in the same level can run in parallel.</summary>
    [JsonPropertyName("level")] public int Level { get; init; }

    [JsonPropertyName("earliestStart")] public decimal EarliestStart { get; init; }
    [JsonPropertyName("earliestFinish")] public decimal EarliestFinish { get; init; }

    /// <summary>How long this task can slip without delaying the whole set.</summary>
    [JsonPropertyName("slack")] public decimal Slack { get; init; }

    /// <summary>True when the task has no slack: any delay delays the whole set. With tied
    /// longest chains this covers every tied chain, while <see cref="TaskGraph.CriticalPath"/>
    /// names one of them.</summary>
    [JsonPropertyName("critical")] public bool Critical { get; init; }
}

/// <summary>A blocking edge: <see cref="From"/> must land before <see cref="To"/> starts.</summary>
public sealed record TaskGraphEdge(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To);

/// <summary>The result of <see cref="TaskDependencyGraph.Build"/>.</summary>
public sealed record TaskGraph
{
    [JsonPropertyName("isValid")] public bool IsValid { get; init; }

    /// <summary>Why the graph was rejected (cycle, unknown dependency, ...). Empty when valid.</summary>
    [JsonPropertyName("violations")] public IReadOnlyList<DocumentViolation> Violations { get; init; } = [];

    [JsonPropertyName("nodes")] public IReadOnlyList<TaskGraphNode> Nodes { get; init; } = [];
    [JsonPropertyName("edges")] public IReadOnlyList<TaskGraphEdge> Edges { get; init; } = [];

    /// <summary>Run order: every task after its prerequisites; ties keep the list order.</summary>
    [JsonPropertyName("order")] public IReadOnlyList<string> Order { get; init; } = [];

    /// <summary>Tasks grouped by level; each group can run in parallel.</summary>
    [JsonPropertyName("levels")] public IReadOnlyList<IReadOnlyList<string>> Levels { get; init; } = [];

    /// <summary>The longest chain of blocking tasks (by weight), first to last.</summary>
    [JsonPropertyName("criticalPath")] public IReadOnlyList<string> CriticalPath { get; init; } = [];

    /// <summary>Total weight of the critical path (task count when no estimates are given).</summary>
    [JsonPropertyName("criticalPathLength")] public decimal CriticalPathLength { get; init; }
}

/// <summary>
/// Story 2-15 (#138) — builds a task dependency graph, rejects cycles and unknown or
/// self dependencies with a clear message, and computes run order, parallel levels,
/// the critical path, per-task slack and downstream impact. Pure and deterministic.
/// Validation reuses <see cref="DependencyGraphCheck"/>, the same checker the plan
/// document type uses, so the plan validator and this graph never disagree.
/// </summary>
public static class TaskDependencyGraph
{
    public const string DuplicateId = "TASK_GRAPH_DUPLICATE_ID";
    public const string UnknownDependency = "TASK_GRAPH_UNKNOWN_DEPENDENCY";
    public const string SelfDependency = "TASK_GRAPH_SELF_DEPENDENCY";
    public const string Cycle = "TASK_GRAPH_CYCLE";
    public const string NoOrder = "TASK_GRAPH_NO_ORDER";
    public const string MissingId = "TASK_GRAPH_MISSING_ID";
    public const string Unreadable = "TASK_GRAPH_UNREADABLE";

    /// <summary>Estimates above this are capped so sums stay exact and bounded.</summary>
    public const decimal MaxWeight = 10_000m;

    private static readonly DependencyGraphCodes Codes = new(
        DuplicateId: DuplicateId,
        DanglingDependency: UnknownDependency,
        SelfDependency: SelfDependency,
        Cyclic: Cycle,
        NoPrerequisiteOrder: NoOrder);

    /// <summary>Build and analyse the graph. Invalid input returns <c>IsValid=false</c> with violations.</summary>
    public static TaskGraph Build(IReadOnlyList<TaskGraphInput> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var violations = new List<DocumentViolation>();
        for (var i = 0; i < tasks.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(tasks[i].Id))
                violations.Add(new DocumentViolation(MissingId, $"Task at position {i} has no id."));
        }

        var trimmed = tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.Id))
            .Select(t => t with
            {
                Id = t.Id.Trim(),
                DependsOn = (t.DependsOn ?? [])
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => d.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                Weight = t.Weight > 0 ? Math.Min(t.Weight, MaxWeight) : 1,
            })
            .ToList();

        violations.AddRange(DependencyGraphCheck.Check(
            trimmed.Select(t => (t.Id, t.DependsOn)).ToList(), Codes));

        if (violations.Count > 0)
            return new TaskGraph { IsValid = false, Violations = violations };

        return Analyse(trimmed);
    }

    /// <summary>
    /// Build from a JSON task array (the accepted plan's <c>tasks</c>) or a plan object
    /// with a <c>tasks</c> array. Reads <c>id</c>, <c>dependsOn</c>, <c>description</c>,
    /// <c>kind</c> and an optional positive numeric <c>estimate</c> used as the weight.
    /// </summary>
    public static TaskGraph BuildFromJson(string? json)
    {
        if (!TryParse(json, out var tasks, out var error))
            return new TaskGraph { IsValid = false, Violations = [new DocumentViolation(Unreadable, error)] };
        return Build(tasks);
    }

    /// <summary>Parse a task array (or <c>{ "tasks": [...] }</c>) into graph inputs.</summary>
    public static bool TryParse(string? json, out IReadOnlyList<TaskGraphInput> tasks, out string error)
    {
        tasks = [];
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "The task list is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tasks", out var inner))
                root = inner;
            if (root.ValueKind != JsonValueKind.Array)
            {
                error = "Expected a JSON array of tasks or an object with a 'tasks' array.";
                return false;
            }

            var list = new List<TaskGraphInput>();
            foreach (var t in root.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object)
                {
                    list.Add(new TaskGraphInput("", []));
                    continue;
                }
                var deps = new List<string>();
                if (t.TryGetProperty("dependsOn", out var d) && d.ValueKind != JsonValueKind.Null)
                {
                    if (d.ValueKind != JsonValueKind.Array || d.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                    {
                        error = $"Task '{Str(t, "id") ?? "(no id)"}' has a dependsOn that is not a list of task ids.";
                        tasks = [];
                        return false;
                    }
                    deps.AddRange(d.EnumerateArray().Select(x => x.GetString()!));
                }
                var weight = 1m;
                if (t.TryGetProperty("estimate", out var e) && e.ValueKind == JsonValueKind.Number)
                {
                    if (e.TryGetDecimal(out var w)) weight = w;
                    else if (e.TryGetDouble(out var big) && big > 0) weight = MaxWeight; // beyond decimal range
                }
                list.Add(new TaskGraphInput(
                    Str(t, "id") ?? "",
                    deps,
                    Str(t, "description"),
                    Str(t, "kind"),
                    weight));
            }
            tasks = list;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"The task list is not valid JSON: {ex.Message}";
            return false;
        }
    }

    private static TaskGraph Analyse(IReadOnlyList<TaskGraphInput> tasks)
    {
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < tasks.Count; i++) position[tasks[i].Id] = i;
        var byId = tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);

        var dependents = tasks.ToDictionary(t => t.Id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var t in tasks)
            foreach (var dep in t.DependsOn)
                dependents[dep].Add(t.Id);

        // Kahn's algorithm; the ready set is always taken in list order so the result is stable.
        var remaining = tasks.ToDictionary(t => t.Id, t => t.DependsOn.Count, StringComparer.Ordinal);
        var ready = new SortedSet<int>(tasks.Where(t => t.DependsOn.Count == 0).Select(t => position[t.Id]));
        var order = new List<string>(tasks.Count);
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            var id = tasks[next].Id;
            order.Add(id);
            foreach (var child in dependents[id])
            {
                if (--remaining[child] == 0) ready.Add(position[child]);
            }
        }

        var level = new Dictionary<string, int>(StringComparer.Ordinal);
        var es = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var ef = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var id in order)
        {
            var deps = byId[id].DependsOn;
            level[id] = deps.Count == 0 ? 0 : deps.Max(d => level[d]) + 1;
            es[id] = deps.Count == 0 ? 0 : deps.Max(d => ef[d]);
            ef[id] = es[id] + byId[id].Weight;
        }

        var total = order.Count == 0 ? 0 : order.Max(id => ef[id]);

        var lf = new Dictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var id = order[i];
            lf[id] = dependents[id].Count == 0 ? total : dependents[id].Min(c => lf[c] - byId[c].Weight);
        }

        // Critical path: from the first task (list order) that finishes last, walk back through
        // the prerequisite that finishes last (ties: list order).
        var path = new List<string>();
        if (order.Count > 0)
        {
            var current = order.Where(id => ef[id] == total).OrderBy(id => position[id]).First();
            while (true)
            {
                path.Add(current);
                var deps = byId[current].DependsOn;
                if (deps.Count == 0) break;
                var start = es[current];
                current = deps.Where(d => ef[d] == start).OrderBy(d => position[d]).First();
            }
            path.Reverse();
        }
        var nodes = tasks.Select(t => new TaskGraphNode
        {
            Id = t.Id,
            Description = t.Description,
            Kind = t.Kind,
            Weight = t.Weight,
            DependsOn = t.DependsOn,
            Dependents = dependents[t.Id],
            Downstream = DownstreamOf(t.Id, dependents, position),
            Level = level[t.Id],
            EarliestStart = es[t.Id],
            EarliestFinish = ef[t.Id],
            Slack = Math.Max(0, lf[t.Id] - ef[t.Id]),
            Critical = lf[t.Id] - ef[t.Id] <= 0,
        }).ToList();

        var edges = tasks
            .SelectMany(t => t.DependsOn.Select(d => new TaskGraphEdge(d, t.Id)))
            .ToList();

        var levels = order
            .GroupBy(id => level[id])
            .OrderBy(g => g.Key)
            .Select(g => (IReadOnlyList<string>)g.OrderBy(id => position[id]).ToList())
            .ToList();

        return new TaskGraph
        {
            IsValid = true,
            Nodes = nodes,
            Edges = edges,
            Order = order,
            Levels = levels,
            CriticalPath = path,
            CriticalPathLength = total,
        };
    }

    private static IReadOnlyList<string> DownstreamOf(
        string id, IReadOnlyDictionary<string, List<string>> dependents, IReadOnlyDictionary<string, int> position)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        foreach (var c in dependents[id])
            if (seen.Add(c)) stack.Push(c);
        while (stack.Count > 0)
        {
            foreach (var c in dependents[stack.Pop()])
                if (seen.Add(c)) stack.Push(c);
        }
        return seen.OrderBy(x => position[x]).ToList();
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A one-line summary of the first violation, for API error bodies and logs.</summary>
    public static string Describe(TaskGraph graph)
        => graph.IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"{graph.Nodes.Count} tasks, critical path {graph.CriticalPathLength}")
            : graph.Violations.FirstOrDefault()?.Message ?? "Invalid task graph.";
}
