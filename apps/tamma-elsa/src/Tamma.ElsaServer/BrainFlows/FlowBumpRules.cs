using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// The semver bump a change to a Brain flow needs:
/// <list type="bullet">
///   <item><b>major</b>: a contract change — a workflow input, output or outcome, or a step id
///     (an activity id, or the activity type behind one) was removed or changed;</item>
///   <item><b>minor</b>: a compatible addition — a new input, output, outcome or step, a new
///     sub-flow pin or a changed one, other pools, or a higher engine requirement;</item>
///   <item><b>patch</b>: anything else (values, wiring, names, descriptions).</item>
/// </list>
/// A rollback — a version that names <c>tamma:rollbackOf</c> and has exactly that earlier
/// version's content — needs only a patch bump.
/// </summary>
public static class FlowBumpRules
{
    public const string RollbackOfKey = "tamma:rollbackOf";

    public sealed record Verdict(FlowBump Required, IReadOnlyList<string> Reasons);

    /// <summary>The bump <paramref name="next"/> needs over <paramref name="previous"/>, given every earlier version (for rollbacks).</summary>
    public static Verdict Required(BrainFlowFile previous, BrainFlowFile next, IEnumerable<BrainFlowFile>? earlier = null)
    {
        var nextContent = Content(next.Json);
        if (RollbackTarget(next.Json) is { } target)
        {
            var match = (earlier ?? Array.Empty<BrainFlowFile>()).FirstOrDefault(f => f.Version.ToString() == target);
            if (match is not null && Content(match.Json) == nextContent)
                return new Verdict(FlowBump.Patch, new[] { $"rollback to {target}" });
        }

        var reasons = new List<string>();
        var bump = FlowBump.None;
        void Need(FlowBump b, string why)
        {
            reasons.Add($"{b.ToString().ToLowerInvariant()}: {why}");
            if (b > bump) bump = b;
        }

        var a = Contract.Of(previous.Json);
        var b = Contract.Of(next.Json);
        Compare("workflow input", a.Inputs, b.Inputs, Need);
        Compare("workflow output", a.Outputs, b.Outputs, Need);
        Compare("workflow outcome", a.Outcomes, b.Outcomes, Need);
        Compare("step", a.Steps, b.Steps, Need);

        if (next.RequiresEngine > previous.RequiresEngine)
            Need(FlowBump.Minor, $"requires engine {previous.RequiresEngine} → {next.RequiresEngine}");
        else if (next.RequiresEngine < previous.RequiresEngine)
            Need(FlowBump.Patch, $"requires engine {previous.RequiresEngine} → {next.RequiresEngine}");
        if (!previous.Pools.OrderBy(p => p).SequenceEqual(next.Pools.OrderBy(p => p)))
            Need(FlowBump.Minor, $"pools [{string.Join(", ", previous.Pools)}] → [{string.Join(", ", next.Pools)}]");
        var subA = string.Join(";", previous.Subflows.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
        var subB = string.Join(";", next.Subflows.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
        if (subA != subB) Need(FlowBump.Minor, $"sub-flows {subA} → {subB}");

        if (bump == FlowBump.None && Content(previous.Json) != nextContent)
            Need(FlowBump.Patch, "steps' values, wiring or text changed");
        return new Verdict(bump, reasons);
    }

    private static void Compare(string what, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after,
        Action<FlowBump, string> need)
    {
        foreach (var (key, type) in before)
        {
            if (!after.TryGetValue(key, out var now)) need(FlowBump.Major, $"{what} '{key}' removed");
            else if (now != type) need(FlowBump.Major, $"{what} '{key}' changed {type} → {now}");
        }
        foreach (var key in after.Keys.Where(k => !before.ContainsKey(k)))
            need(FlowBump.Minor, $"{what} '{key}' added");
    }

    private static string? RollbackTarget(string json)
        => JsonNode.Parse(json)?["customProperties"]?[RollbackOfKey] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The definition with its version markers taken out, canonical: two versions with the same content compare equal.</summary>
    public static string Content(string json)
    {
        var root = (JsonObject)JsonNode.Parse(json)!;
        root.Remove("$schema");
        root.Remove("version");
        if (root["customProperties"] is JsonObject props)
        {
            props.Remove(BrainFlowKeys.FlowVersion);
            props.Remove(RollbackOfKey);
        }
        return Canonical(root);
    }

    private static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => JsonSerializer.Serialize(kv.Key) + ":" + Canonical(kv.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    /// <summary>The parts of a definition other flows and the bridge depend on.</summary>
    private sealed record Contract(
        IReadOnlyDictionary<string, string> Inputs,
        IReadOnlyDictionary<string, string> Outputs,
        IReadOnlyDictionary<string, string> Outcomes,
        IReadOnlyDictionary<string, string> Steps)
    {
        public static Contract Of(string json)
        {
            var root = JsonNode.Parse(json)!;
            return new Contract(Named(root["inputs"]), Named(root["outputs"]), OutcomeList(root["outcomes"]), StepsOf(root["root"]));
        }

        private static IReadOnlyDictionary<string, string> Named(JsonNode? list)
            => (list as JsonArray ?? new JsonArray())
                .OfType<JsonObject>()
                .Where(o => o["name"] is not null)
                .ToDictionary(o => o["name"]!.GetValue<string>(), o => o["type"]?.ToJsonString() ?? o["typeName"]?.ToJsonString() ?? "", StringComparer.Ordinal);

        private static IReadOnlyDictionary<string, string> OutcomeList(JsonNode? list)
            => (list as JsonArray ?? new JsonArray()).Select(n => n!.GetValue<string>()).Distinct().ToDictionary(o => o, _ => "", StringComparer.Ordinal);

        private static IReadOnlyDictionary<string, string> StepsOf(JsonNode? node)
        {
            var steps = new Dictionary<string, string>(StringComparer.Ordinal);
            Walk(node, steps);
            return steps;

            static void Walk(JsonNode? n, Dictionary<string, string> steps)
            {
                switch (n)
                {
                    case JsonObject o:
                        if (o["id"] is JsonValue id && id.TryGetValue<string>(out var sid) && o["type"] is JsonValue t && t.TryGetValue<string>(out var type))
                            steps[sid] = type;
                        foreach (var (_, child) in o) Walk(child, steps);
                        break;
                    case JsonArray a:
                        foreach (var child in a) Walk(child, steps);
                        break;
                }
            }
        }
    }
}
