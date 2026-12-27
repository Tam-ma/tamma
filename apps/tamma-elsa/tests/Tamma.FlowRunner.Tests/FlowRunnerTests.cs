using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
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

    private static string PinnedCodedDefinition(
        string templateName,
        string flowId,
        string flowVersion = "1.0.0",
        Dictionary<string, string>? reqFlows = null,
        string[]? pools = null,
        int? minEngine = null)
    {
        var node = BrainFlowDeliveryAudit.CloneKnownTemplate(templateName);
        node["definitionId"] = flowId;
        node["name"] = flowId;
        node["version"] = 1;
        var requires = new JsonObject { ["engine"] = $">={minEngine ?? BrainEngine.ApiVersion}" };
        if (reqFlows is { Count: > 0 })
        {
            var map = new JsonObject();
            foreach (var (k, v) in reqFlows) map[k] = v;
            requires["flows"] = map;
        }
        node["requires"] = requires;
        node["customProperties"] = new JsonObject
        {
            [BrainFlowKeys.FlowVersion] = flowVersion,
            [BrainFlowKeys.Pools] = new JsonArray((pools ?? new[] { "desktop", "saas" }).Select(p => (JsonNode)p).ToArray()),
        };
        return node.ToJsonString();
    }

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

    private static void WriteValidPrompt(string repoRoot, string role, string action, string bodyText = "Follow the instructions.")
    {
        var dir = Path.Combine(repoRoot, "prompts", role);
        Directory.CreateDirectory(dir);
        var sysPath = Path.Combine(dir, "_system.md");
        if (!File.Exists(sysPath))
            File.WriteAllText(sysPath, $"---\nrole: {role}\n---\nSystem prompt for {role}.\n");
        File.WriteAllText(Path.Combine(dir, $"{action}.md"), $"---\nrole: {role}\naction: {action}\n---\n{bodyText}\n");
    }

    [Test]
    public async Task Delivers_changes_prints_deterministic_json_through_children_and_checks_unknowns_and_missing_children()
    {
        var flowsDir = Path.Combine(_tmp, "dc-flows", "brain");

        PutFlow(flowsDir, "leaf-edit", "1.0.0", MakeCatalogDefinition("leaf-edit", "1.0.0", new CatalogFlowSpec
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
                new() { StageId = "run_leaf", Title = "Run leaf", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "leaf-edit", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["leaf-edit"] = "1.0.0" }, asSubflow: true, minEngine: 10));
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
                new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep", "glob", "web_search" } },
            },
        }));

        BrainFlowSubflows.Check(BrainFlowCatalog.LoadDirectory(flowsDir)).Refused.Should().BeEmpty();

        var (code1, out1, err1) = await RunAsync("delivers-changes", "--flows", flowsDir);
        var (code2, out2, err2) = await RunAsync("delivers-changes", "--flows", flowsDir);
        code1.Should().Be(Program.ExitOk, err1);
        code2.Should().Be(Program.ExitOk, err2);
        err1.Should().BeEmpty();
        out1.Should().Be(out2, "two runs must produce identical deterministic output");

        var doc = JsonNode.Parse(out1)!.AsObject();
        var flows = doc["flows"]!.AsArray().OfType<JsonObject>().ToDictionary(o => o["id"]!.GetValue<string>(), StringComparer.Ordinal);
        flows["reader-only"]["can_change_files"]!.GetValue<bool>().Should().BeFalse();
        flows["leaf-edit"]["can_change_files"]!.GetValue<bool>().Should().BeTrue();
        flows["top-call"]["can_change_files"]!.GetValue<bool>().Should().BeTrue();
        flows["top-call"]["changes_files"]!.AsArray().Should().Contain(c =>
            c!["stage"]!.GetValue<string>() == "read_step"
            && c["tool"]!.GetValue<string>() == "bash"
            && c["effect"]!.GetValue<string>() == "allows a shell"
            && c["via"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(new[] { "mid-call@1.0.0", "leaf-edit@1.0.0" }));

        // Unknown provider tool -> exit 3 with non-empty JSON on stdout.
        PutFlow(flowsDir, "mystery-flow", "1.0.0", MakeCatalogDefinition("mystery-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "act", Title = "Act", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "totally_unknown_tool" } },
            },
        }));
        var (codeUnk, outUnk, _) = await RunAsync("delivers-changes", "--flows", flowsDir);
        codeUnk.Should().Be(Program.ExitUnknown);
        outUnk.Should().NotBeEmpty();
        var unkFlows = JsonNode.Parse(outUnk)!["flows"]!.AsArray().OfType<JsonObject>().ToDictionary(o => o["id"]!.GetValue<string>(), StringComparer.Ordinal);
        unkFlows["mystery-flow"]["unknown"]!.AsArray().Should().Contain(u =>
            u!["stage"]!.GetValue<string>() == "act" && u["tool"]!.GetValue<string>() == "totally_unknown_tool");

        // Missing child -> exit 1 with empty stdout.
        var missingDir = Path.Combine(_tmp, "dc-missing", "brain");
        PutFlow(missingDir, "orphan", "1.0.0", MakeCatalogDefinition("orphan", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_missing", Title = "Call", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "no-such-child", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["no-such-child"] = "1.0.0" }, minEngine: 10));
        var (codeMiss, outMiss, errMiss) = await RunAsync("delivers-changes", "--flows", missingDir);
        codeMiss.Should().Be(Program.ExitFailed);
        outMiss.Should().BeEmpty();
        errMiss.Should().Contain("no-such-child");
    }

    [Test]
    public async Task Delivers_changes_exits_2_on_invalid_definitions_utf8_lock_prompts_symlinks_and_overlapping_baseline()
    {
        // Empty folder -> exit 2, empty stdout.
        var emptyDir = Path.Combine(_tmp, "empty-flows", "brain");
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(Path.Combine(_tmp, "empty-flows", "subflows"));
        File.WriteAllText(Path.Combine(_tmp, "empty-flows", "subflows", "lock.json"), """{"calls":{}}""");
        var (cEmpty, oEmpty, eEmpty) = await RunAsync("delivers-changes", "--flows", emptyDir);
        cEmpty.Should().Be(Program.ExitUsage);
        oEmpty.Should().BeEmpty();
        eEmpty.Should().Contain("no flow definitions");

        // Invalid UTF-8 in definition -> exit 2, empty stdout.
        var badUtf8Root = Path.Combine(_tmp, "bad-utf8");
        var badUtf8Brain = Path.Combine(badUtf8Root, "brain");
        Directory.CreateDirectory(Path.Combine(badUtf8Root, "subflows"));
        File.WriteAllText(Path.Combine(badUtf8Root, "subflows", "lock.json"), """{"calls":{}}""");
        Directory.CreateDirectory(Path.Combine(badUtf8Brain, "bad"));
        File.WriteAllBytes(Path.Combine(badUtf8Brain, "bad", "1.0.0.json"), new byte[] { 0xFF, 0xFE, 0x7B, 0x7D });
        var (cUtf8, oUtf8, _) = await RunAsync("delivers-changes", "--flows", badUtf8Brain);
        cUtf8.Should().Be(Program.ExitUsage);
        oUtf8.Should().BeEmpty();

        // Missing lock.json must exit 2 BEFORE graph errors (exit 1).
        var noLockRoot = Path.Combine(_tmp, "no-lock");
        var noLockBrain = Path.Combine(noLockRoot, "brain");
        PutFlow(noLockBrain, "orphan", "1.0.0", MakeCatalogDefinition("orphan", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "missing", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["missing"] = "1.0.0" }, minEngine: 10), ensureLock: false);
        var (cNoLock, oNoLock, eNoLock) = await RunAsync("delivers-changes", "--flows", noLockBrain);
        cNoLock.Should().Be(Program.ExitUsage);
        oNoLock.Should().BeEmpty();
        eNoLock.Should().Contain("lock.json");

        // Malformed lock.json (non-semver pin) -> exit 2, empty stdout.
        var badPinRoot = Path.Combine(_tmp, "bad-pin");
        PutFlow(Path.Combine(badPinRoot, "brain"), "clean", "1.0.0", MakeCatalogDefinition("clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }), ensureLock: false);
        Directory.CreateDirectory(Path.Combine(badPinRoot, "subflows"));
        File.WriteAllText(Path.Combine(badPinRoot, "subflows", "lock.json"), """{"calls":{"brain/clean/1.0.0.json":{"x":"^1.0.0"}}}""");
        var (cPin, oPin, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(badPinRoot, "brain"));
        cPin.Should().Be(Program.ExitUsage);
        oPin.Should().BeEmpty();

        // Prompts: missing front matter ("hello"), empty body after standalone heading, >64KiB single prompt, and >128KiB combined step prompt -> all exit 2, empty stdout.
        static string PromptFlowJson() => MakeCatalogDefinition("prompted", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "s",
                    Title = "S",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    Brief = new CatalogText("Read files.", null),
                    Prompt = new CatalogStagePrompt { Role = "developer", Action = "scan" },
                    AllowedTools = new() { "read" },
                },
            },
        }, minEngine: 13);

        var noFmRoot = Path.Combine(_tmp, "prompt-no-fm");
        PutFlow(Path.Combine(noFmRoot, "brain"), "prompted", "1.0.0", PromptFlowJson());
        Directory.CreateDirectory(Path.Combine(noFmRoot, "prompts", "developer"));
        File.WriteAllText(Path.Combine(noFmRoot, "prompts", "developer", "_system.md"), "---\nrole: developer\n---\nSystem.\n");
        File.WriteAllText(Path.Combine(noFmRoot, "prompts", "developer", "scan.md"), "hello");
        var (cNoFm, oNoFm, eNoFm) = await RunAsync("delivers-changes", "--flows", Path.Combine(noFmRoot, "brain"));
        cNoFm.Should().Be(Program.ExitUsage);
        oNoFm.Should().BeEmpty();
        eNoFm.Should().Contain("prompt");

        var emptyBodyRoot = Path.Combine(_tmp, "prompt-empty-body");
        PutFlow(Path.Combine(emptyBodyRoot, "brain"), "prompted", "1.0.0", PromptFlowJson());
        Directory.CreateDirectory(Path.Combine(emptyBodyRoot, "prompts", "developer"));
        File.WriteAllText(Path.Combine(emptyBodyRoot, "prompts", "developer", "_system.md"), "---\nrole: developer\n---\nSystem.\n");
        File.WriteAllText(Path.Combine(emptyBodyRoot, "prompts", "developer", "scan.md"), "---\nrole: developer\n---\n\n## Standalone input and reply\nOnly standalone.\n");
        var (cEmptyBody, oEmptyBody, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(emptyBodyRoot, "brain"));
        cEmptyBody.Should().Be(Program.ExitUsage);
        oEmptyBody.Should().BeEmpty();

        var hugePromptRoot = Path.Combine(_tmp, "prompt-too-large");
        PutFlow(Path.Combine(hugePromptRoot, "brain"), "prompted", "1.0.0", PromptFlowJson());
        WriteValidPrompt(hugePromptRoot, "developer", "scan", new string('a', BrainPrompts.MaxTextBytes + 10));
        var (cHuge, oHuge, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(hugePromptRoot, "brain"));
        cHuge.Should().Be(Program.ExitUsage);
        oHuge.Should().BeEmpty();

        var hugeStepRoot = Path.Combine(_tmp, "prompt-step-too-large");
        var bigBriefSpec = MakeCatalogDefinition("prompted", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "s",
                    Title = "S",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    Brief = new CatalogText(new string('b', 4000), null),
                    Prompt = new CatalogStagePrompt { Role = "developer", Action = "scan" },
                    AllowedTools = new() { "read" },
                },
            },
        }, minEngine: 13);
        PutFlow(Path.Combine(hugeStepRoot, "brain"), "prompted", "1.0.0", bigBriefSpec);
        Directory.CreateDirectory(Path.Combine(hugeStepRoot, "prompts", "developer"));
        File.WriteAllText(Path.Combine(hugeStepRoot, "prompts", "developer", "_system.md"), "---\nrole: developer\n---\n" + new string('s', 65000));
        File.WriteAllText(Path.Combine(hugeStepRoot, "prompts", "developer", "scan.md"), "---\nrole: developer\n---\n" + new string('a', 65000));
        var (cBigStep, oBigStep, eBigStep) = await RunAsync("delivers-changes", "--flows", Path.Combine(hugeStepRoot, "brain"));
        cBigStep.Should().Be(Program.ExitUsage);
        oBigStep.Should().BeEmpty();
        eBigStep.Should().Contain("combined prompt exceeds");

        // Overlapping baseline paths & symlinks -> exit 2, empty stdout.
        var repo = Path.Combine(_tmp, "overlap-repo");
        PutFlow(Path.Combine(repo, "brain"), "clean", "1.0.0", MakeCatalogDefinition("clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }));
        File.WriteAllText(Path.Combine(repo, "enabled.json"), """{"brain":{"clean":true}}""");

        var (cSame, oSame, eSame) = await RunAsync("delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", repo);
        cSame.Should().Be(Program.ExitUsage);
        oSame.Should().BeEmpty();
        eSame.Should().Contain("separate");

        var (cParent, oParent, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", _tmp);
        cParent.Should().Be(Program.ExitUsage);
        oParent.Should().BeEmpty();

        var symlinkAlias = Path.Combine(_tmp, "overlap-link");
        Directory.CreateSymbolicLink(symlinkAlias, repo);
        var (cLink, oLink, _) = await RunAsync("delivers-changes", "--flows", Path.Combine(repo, "brain"), "--enabled", Path.Combine(repo, "enabled.json"), "--baseline", symlinkAlias);
        cLink.Should().Be(Program.ExitUsage);
        oLink.Should().BeEmpty();
    }

    [Test]
    public async Task Delivers_changes_reports_file_changing_stages_in_stderr_and_json()
    {
        var root = Path.Combine(_tmp, "file-changing-stages");
        var brain = Path.Combine(root, "brain");

        PutFlow(brain, "shell-read", "1.0.0", MakeCatalogDefinition("shell-read", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "inspect", Title = "Inspect", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "git_read" } },
            },
        }));
        PutFlow(brain, "proof-gate", "1.0.0", MakeCatalogDefinition("proof-gate", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "verify", Title = "Verify", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" }, ProofKind = CatalogProofKinds.TestsPassed },
            },
        }));
        PutFlow(brain, "finally-commit", "1.0.0", MakeCatalogDefinition("finally-commit", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "edit_step", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
                new() { StageId = "final_commit", Title = "Commit", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Finally = true, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
            },
        }));
        PutFlow(brain, "only-sync-turn", "1.0.0", MakeCatalogDefinition("only-sync-turn", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = DesktopCyclePolicy.Sync, Title = "Sync", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
            },
        }));
        PutFlow(brain, "child-esc", "1.0.0", MakeCatalogDefinition("child-esc", "1.0.0", new CatalogFlowSpec
        {
            Outcomes = new() { ["missing"] = "escalate" },
            Stages = new()
            {
                new()
                {
                    StageId = "edit_step",
                    Title = "Edit",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read", "edit" },
                    Result = new() { "ready", "missing" },
                    Routes = new()
                    {
                        ["ready"] = CatalogRoute.Of(CatalogRouteKind.Next),
                        ["missing"] = new CatalogRoute { Kind = CatalogRouteKind.End, Target = "missing" },
                    },
                },
                new() { StageId = "commit_step", Title = "Commit", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
            },
        }, asSubflow: true, minEngine: 10));
        PutFlow(brain, "parent-esc", "1.0.0", MakeCatalogDefinition("parent-esc", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new()
                {
                    StageId = "run_child",
                    Title = "Run child",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    SubFlow = new() { WorkflowId = "child-esc", Version = "1.0.0" },
                    Routes = new()
                    {
                        ["completed"] = CatalogRoute.Of(CatalogRouteKind.Next),
                        ["missing"] = CatalogRoute.Of(CatalogRouteKind.Next),
                        ["escalated"] = CatalogRoute.Of(CatalogRouteKind.Escalate),
                        ["halted"] = CatalogRoute.Of(CatalogRouteKind.Halt),
                    },
                },
                new() { StageId = "report", Title = "Report", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
            },
        }, new() { ["child-esc"] = "1.0.0" }, minEngine: 10));
        PutFlow(brain, "clean-reader", "1.0.0", MakeCatalogDefinition("clean-reader", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep", "glob", "web_search" } },
            },
        }));

        foreach (var target in new[] { "shell-read", "proof-gate", "finally-commit", "only-sync-turn", "parent-esc" })
        {
            var enPath = Path.Combine(root, $"en-{target}.json");
            File.WriteAllText(enPath, new JsonObject
            {
                ["brain"] = new JsonObject
                {
                    ["shell-read"] = target == "shell-read",
                    ["proof-gate"] = target == "proof-gate",
                    ["finally-commit"] = target == "finally-commit",
                    ["only-sync-turn"] = target == "only-sync-turn",
                    ["child-esc"] = false,
                    ["parent-esc"] = target == "parent-esc",
                    ["clean-reader"] = true,
                },
            }.ToJsonString());

            var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
            code.Should().Be(Program.ExitRefused, $"flow '{target}' must be refused with exit 4");
            output.Should().NotBeEmpty();
            err.Should().Contain(target);
            err.Should().Contain(BrainFlowDeliveryAudit.MissingCapabilityMessage);

            var refused = JsonNode.Parse(output)!["refused"]!.AsArray().OfType<JsonObject>().ToList();
            refused.Should().ContainSingle(r => r["id"]!.GetValue<string>() == target);
            refused[0]["message"]!.GetValue<string>().Should().Be(BrainFlowDeliveryAudit.MissingCapabilityMessage);
            refused[0]["blocking"]!.GetValue<bool>().Should().BeTrue();
        }

        var enShell = Path.Combine(root, "en-shell-read.json");
        var (_, outShell, errShell) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enShell);
        errShell.Should().Contain("stage inspect uses 'git_read', which allows a shell");
        JsonNode.Parse(outShell)!["refused"]![0]!["changes_files"]![0]!["effect"]!.GetValue<string>().Should().Be("allows a shell");

        var enParent = Path.Combine(root, "en-parent-esc.json");
        var (_, _, errParent) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enParent);
        errParent.Should().Contain("via started flow child-esc@1.0.0");
        errParent.Should().Contain("can edit files");

        var enClean = Path.Combine(root, "en-clean.json");
        File.WriteAllText(enClean, """{"brain":{"shell-read":false,"proof-gate":false,"finally-commit":false,"only-sync-turn":false,"child-esc":false,"parent-esc":false,"clean-reader":true}}""");
        var (cClean, oClean, eClean) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enClean);
        cClean.Should().Be(Program.ExitOk, eClean);
        oClean.Should().NotBeEmpty();
        eClean.Should().BeEmpty();
    }

    [Test]
    public async Task Delivers_changes_reports_unrecognized_coded_modes_and_activities()
    {
        var root = Path.Combine(_tmp, "coded-cli");
        var brain = Path.Combine(root, "brain");

        var cycleNode = JsonNode.Parse(PinnedCodedDefinition("desktop-issue-cycle@1.0.0", "desktop-issue-cycle", "1.0.0",
            reqFlows: new() { ["desktop-coding"] = "^1.0.0", ["desktop-subtask"] = "^1.0.0" }))!.AsObject();
        foreach (var act in cycleNode["root"]!["activities"]!.AsArray().OfType<JsonObject>())
        {
            if (act["type"]?.GetValue<string>() == "Tamma.BrainCell.DesktopCycleInitActivity")
            {
                act["isChild"] = new JsonObject
                {
                    ["typeName"] = "Boolean",
                    ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = true },
                };
            }
        }
        PutFlow(brain, "desktop-issue-cycle", "1.0.0", cycleNode.ToJsonString());
        PutFlow(brain, "desktop-coding", "1.0.0", PinnedCodedDefinition("desktop-coding@1.0.0", "desktop-coding", "1.0.0"));
        PutFlow(brain, "desktop-subtask", "1.0.0", PinnedCodedDefinition("desktop-subtask@1.0.0", "desktop-subtask", "1.0.0"));

        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"desktop-issue-cycle":true,"desktop-coding":false,"desktop-subtask":false}}""");
        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitUnknown);
        output.Should().NotBeEmpty();
        err.Should().Contain("UNKNOWN desktop-issue-cycle@1.0.0");
        err.Should().Contain("unrecognized_template:");
        err.Should().Contain(BrainFlowDeliveryAudit.MissingCapabilityMessage);
    }

    [Test]
    public async Task Delivers_changes_conservative_baseline_rules_a_b_c_d_and_unknown_blocking()
    {
        var baseDir = Path.Combine(_tmp, "base-abcd");
        var researchV1 = MakeCatalogDefinition("research", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "gather",
                    Title = "Gather",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    Brief = new CatalogText("Gather facts.", null),
                    Prompt = new CatalogStagePrompt { Role = "developer", Action = "gather" },
                    AllowedTools = new() { "read", "git_read" },
                },
            },
        }, minEngine: 13);
        var researchV11Clean = MakeCatalogDefinition("research", "1.1.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
            },
        });
        var childV1 = MakeCatalogDefinition("child-helper", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "work", Title = "Work", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
            },
        }, asSubflow: true);
        var parentV1 = MakeCatalogDefinition("parent-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_child", Title = "Call", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-helper", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child-helper"] = "1.0.0" }, minEngine: 10);
        var unkV1 = MakeCatalogDefinition("ops-flow", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "check", Title = "Check", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } },
            },
        });
        var offFlowV1 = MakeCatalogDefinition("off-editor", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
            },
        });

        void PopulateRepo(string root, bool includeV11 = true, bool addV12Clean = false, string promptBody = "Gather facts v1.",
            bool offEditorOn = false, bool childOn = false, string? overrideChild = null, bool changeOps = false)
        {
            var brain = Path.Combine(root, "brain");
            PutFlow(brain, "research", "1.0.0", researchV1);
            if (includeV11) PutFlow(brain, "research", "1.1.0", researchV11Clean);
            if (addV12Clean)
            {
                PutFlow(brain, "research", "1.2.0", MakeCatalogDefinition("research", "1.2.0", new CatalogFlowSpec
                {
                    Stages = new() { new() { StageId = "scan", Title = "Scan", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep" } } },
                }));
            }
            PutFlow(brain, "child-helper", "1.0.0", overrideChild ?? childV1);
            PutFlow(brain, "parent-flow", "1.0.0", parentV1);
            PutFlow(brain, "ops-flow", "1.0.0", changeOps
                ? MakeCatalogDefinition("ops-flow", "1.0.0", new CatalogFlowSpec
                {
                    Stages = new() { new() { StageId = "check", Title = "Changed", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } } },
                })
                : unkV1);
            PutFlow(brain, "off-editor", "1.0.0", offFlowV1);
            WriteValidPrompt(root, "developer", "gather", promptBody);
            File.WriteAllText(Path.Combine(root, "enabled.json"), new JsonObject
            {
                ["brain"] = new JsonObject
                {
                    ["research"] = true,
                    ["child-helper"] = childOn,
                    ["parent-flow"] = true,
                    ["ops-flow"] = true,
                    ["off-editor"] = offEditorOn,
                },
            }.ToJsonString());
        }

        PopulateRepo(baseDir);

        // 1. Identical head (including existing failing + existing unknown) -> exit 0, all non-blocking.
        var headSame = Path.Combine(_tmp, "head-same");
        PopulateRepo(headSame);
        var (cSame, oSame, eSame) = await RunAsync("delivers-changes", "--flows", Path.Combine(headSame, "brain"), "--enabled", Path.Combine(headSame, "enabled.json"), "--baseline", baseDir);
        cSame.Should().Be(Program.ExitOk, eSame);
        eSame.Should().Contain("FAILING (existing in baseline, non-blocking) research@1.0.0");
        eSame.Should().Contain("UNKNOWN (existing in baseline, non-blocking) ops-flow@1.0.0");
        JsonNode.Parse(oSame)!["refused"]!.AsArray().All(r => r!["blocking"]!.GetValue<bool>() == false).Should().BeTrue();

        // 2. Rule (c) allows ADDING a new clean version next to old failing ones -> exit 0.
        var headAddClean = Path.Combine(_tmp, "head-add-clean");
        PopulateRepo(headAddClean, addV12Clean: true);
        var (cAdd, _, eAdd) = await RunAsync("delivers-changes", "--flows", Path.Combine(headAddClean, "brain"), "--enabled", Path.Combine(headAddClean, "enabled.json"), "--baseline", baseDir);
        cAdd.Should().Be(Program.ExitOk, eAdd);

        // 3. Rule (c): REMOVING baseline version 1.1.0 blocks with "version 1.1.0 was removed" -> exit 4.
        var headRemoved = Path.Combine(_tmp, "head-removed-v11");
        PopulateRepo(headRemoved, includeV11: false);
        var (cRem, oRem, eRem) = await RunAsync("delivers-changes", "--flows", Path.Combine(headRemoved, "brain"), "--enabled", Path.Combine(headRemoved, "enabled.json"), "--baseline", baseDir);
        cRem.Should().Be(Program.ExitRefused);
        eRem.Should().Contain("version 1.1.0 was removed");
        var resEntry = JsonNode.Parse(oRem)!["refused"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]!.GetValue<string>() == "research");
        resEntry["blocking"]!.GetValue<bool>().Should().BeTrue();
        resEntry["baseline_changes"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Contain("version 1.1.0 was removed");

        // 4. Rule (b): prompt change -> blocks with exit 4 and names the prompt.
        var headPrompt = Path.Combine(_tmp, "head-prompt-chg");
        PopulateRepo(headPrompt, promptBody: "Gather facts v2.");
        var (cPrompt, _, ePrompt) = await RunAsync("delivers-changes", "--flows", Path.Combine(headPrompt, "brain"), "--enabled", Path.Combine(headPrompt, "enabled.json"), "--baseline", baseDir);
        cPrompt.Should().Be(Program.ExitRefused);
        ePrompt.Should().Contain("prompt 'developer/gather' changed");

        // 5. Rule (a): flow switched from off to on -> blocks with exit 4.
        var headSwitched = Path.Combine(_tmp, "head-switched-on");
        PopulateRepo(headSwitched, offEditorOn: true);
        var (cSw, _, eSw) = await RunAsync("delivers-changes", "--flows", Path.Combine(headSwitched, "brain"), "--enabled", Path.Combine(headSwitched, "enabled.json"), "--baseline", baseDir);
        cSw.Should().Be(Program.ExitRefused);
        eSw.Should().Contain("flow 'off-editor' was not enabled in baseline");

        // 6. Rule (d): started child switched from off to on -> blocks parent too (exit 4).
        var headChildOn = Path.Combine(_tmp, "head-child-on");
        PopulateRepo(headChildOn, childOn: true);
        var (cChildOn, oChildOn, eChildOn) = await RunAsync("delivers-changes", "--flows", Path.Combine(headChildOn, "brain"), "--enabled", Path.Combine(headChildOn, "enabled.json"), "--baseline", baseDir);
        cChildOn.Should().Be(Program.ExitRefused);
        eChildOn.Should().Contain("started flow 'child-helper' was switched on");
        JsonNode.Parse(oChildOn)!["refused"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]!.GetValue<string>() == "parent-flow")["blocking"]!.GetValue<bool>().Should().BeTrue();

        // 7. Rule (d): unchanged parent whose started child changed -> blocks with exit 4.
        var headChildChg = Path.Combine(_tmp, "head-child-chg");
        PopulateRepo(headChildChg, overrideChild: MakeCatalogDefinition("child-helper", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "work", Title = "Work v2", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }, asSubflow: true));
        var (cChildChg, _, eChildChg) = await RunAsync("delivers-changes", "--flows", Path.Combine(headChildChg, "brain"), "--enabled", Path.Combine(headChildChg, "enabled.json"), "--baseline", baseDir);
        cChildChg.Should().Be(Program.ExitRefused);
        eChildChg.Should().Contain("started flow 'child-helper' version 1.0.0 definition changed");

        // 8. Changed unknown flow -> blocks with exit 3.
        var headOpsChg = Path.Combine(_tmp, "head-ops-chg");
        PopulateRepo(headOpsChg, changeOps: true);
        var (cOps, _, eOps) = await RunAsync("delivers-changes", "--flows", Path.Combine(headOpsChg, "brain"), "--enabled", Path.Combine(headOpsChg, "enabled.json"), "--baseline", baseDir);
        cOps.Should().Be(Program.ExitUnknown);
        eOps.Should().Contain("UNKNOWN ops-flow@1.0.0");
        eOps.Should().Contain("version 1.0.0 definition changed");
    }

    [Test]
    public async Task Delivers_changes_baseline_rule_e_blocks_added_version_when_baseline_not_uniform()
    {
        var editSpec = new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        };
        var cleanSpec = new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        };

        // Example 1: baseline has 1.0.0 (failing, desktop) + 2.0.0 (only_for_flows: true, desktop).
        // Adding clean 3.0.0 (directly startable, desktop) must block under rule (e).
        var baseClosed = Path.Combine(_tmp, "e-closed-base");
        var headClosed = Path.Combine(_tmp, "e-closed-head");
        foreach (var root in new[] { baseClosed, headClosed })
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "reopen-subflow", "1.0.0", MakeCatalogDefinition("reopen-subflow", "1.0.0", editSpec, pools: new[] { "desktop" }));
            PutFlow(b, "reopen-subflow", "2.0.0", MakeCatalogDefinition("reopen-subflow", "2.0.0", cleanSpec, asSubflow: true, pools: new[] { "desktop" }));
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"reopen-subflow":true}}""");
        }
        PutFlow(Path.Combine(headClosed, "brain"), "reopen-subflow", "3.0.0",
            MakeCatalogDefinition("reopen-subflow", "3.0.0", cleanSpec, pools: new[] { "desktop" }));

        var (cClosed, oClosed, eClosed) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headClosed, "brain"),
            "--enabled", Path.Combine(headClosed, "enabled.json"),
            "--baseline", baseClosed);
        cClosed.Should().Be(Program.ExitRefused, eClosed);
        eClosed.Should().Contain("version 3.0.0 was added, and version 2.0.0 was closed for direct starts, so an older version could start again");
        JsonNode.Parse(oClosed)!["refused"]![0]!["baseline_changes"]!.AsArray()
            .Select(x => x!.GetValue<string>())
            .Should().Contain("version 3.0.0 was added, and version 2.0.0 was closed for direct starts, so an older version could start again");

        // Example 2: baseline has 1.0.0 (failing, desktop) + 2.0.0 (saas only).
        // Adding clean 3.0.0 (desktop) must block under rule (e).
        var basePools = Path.Combine(_tmp, "e-pools-base");
        var headPools = Path.Combine(_tmp, "e-pools-head");
        foreach (var root in new[] { basePools, headPools })
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "reopen-pools", "1.0.0", MakeCatalogDefinition("reopen-pools", "1.0.0", editSpec, pools: new[] { "desktop" }));
            PutFlow(b, "reopen-pools", "2.0.0", MakeCatalogDefinition("reopen-pools", "2.0.0", cleanSpec, pools: new[] { "saas" }));
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"reopen-pools":true}}""");
        }
        PutFlow(Path.Combine(headPools, "brain"), "reopen-pools", "3.0.0",
            MakeCatalogDefinition("reopen-pools", "3.0.0", cleanSpec, pools: new[] { "desktop" }));

        var (cPools, oPools, ePools) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headPools, "brain"),
            "--enabled", Path.Combine(headPools, "enabled.json"),
            "--baseline", basePools);
        cPools.Should().Be(Program.ExitRefused, ePools);
        ePools.Should().Contain("version 3.0.0 was added, and baseline versions did not share the same pools (1.0.0: desktop, 2.0.0: saas), so an older version could start again");
        JsonNode.Parse(oPools)!["refused"]![0]!["baseline_changes"]!.AsArray()
            .Select(x => x!.GetValue<string>())
            .Should().Contain("version 3.0.0 was added, and baseline versions did not share the same pools (1.0.0: desktop, 2.0.0: saas), so an older version could start again");

        // Transitive (d) + (e): adding a clean version to a started subflow (only_for_flows in baseline) blocks the unchanged parent.
        var baseTrans = Path.Combine(_tmp, "e-trans-base");
        var headTrans = Path.Combine(_tmp, "e-trans-head");
        var parentSpec = new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_sub", Title = "Call", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child-sub", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        };
        foreach (var root in new[] { baseTrans, headTrans })
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "child-sub", "1.0.0", MakeCatalogDefinition("child-sub", "1.0.0", editSpec, asSubflow: true));
            PutFlow(b, "parent-sub", "1.0.0", MakeCatalogDefinition("parent-sub", "1.0.0", parentSpec, new() { ["child-sub"] = "1.0.0" }, minEngine: 10));
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"parent-sub":true,"child-sub":false}}""");
        }
        PutFlow(Path.Combine(headTrans, "brain"), "child-sub", "1.1.0", MakeCatalogDefinition("child-sub", "1.1.0", cleanSpec, asSubflow: true));

        var (cTrans, _, eTrans) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headTrans, "brain"),
            "--enabled", Path.Combine(headTrans, "enabled.json"),
            "--baseline", baseTrans);
        cTrans.Should().Be(Program.ExitRefused, eTrans);
        eTrans.Should().Contain("started flow 'child-sub' version 1.1.0 was added, and version 1.0.0 was closed for direct starts, so an older version could start again");

        // Uniform baseline (all directly startable, identical pool set): adding a clean version stays exit 0.
        var baseUnif = Path.Combine(_tmp, "e-unif-base");
        var headUnif = Path.Combine(_tmp, "e-unif-head");
        foreach (var root in new[] { baseUnif, headUnif })
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "uniform-flow", "1.0.0", MakeCatalogDefinition("uniform-flow", "1.0.0", editSpec, pools: new[] { "desktop", "saas" }));
            PutFlow(b, "uniform-flow", "1.1.0", MakeCatalogDefinition("uniform-flow", "1.1.0", cleanSpec, pools: new[] { "desktop", "saas" }));
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"uniform-flow":true}}""");
        }
        PutFlow(Path.Combine(headUnif, "brain"), "uniform-flow", "1.2.0",
            MakeCatalogDefinition("uniform-flow", "1.2.0", cleanSpec, pools: new[] { "desktop", "saas" }));

        var (cUnif, _, eUnif) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headUnif, "brain"),
            "--enabled", Path.Combine(headUnif, "enabled.json"),
            "--baseline", baseUnif);
        cUnif.Should().Be(Program.ExitOk, eUnif);
    }

    [Test]
    public async Task Delivers_changes_prints_both_unknown_and_file_change_reasons_on_stderr()
    {
        var root = Path.Combine(_tmp, "both-refused-and-unknown");
        var brain = Path.Combine(root, "brain");
        PutFlow(brain, "both-bad", "1.0.0", MakeCatalogDefinition("both-bad", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "edit_step", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "write", "git_read" } },
                new() { StageId = "mystery_step", Title = "Mystery", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } },
            },
        }));
        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"both-bad":true}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitUnknown);
        output.Should().NotBeEmpty();
        err.Should().Contain("FAILING+UNKNOWN both-bad@1.0.0:");
        err.Should().Contain("unknown: stage mystery_step uses 'cloud_read_nonprod', which is unknown or unsupported");
        err.Should().Contain("changes files:");
        err.Should().Contain("stage edit_step uses 'write', which can edit files");
        err.Should().Contain("stage edit_step uses 'git_read', which allows a shell");
        err.Should().Contain(BrainFlowDeliveryAudit.MissingCapabilityMessage);
    }

    [Test]
    public async Task Delivers_changes_reports_distinct_per_pool_results_for_one_dual_pool_version()
    {
        // ONE version (desktop-coding@1.0.0, pools: desktop + saas) with a refusalRoute to requirement-question@^1.0.0:
        // - requirement-question@1.0.0 runs in desktop+saas and is clean;
        // - requirement-question@1.1.0 runs in desktop ONLY and has an unknown tool (cloud_read_nonprod).
        // Therefore, for that ONE version:
        // - in saas pool: refused for its own file changes, unknown is EMPTY;
        // - in desktop pool: unknown contains cloud_read_nonprod via requirement-question@1.1.0 -> CLI exits 3.
        var root = Path.Combine(_tmp, "one-version-mixed-pool");
        var brain = Path.Combine(root, "brain");

        var codingJson = PinnedCodedDefinition("desktop-coding@2.0.0", "desktop-coding", "2.0.0",
            reqFlows: new() { ["requirement-question"] = "^1.0.0", ["tool-availability"] = "^1.0.0" },
            pools: new[] { "desktop", "saas" });
        PutFlow(brain, "desktop-coding", "2.0.0", codingJson);

        PutFlow(brain, "tool-availability", "1.0.0", MakeCatalogDefinition("tool-availability", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "check", Title = "Check", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop", "saas" }));
        PutFlow(brain, "requirement-question", "1.0.0", MakeCatalogDefinition("requirement-question", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "read_step", Title = "Read", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop", "saas" }));
        PutFlow(brain, "requirement-question", "1.1.0", MakeCatalogDefinition("requirement-question", "1.1.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "probe_cloud", Title = "Probe", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } } },
        }, asSubflow: true, pools: new[] { "desktop" }));

        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"desktop-coding":true,"requirement-question":false,"tool-availability":false}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitUnknown);
        output.Should().NotBeEmpty();
        err.Should().Contain("FAILING+UNKNOWN desktop-coding@2.0.0");
        err.Should().Contain("requirement-question@1.1.0");

        var codingFlow = JsonNode.Parse(output)!["flows"]!.AsArray().OfType<JsonObject>()
            .Single(f => f["id"]!.GetValue<string>() == "desktop-coding");
        var pools = codingFlow["pools"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(p => p["pool"]!.GetValue<string>(), StringComparer.Ordinal);
        pools["saas"]["unknown"]!.AsArray().Should().BeEmpty("saas resolves requirement-question@1.0.0 which is clean");
        pools["desktop"]["unknown"]!.AsArray().Should().Contain(u =>
            u!["tool"]!.GetValue<string>() == "cloud_read_nonprod"
            && u["via"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(new[] { "requirement-question@1.1.0" }));
    }

    [Test]
    public async Task Delivers_changes_markdown_format_is_sorted_and_includes_flows_commit()
    {
        var root = Path.Combine(_tmp, "md-report");
        var brain = Path.Combine(root, "brain");
        PutFlow(brain, "z-clean", "1.0.0", MakeCatalogDefinition("z-clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }));
        PutFlow(brain, "a-edit", "1.0.0", MakeCatalogDefinition("a-edit", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        }));
        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"a-edit":false,"z-clean":true}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath, "--format", "markdown", "--flows-commit", "deadbeef");
        code.Should().Be(Program.ExitOk, err);
        output.Should().Contain("Flows commit: `deadbeef`");
        output.Should().Contain("| a-edit | 1.0.0 | off | refused | e:edit [edit] |");
        output.Should().Contain("| z-clean | 1.0.0 | on | clean | - |");
        output.IndexOf("| a-edit |", StringComparison.Ordinal).Should().BeLessThan(output.IndexOf("| z-clean |", StringComparison.Ordinal));
    }

    [Test]
    public async Task Delivers_changes_checks_graph_errors_enabled_validation_raw_bytes_next_flow_and_clean_coded_flows()
    {
        // 1. Cycle -> exit 1, empty stdout.
        var cycDir = Path.Combine(_tmp, "g-cycle", "brain");
        PutFlow(cycDir, "ca", "1.0.0", MakeCatalogDefinition("ca", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "cb", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["cb"] = "1.0.0" }, asSubflow: true, minEngine: 10));
        PutFlow(cycDir, "cb", "1.0.0", MakeCatalogDefinition("cb", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "ca", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["ca"] = "1.0.0" }, asSubflow: true, minEngine: 10));
        var (cCyc, oCyc, eCyc) = await RunAsync("delivers-changes", "--flows", cycDir);
        cCyc.Should().Be(Program.ExitFailed);
        oCyc.Should().BeEmpty();
        eCyc.Should().Contain("cycle");

        // 2. Pool mismatch & unused requires.flows -> exit 1, empty stdout.
        var pmDir = Path.Combine(_tmp, "g-pool", "brain");
        PutFlow(pmDir, "dc", "1.0.0", MakeCatalogDefinition("dc", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop" }));
        PutFlow(pmDir, "bp", "1.0.0", MakeCatalogDefinition("bp", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "s", Title = "S", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "dc", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["dc"] = "1.0.0" }, minEngine: 10, pools: new[] { "desktop", "saas" }));
        var (cPm, oPm, _) = await RunAsync("delivers-changes", "--flows", pmDir);
        cPm.Should().Be(Program.ExitFailed);
        oPm.Should().BeEmpty();

        // 3. Invalid --enabled (unknown section, unknown flow id, non-boolean, duplicate key) -> exit 2, empty stdout.
        var enRoot = Path.Combine(_tmp, "g-en");
        var enBrain = Path.Combine(enRoot, "brain");
        PutFlow(enBrain, "ok", "1.0.0", MakeCatalogDefinition("ok", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }));
        foreach (var badJson in new[]
        {
            """{"other":{"ok":true}}""",
            """{"brain":{"no-such":true}}""",
            """{"brain":{"ok":"yes"}}""",
            """{"brain":{"ok":true,"ok":false}}""",
        })
        {
            var p = Path.Combine(enRoot, $"bad-{Guid.NewGuid():N}.json");
            File.WriteAllText(p, badJson);
            var (cBad, oBad, _) = await RunAsync("delivers-changes", "--flows", enBrain, "--enabled", p);
            cBad.Should().Be(Program.ExitUsage, badJson);
            oBad.Should().BeEmpty();
        }

        // 4. CRLF raw-byte change blocks against baseline, while offered-only next_flow pin change does NOT block.
        var baseNf = Path.Combine(_tmp, "nf-base");
        var headCrlf = Path.Combine(_tmp, "nf-crlf");
        var headOfferPin = Path.Combine(_tmp, "nf-pin");
        var offerV1 = MakeCatalogDefinition("offered", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        });
        var offerV2 = MakeCatalogDefinition("offered", "1.1.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
        });
        var mainEditWithOffer = MakeCatalogDefinition("main-edit", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "work",
                    Title = "Work",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read", "edit" },
                    Routes = new() { ["pass"] = new CatalogRoute { Kind = CatalogRouteKind.End, Target = "completed", NextFlow = "offered" } },
                },
            },
        }, new() { ["offered"] = "^1.0.0" }, minEngine: 16);

        void SetupOfferRepo(string root, string mainText, string offerPin)
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "offered", "1.0.0", offerV1, ensureLock: false);
            PutFlow(b, "offered", "1.1.0", offerV2, ensureLock: false);
            PutFlow(b, "main-edit", "1.0.0", mainText, ensureLock: false);
            Directory.CreateDirectory(Path.Combine(root, "subflows"));
            File.WriteAllText(Path.Combine(root, "subflows", "lock.json"), new JsonObject
            {
                ["calls"] = new JsonObject
                {
                    ["brain/main-edit/1.0.0.json"] = new JsonObject { ["offered"] = offerPin },
                },
            }.ToJsonString());
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"main-edit":true,"offered":false}}""");
        }

        var lfText = mainEditWithOffer.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        var crlfText = lfText.Replace("\n", "\r\n", StringComparison.Ordinal);
        SetupOfferRepo(baseNf, lfText, "1.0.0");
        SetupOfferRepo(headCrlf, crlfText, "1.0.0");
        SetupOfferRepo(headOfferPin, lfText, "1.1.0");

        var (cCrlf, _, eCrlf) = await RunAsync("delivers-changes", "--flows", Path.Combine(headCrlf, "brain"), "--enabled", Path.Combine(headCrlf, "enabled.json"), "--baseline", baseNf);
        cCrlf.Should().Be(Program.ExitRefused, "CRLF change alters raw definition bytes");
        eCrlf.Should().Contain("version 1.0.0 definition changed");

        var (cOfferPin, _, eOfferPin) = await RunAsync("delivers-changes", "--flows", Path.Combine(headOfferPin, "brain"), "--enabled", Path.Combine(headOfferPin, "enabled.json"), "--baseline", baseNf);
        cOfferPin.Should().Be(Program.ExitOk, $"changing an offered-only next_flow pin must not block; stderr={eOfferPin}");

        // 5. Verified clean coded flows (desktop-requirements, desktop-triage) pass with exit 0,
        //    while adding an extra activity to desktop-requirements exits 3.
        var codedRoot = Path.Combine(_tmp, "coded-clean");
        var codedBrain = Path.Combine(codedRoot, "brain");
        PutFlow(codedBrain, "desktop-requirements", "1.0.0", PinnedCodedDefinition("desktop-requirements@1.0.0", "desktop-requirements", "1.0.0"));
        PutFlow(codedBrain, "desktop-triage", "1.0.0", PinnedCodedDefinition("desktop-triage@1.0.0", "desktop-triage", "1.0.0"));
        File.WriteAllText(Path.Combine(codedRoot, "enabled.json"), """{"brain":{"desktop-requirements":true,"desktop-triage":true}}""");
        var (cCleanCoded, _, eCleanCoded) = await RunAsync("delivers-changes", "--flows", codedBrain, "--enabled", Path.Combine(codedRoot, "enabled.json"));
        cCleanCoded.Should().Be(Program.ExitOk, eCleanCoded);

        var modifiedReq = JsonNode.Parse(PinnedCodedDefinition("desktop-requirements@1.0.0", "desktop-requirements", "1.0.0"))!.AsObject();
        modifiedReq["root"]!["activities"]!.AsArray().Add(new JsonObject { ["id"] = "extra", ["type"] = "Tamma.BrainCell.DesktopCodingFinishActivity", ["version"] = 1 });
        PutFlow(codedBrain, "desktop-requirements", "1.0.0", modifiedReq.ToJsonString());
        var (cModifiedReq, oModifiedReq, eModifiedReq) = await RunAsync("delivers-changes", "--flows", codedBrain, "--enabled", Path.Combine(codedRoot, "enabled.json"));
        cModifiedReq.Should().Be(Program.ExitUnknown, eModifiedReq);
        oModifiedReq.Should().NotBeEmpty();
        eModifiedReq.Should().Contain("UNKNOWN desktop-requirements@1.0.0").And.Contain("unrecognized_template:");
    }

    [Test]
    public async Task Delivers_changes_point1_empty_call_list_sync_stage_is_refused_without_other_editing_stage()
    {
        var root = Path.Combine(_tmp, "p1-empty-sync");
        var brain = Path.Combine(root, "brain");
        PutFlow(brain, "only-sync", "1.0.0", MakeCatalogDefinition("only-sync", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = DesktopCyclePolicy.Sync, Title = "Sync", Role = "developer", Kind = CatalogStageKinds.Bookkeeping },
            },
        }));
        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"only-sync":true}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitRefused, $"bookkeeping sync stage with empty exact_calls must be refused; stderr={err}");
        output.Should().NotBeEmpty();
        err.Should().Contain("FAILING only-sync@1.0.0").And.Contain("stage sync uses 'sync'");
    }

    [Test]
    public async Task Delivers_changes_point2_rewired_wait_stepJson_literal_and_shape_changes_exit_3()
    {
        var cleanBase = MakeCatalogDefinition("rewired-catalog", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "read_only", Title = "Read", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
            },
        });

        // 1. Input binding mutation: replace WaitForDesktopStepActivity.stepJson variable ref with a literal editing step.
        var inputMut = JsonNode.Parse(cleanBase)!.AsObject();
        foreach (var act in inputMut["root"]!["activities"]!.AsArray().OfType<JsonObject>())
        {
            if (act["type"]?.GetValue<string>() == "Tamma.BrainCell.WaitForDesktopStepActivity")
            {
                act["stepJson"] = new JsonObject
                {
                    ["typeName"] = "String",
                    ["expression"] = new JsonObject
                    {
                        ["type"] = "Literal",
                        ["value"] = """{"stage_id":"read_only","role":"developer","recommended_tier":"balanced","brief":"edit","exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","edit"]}]}""",
                    },
                };
            }
        }

        // 2. Connection mutation: redirect Prepare -> Finish instead of Prepare -> Step.
        var connMut = JsonNode.Parse(cleanBase)!.AsObject();
        connMut["root"]!["connections"]!.AsArray()[1]!["target"]!["activity"] = "Finish";

        // 3. Activity type mutation: swap Elsa.Finish for Elsa.WriteLine.
        var actTypeMut = JsonNode.Parse(cleanBase)!.AsObject();
        actTypeMut["root"]!["activities"]!.AsArray().OfType<JsonObject>().Last()["type"] = "Elsa.WriteLine";

        // 4. Variable default mutation: attach a default value to stepJson variable.
        var varDefaultMut = JsonNode.Parse(cleanBase)!.AsObject();
        varDefaultMut["variables"]!.AsArray().OfType<JsonObject>().First(v => v["id"]?.GetValue<string>() == "stepJson")["value"] = "preset";

        foreach (var (name, json) in new[]
        {
            ("input-binding", inputMut.ToJsonString()),
            ("connection", connMut.ToJsonString()),
            ("activity-type", actTypeMut.ToJsonString()),
            ("variable-default", varDefaultMut.ToJsonString()),
        })
        {
            var root = Path.Combine(_tmp, $"p2-{name}");
            var brain = Path.Combine(root, "brain");
            PutFlow(brain, "rewired-catalog", "1.0.0", json);
            var enPath = Path.Combine(root, "enabled.json");
            File.WriteAllText(enPath, """{"brain":{"rewired-catalog":true}}""");

            var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
            code.Should().Be(Program.ExitUnknown, $"mutation '{name}' must exit 3 (unknown); stderr={err}");
            output.Should().NotBeEmpty();
            err.Should().Contain("UNKNOWN rewired-catalog@1.0.0");
        }
    }

    [Test]
    public async Task Delivers_changes_point3_ranged_child_traverses_all_matching_versions_regardless_of_lock()
    {
        var baseDir = Path.Combine(_tmp, "p3-range-base");
        var headDir = Path.Combine(_tmp, "p3-range-head");

        var leafClean = MakeCatalogDefinition("leaf", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop" });
        var rq10 = MakeCatalogDefinition("requirement-question", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "q", Title = "Q", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop" });
        var rq11 = MakeCatalogDefinition("requirement-question", "1.1.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "q", Title = "Q", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_leaf", Title = "Leaf", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "leaf", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["leaf"] = "1.0.0" }, asSubflow: true, minEngine: 10, pools: new[] { "desktop" });
        var rq20 = MakeCatalogDefinition("requirement-question", "2.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "q", Title = "Q", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } } },
        }, asSubflow: true, pools: new[] { "desktop" });

        var codingJson = PinnedCodedDefinition("desktop-coding@2.0.0", "desktop-coding", "2.0.0",
            reqFlows: new() { ["requirement-question"] = "^1.0.0", ["tool-availability"] = "^1.0.0" },
            pools: new[] { "desktop" });
        var taClean = MakeCatalogDefinition("tool-availability", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "t", Title = "T", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true, pools: new[] { "desktop" });

        void Setup(string root, bool leafOn)
        {
            var b = Path.Combine(root, "brain");
            PutFlow(b, "desktop-coding", "2.0.0", codingJson, ensureLock: false);
            PutFlow(b, "tool-availability", "1.0.0", taClean, ensureLock: false);
            PutFlow(b, "requirement-question", "1.0.0", rq10, ensureLock: false);
            PutFlow(b, "requirement-question", "1.1.0", rq11, ensureLock: false);
            PutFlow(b, "requirement-question", "2.0.0", rq20, ensureLock: false);
            PutFlow(b, "leaf", "1.0.0", leafClean, ensureLock: false);
            Directory.CreateDirectory(Path.Combine(root, "subflows"));
            File.WriteAllText(Path.Combine(root, "subflows", "lock.json"), new JsonObject
            {
                ["calls"] = new JsonObject
                {
                    ["brain/desktop-coding/2.0.0.json"] = new JsonObject { ["requirement-question"] = "1.0.0", ["tool-availability"] = "1.0.0" },
                    ["brain/requirement-question/1.1.0.json"] = new JsonObject { ["leaf"] = "1.0.0" },
                },
            }.ToJsonString());
            File.WriteAllText(Path.Combine(root, "enabled.json"), new JsonObject
            {
                ["brain"] = new JsonObject
                {
                    ["desktop-coding"] = true,
                    ["tool-availability"] = false,
                    ["requirement-question"] = false,
                    ["leaf"] = leafOn,
                },
            }.ToJsonString());
        }

        Setup(baseDir, leafOn: false);
        Setup(headDir, leafOn: true);

        var (code, output, err) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headDir, "brain"),
            "--enabled", Path.Combine(headDir, "enabled.json"),
            "--baseline", baseDir);
        code.Should().Be(Program.ExitRefused, $"switching on leaf reachable via ranged requirement-question@1.1.0 must block even when locked to 1.0.0; stderr={err}");
        output.Should().NotBeEmpty();
        err.Should().Contain("started flow 'leaf' was switched on");
        // 2.0.0 is outside ^1.0.0 so its unknown tool must NOT be traversed.
        err.Should().NotContain("cloud_read_nonprod");

        // Conversely, catalog sub_flow stages use ONLY their exact pin: an unpinned 1.1.0 with an unknown tool in the pool is NOT traversed.
        var catDir = Path.Combine(_tmp, "p3-catalog-exact-pin");
        var catBrain = Path.Combine(catDir, "brain");
        PutFlow(catBrain, "sub-clean", "1.0.0", MakeCatalogDefinition("sub-clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true), ensureLock: false);
        PutFlow(catBrain, "sub-clean", "1.1.0", MakeCatalogDefinition("sub-clean", "1.1.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "u", Title = "U", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "cloud_read_nonprod" } } },
        }, asSubflow: true), ensureLock: false);
        PutFlow(catBrain, "cat-parent", "1.0.0", MakeCatalogDefinition("cat-parent", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "prep", Title = "Prep", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "call_sub", Title = "Call", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "sub-clean", Version = "^1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["sub-clean"] = "^1.0.0" }, minEngine: 10), ensureLock: false);
        Directory.CreateDirectory(Path.Combine(catDir, "subflows"));
        File.WriteAllText(Path.Combine(catDir, "subflows", "lock.json"), """{"calls":{"brain/cat-parent/1.0.0.json":{"sub-clean":"1.0.0"}}}""");
        File.WriteAllText(Path.Combine(catDir, "enabled.json"), """{"brain":{"cat-parent":true,"sub-clean":false}}""");

        var (cCat, _, eCat) = await RunAsync("delivers-changes", "--flows", catBrain, "--enabled", Path.Combine(catDir, "enabled.json"));
        cCat.Should().Be(Program.ExitOk, $"catalog sub_flow must follow exact pin 1.0.0 only; stderr={eCat}");
    }

    [Test]
    public async Task Delivers_changes_point4_newly_admitted_option_forces_baseline_version_to_block()
    {
        var baseDir = Path.Combine(_tmp, "p4-admit-base");
        var headDir = Path.Combine(_tmp, "p4-admit-head");
        var failingSpec = new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "g", Title = "G", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "git_read" } } },
        };
        foreach (var root in new[] { baseDir, headDir })
        {
            PutFlow(Path.Combine(root, "brain"), "research", "1.2.0", MakeCatalogDefinition("research", "1.2.0", failingSpec));
            File.WriteAllText(Path.Combine(root, "enabled.json"), """{"brain":{"research":true}}""");
        }

        var (cUnchanged, _, eUnchanged) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headDir, "brain"),
            "--enabled", Path.Combine(headDir, "enabled.json"),
            "--baseline", baseDir);
        cUnchanged.Should().Be(Program.ExitOk, eUnchanged);

        var (cAdmitted, oAdmitted, eAdmitted) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headDir, "brain"),
            "--enabled", Path.Combine(headDir, "enabled.json"),
            "--baseline", baseDir,
            "--newly-admitted", "research@1.2.0");
        cAdmitted.Should().Be(Program.ExitRefused, eAdmitted);
        eAdmitted.Should().Contain("version 1.2.0 was newly admitted");
        JsonNode.Parse(oAdmitted)!["refused"]![0]!["baseline_changes"]!.AsArray()
            .Select(x => x!.GetValue<string>())
            .Should().Contain("version 1.2.0 was newly admitted");
        // Malformed --newly-admitted exits 2 with empty stdout.
        var (cBadAdmit, oBadAdmit, _) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(headDir, "brain"),
            "--enabled", Path.Combine(headDir, "enabled.json"),
            "--baseline", baseDir,
            "--newly-admitted", "not-a-semver");
        cBadAdmit.Should().Be(Program.ExitUsage);
        oBadAdmit.Should().BeEmpty();
    }

    [Test]
    public async Task Delivers_changes_point5_unsupported_tracker_action_like_adr_exits_3()
    {
        var root = Path.Combine(_tmp, "p5-adr");
        var brain = Path.Combine(root, "brain");
        PutFlow(brain, "adr-like", "1.0.0", MakeCatalogDefinition("adr-like", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "draft", Title = "Draft", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "grep", "glob" } },
                new() { StageId = "store_adr", Title = "Store", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, ActionKey = "tracker.doc.publish" },
            },
        }));
        var enPath = Path.Combine(root, "enabled.json");
        File.WriteAllText(enPath, """{"brain":{"adr-like":true}}""");

        var (code, output, err) = await RunAsync("delivers-changes", "--flows", brain, "--enabled", enPath);
        code.Should().Be(Program.ExitUnknown, $"unsupported tracker.doc.publish must exit 3; stderr={err}");
        output.Should().NotBeEmpty();
        err.Should().Contain("UNKNOWN adr-like@1.0.0").And.Contain("tracker_action:tracker.doc.publish");
    }

    [Test]
    public async Task Delivers_changes_point6_baseline_graph_error_exits_1_and_wrong_enabled_with_baseline_exits_2()
    {
        var cleanDef = MakeCatalogDefinition("clean", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        });
        var childDef = MakeCatalogDefinition("child", "1.0.0", new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "r", Title = "R", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } } },
        }, asSubflow: true);
        var parentDef = MakeCatalogDefinition("parent", "1.0.0", new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "p", Title = "P", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read" } },
                new() { StageId = "c", Title = "C", Role = "developer", Kind = CatalogStageKinds.Work, SubFlow = new() { WorkflowId = "child", Version = "1.0.0" }, Routes = SubflowRoutes() },
            },
        }, new() { ["child"] = "1.0.0" }, minEngine: 10);

        // 1. Baseline with well-formed but inconsistent child pin -> exit 1, empty stdout.
        var badBase = Path.Combine(_tmp, "p6-bad-base");
        PutFlow(Path.Combine(badBase, "brain"), "parent", "1.0.0", parentDef, ensureLock: false);
        PutFlow(Path.Combine(badBase, "brain"), "child", "1.0.0", childDef, ensureLock: false);
        Directory.CreateDirectory(Path.Combine(badBase, "subflows"));
        File.WriteAllText(Path.Combine(badBase, "subflows", "lock.json"), """{"calls":{"brain/parent/1.0.0.json":{"child":"9.9.9"}}}""");
        File.WriteAllText(Path.Combine(badBase, "enabled.json"), """{"brain":{"parent":true,"child":false}}""");

        var okHead = Path.Combine(_tmp, "p6-ok-head");
        PutFlow(Path.Combine(okHead, "brain"), "clean", "1.0.0", cleanDef);
        File.WriteAllText(Path.Combine(okHead, "enabled.json"), """{"brain":{"clean":true}}""");

        var (cGraph, oGraph, eGraph) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(okHead, "brain"),
            "--enabled", Path.Combine(okHead, "enabled.json"),
            "--baseline", badBase);
        cGraph.Should().Be(Program.ExitFailed, $"baseline graph error must exit 1; stderr={eGraph}");
        oGraph.Should().BeEmpty();

        // 2. With --baseline, passing baseline's enabled.json as --enabled -> exit 2, empty stdout.
        var goodBase = Path.Combine(_tmp, "p6-good-base");
        PutFlow(Path.Combine(goodBase, "brain"), "clean", "1.0.0", cleanDef);
        File.WriteAllText(Path.Combine(goodBase, "enabled.json"), """{"brain":{"clean":true}}""");

        var (cWrongEn, oWrongEn, eWrongEn) = await RunAsync("delivers-changes",
            "--flows", Path.Combine(okHead, "brain"),
            "--enabled", Path.Combine(goodBase, "enabled.json"),
            "--baseline", goodBase);
        cWrongEn.Should().Be(Program.ExitUsage, $"passing baseline's enabled.json with --baseline must exit 2; stderr={eWrongEn}");
        oWrongEn.Should().BeEmpty();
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
