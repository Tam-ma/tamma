using System.Text.Json;

namespace Tamma.Core.Tasks;

/// <summary>The task list put in run order, or why it could not be.</summary>
/// <param name="IsValid">False when the list cannot be ordered (cycle, unknown dependency, unreadable).</param>
/// <param name="TasksJson">The JSON array in run order; the input unchanged when invalid.</param>
/// <param name="Order">Task ids in run order (id-less tasks appear as <c>#position</c>).</param>
/// <param name="Error">Why the list cannot be ordered; null when valid.</param>
public sealed record TaskSequence(bool IsValid, string TasksJson, IReadOnlyList<string> Order, string? Error);

/// <summary>
/// Story 2-16 (#139) — puts a task list (JSON array) in dependency order so the cycle runs
/// one task at a time and each task lands before any task that depends on it starts.
/// The order is the <see cref="TaskDependencyGraph"/> run order: prerequisites first, ties
/// keep the list order, so a list that is already in order is returned unchanged.
/// Deterministic — the task loop and crash re-entry both sequence the same stored list and
/// get the same positions.
/// </summary>
public static class TaskSequencer
{
    public static TaskSequence Sequence(string? tasksJson)
    {
        var input = tasksJson ?? "";
        List<JsonElement> items;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(input) ? "[]" : input);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new TaskSequence(false, input, [], "The task list is not a JSON array.");
            items = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch (JsonException ex)
        {
            return new TaskSequence(false, input, [], $"The task list is not valid JSON: {ex.Message}");
        }

        if (items.Count == 0)
            return new TaskSequence(true, input, [], null);

        // Tasks without an id cannot be depended on. They get an internal key no JSON id can
        // equal (it starts with a NUL), so a dependsOn can never reach them; Order shows "#i".
        const char Internal = '\0';
        var nodes = new List<TaskGraphInput>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var e = items[i];
            var id = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var idEl)
                     && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
                ? idEl.GetString()!.Trim()
                : $"{Internal}{i}";
            var deps = new List<string>();
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("dependsOn", out var d)
                && d.ValueKind != JsonValueKind.Null)
            {
                if (d.ValueKind != JsonValueKind.Array || d.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                    return new TaskSequence(false, input, [], $"Task '{id.Replace(Internal, '#')}' has a dependsOn that is not a list of task ids.");
                deps.AddRange(d.EnumerateArray().Select(x => x.GetString()!));
            }
            nodes.Add(new TaskGraphInput(id, deps));
        }

        var graph = TaskDependencyGraph.Build(nodes);
        if (!graph.IsValid)
        {
            var error = graph.Violations.FirstOrDefault(v => v.Code == TaskDependencyGraph.Cycle)?.Message
                        ?? TaskDependencyGraph.Describe(graph);
            return new TaskSequence(false, input, [], error.Replace(Internal, '#'));
        }

        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++) position[nodes[i].Id] = i;
        var ordered = graph.Order.Select(id => items[position[id]]).ToList();

        var unchanged = graph.Order.Select((id, i) => position[id] == i).All(x => x);
        var json = unchanged ? input : JsonSerializer.Serialize(ordered);
        var order = graph.Order.Select(id => id[0] == Internal ? "#" + id[1..] : id).ToList();
        return new TaskSequence(true, json, order, null);
    }
}
