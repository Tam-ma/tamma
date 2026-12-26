using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using static Tamma.FlowRunner.Tests.Runner;

namespace Tamma.FlowRunner.Tests;

/// <summary>Tests for the <c>Tamma.FlowRunner graph</c> offline export command.</summary>
[TestFixture]
public class GraphCommandTests
{
    private string _tmp = null!;

    [SetUp]
    public void SetUp()
    {
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "graph-cmd-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    [Test]
    public async Task Exports_single_catalog_flow_graph_deterministically()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "step_a", "title": "Step A", "role": "developer", "kind": "work", "max_retries": 0,
                  "routes": {"pass": "next", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} },
                { "stage_id": "step_b", "title": "Step B", "role": "developer", "kind": "work", "max_retries": 0,
                  "routes": {"pass": "complete", "failed": "escalate", "blocked": "escalate", "denied": "escalate", "needs_approval": "escalate"} } ] }
            """)!;
        var file = WriteFlow("alpha", "Alpha", "1.0.0", spec);

        var (code1, out1, err1) = await RunAsync("graph", "--definition", file);
        code1.Should().Be(0, err1 + out1);
        err1.Should().BeEmpty();

        var (code2, out2, err2) = await RunAsync("graph", "--definition", file);
        code2.Should().Be(0, err2);
        out2.Should().Be(out1, "graph export must be deterministic");

        var doc = JsonNode.Parse(out1)!.AsObject();
        doc["schema_version"]!.GetValue<int>().Should().Be(1);
        doc["workflow_id"]!.GetValue<string>().Should().Be("alpha");
        doc["version"]!.GetValue<string>().Should().Be("1.0.0");
        doc["note"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        doc["stages"]!.AsArray().Select(s => s!["stage_id"]!.GetValue<string>()).Should().Equal("step_a", "step_b");
        doc["routes"]!.AsArray().Should().Contain(r =>
            r!["from"]!.GetValue<string>() == "step_a" && r["to"]!.GetValue<string>() == "step_b" && r["result"]!.GetValue<string>() == "pass");
    }

    [Test]
    public async Task Exports_directory_of_flows_in_fixed_sorted_order()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [ { "stage_id": "only", "title": "Only", "role": "developer", "kind": "work", "max_retries": 0 } ] }
            """)!;
        WriteFlow("zeta", "Zeta", "1.0.0", spec);
        WriteFlow("alpha", "Alpha", "1.1.0", spec);
        WriteFlow("alpha", "Alpha", "1.0.0", spec);

        var outFile = Path.Combine(_tmp, "graphs.json");
        var (code, _, err) = await RunAsync("graph", "--flows", Path.Combine(_tmp, "definitions"), "--out", outFile);
        code.Should().Be(0, err);

        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(outFile))!.AsObject();
        var keys = bundle["graphs"]!.AsArray()
            .Select(g => $"{g!["workflow_id"]!.GetValue<string>()}@{g["version"]!.GetValue<string>()}")
            .ToArray();
        keys.Should().Equal("alpha@1.0.0", "alpha@1.1.0", "zeta@1.0.0");
    }

    [Test]
    public async Task Fails_loudly_on_invalid_spec_unknown_field_or_too_high_requires_engine()
    {
        // 1. Invalid spec (dangling goto)
        var badSpec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [ { "stage_id": "a", "title": "A", "role": "developer", "kind": "work", "routes": {"pass": {"goto": "missing"}} } ] }
            """)!;
        var badFile = WriteFlow("bad-goto", "Bad", "1.0.0", badSpec);
        var (badCode, _, badErr) = await RunAsync("graph", "--definition", badFile);
        badCode.Should().NotBe(0);
        badErr.Should().NotBeEmpty();

        // 2. Unknown field on engine >= 17
        var validSpec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [ { "stage_id": "a", "title": "A", "role": "developer", "kind": "work", "max_retries": 0 } ] }
            """)!;
        var unknownFile = WriteFlow("bad-field", "Bad Field", "1.0.0", validSpec);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(unknownFile))!.AsObject();
        node["requires"]!["engine"] = ">=17";
        node["customProperties"]!["tamma:catalogSpec"]!["stages"]![0]!["mystery_flag"] = true;
        await File.WriteAllTextAsync(unknownFile, node.ToJsonString());
        var (unkCode, _, unkErr) = await RunAsync("graph", "--definition", unknownFile);
        unkCode.Should().NotBe(0);
        unkErr.Should().Contain("mystery_flag");

        // 3. requires.engine higher than this engine
        var highEngineFile = WriteFlow("future-flow", "Future", "1.0.0", validSpec);
        var highNode = JsonNode.Parse(await File.ReadAllTextAsync(highEngineFile))!.AsObject();
        highNode["requires"]!["engine"] = ">=999";
        await File.WriteAllTextAsync(highEngineFile, highNode.ToJsonString());
        var (highCode, _, highErr) = await RunAsync("graph", "--definition", highEngineFile);
        highCode.Should().NotBe(0);
        highErr.Should().Contain("999");
    }

    private string WriteFlow(string id, string name, string version, CatalogFlowSpec spec)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_tmp, "definitions", id));
        var path = Path.Combine(dir.FullName, $"{version}.json");
        File.WriteAllText(path, CatalogFlowPolicy.BuildFlowDefinitionJson(id, name, new[] { "desktop" }, spec, flowVersion: version));
        return path;
    }
}
