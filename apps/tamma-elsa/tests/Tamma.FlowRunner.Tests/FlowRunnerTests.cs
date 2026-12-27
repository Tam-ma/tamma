using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.FlowRunner.Tests.Runner;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// The runner end to end, in process: sample definition files, the real bridge on an in-memory
/// Elsa, stdout captured as JSON lines and stdin scripted.
/// </summary>
[TestFixture]
public class FlowRunnerTests
{
    private string _tmp = null!;

    [SetUp]
    public void SetUp()
    {
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "runner-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_tmp, recursive: true);

    // ── command line ────────────────────────────────────────────────────

    [TestCase(new[] { "dry-run" }, "dry-run needs --definition <file>: the runner has no flows of its own")]
    [TestCase(new[] { "sandbox", "--script", "s.json" }, "sandbox needs --definition")]
    [TestCase(new[] { "replay", "--recording", "r.jsonl" }, "replay needs --definition")]
    [TestCase(new[] { "manifest" }, "manifest needs --flows <dir>: the runner has no flows of its own")]
    [TestCase(new[] { "manifest", "--flows", "no-such-folder" }, "cannot read the flows")]
    [TestCase(new[] { "delivers-changes" }, "delivers-changes needs --flows <dir>: the runner has no flows of its own")]
    [TestCase(new[] { "delivers-changes", "--flows", "no-such-folder" }, "cannot read the flows")]
    [TestCase(new[] { "delivers-changes", "--flows", "dir", "--definition", "x.json" }, "does not go with delivers-changes")]
    [TestCase(new[] { "delivers-changes", "--flows", "dir", "--engine", "10" }, "does not go with delivers-changes")]
    [TestCase(new[] { "delivers-changes", "--flows", "dir", "--step" }, "does not go with delivers-changes")]
    [TestCase(new[] { "delivers-changes", "--flows", "dir", "--protocol", "v2" }, "does not go with delivers-changes")]
    [TestCase(new[] { "dry-run", "--definition", "x.json", "--enabled", "e.json" }, "--enabled goes with delivers-changes")]
    [TestCase(new[] { "dry-run", "--definition", "no-such-file.json" }, "cannot read the definition")]
    [TestCase(new[] { "sandbox", "--definition", "x.json" }, "needs --script")]
    [TestCase(new[] { "replay", "--definition", "x.json" }, "needs --recording")]
    [TestCase(new[] { "dry-run", "--definition", "x.json", "--engine", "0" }, "at least 1")]
    [TestCase(new[] { "dry-run", "--definition", "x.json", "--engine", "99" }, "this runner implements engine")]
    [TestCase(new[] { "sandbox", "--definition", "x.json", "--script", "s.json", "--store", "postgres" }, "only 'memory'")]
    [TestCase(new[] { "fly" }, "unknown command")]
    [TestCase(new[] { "sandbox", "--definition", "x.json", "--script", "s.json", "--capability", "full_v3" }, "--capability goes with dry-run")]
    [TestCase(new[] { "replay", "--definition", "x.json", "--recording", "r.jsonl", "--views" }, "--views goes with dry-run")]
    public async Task Refuses_bad_command_lines_with_exit_2(string[] args, string message)
    {
        var (code, _, err) = await RunAsync(args);
        code.Should().Be(Program.ExitUsage);
        err.Should().Contain(message);
    }

    [Test]
    public async Task Manifest_prints_the_release_manifest()
    {
        var (code, output, _) = await RunAsync("manifest", "--flows", SampleFlows.Folder);
        code.Should().Be(0);
        var manifest = JsonNode.Parse(output)!;
        manifest["engine_version"]!.GetValue<int>().Should().Be(BrainEngine.ApiVersion);
        manifest["flows"]!.AsArray().Should().HaveCount(BrainFlowCatalog.LoadDirectory(SampleFlows.Folder).Count);

        Dictionary<string, string> Named(string list) => manifest[list]!.AsArray()
            .ToDictionary(w => w!["workflow_id"]!.GetValue<string>(), w => w!["flow_id"]!.GetValue<string>());
        var startable = BrainFlowCatalog.LoadDirectory(SampleFlows.Folder).Select(f => f.FlowId).Where(BrainCellFlowRegistry.IsCatalogFlow);
        Named("roots").Values.Should().BeEquivalentTo(ElsaBrainCellBridgeService.RootWorkflows.Values.Union(startable), "the runner starts every one of them alone");
        Named("roots").Should().OnlyContain(w => Driver.RootWorkflowIdFor(w.Value) == w.Key).And.Contain(ElsaBrainCellBridgeService.RootWorkflows);
        Named("children").Should().Equal(ElsaBrainCellBridgeService.ChildWorkflows);
        manifest["roots"]!.AsArray().Where(w => w!["desktop_only"]!.GetValue<bool>()).Select(w => w!["workflow_id"]!.GetValue<string>())
            .Should().BeEquivalentTo(ElsaBrainCellBridgeService.DesktopOnlyRoots);
    }

    [Test]
    public async Task Manifest_takes_the_roots_and_their_pools_from_the_files()
    {
        void Put(string id, string version, params string[] pools)
        {
            Directory.CreateDirectory(Path.Combine(_tmp, "flows", id));
            File.WriteAllText(Path.Combine(_tmp, "flows", id, $"{version}.json"), CatalogFlowPolicy.BuildFlowDefinitionJson(id, id, pools,
                new CatalogFlowSpec { Stages = new() { new() { StageId = "a", Title = "A", Role = "developer", Kind = CatalogStageKinds.Work } } }, version));
        }
        Put("sample-new", "1.0.0", "desktop", "saas");
        Put("sample-new", "1.1.0", "desktop");
        Put("sample-other", "1.0.0", "saas");
        var (code, output, err) = await RunAsync("manifest", "--flows", Path.Combine(_tmp, "flows"));
        code.Should().Be(0, err);
        JsonNode.Parse(output)!["roots"]!.AsArray().Where(r => r!["flow_id"]!.GetValue<string>().StartsWith("sample-", StringComparison.Ordinal))
            .Select(r => (r!["workflow_id"]!.GetValue<string>(), r["desktop_only"]!.GetValue<bool>()))
            .Should().Equal(("sample-new", true), ("sample-other", false));

        // One for other flows only is a child, and does not run alone.
        var path = Path.Combine(_tmp, "flows", "sample-other", "1.0.0.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["customProperties"]!["tamma:subflow"] = JsonNode.Parse("""{"inputs": [], "outputs": [{"name": "status", "meaning": "How it went", "codes": ["done"]}]}""");
        File.WriteAllText(path, json.ToJsonString());
        (code, output, err) = await RunAsync("manifest", "--flows", Path.Combine(_tmp, "flows"));
        code.Should().Be(0, err);
        var ids = (string list) => JsonNode.Parse(output)![list]!.AsArray().Select(r => r!["flow_id"]!.GetValue<string>()).Where(id => id.StartsWith("sample-", StringComparison.Ordinal));
        ids("roots").Should().Equal("sample-new");
        ids("children").Should().Equal("sample-other");
        (code, output, _) = await RunAsync("dry-run", "--definition", path);
        code.Should().Be(2);
        output.Should().Contain("not_a_root");
    }

    private const string ChildSubflowContract = """{ "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }""";

    private static string MakeCatalogDefinition(
        string id,
        string version,
        CatalogFlowSpec spec,
        Dictionary<string, string>? reqFlows = null,
        bool asSubflow = false,
        int? minEngine = null,
        string[]? pools = null)
    {
        var raw = CatalogFlowPolicy.BuildFlowDefinitionJson(id, id, pools ?? new[] { "desktop", "saas" }, spec, version);
        var node = JsonNode.Parse(raw)!.AsObject();
        if (reqFlows is { Count: > 0 })
        {
            var req = node["requires"]!.AsObject();
            var map = new JsonObject();
            foreach (var (k, v) in reqFlows) map[k] = v;
            req["flows"] = map;
        }
        if (minEngine is { } eng)
        {
            var current = BrainFlowCatalog.ParseEngineRequirement(node["requires"]!["engine"]!.GetValue<string>());
            if (eng > current) node["requires"]!["engine"] = $">={eng}";
        }
        if (asSubflow)
            node["customProperties"]![BrainFlowKeys.Subflow] = JsonNode.Parse(ChildSubflowContract);
        return node.ToJsonString();
    }

    private static Dictionary<string, CatalogRoute> SubflowRoutes() => new(StringComparer.Ordinal)
    {
        ["completed"] = CatalogRoute.Of(CatalogRouteKind.Next),
        ["escalated"] = CatalogRoute.Of(CatalogRouteKind.Escalate),
        ["halted"] = CatalogRoute.Of(CatalogRouteKind.Halt),
    };

    private static void PutFlow(string flowsDir, string id, string version, string json, bool ensureLock = true)
    {
        Directory.CreateDirectory(Path.Combine(flowsDir, id));
        File.WriteAllText(Path.Combine(flowsDir, id, $"{version}.json"), json);
        if (ensureLock)
        {
            var lockDir = Path.Combine(Path.GetFullPath(flowsDir), "..", "subflows");
            var lockPath = Path.Combine(lockDir, "lock.json");
            if (!File.Exists(lockPath))
            {
                Directory.CreateDirectory(lockDir);
                File.WriteAllText(lockPath, """{"calls":{}}""");
            }
        }
    }

    [Test]
    public async Task Delivers_changes_prints_deterministic_json_through_children_and_checks_unknowns_and_missing_children()
    {
        var flowsDir = Path.Combine(_tmp, "dc-flows");

        PutFlow(flowsDir, "leaf-push", "1.0.0", MakeCatalogDefinition("leaf-push", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "read_step", Title = "Read", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "bash" } },
                new() { StageId = "push_step", Title = "Push", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "push" } },
            },
        }, asSubflow: true));
        PutFlow(flowsDir, "mid-call", "1.0.0", MakeCatalogDefinition("mid-call", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run_leaf", Title = "Run leaf", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "leaf-push", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["leaf-push"] = "1.0.0" }, asSubflow: true, minEngine: 10));
        PutFlow(flowsDir, "top-call", "1.0.0", MakeCatalogDefinition("top-call", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run_mid", Title = "Run mid", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "mid-call", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["mid-call"] = "1.0.0" }, minEngine: 10));
        PutFlow(flowsDir, "reader-only", "1.0.0", MakeCatalogDefinition("reader-only", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep", "glob", "bash", "web_search" } },
            },
        }));

        // Fixture sanity: server's own graph check accepts this folder.
        BrainFlowSubflows.Check(BrainFlowCatalog.LoadDirectory(flowsDir)).Refused.Should().BeEmpty();

        var (code1, out1, err1) = await RunAsync("delivers-changes", "--flows", flowsDir);
        var (code2, out2, err2) = await RunAsync("delivers-changes", "--flows", flowsDir);
        code1.Should().Be(Program.ExitOk, err1);
        code2.Should().Be(Program.ExitOk, err2);
        err1.Should().BeEmpty();
        out1.Should().Be(out2, "two runs must produce the exact same bytes");
        out1.Should().NotContain(_tmp, "output must contain no filesystem paths");

        var doc = JsonNode.Parse(out1)!.AsObject();
        doc["format"]!.GetValue<int>().Should().Be(1);
        doc["engine"]!.GetValue<int>().Should().Be(BrainEngine.ApiVersion);
        var flows = doc["flows"]!.AsArray().Select(n => n!.AsObject()).ToList();
        flows.Select(f => (f["id"]!.GetValue<string>(), f["version"]!.GetValue<string>()))
            .Should().Equal(("leaf-push", "1.0.0"), ("mid-call", "1.0.0"), ("reader-only", "1.0.0"), ("top-call", "1.0.0"));

        var reader = flows.Single(f => f["id"]!.GetValue<string>() == "reader-only");
        reader["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
        reader["reasons"]!.AsArray().Should().BeEmpty();
        reader["unknown"]!.AsArray().Should().BeEmpty();
        reader["changes_files"]!.AsArray().Should().ContainSingle(n =>
            n!["stage"]!.GetValue<string>() == "scan" && n["tool"]!.GetValue<string>() == "bash");

        var top = flows.Single(f => f["id"]!.GetValue<string>() == "top-call");
        top["delivers_changes"]!.GetValue<bool>().Should().BeTrue();
        var topReason = top["reasons"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        topReason["stage"]!.GetValue<string>().Should().Be("push_step");
        topReason["tool"]!.GetValue<string>().Should().Be("push");
        topReason["via"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("mid-call@1.0.0", "leaf-push@1.0.0");

        // Unknown tool -> exit code 3, still prints the full JSON document.
        PutFlow(flowsDir, "mystery-flow", "1.0.0", MakeCatalogDefinition("mystery-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "do_it", Title = "Do it", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "brand_new_tool" } },
            },
        }));
        var (codeUnknown, outUnknown, _) = await RunAsync("delivers-changes", "--flows", flowsDir);
        codeUnknown.Should().Be(3, "unknown names must return exit code 3 while still printing everything");
        var unknownDoc = JsonNode.Parse(outUnknown)!.AsObject();
        var mystery = unknownDoc["flows"]!.AsArray().Select(n => n!.AsObject()).Single(f => f["id"]!.GetValue<string>() == "mystery-flow");
        mystery["delivers_changes"]!.GetValue<bool>().Should().BeFalse("unknown tools must not prove delivery");
        var unk = mystery["unknown"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        unk["stage"]!.GetValue<string>().Should().Be("do_it");
        unk["tool"]!.GetValue<string>().Should().Be("brand_new_tool");
        mystery["changes_files"]!.AsArray().Should().ContainSingle(n =>
            n!["stage"]!.GetValue<string>() == "do_it"
            && n["tool"]!.GetValue<string>() == "brand_new_tool"
            && n["reason"]!.GetValue<string>() == "unknown");

        // Missing child version -> error exit code (not 0 and not 3), nothing on stdout.
        var missingDir = Path.Combine(_tmp, "dc-missing");
        PutFlow(missingDir, "broken-parent", "1.0.0", MakeCatalogDefinition("broken-parent", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_missing", Title = "Call missing", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "no-such-child", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["no-such-child"] = "1.0.0" }));
        var (codeMissing, outMissing, errMissing) = await RunAsync("delivers-changes", "--flows", missingDir);
        codeMissing.Should().Be(Program.ExitFailed, "a missing child version is an error, not false");
        outMissing.Should().BeEmpty();
        errMissing.Should().Contain("no-such-child");
    }

    [Test]
    public async Task Delivers_changes_pin_rules_match_server_for_unlocked_mismatched_and_valid_locks()
    {
        void WriteChildren(string brainDir)
        {
            PutFlow(brainDir, "child-flow", "1.0.0", MakeCatalogDefinition("child-flow", "1.0.0", new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "look", Title = "Look", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                },
            }, asSubflow: true));
            PutFlow(brainDir, "child-flow", "1.1.0", MakeCatalogDefinition("child-flow", "1.1.0", new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "land", Title = "Land", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
                },
            }, asSubflow: true));
        }

        // 1. Unlocked ^1.0.0 -> exit 1, server refuses.
        var root1 = Path.Combine(_tmp, "pin-unlocked");
        var brain1 = Path.Combine(root1, "brain");
        WriteChildren(brain1);
        PutFlow(brain1, "caller", "1.0.0", MakeCatalogDefinition("caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-flow", Version = "^1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-flow"] = "^1.0.0" }, minEngine: 10));
        BrainFlowSubflows.Check(BrainFlowCatalog.LoadDirectory(brain1)).Refused.Should().NotBeEmpty();
        var (code1, out1, err1) = await RunAsync("delivers-changes", "--flows", brain1);
        code1.Should().Be(Program.ExitFailed);
        out1.Should().BeEmpty();
        err1.Should().NotBeEmpty();

