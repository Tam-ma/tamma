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

    public static BrainFlowFile File(string id, string spec, string? contract = NoInputs, string version = "1.0.0", Action<JsonObject>? change = null)
    {
        var json = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(
            id, id, new[] { "desktop", "saas" }, JsonSerializer.Deserialize<CatalogFlowSpec>(spec)!, version))!.AsObject();
        if (contract is not null) json["customProperties"]!["tamma:subflow"] = JsonNode.Parse(contract);
        change?.Invoke(json);
        return BrainFlowCatalog.Parse(json.ToJsonString());
    }

    /// <summary>For <see cref="File"/>: the flow is for SaaS cells only.</summary>
    public static void SaasOnly(JsonObject definition)
        => definition["customProperties"]![BrainFlowKeys.Pools] = new JsonArray("saas");

    /// <summary>One step, no outcomes of its own.</summary>
    public static BrainFlowFile Leaf(string id = "sample-child", string version = "1.0.0") => File(id, Flow("", S("look")), version: version);
}
