using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Small made-up flows that start each other.</summary>
internal static class SampleSubFlows
{
    /// <summary>What <c>sample-child</c> says about itself: one required and one optional input.</summary>
    public const string Contract = """
        { "inputs": [ { "name": "target", "meaning": "What to look at.", "required": true }, { "name": "depth", "meaning": "How far to go.", "required": false } ],
          "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["found", "missing"] } ] }
        """;

    public const string NoInputs = """{ "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }""";

    /// <summary>A stage that starts <paramref name="child"/>.</summary>
    public static string Sub(string id, string child, string fields = "", string version = "1.0.0", string inputs = "{}", string more = "")
        => S(id, $$""" "sub_flow": {"workflow_id": "{{child}}", "version": "{{version}}", "inputs": {{inputs}}{{more}}}{{(fields.Length > 0 ? "," + fields : "")}} """);

    /// <summary>Routes for a child without outcomes of its own.</summary>
    public const string Plain = """ "routes": {"completed": "next", "escalated": "escalate", "halted": "halt"} """;

    /// <summary>In these tests an id that starts with <c>sample-</c> is a flow that only other flows start.</summary>
    internal const string ById = "by id";

    /// <param name="contract">Its <c>tamma:subflow</c>; null for none.</param>
    public static BrainFlowFile File(string id, string spec, string? contract = ById, string version = "1.0.0", Action<JsonObject>? change = null)
    {
        var json = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(
            id, id, new[] { "desktop", "saas" }, JsonSerializer.Deserialize<CatalogFlowSpec>(spec)!, version))!.AsObject();
        if (contract == ById) contract = id.StartsWith("sample-", StringComparison.Ordinal) ? NoInputs : null;
        if (contract is not null) json["customProperties"]!["tamma:subflow"] = JsonNode.Parse(contract);
        change?.Invoke(json);
        return BrainFlowCatalog.Parse(json.ToJsonString());
    }

    /// <summary>
    /// The same flows, where each declares at least the engine of the ones it names, as an author has to. <see cref="File"/> knows
    /// only what a flow uses itself.
    /// </summary>
    public static BrainFlowFile[] WithEngines(IEnumerable<BrainFlowFile> flows)
    {
        var files = flows.ToArray();
        for (var again = true; again;)
        {
            again = false;
            for (var i = 0; i < files.Length; i++)
            {
                var file = files[i];
                var needed = files.Where(f => file.Subflows.TryGetValue(f.FlowId, out var range) && range.Matches(f.Version))
                    .Select(f => f.RequiresEngine).Append(file.RequiresEngine).Max();
                if (needed == file.RequiresEngine) continue;
                var json = JsonNode.Parse(file.Json)!;
                json["requires"]!["engine"] = $">={needed}";
                files[i] = BrainFlowCatalog.Parse(json.ToJsonString()) with { Calls = file.Calls };
                again = true;
            }
        }
        return files;
    }

    /// <summary>For <see cref="File"/>: the flow is for SaaS cells only.</summary>
    public static void SaasOnly(JsonObject definition)
        => definition["customProperties"]![BrainFlowKeys.Pools] = new JsonArray("saas");

    /// <summary>One step, no outcomes of its own.</summary>
    public static BrainFlowFile Leaf(string id = "sample-child", string version = "1.0.0") => File(id, Flow("", S("look")), version: version);
}