        // 2. Exact 1.0.0 locked to 1.1.0 -> exit 1, server refuses.
        var root2 = Path.Combine(_tmp, "pin-mismatch");
        var brain2 = Path.Combine(root2, "brain");
        WriteChildren(brain2);
        PutFlow(brain2, "caller", "1.0.0", MakeCatalogDefinition("caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-flow", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-flow"] = "1.0.0" }, minEngine: 10));
        Directory.CreateDirectory(Path.Combine(root2, "subflows"));
        File.WriteAllText(Path.Combine(root2, "subflows", "lock.json"), """{"calls":{"brain/caller/1.0.0.json":{"child-flow":"1.1.0"}}}""");
        BrainFlowSubflows.Check(BrainFlowCatalog.LoadDirectory(brain2)).Refused.Should().NotBeEmpty();
        var (code2, out2, err2) = await RunAsync("delivers-changes", "--flows", brain2);
        code2.Should().Be(Program.ExitFailed);
        out2.Should().BeEmpty();
        err2.Should().NotBeEmpty();

        // 3. Valid lock ^1.0.0 -> 1.0.0 -> exit 0, server accepts, caller is false (not committing 1.1.0).
        var root3 = Path.Combine(_tmp, "pin-valid");
        var brain3 = Path.Combine(root3, "brain");
        WriteChildren(brain3);
        PutFlow(brain3, "caller", "1.0.0", MakeCatalogDefinition("caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-flow", Version = "^1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-flow"] = "^1.0.0" }, minEngine: 10));
        Directory.CreateDirectory(Path.Combine(root3, "subflows"));
        File.WriteAllText(Path.Combine(root3, "subflows", "lock.json"), """{"calls":{"brain/caller/1.0.0.json":{"child-flow":"1.0.0"}}}""");
        BrainFlowSubflows.Check(BrainFlowCatalog.LoadDirectory(brain3)).Refused.Should().BeEmpty();
        var (code3, out3, err3) = await RunAsync("delivers-changes", "--flows", brain3);
        code3.Should().Be(Program.ExitOk, err3);
        var caller = JsonNode.Parse(out3)!["flows"]!.AsArray().Select(n => n!.AsObject()).Single(f => f["id"]!.GetValue<string>() == "caller");
        caller["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
    }

