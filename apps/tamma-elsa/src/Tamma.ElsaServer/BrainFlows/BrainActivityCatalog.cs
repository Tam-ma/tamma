using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Elsa.Expressions.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Models;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// The activities a Brain flow definition may name, exported as data for the flow editor: each
/// type with its typed inputs (and defaults), outputs, outcomes and the engine version that
/// introduced it. Built from Elsa's own activity registry, so it is what the cell really accepts.
/// Checked in as <c>flows/brain/catalog/activity-catalog.json</c>; a test keeps it current. It says
/// nothing about the flows themselves: <c>GET /internal/brain/v1/manifest</c> lists those.
/// </summary>
public static class BrainActivityCatalog
{
    public const int CatalogVersion = 1;

    /// <summary>The Elsa activities listed next to Tamma's own.</summary>
    private static readonly HashSet<string> s_elsaActivities = new(StringComparer.Ordinal) { "Elsa.Flowchart", "Elsa.Finish" };

    /// <summary>Every <c>Tamma.BrainCell.*</c> activity, plus the Elsa activities flows are built from.</summary>
    public static JsonObject Build(IServiceProvider services)
    {
        var registry = services.GetRequiredService<IActivityRegistry>();
        var types = services.GetRequiredService<IWellKnownTypeRegistry>();
        var descriptors = registry.ListAll()
            .Where(d => d.TypeName.StartsWith("Tamma.BrainCell.", StringComparison.Ordinal) || s_elsaActivities.Contains(d.TypeName))
            .GroupBy(d => d.TypeName)
            .Select(g => g.OrderByDescending(d => d.Version).First())
            .OrderBy(d => d.TypeName, StringComparer.Ordinal)
            .ToList();

        var activities = new JsonArray();
        foreach (var d in descriptors)
        {
            var inputs = new JsonArray();
            foreach (var input in d.Inputs.OrderBy(i => i.Order).ThenBy(i => i.Name, StringComparer.Ordinal))
            {
                var entry = new JsonObject
                {
                    ["name"] = Camel(input.Name),
                    ["type"] = TypeName(types, input.Type),
                    ["since_engine"] = BrainEngine.Since(d.TypeName, Camel(input.Name)),
                };
                if (input.DefaultValue is { } dv) entry["default"] = JsonSerializer.SerializeToNode(dv);
                if (!string.IsNullOrWhiteSpace(input.Description)) entry["description"] = input.Description;
                if (BrainSafetyBounds.For(d.TypeName, Camel(input.Name)) is { } bound)
                {
                    var floor = new JsonObject { ["min"] = bound.Min, ["max"] = bound.Max };
                    if (bound.Note is not null) floor["note"] = bound.Note;
                    entry["safety_bounds"] = floor;
                }
                inputs.Add(entry);
            }
            var outputs = new JsonArray();
            foreach (var output in d.Outputs.OrderBy(o => o.Name, StringComparer.Ordinal))
            {
                var entry = new JsonObject { ["name"] = Camel(output.Name), ["type"] = TypeName(types, output.Type) };
                if (!string.IsNullOrWhiteSpace(output.Description)) entry["description"] = output.Description;
                outputs.Add(entry);
            }
            var activity = new JsonObject
            {
                ["type"] = d.TypeName,
                ["version"] = d.Version,
                ["since_engine"] = BrainEngine.Since(d.TypeName),
                ["category"] = d.Category,
                ["display_name"] = d.DisplayName,
                ["kind"] = d.Kind.ToString(),
                ["inputs"] = inputs,
                ["outputs"] = outputs,
                ["outcomes"] = new JsonArray(OutcomesOf(d).Select(o => (JsonNode)o).ToArray()),
                ["suspends"] = Suspends(d),
            };
            if (!string.IsNullOrWhiteSpace(d.Description)) activity["description"] = d.Description;
            activities.Add(activity);
        }

        return new JsonObject
        {
            ["catalog_version"] = CatalogVersion,
            ["engine_version"] = BrainEngine.ApiVersion,
            ["engines"] = EngineTable(descriptors),
            ["activities"] = activities,
            // What a catalog spec's call and after may name.
            ["calls"] = BrainCell.CatalogCalls.Describe(BrainEngine.SpecFieldsIntroduced[BrainEngine.SpecCall]),
        };
    }

    /// <summary>
    /// One row per engine version up to this cell's: the bridge protocols and the activity types
    /// (and inputs) a definition may use from that engine on.
    /// </summary>
    private static JsonArray EngineTable(IReadOnlyList<ActivityDescriptor> descriptors)
    {
        var table = new JsonArray();
        for (var engine = 1; engine <= BrainEngine.ApiVersion; engine++)
        {
            var e = engine;
            var added = descriptors.Where(d => BrainEngine.Since(d.TypeName) == e).Select(d => (JsonNode)d.TypeName).ToArray();
            var inputs = descriptors
                .SelectMany(d => d.Inputs.Select(i => (d.TypeName, Name: Camel(i.Name))))
                .Where(x => BrainEngine.Since(x.TypeName) < e && BrainEngine.Since(x.TypeName, x.Name) == e)
                .Select(x => (JsonNode)$"{x.TypeName}.{x.Name}")
                .ToArray();
            var row = new JsonObject
            {
                ["engine"] = e,
                ["protocol_versions"] = new JsonArray(BrainEngine.ProtocolsFor(e).Select(p => (JsonNode)p).ToArray()),
                ["activities_added"] = new JsonArray(added),
                ["inputs_added"] = new JsonArray(inputs),
                ["spec_fields_added"] = new JsonArray(BrainEngine.SpecFieldsIntroduced
                    .Where(f => f.Value == e).Select(f => (JsonNode)f.Key).ToArray()),
            };
            var rules = BrainEngine.CodedRulesIntroduced.Where(r => r.Value == e).Select(r => (JsonNode)r.Key).ToArray();
            if (rules.Length > 0) row["coded_rules_added"] = new JsonArray(rules);
            table.Add(row);
        }
        return table;
    }

    /// <summary>The catalog as the checked-in file text (indented, <c>\n</c> line ends, trailing newline).</summary>
    public static string ToFileText(JsonObject catalog)
        => catalog.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    /// <summary>Every activity <c>type</c> named anywhere in a definition file.</summary>
    public static IEnumerable<string> ActivityTypesIn(string definitionJson)
    {
        var found = new List<string>();
        Walk(JsonNode.Parse(definitionJson)?["root"], found);
        return found;

        static void Walk(JsonNode? node, List<string> found)
        {
            switch (node)
            {
                case JsonObject o:
                    if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type) && o.ContainsKey("id"))
                        found.Add(type);
                    foreach (var (_, child) in o) Walk(child, found);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child, found);
                    break;
            }
        }
    }

    private static IEnumerable<string> OutcomesOf(ActivityDescriptor d)
    {
        var flowNode = d.Attributes.OfType<FlowNodeAttribute>().FirstOrDefault();
        if (flowNode is not null) return flowNode.Outcomes;
        return d.TypeName == "Elsa.Finish" ? Array.Empty<string>() : new[] { "Done" };
    }

    private static bool Suspends(ActivityDescriptor d)
        => d.Name is "WaitForDesktopStepActivity" or "WaitForHumanResponseActivity";

    private static string TypeName(IWellKnownTypeRegistry types, Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return types.TryGetAlias(t, out var alias) ? alias : t.Name;
    }

    private static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