    [Test]
    public async Task Delivers_changes_exits_2_on_invalid_definitions_and_empty_folder()
    {
        // Empty folder
        var emptyDir = Path.Combine(_tmp, "dc-empty");
        Directory.CreateDirectory(emptyDir);
        var (codeEmpty, outEmpty, errEmpty) = await RunAsync("delivers-changes", "--flows", emptyDir);
        codeEmpty.Should().Be(Program.ExitUsage);
        outEmpty.Should().BeEmpty();
        errEmpty.Should().NotBeEmpty();

        // Empty stages array
        var emptyStagesDir = Path.Combine(_tmp, "dc-empty-stages");
        var validJson = MakeCatalogDefinition("bad-empty", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "a", Title = "A", Role = "developer", Kind = CatalogStageKinds.Work } },
        });
        var emptyStagesNode = JsonNode.Parse(validJson)!.AsObject();
        emptyStagesNode["customProperties"]![BrainFlowKeys.CatalogSpec] = """{"stages":[]}""";
        PutFlow(emptyStagesDir, "bad-empty", "1.0.0", emptyStagesNode.ToJsonString());
        var (codeEmptyStages, outEmptyStages, errEmptyStages) = await RunAsync("delivers-changes", "--flows", emptyStagesDir);
        codeEmptyStages.Should().Be(Program.ExitUsage);
        outEmptyStages.Should().BeEmpty();
        errEmptyStages.Should().NotBeEmpty();

        // stages: [null]
        var nullStageDir = Path.Combine(_tmp, "dc-null-stage");
        var nullStageNode = JsonNode.Parse(validJson)!.AsObject();
        nullStageNode["definitionId"] = "bad-null";
        nullStageNode["customProperties"]![BrainFlowKeys.CatalogSpec] = """{"stages":[null]}""";
        PutFlow(nullStageDir, "bad-null", "1.0.0", nullStageNode.ToJsonString());
        var (codeNullStage, outNullStage, errNullStage) = await RunAsync("delivers-changes", "--flows", nullStageDir);
        codeNullStage.Should().Be(Program.ExitUsage);
        outNullStage.Should().BeEmpty();
        errNullStage.Should().NotBeEmpty();

        // Numeric init expression type
        var numericExprDir = Path.Combine(_tmp, "dc-numeric-expr");
        var numericNode = JsonNode.Parse(validJson)!.AsObject();
        numericNode["definitionId"] = "bad-expr";
        var activities = numericNode["root"]!["activities"]!.AsArray();
        var init = activities.Select(a => a!.AsObject()).First(a => a["type"]!.GetValue<string>() == CatalogFlowActivities.InitTypeName);
        init["specJson"] = new JsonObject { ["expression"] = new JsonObject { ["type"] = 123, ["value"] = "{}" } };
        PutFlow(numericExprDir, "bad-expr", "1.0.0", numericNode.ToJsonString());
        var (codeNumeric, outNumeric, errNumeric) = await RunAsync("delivers-changes", "--flows", numericExprDir);
        codeNumeric.Should().Be(Program.ExitUsage);
        outNumeric.Should().BeEmpty();
        errNumeric.Should().NotBeEmpty();
    }

    [Test]
    public async Task Delivers_changes_exits_1_on_cycle_excess_depth_and_uncallable_child_and_0_on_coded_fanout()
    {
        // Cycle: a -> b -> a
        var cycleDir = Path.Combine(_tmp, "dc-cycle");
        PutFlow(cycleDir, "flow-a", "1.0.0", MakeCatalogDefinition("flow-a", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "call_b", Title = "Call B", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "flow-b", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["flow-b"] = "1.0.0" }, asSubflow: true));
        PutFlow(cycleDir, "flow-b", "1.0.0", MakeCatalogDefinition("flow-b", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "call_a", Title = "Call A", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "flow-a", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["flow-a"] = "1.0.0" }, asSubflow: true));
        var (codeCycle, outCycle, errCycle) = await RunAsync("delivers-changes", "--flows", cycleDir);
        codeCycle.Should().Be(Program.ExitFailed);
        outCycle.Should().BeEmpty();
        errCycle.Should().Contain("cycle");

        // Excess depth: d1 -> d2 -> d3 -> d4 (4 levels > MaxDepth 3)
        var depthDir = Path.Combine(_tmp, "dc-depth");
        PutFlow(depthDir, "d4", "1.0.0", MakeCatalogDefinition("d4", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work } },
        }, asSubflow: true));
        PutFlow(depthDir, "d3", "1.0.0", MakeCatalogDefinition("d3", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "d4", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["d4"] = "1.0.0" }, asSubflow: true));
        PutFlow(depthDir, "d2", "1.0.0", MakeCatalogDefinition("d2", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "d3", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["d3"] = "1.0.0" }, asSubflow: true));
        PutFlow(depthDir, "d1", "1.0.0", MakeCatalogDefinition("d1", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "d2", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["d2"] = "1.0.0" }));
        var (codeDepth, outDepth, errDepth) = await RunAsync("delivers-changes", "--flows", depthDir);
        codeDepth.Should().Be(Program.ExitFailed);
        outDepth.Should().BeEmpty();
        errDepth.Should().Contain("levels");

        // Uncallable child (missing tamma:subflow contract)
        var uncallableDir = Path.Combine(_tmp, "dc-uncallable");
        PutFlow(uncallableDir, "not-a-sub", "1.0.0", MakeCatalogDefinition("not-a-sub", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work } },
        }, asSubflow: false));
        PutFlow(uncallableDir, "caller", "1.0.0", MakeCatalogDefinition("caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "not-a-sub", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["not-a-sub"] = "1.0.0" }));
        var (codeUncallable, outUncallable, errUncallable) = await RunAsync("delivers-changes", "--flows", uncallableDir);
        codeUncallable.Should().Be(Program.ExitFailed);
        outUncallable.Should().BeEmpty();
        errUncallable.Should().Contain("not made to be called");

        // Valid coded fan-out (desktop-issue-cycle -> desktop-coding & desktop-subtask)
        var fanoutDir = Path.Combine(_tmp, "dc-coded-fanout");
        foreach (var id in new[] { DesktopCyclePolicy.RootWorkflowId, DesktopCodingPolicy.WorkflowId, DesktopCyclePolicy.ChildWorkflowId })
        {
            var node = JsonNode.Parse(File.ReadAllText(Definition(id)))!.AsObject();
            if (node["root"]?["activities"] is JsonArray acts)
            {
                foreach (var act in acts.OfType<JsonObject>())
                {
                    if (act["type"]?.GetValue<string>() == BrainEngine.CodingInitTypeName && act["waitTimeoutSeconds"] is JsonObject wt)
                        wt["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = 60 };
                }
            }
            PutFlow(fanoutDir, id, "1.0.0", node.ToJsonString());
        }
        var (codeFanout, outFanout, errFanout) = await RunAsync("delivers-changes", "--flows", fanoutDir);
        codeFanout.Should().Be(Program.ExitOk, errFanout);
        var fanoutFlows = JsonNode.Parse(outFanout)!["flows"]!.AsArray().Select(n => n!.AsObject()).ToList();
        var cycle = fanoutFlows.Single(f => f["id"]!.GetValue<string>() == DesktopCyclePolicy.RootWorkflowId);
        cycle["delivers_changes"]!.GetValue<bool>().Should().BeTrue();
        cycle["reasons"]!.AsArray().Should().Contain(r =>
            r!["stage"]!.GetValue<string>() == DesktopCyclePolicy.Implement
            && r["tool"]!.GetValue<string>() == "commit"
            && r["via"]!.AsArray().Any(v => v!.GetValue<string>().StartsWith("desktop-subtask@", StringComparison.Ordinal)));
    }

    [Test]
    public async Task Delivers_changes_with_enabled_refuses_enabled_flows_that_change_files_without_landing()
    {
        var dir = Path.Combine(_tmp, "dc-enabled");
        string EnabledFile(string name, string json)
        {
            var path = Path.Combine(_tmp, name);
            File.WriteAllText(path, json);
            return path;
        }

        PutFlow(dir, "edits-no-land", "1.0.0", MakeCatalogDefinition("edits-no-land", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "edit_it", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }));
        PutFlow(dir, "edits-and-lands", "1.0.0", MakeCatalogDefinition("edits-and-lands", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "edit_it", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
                new() { StageId = "commit_it", Title = "Commit", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
            },
        }));
        PutFlow(dir, "child-editor", "1.0.0", MakeCatalogDefinition("child-editor", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "edit_child", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "write" } } },
        }, asSubflow: true));
        PutFlow(dir, "parent-via-child", "1.0.0", MakeCatalogDefinition("parent-via-child", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-editor", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-editor"] = "1.0.0" }));
        PutFlow(dir, "shell-only", "1.0.0", MakeCatalogDefinition("shell-only", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "sh", Title = "Shell", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "bash" } } },
        }));
        PutFlow(dir, "versioned-flow", "1.0.0", MakeCatalogDefinition("versioned-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "old_edit", Title = "Old", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }));
        PutFlow(dir, "versioned-flow", "1.1.0", MakeCatalogDefinition("versioned-flow", "1.1.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "new_read", Title = "New", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep" } } },
        }));
        PutFlow(dir, "read-only-flow", "1.0.0", MakeCatalogDefinition("read-only-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep", "glob", "web_search" } } },
        }));
        PutFlow(dir, "gate-with-tools", "1.0.0", MakeCatalogDefinition("gate-with-tools", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "ask", Title = "Ask", Role = "developer", Kind = CatalogStageKinds.Gate, AllowedTools = new() { "edit", "bash" }, HumanApprovalAction = "doc.accept.plan" },
            },
        }));

        const string AllOff = """
            {"brain":{
              "edits-no-land":false,"edits-and-lands":false,"child-editor":false,"parent-via-child":false,
              "shell-only":false,"versioned-flow":false,"read-only-flow":false,"gate-with-tools":false
            }}
            """;

        // All off -> exit 0, empty refused.
        var (cOff, oOff, eOff) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", EnabledFile("all-off.json", AllOff));
        cOff.Should().Be(Program.ExitOk, eOff);
        eOff.Should().BeEmpty();
        JsonNode.Parse(oOff)!["refused"]!.AsArray().Should().BeEmpty();

        // Only safe flows on (lands, read-only, gate-with-tools) -> exit 0.
        var safePath = EnabledFile("safe-on.json", """
            {"brain":{
              "edits-no-land":false,"edits-and-lands":true,"child-editor":false,"parent-via-child":false,
              "shell-only":false,"versioned-flow":false,"read-only-flow":true,"gate-with-tools":true
            }}
            """);
        var (cSafe, oSafe, eSafe) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", safePath);
        cSafe.Should().Be(Program.ExitOk, eSafe);
        eSafe.Should().BeEmpty();
        JsonNode.Parse(oSafe)!["refused"]!.AsArray().Should().BeEmpty();

        // On + edits + never lands -> exit 4.
        var editsPath = EnabledFile("edits-on.json", AllOff.Replace("\"edits-no-land\":false", "\"edits-no-land\":true"));
        var (cEdits, oEdits, eEdits) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", editsPath);
        cEdits.Should().Be(4);
        eEdits.Should().Contain("edits-no-land@1.0.0");
        JsonNode.Parse(oEdits)!["refused"]!.AsArray().Should().ContainSingle(r =>
            r!["id"]!.GetValue<string>() == "edits-no-land" && r["version"]!.GetValue<string>() == "1.0.0");

        // Only through a child (both parent and child enabled so parent is startable) -> exit 4 with via populated.
        var childPath = EnabledFile("child-on.json", AllOff
            .Replace("\"parent-via-child\":false", "\"parent-via-child\":true")
            .Replace("\"child-editor\":false", "\"child-editor\":true"));
        var (cChild, oChild, eChild) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", childPath);
        cChild.Should().Be(4);
        eChild.Should().Contain("parent-via-child@1.0.0");
        var refChild = JsonNode.Parse(oChild)!["refused"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        refChild["changes_files"]!.AsArray().Should().ContainSingle(c =>
            c!["stage"]!.GetValue<string>() == "edit_child" && c["tool"]!.GetValue<string>() == "write"
            && c["via"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(new[] { "child-editor@1.0.0" }));

        // Only a shell -> exit 4.
        var shellPath = EnabledFile("shell-on.json", AllOff.Replace("\"shell-only\":false", "\"shell-only\":true"));
        var (cShell, _, eShell) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", shellPath);
        cShell.Should().Be(4);
        eShell.Should().Contain("shell-only@1.0.0");

        // Older version bad while newest selected version (1.1.0) is read-only -> server selects 1.1.0 -> exit 0.
        var verPath = EnabledFile("ver-on.json", AllOff.Replace("\"versioned-flow\":false", "\"versioned-flow\":true"));
        var (cVer, oVer, eVer) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", verPath);
        cVer.Should().Be(Program.ExitOk, eVer);
        JsonNode.Parse(oVer)!["refused"]!.AsArray().Should().BeEmpty();

        // Missing id in brain section = on -> exit 4.
        var missingIdPath = EnabledFile("missing-id.json", """
            {"brain":{
              "edits-and-lands":false,"child-editor":false,"parent-via-child":false,
              "shell-only":false,"versioned-flow":false,"read-only-flow":false,"gate-with-tools":false
            }}
            """);
        var (cMissingId, oMissingId, _) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", missingIdPath);
        cMissingId.Should().Be(4);
        JsonNode.Parse(oMissingId)!["refused"]!.AsArray().Should().ContainSingle(r => r!["id"]!.GetValue<string>() == "edits-no-land");

        // Missing brain section = all on -> exit 4 for startable failing roots (child-editor is subflow-only, versioned-flow selects 1.1.0).
        var (cNoSection, oNoSection, _) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", EnabledFile("no-section.json", "{}"));
        cNoSection.Should().Be(4);
        JsonNode.Parse(oNoSection)!["refused"]!.AsArray().Select(r => $"{r!["id"]!.GetValue<string>()}@{r["version"]!.GetValue<string>()}")
            .Should().Equal("edits-no-land@1.0.0", "parent-via-child@1.0.0", "shell-only@1.0.0");

        // Malformed enabled.json, unknown section, duplicate keys, or unknown flow id -> exit 2, empty stdout.
        foreach (var bad in new[]
        {
            """{"brain":{"unknown-flow":false}}""",
            """{"brain":{"edits-no-land":"false"}}""",
            """{"brain":[]}""",
            """{"unknown_section":{}}""",
            """{"brain":{"edits-no-land":false,"edits-no-land":true}}""",
            """{"brain":{},"brain":{}}""",
            """not-json""",
        })
        {
            var (cBad, oBad, eBad) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", EnabledFile($"bad-{Guid.NewGuid():N}.json", bad));
            cBad.Should().Be(Program.ExitUsage, $"expected exit 2 for {bad}");
            oBad.Should().BeEmpty();
            eBad.Should().NotBeEmpty();
        }

        // Known sections brain, lite, desktop are accepted.
        var knownSectionsPath = EnabledFile("known-sections.json", """
            {"brain":{
              "edits-no-land":false,"edits-and-lands":true,"child-editor":false,"parent-via-child":false,
              "shell-only":false,"versioned-flow":false,"read-only-flow":true,"gate-with-tools":true
            },"lite":{"some-lite":false},"desktop":{"some-desktop":true}}
            """);
        var (cKnownSec, _, eKnownSec) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", knownSectionsPath);
        cKnownSec.Should().Be(Program.ExitOk, eKnownSec);

        // Precedence: unknown (3) beats refused (4) for startable flows.
        PutFlow(dir, "unknown-tool-flow", "1.0.0", MakeCatalogDefinition("unknown-tool-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "future_tool" } } },
        }));
        var (cPrec, oPrec, _) = await RunAsync("delivers-changes", "--flows", dir, "--enabled", EnabledFile("prec.json", """
            {"brain":{
              "edits-no-land":true,"edits-and-lands":false,"child-editor":false,"parent-via-child":false,
              "shell-only":false,"versioned-flow":false,"read-only-flow":false,"gate-with-tools":false,"unknown-tool-flow":true
            }}
            """));
        cPrec.Should().Be(3, "exit 3 (unknown) must take precedence over exit 4 (refused)");
        JsonNode.Parse(oPrec)!["refused"]!.AsArray().Should().Contain(r => r!["id"]!.GetValue<string>() == "edits-no-land");
    }

    [Test]
    public async Task Delivers_changes_inverted_file_rule_counts_tests_deps_git_local_typed_calls_local_flows_sync_and_children()
    {
        var dir = Path.Combine(_tmp, "dc-inverted");
        var allOn = Path.Combine(_tmp, "dc-inverted-enabled.json");
        File.WriteAllText(allOn, "{}");

        // Each non-landing tool that is not on the cannot-change-files list -> exit 4 when enabled.
        foreach (var tool in new[] { "run_tests", "run_lint", "test.run", "deps.install", "git.stash", "git.switch.ref", "process_server", "container_run_host" })
        {
            var subDir = Path.Combine(dir, $"tool-{tool.Replace('.', '_')}");
            PutFlow(subDir, "check-tool", "1.0.0", MakeCatalogDefinition("check-tool", "1.0.0", new CatalogFlowSpec
            {
                Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", tool } } },
            }));
            var (code, output, err) = await RunAsync("delivers-changes", "--flows", subDir, "--enabled", allOn);
            code.Should().Be(Program.ExitRefused, $"tool '{tool}' must count in changes_files and cause exit 4; stderr={err}");
            var cf = JsonNode.Parse(output)!["flows"]![0]!["changes_files"]!.AsArray();
            cf.Should().ContainSingle(c => c!["stage"]!.GetValue<string>() == "s" && c["tool"]!.GetValue<string>() == tool);
        }

        // Typed calls (call, after, local_flow.run) that land nothing but change files -> exit 4, own and through a child.
        var callCases = new (string Name, List<CatalogStageSpec> Stages, string ExpectedTool)[]
        {
            ("worktree-create", new() { new() { StageId = "wt", Title = "WT", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.TrackerAction, Key = "worktree.create" } } }, "worktree.create"),
            ("worktree-remove", new() { new() { StageId = "wt", Title = "WT", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.TrackerAction, Key = "worktree.remove.clean" } } }, "worktree.remove.clean"),
            ("local-flow-prepare", new()
            {
                new()
                {
                    StageId = "pick", Title = "Pick", Role = "developer", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read" },
                    Output = new() { Local = new() { ["repo"] = System.Text.Json.JsonSerializer.SerializeToElement(new { max_chars = 100 }) } },
                },
                new()
                {
                    StageId = "prep_wt", Title = "Prep", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping,
                    ReadsStages = new() { "pick" },
                    Call = new()
                    {
                        Type = CatalogCalls.TrackerAction, Key = CatalogCalls.LocalFlowRun,
                        Params = new()
                        {
                            [CatalogCalls.LocalFlow] = System.Text.Json.JsonSerializer.SerializeToElement(CatalogCalls.PrepareWorktrees),
                            ["repository"] = System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["fill"] = "{pick.repo}" }),
                        },
                    },
                },
            }, CatalogCalls.PrepareWorktrees),
            ("after-verify-gate", new()
            {
                new()
                {
                    StageId = "check", Title = "Check", Role = "developer", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read" },
                    After = new() { new() { Type = CatalogCalls.VerifyGate, Checks = new() { CatalogCalls.Tests } } },
                },
            }, CatalogCalls.VerifyGate),
        };

        foreach (var (name, stages, expectedTool) in callCases)
        {
            var caseDir = Path.Combine(dir, name);
            PutFlow(caseDir, "child-op", "1.0.0", MakeCatalogDefinition("child-op", "1.0.0", new CatalogFlowSpec
            {
                Stages = stages,
            }, asSubflow: true, minEngine: BrainEngine.ApiVersion));
            PutFlow(caseDir, "parent-op", "1.0.0", MakeCatalogDefinition("parent-op", "1.0.0", new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "first", Title = "First", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                    new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-op", Version = "1.0.0" }, Routes = SubflowRoutes() },
                },
            }, new() { ["child-op"] = "1.0.0" }, minEngine: BrainEngine.ApiVersion));
            var onlyParentOn = Path.Combine(_tmp, $"enabled-{name}.json");
            File.WriteAllText(onlyParentOn, """{"brain":{"child-op":true,"parent-op":true}}""");

            var (code, output, err) = await RunAsync("delivers-changes", "--flows", caseDir, "--enabled", onlyParentOn);
            code.Should().Be(Program.ExitRefused, $"case '{name}' must refuse parent via child with exit 4; stderr={err}");
            var doc = JsonNode.Parse(output)!.AsObject();
            var parent = doc["flows"]!.AsArray().Select(n => n!.AsObject()).Single(f => f["id"]!.GetValue<string>() == "parent-op");
            parent["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
            parent["changes_files"]!.AsArray().Should().Contain(c =>
                c!["tool"]!.GetValue<string>() == expectedTool
                && c["via"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(new[] { "child-op@1.0.0" }));
            doc["refused"]!.AsArray().Should().ContainSingle(r => r!["id"]!.GetValue<string>() == "parent-op");
        }

        // Hygiene apply has no Desktop v0.1.81 executor (refused), while implicit sync lands code (exit 0 when enabled).
        var landingDir = Path.Combine(dir, "hygiene-and-sync");
        PutFlow(landingDir, "hygiene-flow", "1.0.0", MakeCatalogDefinition("hygiene-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "apply_it", Title = "Apply", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.HygieneAction, Key = "apply" } } },
        }));
        PutFlow(landingDir, "sync-flow", "1.0.0", MakeCatalogDefinition("sync-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "sync", Title = "Sync", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
            },
        }));
        var onlySyncOn = Path.Combine(_tmp, "only-sync-on.json");
        File.WriteAllText(onlySyncOn, """{"brain":{"hygiene-flow":false,"sync-flow":true}}""");
        var (codeLand, outLand, errLand) = await RunAsync("delivers-changes", "--flows", landingDir, "--enabled", onlySyncOn);
        codeLand.Should().Be(Program.ExitOk, errLand);
        var landFlows = JsonNode.Parse(outLand)!["flows"]!.AsArray().Select(n => n!.AsObject()).ToList();
        landFlows.Single(f => f["id"]!.GetValue<string>() == "hygiene-flow")["changes_files"]!.AsArray()
            .Should().ContainSingle(c => c!["stage"]!.GetValue<string>() == "apply_it" && c["tool"]!.GetValue<string>() == "apply");
        landFlows.Single(f => f["id"]!.GetValue<string>() == "hygiene-flow")["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
        landFlows.Single(f => f["id"]!.GetValue<string>() == "sync-flow")["changes_files"]!.AsArray()
            .Should().ContainSingle(c => c!["stage"]!.GetValue<string>() == "sync" && c["tool"]!.GetValue<string>() == "sync");
        landFlows.Single(f => f["id"]!.GetValue<string>() == "sync-flow")["delivers_changes"]!.GetValue<bool>().Should().BeTrue();

        // next_flow offering a file-changing flow does NOT propagate changes_files or delivers_changes.
        var nextDir = Path.Combine(dir, "next-flow-only");
        PutFlow(nextDir, "offered-editor", "1.0.0", MakeCatalogDefinition("offered-editor", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "ed", Title = "Ed", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }));
        PutFlow(nextDir, "offerer", "1.0.0", MakeCatalogDefinition("offerer", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "done", Title = "Done", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" },
                    Routes = new(StringComparer.Ordinal)
                    {
                        ["pass"] = new CatalogRoute
                        {
                            Kind = CatalogRouteKind.End,
                            Target = CatalogFlowPolicy.OutcomeCompleted,
                            NextFlow = "offered-editor",
                        },
                    },
                },
            },
        }, new() { ["offered-editor"] = "1.0.0" }, minEngine: BrainEngine.ApiVersion));
        var offererOnlyOn = Path.Combine(_tmp, "enabled-offerer.json");
        File.WriteAllText(offererOnlyOn, """{"brain":{"offered-editor":false,"offerer":true}}""");
        var (codeNext, outNext, errNext) = await RunAsync("delivers-changes", "--flows", nextDir, "--enabled", offererOnlyOn);
        codeNext.Should().Be(Program.ExitOk, errNext);
        var offererNode = JsonNode.Parse(outNext)!["flows"]!.AsArray().Select(n => n!.AsObject()).Single(f => f["id"]!.GetValue<string>() == "offerer");
        offererNode["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
        offererNode["changes_files"]!.AsArray().Should().BeEmpty();
    }

    [Test]
    public async Task Delivers_changes_checks_child_graphs_per_pool_and_refuses_unused_dependencies()
    {
        // 1. Parent in saas, child in desktop -> exit 1, stdout empty.
        var diffPoolDir = Path.Combine(_tmp, "pool-diff");
        PutFlow(diffPoolDir, "child-desk", "1.0.0", MakeCatalogDefinition("child-desk", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work } },
        }, asSubflow: true, pools: new[] { "desktop" }));
        PutFlow(diffPoolDir, "parent-saas", "1.0.0", MakeCatalogDefinition("parent-saas", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-desk", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-desk"] = "1.0.0" }, pools: new[] { "saas" }));
        var (cDiff, oDiff, eDiff) = await RunAsync("delivers-changes", "--flows", diffPoolDir);
        cDiff.Should().Be(Program.ExitFailed);
        oDiff.Should().BeEmpty();
        eDiff.Should().NotBeEmpty();

        // 2. Parent in desktop+saas, child only in desktop -> exit 1, stdout empty.
        var twoPoolDir = Path.Combine(_tmp, "pool-two-one");
        PutFlow(twoPoolDir, "child-desk", "1.0.0", MakeCatalogDefinition("child-desk", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work } },
        }, asSubflow: true, pools: new[] { "desktop" }));
        PutFlow(twoPoolDir, "parent-both", "1.0.0", MakeCatalogDefinition("parent-both", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-desk", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-desk"] = "1.0.0" }, pools: new[] { "desktop", "saas" }));
        var (cTwo, oTwo, eTwo) = await RunAsync("delivers-changes", "--flows", twoPoolDir);
        cTwo.Should().Be(Program.ExitFailed);
        oTwo.Should().BeEmpty();
        eTwo.Should().NotBeEmpty();

        // 3. Valid: parent in desktop, child in desktop+saas -> exit 0.
        var validPoolDir = Path.Combine(_tmp, "pool-valid");
        PutFlow(validPoolDir, "child-both", "1.0.0", MakeCatalogDefinition("child-both", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work } },
        }, asSubflow: true, pools: new[] { "desktop", "saas" }));
        PutFlow(validPoolDir, "parent-desk", "1.0.0", MakeCatalogDefinition("parent-desk", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-both", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-both"] = "1.0.0" }, pools: new[] { "desktop" }));
        var (cValid, _, eValid) = await RunAsync("delivers-changes", "--flows", validPoolDir);
        cValid.Should().Be(Program.ExitOk, eValid);

        // 4. Unused dependency in catalog flow's requires.flows -> exit 1, naming it.
        var unusedDir = Path.Combine(_tmp, "unused-dep");
        PutFlow(unusedDir, "unused-committer", "1.0.0", MakeCatalogDefinition("unused-committer", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "c", Title = "C", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } } },
        }, asSubflow: true));
        PutFlow(unusedDir, "reader-with-unused", "1.0.0", MakeCatalogDefinition("reader-with-unused", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, new() { ["unused-committer"] = "1.0.0" }));
        var (cUnused, oUnused, eUnused) = await RunAsync("delivers-changes", "--flows", unusedDir);
        cUnused.Should().Be(Program.ExitFailed);
        oUnused.Should().BeEmpty();
        eUnused.Should().Contain("unused-committer");
    }

    [Test]
    public async Task Delivers_changes_handles_400_digit_integer_blank_tools_and_exit_code_precedence()
    {
        var baseJson = MakeCatalogDefinition("sample-ok", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "a", Title = "A", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });

        // 400-digit integer (Newtonsoft JsonReaderException inside Elsa loader) -> exit 2, empty stdout, no unhandled exception.
        var bigIntDir = Path.Combine(_tmp, "dc-400-digit");
        var bigIntJson = baseJson.Replace("\"customProperties\":{", $"\"customProperties\":{{\"huge\":{new string('9', 400)},");
        PutFlow(bigIntDir, "sample-ok", "1.0.0", bigIntJson);
        var (cBig, oBig, eBig) = await RunAsync("delivers-changes", "--flows", bigIntDir);
        cBig.Should().Be(Program.ExitUsage);
        oBig.Should().BeEmpty();
        eBig.Should().NotBeEmpty();

        // Null tool name and blank tool name -> exit 2, empty stdout.
        foreach (var (tag, toolJson) in new[] { ("null-tool", "[null]"), ("blank-tool", "[\"   \"]") })
        {
            var toolDir = Path.Combine(_tmp, $"dc-{tag}");
            var node = JsonNode.Parse(baseJson)!.AsObject();
            var specObj = node["customProperties"]![BrainFlowKeys.CatalogSpec]!.AsObject();
            specObj["stages"]![0]!["allowed_tools"] = JsonNode.Parse(toolJson);
            PutFlow(toolDir, "sample-ok", "1.0.0", node.ToJsonString());
            var (cTool, oTool, eTool) = await RunAsync("delivers-changes", "--flows", toolDir);
            cTool.Should().Be(Program.ExitUsage, $"expected exit 2 for {tag}");
            oTool.Should().BeEmpty();
            eTool.Should().NotBeEmpty();
        }

        // Precedence 2 over 1: invalid definition + missing child -> exit 2, empty stdout.
        var p21Dir = Path.Combine(_tmp, "prec-2-over-1");
        PutFlow(p21Dir, "missing-caller", "1.0.0", MakeCatalogDefinition("missing-caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "gone", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["gone"] = "1.0.0" }));
        var brokenNode = JsonNode.Parse(baseJson)!.AsObject();
        brokenNode["definitionId"] = "broken-def";
        brokenNode["customProperties"]![BrainFlowKeys.CatalogSpec] = """{"stages":[]}""";
        PutFlow(p21Dir, "broken-def", "1.0.0", brokenNode.ToJsonString());
        var (c21, o21, e21) = await RunAsync("delivers-changes", "--flows", p21Dir);
        c21.Should().Be(Program.ExitUsage);
        o21.Should().BeEmpty();
        e21.Should().NotBeEmpty();

        // Precedence 1 over 3: missing child + unknown tool -> exit 1, empty stdout.
        var p13Dir = Path.Combine(_tmp, "prec-1-over-3");
        PutFlow(p13Dir, "missing-caller", "1.0.0", MakeCatalogDefinition("missing-caller", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "gone", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["gone"] = "1.0.0" }));
        PutFlow(p13Dir, "unknown-tool", "1.0.0", MakeCatalogDefinition("unknown-tool", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "future_tool" } } },
        }));
        var (c13, o13, e13) = await RunAsync("delivers-changes", "--flows", p13Dir);
        c13.Should().Be(Program.ExitFailed);
        o13.Should().BeEmpty();
        e13.Should().NotBeEmpty();
    }

    [Test]
    public async Task Delivers_changes_refuses_proof_kind_shell_reads_unproven_conditions_and_reports_reasons()
    {
        var dir = Path.Combine(_tmp, "dc-review-fixes");
        var allOn = Path.Combine(_tmp, "dc-review-enabled.json");
        File.WriteAllText(allOn, "{}");

        // 1. proof_kind tests_passed / lint_passed / tests_and_lint -> verify_gate with reason "check", exit 4.
        foreach (var proofKind in new[] { CatalogProofKinds.TestsPassed, CatalogProofKinds.LintPassed, CatalogProofKinds.TestsAndLint })
        {
            var subDir = Path.Combine(dir, $"proof-{proofKind}");
            PutFlow(subDir, "proof-flow", "1.0.0", MakeCatalogDefinition("proof-flow", "1.0.0", new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "verify_it", Title = "Verify", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" }, ProofKind = proofKind },
                },
            }));
            var (code, output, err) = await RunAsync("delivers-changes", "--flows", subDir, "--enabled", allOn);
            code.Should().Be(Program.ExitRefused, $"proof_kind '{proofKind}' must refuse with exit 4; stderr={err}");
            var cf = JsonNode.Parse(output)!["flows"]![0]!["changes_files"]!.AsArray();
            cf.Should().ContainSingle(c =>
                c!["stage"]!.GetValue<string>() == "verify_it"
                && c["tool"]!.GetValue<string>() == CatalogCalls.VerifyGate
                && c["reason"]!.GetValue<string>() == "check");
            err.Should().Contain("verify_it").And.Contain("verify_gate").And.Contain("check");
        }

        // 2. Shell-backed read names (git_read, forge_read, tracker_read, web_fetch) -> reason "shell", exit 4.
        var researchDir = Path.Combine(dir, "research-like");
        PutFlow(researchDir, "research-like", "1.0.0", MakeCatalogDefinition("research-like", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "scan", Title = "Scan", Role = "researcher", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "git_read", "forge_read", "tracker_read", "web_fetch" } },
            },
        }));
        var (cRes, oRes, eRes) = await RunAsync("delivers-changes", "--flows", researchDir, "--enabled", allOn);
        cRes.Should().Be(Program.ExitRefused, eRes);
        var resCf = JsonNode.Parse(oRes)!["flows"]![0]!["changes_files"]!.AsArray();
        resCf.Select(c => (c!["tool"]!.GetValue<string>(), c["reason"]!.GetValue<string>()))
            .Should().BeEquivalentTo(new[]
            {
                ("forge_read", "shell"),
                ("git_read", "shell"),
                ("tracker_read", "shell"),
                ("web_fetch", "shell"),
            });
        eRes.Should().Contain("research-like@1.0.0").And.Contain("scan").And.Contain("git_read").And.Contain("shell");

        // 3. Undecided when on landing stage -> unproven_delivery populated, delivers_changes false, exit 4.
        var condDir = Path.Combine(dir, "undecided-when");
        PutFlow(condDir, "cond-flow", "1.0.0", MakeCatalogDefinition("cond-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "plan", Title = "Plan", Role = "developer", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read", "edit" },
                    Result = new() { "fixes", "reply_only" },
                    Routes = new(StringComparer.Ordinal)
                    {
                        ["fixes"] = new CatalogRoute { Kind = CatalogRouteKind.Goto, Target = "commit_it" },
                        ["reply_only"] = new CatalogRoute { Kind = CatalogRouteKind.Goto, Target = "commit_it" },
                    },
                },
                new()
                {
                    StageId = "commit_it", Title = "Commit", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping,
                    When = new() { new CatalogCondition { Stage = "plan", In = new() { "fixes" } } },
                    Call = new() { Type = CatalogCalls.GitAction, Key = "commit" },
                },
            },
        }, minEngine: BrainEngine.ApiVersion));
        var (cCond, oCond, eCond) = await RunAsync("delivers-changes", "--flows", condDir, "--enabled", allOn);
        cCond.Should().Be(Program.ExitRefused, eCond);
        var condFlow = JsonNode.Parse(oCond)!["flows"]![0]!.AsObject();
        condFlow["delivers_changes"]!.GetValue<bool>().Should().BeFalse();
        condFlow["unproven_delivery"]!.AsArray().Should().ContainSingle(u =>
            u!["stage"]!.GetValue<string>() == "commit_it" && u["tool"]!.GetValue<string>() == "commit");
    }

    [Test]
    public async Task Delivers_changes_rejects_invalid_utf8_in_definitions_lock_and_enabled_with_exit_2()
    {
        var validJson = MakeCatalogDefinition("sample-utf8", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "a", Title = "MARK", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });
        // Replace the placeholder bytes with invalid UTF-8 bytes to verify strict UTF-8 decoding.
        static byte[] InjectBadUtf8(string text, string marker)
        {
            var raw = System.Text.Encoding.UTF8.GetBytes(text);
            var idx = raw.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(marker));
            idx.Should().BeGreaterThanOrEqualTo(0);
            raw[idx] = 0xFF;
            raw[idx + 1] = 0xFE;
            return raw;
        }

        // 1. Bad UTF-8 in definition file -> exit 2, empty stdout.
        var badDefRoot = Path.Combine(_tmp, "utf8-def");
        var badDefDir = Path.Combine(badDefRoot, "brain");
        Directory.CreateDirectory(Path.Combine(badDefRoot, "subflows"));
        File.WriteAllText(Path.Combine(badDefRoot, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(badDefDir, "sample-utf8"));
        File.WriteAllBytes(Path.Combine(badDefDir, "sample-utf8", "1.0.0.json"), InjectBadUtf8(validJson, "MARK"));
        var (cDef, oDef, eDef) = await RunAsync("delivers-changes", "--flows", badDefDir);
        cDef.Should().Be(Program.ExitUsage);
        oDef.Should().BeEmpty();
        eDef.Should().NotBeEmpty();

        // 2. Bad UTF-8 in ../subflows/lock.json -> exit 2, empty stdout.
        var badLockRoot = Path.Combine(_tmp, "utf8-lock");
        var badLockBrain = Path.Combine(badLockRoot, "brain");
        PutFlow(badLockBrain, "sample-utf8", "1.0.0", validJson);
        Directory.CreateDirectory(Path.Combine(badLockRoot, "subflows"));
        File.WriteAllBytes(Path.Combine(badLockRoot, "subflows", "lock.json"), InjectBadUtf8("""{"calls":{"MARK":{}}}""", "MARK"));
        var (cLock, oLock, eLock) = await RunAsync("delivers-changes", "--flows", badLockBrain);
        cLock.Should().Be(Program.ExitUsage);
        oLock.Should().BeEmpty();
        eLock.Should().NotBeEmpty();

        // 3. Bad UTF-8 in --enabled file -> exit 2, empty stdout.
        var okDir = Path.Combine(_tmp, "utf8-enabled");
        PutFlow(okDir, "sample-utf8", "1.0.0", validJson);
        var badEnabled = Path.Combine(_tmp, "bad-utf8-enabled.json");
        File.WriteAllBytes(badEnabled, InjectBadUtf8("""{"lite":{"MARK":false}}""", "MARK"));
        var (cEn, oEn, eEn) = await RunAsync("delivers-changes", "--flows", okDir, "--enabled", badEnabled);
        cEn.Should().Be(Program.ExitUsage);
        oEn.Should().BeEmpty();
        eEn.Should().NotBeEmpty();
    }

    [Test]
    public async Task Delivers_changes_with_baseline_reports_existing_failures_as_non_blocking_and_blocks_new_or_changed()
    {
        string MakeResearchFlow(string version, string title = "Scan", List<string>? tools = null, CatalogStagePrompt? prompt = null)
            => MakeCatalogDefinition("research-like", version, new CatalogFlowSpec
            {
                Stages = new()
                {
                    new()
                    {
                        StageId = "scan", Title = title, Role = "researcher", Kind = CatalogStageKinds.Work,
                        AllowedTools = tools ?? new() { "read", "git_read" },
                        Brief = prompt is not null ? new CatalogText("Scan the code") : null,
                        Prompt = prompt,
                    },
                },
            }, minEngine: BrainEngine.ApiVersion);

        string SetupRepo(string name, Action<string> write)
        {
            var root = Path.Combine(_tmp, name);
            Directory.CreateDirectory(Path.Combine(root, "brain"));
            write(root);
            return root;
        }

        // 1. Research-like flow on in both, identical -> exit 0, JSON status="failing", blocking=false, stderr FAILING (never passed/skipped/exempt).
        var base1 = SetupRepo("bl-base-1", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0"));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var pr1 = SetupRepo("bl-pr-1", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0"));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var (c1, o1, e1) = await RunAsync("delivers-changes", "--flows", Path.Combine(pr1, "brain"), "--enabled", Path.Combine(pr1, "enabled.json"), "--baseline", base1);
        c1.Should().Be(Program.ExitOk, e1);
        var ref1 = JsonNode.Parse(o1)!["refused"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        ref1["id"]!.GetValue<string>().Should().Be("research-like");
        ref1["version"]!.GetValue<string>().Should().Be("1.0.0");
        ref1["status"]!.GetValue<string>().Should().Be("failing");
        ref1["blocking"]!.GetValue<bool>().Should().BeFalse();
        e1.Should().Contain("FAILING").And.Contain("research-like@1.0.0").And.Contain("scan").And.Contain("git_read").And.Contain("shell");
        e1.Should().NotContain("passed").And.NotContain("skipped").And.NotContain("exempt");

        // 2a. Same flow with one changed tool -> exit 4, blocking=true.
        var prTool = SetupRepo("bl-pr-tool", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0", tools: new() { "read", "git_read", "forge_read" }));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var (cTool, oTool, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(prTool, "brain"), "--enabled", Path.Combine(prTool, "enabled.json"), "--baseline", base1);
        cTool.Should().Be(Program.ExitRefused);
        JsonNode.Parse(oTool)!["refused"]![0]!["blocking"]!.GetValue<bool>().Should().BeTrue();

        // 2b. Same flow with one changed prompt file -> exit 4, blocking=true.
        var promptRef = new CatalogStagePrompt { Role = "researcher", Action = "frame-research" };
        var basePrompt = SetupRepo("bl-base-prompt", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0", prompt: promptRef));
            Directory.CreateDirectory(Path.Combine(r, "prompts", "researcher"));
            File.WriteAllText(Path.Combine(r, "prompts", "researcher", "_system.md"), "System v1");
            File.WriteAllText(Path.Combine(r, "prompts", "researcher", "frame-research.md"), "Action v1");
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var prPrompt = SetupRepo("bl-pr-prompt", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0", prompt: promptRef));
            Directory.CreateDirectory(Path.Combine(r, "prompts", "researcher"));
            File.WriteAllText(Path.Combine(r, "prompts", "researcher", "_system.md"), "System v1");
            File.WriteAllText(Path.Combine(r, "prompts", "researcher", "frame-research.md"), "Action v2 changed");
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var (cPrompt, oPrompt, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(prPrompt, "brain"), "--enabled", Path.Combine(prPrompt, "enabled.json"), "--baseline", basePrompt);
        cPrompt.Should().Be(Program.ExitRefused);
        JsonNode.Parse(oPrompt)!["refused"]![0]!["blocking"]!.GetValue<bool>().Should().BeTrue();

        // 3. New version added -> server selects 1.1.0, which is new and blocks (exit 4).
        var prNewVer = SetupRepo("bl-pr-newver", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0"));
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.1.0", MakeResearchFlow("1.1.0"));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":true}}""");
        });
        var (cNewVer, oNewVer, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(prNewVer, "brain"), "--enabled", Path.Combine(prNewVer, "enabled.json"), "--baseline", base1);
        cNewVer.Should().Be(Program.ExitRefused);
        var refsNewVer = JsonNode.Parse(oNewVer)!["refused"]!.AsArray().Select(n => n!.AsObject()).ToList();
        refsNewVer.Should().ContainSingle(r => r["version"]!.GetValue<string>() == "1.1.0" && r["blocking"]!.GetValue<bool>());

        // 4. Flow switched from off to on -> exit 4.
        var baseOff = SetupRepo("bl-base-off", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0"));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"research-like":false}}""");
        });
        var (cSwitched, oSwitched, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(pr1, "brain"), "--enabled", Path.Combine(pr1, "enabled.json"), "--baseline", baseOff);
        cSwitched.Should().Be(Program.ExitRefused);
        JsonNode.Parse(oSwitched)!["refused"]![0]!["blocking"]!.GetValue<bool>().Should().BeTrue();

        // 5. Unchanged parent whose child changed -> exit 4.
        string MakeParent() => MakeCatalogDefinition("parent-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "run", Title = "Run", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-flow", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-flow"] = "1.0.0" }, minEngine: BrainEngine.ApiVersion);
        string MakeChild(string title) => MakeCatalogDefinition("child-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "work", Title = title, Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "git_read" } } },
        }, asSubflow: true, minEngine: BrainEngine.ApiVersion);

        var baseParent = SetupRepo("bl-base-parent", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "child-flow", "1.0.0", MakeChild("Child v1"));
            PutFlow(Path.Combine(r, "brain"), "parent-flow", "1.0.0", MakeParent());
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"child-flow":true,"parent-flow":true}}""");
        });
        var prParent = SetupRepo("bl-pr-parent", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "child-flow", "1.0.0", MakeChild("Child v1 edited"));
            PutFlow(Path.Combine(r, "brain"), "parent-flow", "1.0.0", MakeParent());
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"child-flow":true,"parent-flow":true}}""");
        });
        var (cChildChg, oChildChg, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(prParent, "brain"), "--enabled", Path.Combine(prParent, "enabled.json"), "--baseline", baseParent);
        cChildChg.Should().Be(Program.ExitRefused);
        JsonNode.Parse(oChildChg)!["refused"]!.AsArray().Should().ContainSingle(r =>
            r!["id"]!.GetValue<string>() == "parent-flow" && r["blocking"]!.GetValue<bool>());

        // 6. Broken / missing / malformed baseline -> exit 2, empty stdout.
        var (cMiss, oMiss, eMiss) = await RunAsync("delivers-changes", "--flows", Path.Combine(pr1, "brain"), "--enabled", Path.Combine(pr1, "enabled.json"), "--baseline", Path.Combine(_tmp, "no-such-baseline"));
        cMiss.Should().Be(Program.ExitUsage);
        oMiss.Should().BeEmpty();
        eMiss.Should().NotBeEmpty();

        var badBase = SetupRepo("bl-base-bad", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "research-like", "1.0.0", MakeResearchFlow("1.0.0"));
            File.WriteAllText(Path.Combine(r, "enabled.json"), """not-valid-json""");
        });
        var (cBadBase, oBadBase, eBadBase) = await RunAsync("delivers-changes", "--flows", Path.Combine(pr1, "brain"), "--enabled", Path.Combine(pr1, "enabled.json"), "--baseline", badBase);
        cBadBase.Should().Be(Program.ExitUsage);
        oBadBase.Should().BeEmpty();
        eBadBase.Should().NotBeEmpty();

        // --baseline without --enabled -> exit 2.
        var (cNoEn, oNoEn, eNoEn) = await RunAsync("delivers-changes", "--flows", Path.Combine(pr1, "brain"), "--baseline", base1);
        cNoEn.Should().Be(Program.ExitUsage);
        oNoEn.Should().BeEmpty();
        eNoEn.Should().Contain("--baseline requires --enabled");
    }

    [Test]
    public async Task Delivers_changes_baseline_uses_server_selection_for_child_switches_version_fallback_and_removed_flows()
    {
        string SetupRepo(string name, Action<string> write)
        {
            var root = Path.Combine(_tmp, name);
            Directory.CreateDirectory(Path.Combine(root, "brain"));
            Directory.CreateDirectory(Path.Combine(root, "subflows"));
            File.WriteAllText(Path.Combine(root, "subflows", "lock.json"), """{"calls":{}}""");
            write(root);
            return root;
        }

        // 1. Child switched on: baseline has enabled editing parent with disabled read-only child.
        // Head enables only the child; parent becomes newly startable and must block (exit 4).
        var readChild = MakeCatalogDefinition("ro-child", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "look", Title = "Look", Role = "researcher", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, minEngine: BrainEngine.ApiVersion);
        var editParent = MakeCatalogDefinition("edit-parent", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "edit_it", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
                new() { StageId = "run_child", Title = "Run child", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "ro-child", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["ro-child"] = "1.0.0" }, minEngine: BrainEngine.ApiVersion);

        var baseChildOff = SetupRepo("sel-base-child-off", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "ro-child", "1.0.0", readChild);
            PutFlow(Path.Combine(r, "brain"), "edit-parent", "1.0.0", editParent);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"ro-child":false,"edit-parent":true}}""");
        });
        var headChildOn = SetupRepo("sel-head-child-on", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "ro-child", "1.0.0", readChild);
            PutFlow(Path.Combine(r, "brain"), "edit-parent", "1.0.0", editParent);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"ro-child":true,"edit-parent":true}}""");
        });
        var (cChildOn, oChildOn, eChildOn) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(headChildOn, "brain"), "--enabled", Path.Combine(headChildOn, "enabled.json"), "--baseline", baseChildOff);
        cChildOn.Should().Be(Program.ExitRefused, $"enabling a child makes the parent newly startable; stderr={eChildOn}");
        JsonNode.Parse(oChildOn)!["refused"]!.AsArray().Should().ContainSingle(r =>
            r!["id"]!.GetValue<string>() == "edit-parent" && r["blocking"]!.GetValue<bool>());

        // 2. Newer version removed (falling back to older failing version):
        // Baseline has failing 1.0.0 and clean 1.1.0 (1.1.0 is selected). Head removes 1.1.0 -> 1.0.0 becomes selected and must block (exit 4).
        var editV1 = MakeCatalogDefinition("fallback-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "edit_it", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        });
        var cleanV2 = MakeCatalogDefinition("fallback-flow", "1.1.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "read_it", Title = "Read", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });
        var baseTwoVers = SetupRepo("sel-base-fallback", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "fallback-flow", "1.0.0", editV1);
            PutFlow(Path.Combine(r, "brain"), "fallback-flow", "1.1.0", cleanV2);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"fallback-flow":true}}""");
        });
        var headFallback = SetupRepo("sel-head-fallback", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "fallback-flow", "1.0.0", editV1);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"fallback-flow":true}}""");
        });
        var (cFallback, oFallback, eFallback) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(headFallback, "brain"), "--enabled", Path.Combine(headFallback, "enabled.json"), "--baseline", baseTwoVers);
        cFallback.Should().Be(Program.ExitRefused, $"removing 1.1.0 selects failing 1.0.0; stderr={eFallback}");
        JsonNode.Parse(oFallback)!["refused"]!.AsArray().Should().ContainSingle(r =>
            r!["id"]!.GetValue<string>() == "fallback-flow" && r["version"]!.GetValue<string>() == "1.0.0" && r["blocking"]!.GetValue<bool>());

        // 3. Removed flow id: baseline has failing flow + clean flow; head removes the failing flow -> exit 0.
        var cleanOther = MakeCatalogDefinition("clean-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "read_it", Title = "Read", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });
        var baseWithOld = SetupRepo("sel-base-removed", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "fallback-flow", "1.0.0", editV1);
            PutFlow(Path.Combine(r, "brain"), "clean-flow", "1.0.0", cleanOther);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"fallback-flow":true,"clean-flow":true}}""");
        });
        var headRemoved = SetupRepo("sel-head-removed", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "clean-flow", "1.0.0", cleanOther);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"clean-flow":true}}""");
        });
        var (cRemoved, oRemoved, eRemoved) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(headRemoved, "brain"), "--enabled", Path.Combine(headRemoved, "enabled.json"), "--baseline", baseWithOld);
        cRemoved.Should().Be(Program.ExitOk, eRemoved);
        JsonNode.Parse(oRemoved)!["refused"]!.AsArray().Should().BeEmpty();
    }

    [Test]
    public async Task Delivers_changes_requires_valid_lock_and_prompts_before_graph_checks()
    {
        var cleanFlow = MakeCatalogDefinition("clean-one", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "a", Title = "A", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });

        // 1. Missing lock.json without --baseline -> exit 2, empty stdout.
        var noLockRoot = Path.Combine(_tmp, "strict-no-lock");
        PutFlow(Path.Combine(noLockRoot, "brain"), "clean-one", "1.0.0", cleanFlow, ensureLock: false);
        var (cNoLock, oNoLock, eNoLock) = await RunAsync("delivers-changes", "--flows", Path.Combine(noLockRoot, "brain"));
        cNoLock.Should().Be(Program.ExitUsage, "missing subflows/lock.json must fail with exit 2");
        oNoLock.Should().BeEmpty();
        eNoLock.Should().Contain("lock.json");

        // 2. Malformed lock.json {"calls":[]} -> exit 2, empty stdout.
        var arrayLockRoot = Path.Combine(_tmp, "strict-array-lock");
        PutFlow(Path.Combine(arrayLockRoot, "brain"), "clean-one", "1.0.0", cleanFlow);
        Directory.CreateDirectory(Path.Combine(arrayLockRoot, "subflows"));
        File.WriteAllText(Path.Combine(arrayLockRoot, "subflows", "lock.json"), """{"calls":[]}""");
        var (cArrLock, oArrLock, eArrLock) = await RunAsync("delivers-changes", "--flows", Path.Combine(arrayLockRoot, "brain"));
        cArrLock.Should().Be(Program.ExitUsage, "calls: [] must be rejected");
        oArrLock.Should().BeEmpty();
        eArrLock.Should().NotBeEmpty();

        // 3. Invalid pin value inside lock.json -> exit 2, empty stdout.
        var badPinRoot = Path.Combine(_tmp, "strict-bad-pin");
        PutFlow(Path.Combine(badPinRoot, "brain"), "clean-one", "1.0.0", cleanFlow);
        Directory.CreateDirectory(Path.Combine(badPinRoot, "subflows"));
        File.WriteAllText(Path.Combine(badPinRoot, "subflows", "lock.json"), """{"calls":{"brain/clean-one/1.0.0.json":{"child":"not-a-semver"}}}""");
        var (cBadPin, oBadPin, eBadPin) = await RunAsync("delivers-changes", "--flows", Path.Combine(badPinRoot, "brain"));
        cBadPin.Should().Be(Program.ExitUsage, "invalid pin value in lock.json must be rejected");
        oBadPin.Should().BeEmpty();
        eBadPin.Should().NotBeEmpty();

        // 4. Missing referenced prompt without --baseline -> exit 2, empty stdout (even when a graph error also exists: 2 before 1).
        var missingPromptRoot = Path.Combine(_tmp, "strict-missing-prompt");
        Directory.CreateDirectory(Path.Combine(missingPromptRoot, "subflows"));
        File.WriteAllText(Path.Combine(missingPromptRoot, "subflows", "lock.json"), """{"calls":{}}""");
        PutFlow(Path.Combine(missingPromptRoot, "brain"), "uses-prompt", "1.0.0", MakeCatalogDefinition("uses-prompt", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "s", Title = "S", Role = "researcher", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read" },
                    Brief = new CatalogText("Brief"),
                    Prompt = new CatalogStagePrompt { Role = "researcher", Action = "missing-action" },
                },
            },
        }, minEngine: BrainEngine.ApiVersion));
        // Also add a missing child flow (graph error 1) to verify input error 2 takes precedence over graph error 1.
        PutFlow(Path.Combine(missingPromptRoot, "brain"), "broken-graph", "1.0.0", MakeCatalogDefinition("broken-graph", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "gone", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["gone"] = "1.0.0" }));
        var (cMissPr, oMissPr, eMissPr) = await RunAsync("delivers-changes", "--flows", Path.Combine(missingPromptRoot, "brain"));
        cMissPr.Should().Be(Program.ExitUsage, "missing prompt must exit 2 before graph errors exit 1");
        oMissPr.Should().BeEmpty();
        eMissPr.Should().Contain("prompt");

        // 5. Invalid UTF-8 in target prompt and in baseline prompt/definition -> exit 2, empty stdout.
        var badPromptRoot = Path.Combine(_tmp, "strict-utf8-prompt");
        Directory.CreateDirectory(Path.Combine(badPromptRoot, "subflows"));
        File.WriteAllText(Path.Combine(badPromptRoot, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(badPromptRoot, "prompts", "researcher"));
        File.WriteAllText(Path.Combine(badPromptRoot, "prompts", "researcher", "_system.md"), "System");
        File.WriteAllBytes(Path.Combine(badPromptRoot, "prompts", "researcher", "missing-action.md"), new byte[] { 0xFF, 0xFE, 0x41 });
        PutFlow(Path.Combine(badPromptRoot, "brain"), "uses-prompt", "1.0.0", MakeCatalogDefinition("uses-prompt", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "s", Title = "S", Role = "researcher", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read" },
                    Brief = new CatalogText("Brief"),
                    Prompt = new CatalogStagePrompt { Role = "researcher", Action = "missing-action" },
                },
            },
        }, minEngine: BrainEngine.ApiVersion));
        var (cUtf8Pr, oUtf8Pr, eUtf8Pr) = await RunAsync("delivers-changes", "--flows", Path.Combine(badPromptRoot, "brain"));
        cUtf8Pr.Should().Be(Program.ExitUsage, "invalid UTF-8 in target prompt must exit 2");
        oUtf8Pr.Should().BeEmpty();
        eUtf8Pr.Should().NotBeEmpty();

        // Baseline with invalid UTF-8 in definition -> exit 2, empty stdout.
        var goodTargetRoot = Path.Combine(_tmp, "strict-good-target");
        Directory.CreateDirectory(Path.Combine(goodTargetRoot, "subflows"));
        File.WriteAllText(Path.Combine(goodTargetRoot, "subflows", "lock.json"), """{"calls":{}}""");
        PutFlow(Path.Combine(goodTargetRoot, "brain"), "clean-one", "1.0.0", cleanFlow);
        File.WriteAllText(Path.Combine(goodTargetRoot, "enabled.json"), """{"brain":{"clean-one":true}}""");

        var badBaseUtf8 = Path.Combine(_tmp, "strict-bad-base-utf8");
        Directory.CreateDirectory(Path.Combine(badBaseUtf8, "subflows"));
        File.WriteAllText(Path.Combine(badBaseUtf8, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(badBaseUtf8, "brain", "clean-one"));
        File.WriteAllBytes(Path.Combine(badBaseUtf8, "brain", "clean-one", "1.0.0.json"), new byte[] { 0x7B, 0xFF, 0xFE, 0x7D });
        File.WriteAllText(Path.Combine(badBaseUtf8, "enabled.json"), """{"brain":{"clean-one":true}}""");
        var (cBaseUtf8, oBaseUtf8, eBaseUtf8) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(goodTargetRoot, "brain"), "--enabled", Path.Combine(goodTargetRoot, "enabled.json"), "--baseline", badBaseUtf8);
        cBaseUtf8.Should().Be(Program.ExitUsage, "invalid UTF-8 in baseline definition must exit 2");
        oBaseUtf8.Should().BeEmpty();
        eBaseUtf8.Should().NotBeEmpty();

        // Baseline with invalid UTF-8 in referenced prompt -> exit 2, empty stdout.
        var badBasePrompt = Path.Combine(_tmp, "strict-bad-base-prompt");
        Directory.CreateDirectory(Path.Combine(badBasePrompt, "subflows"));
        File.WriteAllText(Path.Combine(badBasePrompt, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(badBasePrompt, "prompts", "researcher"));
        File.WriteAllText(Path.Combine(badBasePrompt, "prompts", "researcher", "_system.md"), "System");
        File.WriteAllBytes(Path.Combine(badBasePrompt, "prompts", "researcher", "missing-action.md"), new byte[] { 0xFF, 0xFE, 0x41 });
        PutFlow(Path.Combine(badBasePrompt, "brain"), "uses-prompt", "1.0.0", MakeCatalogDefinition("uses-prompt", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "s", Title = "S", Role = "researcher", Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read" },
                    Brief = new CatalogText("Brief"),
                    Prompt = new CatalogStagePrompt { Role = "researcher", Action = "missing-action" },
                },
            },
        }, minEngine: BrainEngine.ApiVersion));
        File.WriteAllText(Path.Combine(badBasePrompt, "enabled.json"), """{"brain":{"uses-prompt":true}}""");
        var (cBasePrUtf8, oBasePrUtf8, eBasePrUtf8) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(goodTargetRoot, "brain"), "--enabled", Path.Combine(goodTargetRoot, "enabled.json"), "--baseline", badBasePrompt);
        cBasePrUtf8.Should().Be(Program.ExitUsage, "invalid UTF-8 in baseline prompt must exit 2");
        oBasePrUtf8.Should().BeEmpty();
        eBasePrUtf8.Should().NotBeEmpty();
    }

    [Test]
    public async Task Delivers_changes_rejects_overlapping_baseline_paths_and_symlinks()
    {
        var editFlow = MakeCatalogDefinition("edit-only", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        });
        var repo = Path.Combine(_tmp, "overlap-repo");
        Directory.CreateDirectory(Path.Combine(repo, "subflows"));
        File.WriteAllText(Path.Combine(repo, "subflows", "lock.json"), """{"calls":{}}""");
        PutFlow(Path.Combine(repo, "brain"), "edit-only", "1.0.0", editFlow);
        File.WriteAllText(Path.Combine(repo, "enabled.json"), """{"brain":{"edit-only":true}}""");

        // 1. Same directory passed as --baseline -> exit 2, empty stdout.
        var (cSame, oSame, eSame) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", repo);
        cSame.Should().Be(Program.ExitUsage, "passing target repo as --baseline must be rejected");
        oSame.Should().BeEmpty();
        eSame.Should().NotBeEmpty();

        // 2. Parent directory around target passed as --baseline -> exit 2.
        var (cAround, oAround, _) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", _tmp);
        cAround.Should().Be(Program.ExitUsage, "baseline enclosing target must be rejected");
        oAround.Should().BeEmpty();

        // 3. Symlinked baseline alias pointing to target -> exit 2.
        var linkAlias = Path.Combine(_tmp, "overlap-link");
        Directory.CreateSymbolicLink(linkAlias, repo);
        var (cLink, oLink, _) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", linkAlias);
        cLink.Should().Be(Program.ExitUsage, "symlinked baseline must be rejected");
        oLink.Should().BeEmpty();

        // 4. Symlink inside target definitions dir -> exit 2.
        var symTarget = Path.Combine(_tmp, "sym-target");
        Directory.CreateDirectory(Path.Combine(symTarget, "subflows"));
        File.WriteAllText(Path.Combine(symTarget, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(symTarget, "brain", "edit-only"));
        File.CreateSymbolicLink(
            Path.Combine(symTarget, "brain", "edit-only", "1.0.0.json"),
            Path.Combine(repo, "brain", "edit-only", "1.0.0.json"));
        var (cSymDef, oSymDef, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(symTarget, "brain"));
        cSymDef.Should().Be(Program.ExitUsage, "symlink inside target must be rejected");
        oSymDef.Should().BeEmpty();

        // 5. Equal content in two separate non-overlapping directories remains valid (exit 0, non-blocking).
        var sepBase = Path.Combine(_tmp, "separate-base");
        Directory.CreateDirectory(Path.Combine(sepBase, "subflows"));
        File.WriteAllText(Path.Combine(sepBase, "subflows", "lock.json"), """{"calls":{}}""");
        PutFlow(Path.Combine(sepBase, "brain"), "edit-only", "1.0.0", editFlow);
        File.WriteAllText(Path.Combine(sepBase, "enabled.json"), """{"brain":{"edit-only":true}}""");
        var (cSep, _, eSep) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", sepBase);
        cSep.Should().Be(Program.ExitOk, $"separate copy with identical content stays valid; stderr={eSep}");
    }

    [Test]
    public async Task Delivers_changes_applies_baseline_blocking_rules_to_unknown_names()
    {
        var unknownFlowV1 = MakeCatalogDefinition("unk-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "V1", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "future_unknown_tool" } } },
        });
        var unknownFlowV1Changed = MakeCatalogDefinition("unk-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "V1 changed", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "future_unknown_tool" } } },
        });
        var cleanFlow = MakeCatalogDefinition("clean-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "Clean", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });

        string SetupRepo(string name, Action<string> write)
        {
            var root = Path.Combine(_tmp, name);
            Directory.CreateDirectory(Path.Combine(root, "brain"));
            Directory.CreateDirectory(Path.Combine(root, "subflows"));
            File.WriteAllText(Path.Combine(root, "subflows", "lock.json"), """{"calls":{}}""");
            write(root);
            return root;
        }

        var baseUnk = SetupRepo("unk-base", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "unk-flow", "1.0.0", unknownFlowV1);
            PutFlow(Path.Combine(r, "brain"), "clean-flow", "1.0.0", cleanFlow);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"unk-flow":true,"clean-flow":true}}""");
        });
        var headSame = SetupRepo("unk-head-same", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "unk-flow", "1.0.0", unknownFlowV1);
            PutFlow(Path.Combine(r, "brain"), "clean-flow", "1.0.0", cleanFlow);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"unk-flow":true,"clean-flow":true}}""");
        });
        var headChanged = SetupRepo("unk-head-changed", r =>
        {
            PutFlow(Path.Combine(r, "brain"), "unk-flow", "1.0.0", unknownFlowV1Changed);
            PutFlow(Path.Combine(r, "brain"), "clean-flow", "1.0.0", cleanFlow);
            File.WriteAllText(Path.Combine(r, "enabled.json"), """{"brain":{"unk-flow":true,"clean-flow":true}}""");
        });

        // Unchanged baseline unknown is reported by name without blocking (exit 0).
        var (cSame, oSame, eSame) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(headSame, "brain"), "--enabled", Path.Combine(headSame, "enabled.json"), "--baseline", baseUnk);
        cSame.Should().Be(Program.ExitOk, $"unchanged baseline unknown must not block; stderr={eSame}");
        eSame.Should().Contain("unk-flow@1.0.0").And.Contain("future_unknown_tool");
        JsonNode.Parse(oSame)!["flows"]!.AsArray().Should().Contain(f => f!["id"]!.GetValue<string>() == "unk-flow");

        // Changed unknown blocks with exit 3.
        var (cChg, _, _) = await RunAsync(
            "delivers-changes", "--flows", Path.Combine(headChanged, "brain"), "--enabled", Path.Combine(headChanged, "enabled.json"), "--baseline", baseUnk);
        cChg.Should().Be(Program.ExitUnknown, "changed unknown flow must block with exit 3");
    }

    [Test]
    public async Task Delivers_changes_reports_per_pool_mixed_refusal_through_cli()
    {
        // desktop-issue-cycle runs in desktop+saas; give desktop a desktop-only child version that lands
        // and saas a child version that edits without landing — wait: use two pools directly with a coded
        // fan-out or catalog parent that resolves different pool-specific children? Catalog sub_flow pins
        // one version, so use desktop-issue-cycle / desktop-coding where pool filtering selects different versions:
        // Or a catalog flow with desktop+saas where desktop-coding@1.1.0 is desktop-only and desktop-coding@1.0.0 is desktop+saas.
        // Better yet: a catalog flow that calls a sub_flow only in saas? Pool check rejects missing child.
        // Use a real two-pool CLI fixture: parent runs in desktop+saas; in desktop, desktop-coding@1.1.0 is selected,
        // and in saas, desktop-coding@1.0.0 is selected.
        var root = Path.Combine(_tmp, "cli-mixed-pool");
        Directory.CreateDirectory(Path.Combine(root, "subflows"));
        File.WriteAllText(Path.Combine(root, "subflows", "lock.json"), """{"calls":{}}""");
        var brain = Path.Combine(root, "brain");

        // desktop-only flow that delivers + dual-pool flow that edits without delivering -> refused in both pools;
        // plus a desktop-only flow that edits without delivering -> refused only in desktop pool.
        PutFlow(brain, "desk-only-edit", "1.0.0", MakeCatalogDefinition("desk-only-edit", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }, pools: new[] { "desktop" }));
        PutFlow(brain, "both-pools-clean", "1.0.0", MakeCatalogDefinition("both-pools-clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
                new() { StageId = "c", Title = "C", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
            },
        }, pools: new[] { "desktop", "saas" }));
        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"desk-only-edit":true,"both-pools-clean":true}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitRefused, err);
        var refused = JsonNode.Parse(output)!["refused"]!.AsArray();
        refused.Should().ContainSingle(r =>
            r!["id"]!.GetValue<string>() == "desk-only-edit"
            && r["pools"]!.AsArray().Select(p => p!.GetValue<string>()).SequenceEqual(new[] { "desktop" }));
    }

    [Test]
    public async Task A_flow_with_sub_flows_outside_a_definitions_folder_needs_flows()
    {
        var alone = Write("cycle.json", File.ReadAllText(Definition("desktop-issue-cycle")));
        var (code, _, err) = await RunAsync("dry-run", "--definition", alone);
        code.Should().Be(Program.ExitUsage);
        err.Should().Contain("pass --flows <dir>").And.Contain("desktop-coding");

        (code, var output, _) = await RunAsync("dry-run", "--definition", alone, "--flows", SampleFlows.Folder);
        code.Should().Be(0, output);
    }

    // ── dry run ─────────────────────────────────────────────────────────

    [Test]
    public async Task Dry_run_streams_versioned_events_for_every_step_and_finishes()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        code.Should().Be(0);
        var events = Lines(output);

        events.Should().OnlyContain(e =>
            e["schema"]!.GetValue<string>() == EventSink.Schema
            && e["flow_id"]!.GetValue<string>() == "git-commit-push"
            && e["flow_version"]!.GetValue<string>() == "1.0.0"
            && e["engine"]!.GetValue<int>() == BrainEngine.ApiVersion);
        events.Select(e => e["seq"]!.GetValue<long>()).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        Types(events).First().Should().Be("run.started");
        Types(events).Last().Should().Be("run.finished");
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var started = events.Where(e => Type(e) == "stage.started").ToList();
        started.Should().Contain(e => e["activity_id"]!.GetValue<string>() == "Init");
        started.First(e => e["activity_id"]!.GetValue<string>() == "Init")["inputs"]!["workflowId"]!
            .GetValue<string>().Should().Be("git-commit-push");

        var prepare = events.Where(e => Type(e) == "stage.finished" && e["activity_id"]!.GetValue<string>() == "Prepare").ToList();
        prepare.Should().NotBeEmpty();
        prepare.Select(e => e["outcome"]!.GetValue<string>()).Should().Contain(new[] { "ExecuteStep", "Approve", "Terminal" });
        prepare[0]["outputs"]!["stageId"]!.GetValue<string>().Should().Be("stage");

        events.Should().Contain(e => Type(e) == "stage.finished" && e["outcome"]!.GetValue<string>() == "suspended",
            "a step that waits for the client is reported as suspended");
        events.Should().Contain(e => Type(e) == "client.reply" && e["kind"]!.GetValue<string>() == "answer");
    }

    // ── dry run overrides ───────────────────────────────────────────────

    [Test]
    public void A_partial_object_override_keeps_the_declared_rest()
    {
        var stubs = StubOverrides.Load("""{"steps":{"accept":{"receipt":{"acceptance":{"met":0,"unmet":1}}}}}""");
        var flow = BrainFlowCatalog.Parse(File.ReadAllText(Definition("desktop-issue-cycle")));
        var client = new StubClient(new[] { flow }, stubs, new EventSink(TextWriter.Null, flow.FlowId, flow.Version.ToString(), 1, null));
        var accept = new InternalStep
        {
            StageId = "accept", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "", AcceptanceChecks = new(), ExactCalls = new(), MaxRetries = 0,
        };
        var reply = client.Reply(new Directive("i", "b", flow.FlowId, new InternalCellDecision.Execute(accept), false, flow.FlowId, flow.Version.ToString()));
        var counts = reply.Should().BeOfType<ClientReply.Receipt>().Subject.Body.Acceptance!;
        (counts.Criteria, counts.Met, counts.Unmet, counts.Untested).Should().Be((1, 0, 1, 0));
    }

    [Test]
    public async Task An_override_that_leaves_a_receipt_incomplete_is_a_usage_error()
    {
        var stubs = Write("stubs.json", """{"steps":{"design":{"receipt":{"status":null}}}}""");
        var (code, _, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot use the stubs").And.Contain("design");
    }

    [Test]
    public async Task An_override_list_applies_visit_by_visit_then_the_normal_stub_returns()
    {
        var stubs = Write("stubs.json", """{"steps":{"red":[{"receipt":{"coding":{"tests_failed":0}}}]}}""");
        var (_, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply" && e["stage_id"]!.GetValue<string>() == "red")
            .Select(e => e["receipt"]!["coding"]!["tests_failed"]!.GetValue<int>()).Should().Equal(0, 1);
        FinishedNormally(events);
    }

    [Test]
    public async Task An_override_for_a_step_the_run_never_reached_is_named()
    {
        var stubs = Write("stubs.json", """{"steps":{"grene":{"receipt":{"tests_passed":false}}}}""");
        var (code, _, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        code.Should().Be(0);
        error.Should().Contain("grene").And.Contain("never used");
    }

    [TestCase("""[]""")]
    [TestCase("""{"steps":{"red":7}}""")]
    [TestCase("""{"steps":{"red":[]}}""")]
    [TestCase("""{"stepz":{}}""")]
    [TestCase("""{"steps":{"red":{"reciept":{}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"test_passed":false}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"coding":{"tests_failed":"none"}}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"status":"meh"}}}}""")]
    [TestCase("""{"steps":{"approve":{"choice":3}}}""")]
    [TestCase("""{"steps":{"red":{},"red":{}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"documents":[null]}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"test_passed":null}}}}""")]
    public async Task A_malformed_override_file_is_a_usage_error(string stubs)
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", Write("stubs.json", stubs));
        code.Should().Be(Program.ExitUsage, output);
        error.Should().Contain("cannot read the stubs");
    }

    [Test]
    public async Task Only_a_dry_run_takes_stubs()
    {
        var (code, _, error) = await RunAsync("sandbox", "--definition", "x.json", "--script", "s.json", "--stubs", "o.json");
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("--stubs");
    }

    [Test]
    public async Task The_default_stub_answers_every_step_no_other_key_names()
    {
        var stubs = Write("stubs.json", """
            {"steps":{
              "desktop-coding/design":{"receipt":{"notes":"by flow"}},
              "design":{"receipt":{"notes":"by stage"}},
              "red":{"receipt":{"notes":"by stage"}},
              "*":{"receipt":{"notes":"default"}}}}
            """);
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        code.Should().Be(0, error);
        var said = Replies(output).ToLookup(Stage, r => r["receipt"]!["notes"]!.GetValue<string>());
        said["design"].Should().Equal("by flow");
        said["red"].Should().Equal("by stage");
        said.Where(s => s.Key is not ("design" or "red")).SelectMany(s => s).Should().HaveCountGreaterThan(2).And.OnlyContain(s => s == "default");
        error.Should().Contain("'design' was never used").And.NotContain("'*'");
    }

    [Test]
    public async Task A_default_list_counts_the_visits_of_each_step()
    {
        var stubs = Write("stubs.json", """{"steps":{"*":[{"receipt":{"notes":"first"}},{"receipt":{"notes":"second"}}],"verify":[{"receipt":{"tests_passed":false}}]}}""");
        var (_, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        var said = Replies(output).ToLookup(Stage, r => r["receipt"]!["notes"]?.GetValue<string>());
        said["design"].Should().Equal("first");
        said["red"].Should().Equal("first");
        said["green"].Should().Equal("first", "second");
        FinishedNormally(Lines(output));
    }

    [Test]
    public async Task The_default_stub_answers_questions_and_is_never_reported_unused()
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"), "--stubs",
            Write("stubs.json", """{"steps":{"*":{"choice":"decline"}}}"""));
        code.Should().Be(0, error);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("not_delivered");

        (code, _, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs",
            Write("stubs.json", """{"steps":{"*":{"choice":"decline"}}}"""));
        code.Should().Be(0);
        error.Should().BeEmpty();
    }

    // ── an expired wait ─────────────────────────────────────────────────

    [Test]
    public async Task An_expired_wait_leaves_by_its_expired_port_and_replays()
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"), "--views",
            "--stubs", Write("stubs.json", """{"steps":{"approve":{"expired":true}}}"""));
        code.Should().Be(0, error + output);
        AssertExpired(output);
        Lines(output).Single(e => Type(e) == "bridge.events")["response"]!["events"]!.AsArray()
            .Select(e => e!["kind"]!.GetValue<string>()).Should().Contain(DesktopRunEventKinds.HumanWaitExpired);

        (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--recording", Write("run.jsonl", output));
        code.Should().Be(0, output);
        AssertExpired(output);
    }

    [Test]
    public async Task A_script_lets_a_wait_expire()
    {
        var (code, output, _) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", Write("script.json", """
            {
              "start": { "protocol_version": "v2" },
              "replies": [
                { "kind": "receipt", "stage_id": "stage", "receipt": { "status": "succeeded", "outcome": "staged" } },
                { "kind": "receipt", "stage_id": "hygiene-check", "receipt": { "status": "succeeded", "outcome": "clean", "counts": { "secret": 0, "generated": 0, "local": 0 } } },
                { "kind": "answer", "stage_id": "approve", "expired": true }
              ]
            }
            """));
        code.Should().Be(0, output);
        AssertExpired(output);
    }

    private static void AssertExpired(string output)
    {
        var events = Lines(output);
        var answer = Replies(output).Single(r => r["kind"]!.GetValue<string>() == "answer");
        answer["expired"]!.GetValue<bool>().Should().BeTrue();
        answer["choice"].Should().BeNull();
        answer["answer"].Should().BeNull();
        events.Should().Contain(e => Type(e) == "stage.finished" && e["activity_id"]!.GetValue<string>() == "Human" && e["outcome"]!.GetValue<string>() == "Expired");
        events.Last(e => Type(e) == "run.finished")["status"]!.GetValue<string>().Should().Be("finished");
    }

    [Test]
    public async Task An_expired_wait_can_go_on_to_the_flows_next_step_or_end_the_run()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "plan-approval",
            "--label", "wait-timeout:3600", "--stubs", Write("stubs.json", """{"steps":{"*":{"expired":true}}}"""));
        code.Should().Be(0, output);
        var events = Lines(output);
        events.Should().Contain(e => Type(e) == "stage.finished" && e["activity_id"]!.GetValue<string>() == "Apply");
        events.Last()["detail"]!.GetValue<string>().Should().Contain("wait_expired");
    }

    [Test]
    public async Task After_a_childs_wait_expired_the_children_and_the_parent_go_on()
    {
        // A made-up child that asks after each step.
        var folder = Path.Combine(_tmp, "flows");
        foreach (var file in Directory.GetFiles(SampleFlows.Folder, "*.json", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(folder, Path.GetRelativePath(SampleFlows.Folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var flow = JsonNode.Parse(File.ReadAllText(file))!;
            if (flow["definitionId"]!.GetValue<string>() == "desktop-subtask")
            {
                var connections = flow["root"]!["connections"]!.AsArray();
                foreach (var c in connections)
                    if (c!["source"]!["activity"]!.GetValue<string>() is var from && from is "Step" or "Human")
                        c["target"]!["activity"] = from == "Step" ? "Human" : "Advance";
            }
            File.WriteAllText(copy, flow.ToJsonString());
        }
        var args = new[] { "--definition", Path.Combine(folder, "desktop-issue-cycle", "1.0.0.json"), "--flows", folder };

        var (code, output, error) = await RunAsync(args.Prepend("dry-run").Concat(new[] { "--label", "fanout:2", "--label", "tamma:docs", "--protocol", "v2",
            "--stubs", Write("stubs.json", """{"steps":{"*":{"expired":true}}}""") }).ToArray());
        code.Should().Be(0, error + output);
        Check(output);

        (code, output, _) = await RunAsync(args.Prepend("replay").Concat(new[] { "--recording", Write("run.jsonl", output) }).ToArray());
        code.Should().Be(0, output);
        Check(output);

        static void Check(string output)
        {
            Replies(output).Count(r => r["expired"] is not null && r["child"]!.GetValue<bool>()).Should().BeGreaterThan(1);
            var events = Lines(output);
            events.Single(e => Type(e) == "bridge.fan_in")["children"]!.AsArray()
                .Select(c => c!["outcome"]!.GetValue<string>()).Should().Equal("completed", "completed");
            events.Last(e => Type(e) == "run.finished")["status"]!.GetValue<string>().Should().Be("finished");
        }
    }

    [Test]
    public async Task A_wait_without_a_deadline_cannot_expire()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-requirements"),
            "--stubs", Write("stubs.json", """{"steps":{"approve":{"expired":true}}}"""));
        code.Should().Be(Program.ExitNotFinished, output);
        var end = Lines(output).Last();
        end["status"]!.GetValue<string>().Should().Be("client_stopped");
        end["detail"]!.GetValue<string>().Should().Contain("approve").And.Contain("no deadline");
    }

    [TestCase("""{"expired":true,"choice":"approve"}""", "no choice or answer")]
    [TestCase("""{"expired":true,"answer":"yes"}""", "no choice or answer")]
    [TestCase("""{"expired":null}""", "expired is true or false")]
    [TestCase("""{"expired":"yes"}""", "cannot read")]
    public async Task An_expired_wait_with_an_answer_is_a_usage_error(string entry, string message)
    {
        var (code, _, error) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"), "--stubs",
            Write("stubs.json", """{"steps":{"approve":ENTRY}}""".Replace("ENTRY", entry)));
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot read the stubs").And.Contain(message);

        (code, _, error) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script",
            Write("script.json", """{"replies":[{"kind":"answer","stage_id":"approve",ENTRY]}""".Replace("ENTRY", entry[1..])));
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot read the script").And.Contain(message);
    }

    // ── full v3 ─────────────────────────────────────────────────────────

    [Test]
    public async Task A_run_is_full_v3_only_with_the_capability([Values] bool granted)
    {
        // Only a full v3 triage has its split reviewed.
        var split = Write("stubs.json", """{"steps":{"decision.draft":{"receipt":{"triage":{"split":true}}}}}""");
        var args = new[] { "dry-run", "--definition", Definition("desktop-triage"), "--stubs", split };
        if (granted) args = args.Concat(new[] { "--capability", "full_v3", "--capability", "acceptance" }).ToArray();
        var (code, output, _) = await RunAsync(args);
        code.Should().Be(0, output);
        AssertProtocol(output);

        // The same start and replies as a sandbox script.
        var script = new JsonObject
        {
            ["start"] = Lines(output).First()["start"]!.DeepClone(),
            ["replies"] = new JsonArray(Replies(output).Select(r => r.DeepClone()).ToArray()),
        };
        (code, output, _) = await RunAsync("sandbox", "--definition", Definition("desktop-triage"), "--script", Write("script.json", script.ToJsonString()));
        code.Should().Be(0, output);
        AssertProtocol(output);

        void AssertProtocol(string lines)
        {
            var started = Lines(lines).First();
            started["protocol_version"]!.GetValue<string>().Should().Be(granted ? "v3" : "v2");
            started["start"]!["protocol_version"]!.GetValue<string>().Should().Be("v3", "start is the request");
            started["start"]!["capabilities"]!.AsArray().Select(c => c!.GetValue<string>())
                .Should().Equal(granted ? new[] { "full_v3", "acceptance" } : Array.Empty<string>());
            Replies(lines).Any(r => Stage(r) == DesktopTriagePolicy.SplitReviewStage(0)).Should().Be(granted);
            FinishedNormally(Lines(lines));
        }
    }

    /// <summary>A dry run declares by itself what a requirements flow without a round limit needs, and comes to an end.</summary>
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task A_requirements_flow_without_a_round_limit_runs_as_it_is(bool untilAnswered, bool unclear)
    {
        var flow = JsonNode.Parse(File.ReadAllText(Definition("desktop-requirements")))!;
        flow["requires"]!["engine"] = ">=25";
        var init = flow["root"]!["activities"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == "Init")!.AsObject();
        init["untilAnswered"] = new JsonObject
        {
            ["typeName"] = "Boolean", ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = untilAnswered },
        };
        var args = new[] { "dry-run", "--definition", Write("requirements.json", flow.ToJsonString()) };
        if (unclear) args = args.Concat(new[] { "--stubs", Write("stubs.json", """{"steps":{"assess":{"receipt":{"requirements":{"verdict":"clarify"}}}}}""") }).ToArray();
        var (code, output, error) = await RunAsync(args);
        code.Should().Be(0, output + error);
        Lines(output).First()["start"]!["capabilities"]!.AsArray().Select(c => c!.GetValue<string>())
            .Should().Equal(untilAnswered ? new[] { "requirements_settled_by" } : Array.Empty<string>());
        FinishedNormally(Lines(output));
    }

    [TestCase("v1", "v1")]
    [TestCase("v2", "v2")]
    public async Task An_older_protocol_is_kept_whatever_the_capabilities(string asked, string got)
    {
        var (_, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-triage"), "--protocol", asked, "--capability", "full_v3");
        Lines(output).First()["protocol_version"]!.GetValue<string>().Should().Be(got);
    }

    // ── views ───────────────────────────────────────────────────────────

    [Test]
    public async Task Views_show_the_active_runs_after_each_directive_and_the_events_at_the_end()
    {
        var args = new[] { "dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "fanout:2", "--protocol", "v2" };
        var (_, plain, _) = await RunAsync(args);
        var (code, output, _) = await RunAsync(args.Append("--views").ToArray());
        code.Should().Be(0, output);
        var events = Lines(output);
        var types = Types(events).ToList();
        for (var i = 0; i < types.Count; i++)
            if (types[i] == "bridge.directive") types[i + 1].Should().Be("bridge.active");
        types.Count(t => t == "bridge.active").Should().Be(types.Count(t => t == "bridge.directive"));
        types.Where(t => t is not ("bridge.active" or "bridge.events")).Should().Equal(Types(Lines(plain)), "views only add lines");
        types.TakeLast(2).Should().Equal("bridge.events", "run.finished");

        var active = events.Where(e => Type(e) == "bridge.active").Select(e => e["response"]!["runs"]!.AsArray()).ToList();
        active[0].Single()!["waiting_for"]!.GetValue<string>().Should().Be("step");
        active.Should().Contain(runs => runs.Count == 1 && runs[0]!["waiting_for"]!.GetValue<string>() == "children"
            && runs[0]!["children"]!.AsArray().Count == 2);
        active[^1].Should().BeEmpty("the run ended");
        events[^2]["response"]!["events"]!.AsArray().Last()!["kind"]!.GetValue<string>().Should().Be("run.finished");
    }

    [Test]
    public async Task Events_come_once_however_the_run_ends()
    {
        var (_, aborted, _) = await RunAsync(new[] { "dry-run", "--views", "--definition", Definition("git-commit-push"), "--break", "Human" }, stdin: "");
        Lines(aborted).Last()["status"]!.GetValue<string>().Should().Be("aborted");
        Types(Lines(aborted)).Count(t => t == "bridge.events").Should().Be(1);

        var (_, refused, _) = await RunAsync("dry-run", "--views", "--definition", Definition("git-commit-push"), "--stubs",
            Write("stubs.json", """{"steps":{"approve":{"choice":"no-such-choice"}}}"""));
        Lines(refused).Last()["status"]!.GetValue<string>().Should().Be("bridge_error");
        Types(Lines(refused)).Count(t => t == "bridge.events").Should().Be(1);
    }

    private static IEnumerable<JsonObject> Replies(string output) => Lines(output).Where(e => Type(e) == "client.reply");
    private static string Stage(JsonObject e) => e["stage_id"]!.GetValue<string>();

    [Test]
    public async Task A_child_only_flow_is_not_started_alone()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-subtask"));
        code.Should().Be(Program.ExitUsage);
        Lines(output).Last()["status"]!.GetValue<string>().Should().Be("not_a_root");
    }

    // ── breakpoints and stdin control ───────────────────────────────────

    [Test]
    public async Task A_breakpoint_pauses_before_the_step_until_resume()
    {
        var (code, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--break", "Finish" },
            stdin: "resume\n");
        code.Should().Be(0, output);
        var events = Lines(output);
        var paused = events.Single(e => Type(e) == "stage.paused");
        paused["activity_id"]!.GetValue<string>().Should().Be("Finish");
        paused["reason"]!.GetValue<string>().Should().Be("breakpoint");
        var pausedAt = events.IndexOf(paused);
        events.Skip(pausedAt + 1).First(e => Type(e) == "stage.started")["activity_id"]!.GetValue<string>().Should().Be("Finish");
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
    }

    [Test]
    public async Task Step_mode_pauses_before_each_step_and_abort_stops_the_run()
    {
        var (code, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--step" },
            stdin: "step\nbreakpoints Nowhere\nresume\nabort\n");
        var events = Lines(output);
        events.Count(e => Type(e) == "stage.paused").Should().Be(2, "step pauses at the next step; resume runs on");
        events.Should().Contain(e => Type(e) == "control.accepted" && e["line"]!.GetValue<string>() == "breakpoints Nowhere");
        events.Last()["status"]!.GetValue<string>().Should().Be("aborted");
        code.Should().Be(0);
    }

    [Test]
    public async Task Unknown_control_lines_are_rejected_and_the_run_stays_paused()
    {
        var (_, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--break", "Init" },
            stdin: "go\nabort\n");
        var events = Lines(output);
        events.Should().Contain(e => Type(e) == "control.rejected" && e["line"]!.GetValue<string>() == "go");
        events.Last()["status"]!.GetValue<string>().Should().Be("aborted");
        events.Should().NotContain(e => Type(e) == "stage.started", "an abort stops before the paused step and every step after it");
    }

    // ── sandbox ─────────────────────────────────────────────────────────

    [Test]
    public async Task Sandbox_answers_from_the_script_and_stops_at_a_mismatch()
    {
        var script = Write("script.json", """
            {
              "start": { "title": "Commit", "protocol_version": "v2" },
              "replies": [
                { "kind": "receipt", "stage_id": "stage", "receipt": { "status": "succeeded", "outcome": "staged" } },
                { "kind": "receipt", "stage_id": "hygiene-check", "receipt": { "status": "succeeded", "outcome": "clean", "counts": { "secret": 0, "generated": 0, "local": 0 } } },
                { "kind": "answer", "stage_id": "approve", "choice": "decline" },
                { "kind": "receipt", "stage_id": "push", "receipt": { "status": "succeeded", "outcome": "pushed" } }
              ]
            }
            """);
        var (code, output, _) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", script);
        var events = Lines(output);
        events.Count(e => Type(e) == "client.reply").Should().Be(3);
        events.Last()["status"]!.GetValue<string>().Should().Be("finished", "decline ends the run as not delivered");
        events.Last()["detail"]!.GetValue<string>().Should().Be("not_delivered");
        code.Should().Be(0);

        var wrong = Write("wrong.json", """
            { "replies": [ { "kind": "receipt", "stage_id": "commit", "receipt": { "status": "succeeded" } } ] }
            """);
        (code, output, _) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", wrong);
        code.Should().Be(Program.ExitNotFinished);
        Lines(output).Should().Contain(e => Type(e) == "script.mismatch" && e["expected_stage"]!.GetValue<string>() == "stage");
    }

    [TestCase("""{"replies":[{"kind":"receipt","stage_id":"stage"}]}""")]
    [TestCase("""{"replies":[{"kind":7}]}""")]
    [TestCase("""{"start":{"labels":[null]},"replies":[]}""")]
    public async Task A_malformed_script_is_a_usage_error(string script)
    {
        var (code, _, error) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", Write("bad.json", script));
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot read the script");
    }

    [Test]
    public async Task A_definition_elsa_cannot_load_is_a_usage_error()
    {
        var broken = Variant("git-commit-push", "1.0.1", json => json.Replace("\"type\": \"Elsa.Flowchart\"", "\"type\": 5"));
        var (code, _, error) = await RunAsync("dry-run", "--definition", broken);
        code.Should().Be(Program.ExitUsage, error);
    }

    // ── replay ──────────────────────────────────────────────────────────

    [Test]
    public async Task Replaying_a_recording_on_the_same_version_finds_no_differences()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded);

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--recording", recording);
        code.Should().Be(0, output);
        var summary = Lines(output).Last();
        Type(summary).Should().Be("replay.summary");
        summary["differences"]!.GetValue<int>().Should().Be(0);
    }

    [Test]
    public async Task Replaying_one_recording_against_two_versions_reports_where_outcomes_differ()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded);
        // 1.0.1 runs the hygiene stages instead of the commit stages: a different path from the first step.
        var changed = Variant("git-commit-push", "1.0.1", json => json.Replace("\"value\": \"git-commit-push\"", "\"value\": \"repo-hygiene\""));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--against", changed, "--recording", recording);
        var events = Lines(output);
        events.Should().Contain(e => e["run"] != null && e["run"]!.GetValue<string>() == "b" && e["flow_version"]!.GetValue<string>() == "1.0.1");
        var diffs = events.Where(e => Type(e) == "replay.diff").ToList();
        diffs.Should().NotBeEmpty();
        diffs.Should().Contain(d => d["activity_id"]!.GetValue<string>() == "Prepare");
        Lines(output).Last()["differences"]!.GetValue<int>().Should().Be(diffs.Count);
        code.Should().Be(Program.ExitDifferences);
    }

    [Test]
    public async Task A_replay_reports_the_step_whose_outcome_changed()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "tamma:docs", "--protocol", "v1");
        var recording = Write("run.jsonl", recorded);
        // A step budget of 1 (a v1 rule): the run halts where it used to hand out the next step.
        var changed = Variant("desktop-issue-cycle", "1.1.0", json => System.Text.RegularExpressions.Regex.Replace(
            json, "(\"maxSteps\": \\{[^}]*\"value\": )\\d+", "${1}1"));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", changed,
            "--flows", SampleFlows.Folder, "--recording", recording);
        code.Should().Be(Program.ExitDifferences, output);
        Lines(output).Should().Contain(e => Type(e) == "replay.diff" && e["kind"]!.GetValue<string>() == "outcome_differs"
            && e["activity_id"]!.GetValue<string>() == "Prepare");
    }

    [Test]
    public async Task A_replay_reports_a_run_that_ends_differently_after_the_same_steps()
    {
        var stubs = Write("stubs.json", """{"steps":{"desktop-coding/design":{"receipt":{"status":"blocked"}}}}""");
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--protocol", "v1", "--stubs", stubs);
        var recording = Write("run.jsonl", recorded);
        // Same steps, but the run halts on its budget where it used to escalate the failed child.
        var changed = Variant("desktop-issue-cycle", "1.1.0", json => System.Text.RegularExpressions.Regex.Replace(
            json, "(\"maxSteps\": \\{[^}]*\"value\": )\\d+", "${1}1"));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", changed,
            "--flows", SampleFlows.Folder, "--recording", recording);
        code.Should().Be(Program.ExitDifferences, output);
        var diff = Lines(output).Single(e => Type(e) == "replay.diff");
        diff["activity_id"]!.GetValue<string>().Should().Be("run.finished");
        diff["b:1.1.0"]!.GetValue<string>().Should().Be("finished halt:step_budget_exhausted");
    }

    [Test]
    public async Task Two_runs_that_stop_at_the_same_mismatch_are_not_a_clean_replay()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded.Replace("\"kind\":\"receipt\",\"stage_id\":\"stage\"", "\"kind\":\"receipt\",\"stage_id\":\"nowhere\""));
        var same = Variant("git-commit-push", "1.0.1", json => json);

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--against", same, "--recording", recording);
        code.Should().Be(Program.ExitNotFinished, output);
        Lines(output).Last()["run_status"]!.AsArray().Select(s => s!.GetValue<string>()).Should().Equal("client_stopped", "client_stopped");
    }

    [Test]
    public async Task Each_side_of_a_comparison_takes_its_sub_flows_from_its_own_folder()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "fanout:2", "--protocol", "v2");
        var recording = Write("run.jsonl", recorded);
        // B's folder holds the parent and newer sub-flows only.
        var other = Variant("desktop-issue-cycle", "1.0.1", json => json);
        Variant("desktop-coding", "1.1.0", json => json);
        Variant("desktop-subtask", "1.1.0", json => json);

        var (_, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", other, "--recording", recording);
        IEnumerable<string> ChildVersions(string run) => Lines(output)
            .Where(e => Type(e) == "bridge.directive" && e["run"]!.GetValue<string>() == run && !e["root"]!.GetValue<bool>())
            .Select(e => e["run_flow_version"]!.GetValue<string>()).Distinct();
        ChildVersions("a").Should().Equal(SampleFlows.Version);
        ChildVersions("b").Should().Equal("1.1.0");
    }

    // ── engine targeting ────────────────────────────────────────────────

    [Test]
    public async Task A_version_that_needs_a_newer_engine_is_refused_with_exit_3()
    {
        var newer = Variant("git-commit-push", "1.1.0", json => json.Replace("\"engine\": \">=1\"", "\"engine\": \">=2\""));
        var (code, output, _) = await RunAsync("dry-run", "--definition", newer, "--engine", "1");
        code.Should().Be(Program.ExitNeedsNewerEngine);
        var finished = Lines(output).Single();
        finished["status"]!.GetValue<string>().Should().Be("needs_newer_cell");
        finished["required_engine"]!.GetValue<int>().Should().Be(2);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static string Definition(string flowId)
        => Path.Combine(SampleFlows.Folder, flowId, SampleFlows.Version + ".json");

    /// <summary>A new version of a flow in a temp definitions folder (only variants live there; pass <c>--flows</c> for the rest).</summary>
    private string Variant(string flowId, string version, Func<string, string> edit)
    {
        var json = File.ReadAllText(Definition(flowId))
            .Replace($"\"tamma:flowVersion\": \"{SampleFlows.Version}\"", $"\"tamma:flowVersion\": \"{version}\"");
        var dir = Path.Combine(_tmp, "definitions", flowId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, version + ".json");
        File.WriteAllText(path, edit(json));
        return path;
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_tmp, name);
        File.WriteAllText(path, text);
        return path;
    }

}
