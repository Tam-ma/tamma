using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.FlowStore;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// Unit tests for <see cref="BrainFlowDeliveryAudit"/>: pinned Desktop v0.1.81 tool table and
/// call-key contract integrity, empty call-list classification, normalized template matching,
/// per-flow typed-call overrides, <c>next_flow</c> isolation, and refusal verdicts.
/// </summary>
[TestFixture]
public class BrainFlowDeliveryAuditTests
{
    private static string ContractsDir => Path.GetFullPath(Path.Combine(
        TestContext.CurrentContext.TestDirectory,
        "..", "..", "..", "..", "..", "tools", "Tamma.FlowRunner", "Contracts"));

    [Test]
    public void Pinned_desktop_tool_table_matches_embedded_file_and_expected_shell_and_write_classifications()
    {
        const string expectedSha256 = "5acd938d164a0f116296e199debf4093624625709dd6deb4b2c69f08286b58d4";
        BrainFlowDeliveryAudit.DesktopAllowedToolsSha256.Should().Be(expectedSha256);

        var resourcePath = Path.Combine(ContractsDir, "brain-allowed-tools.v1.json");
        File.Exists(resourcePath).Should().BeTrue($"checked-in Desktop tool table must exist at {resourcePath}");
        var diskSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(resourcePath))).ToLowerInvariant();
        diskSha.Should().Be(expectedSha256);

        // Verify every harness_tools and matrix_actions entry in the JSON matches ResolveDesktopTool.
        var doc = JsonNode.Parse(File.ReadAllText(resourcePath))!.AsObject();
        foreach (var entry in doc["harness_tools"]!.AsArray().OfType<JsonObject>())
        {
            var name = entry["name"]!.GetValue<string>();
            var tools = entry["tools"]!.AsArray().Select(t => t!.GetValue<string>()).ToArray();
            var resolved = BrainFlowDeliveryAudit.ResolveDesktopTool(name);
            resolved.Found.Should().BeTrue(name);
            resolved.Supported.Should().BeTrue(name);
            resolved.GrantsShell.Should().Be(tools.Contains("Bash", StringComparer.Ordinal), name);
            resolved.GrantsWrite.Should().Be(tools.Any(t => t is "Edit" or "Write" or "MultiEdit"), name);
        }

        foreach (var entry in doc["matrix_actions"]!.AsArray().OfType<JsonObject>())
        {
            var supported = entry["status"]?.GetValue<string>() == "supported";
            var tools = entry["tools"]!.AsArray().Select(t => t!.GetValue<string>()).ToArray();
            var names = new List<string>();
            if (entry["action_id"]?.GetValue<string>() is { } aid) names.Add(aid);
            if (entry["name"]?.GetValue<string>() is { } uname) names.Add(uname);
            if (entry["aliases"] is JsonArray aliases)
                names.AddRange(aliases.Select(a => a!.GetValue<string>()));

            foreach (var name in names)
            {
                if (doc["harness_tools"]!.AsArray().OfType<JsonObject>().Any(h => h["name"]!.GetValue<string>() == name))
                    continue;
                var resolved = BrainFlowDeliveryAudit.ResolveDesktopTool(name);
                resolved.Found.Should().BeTrue(name);
                resolved.Supported.Should().Be(supported, name);
                resolved.GrantsShell.Should().Be(tools.Contains("Bash", StringComparer.Ordinal), name);
                resolved.GrantsWrite.Should().Be(tools.Any(t => t is "Edit" or "Write" or "MultiEdit"), name);
                BrainFlowDeliveryAudit.IsProviderToolUnknown(name).Should().Be(!supported, name);
            }
        }

        // Expected shell-granting names (including read-sounding names whose Desktop tools include Bash).
        var expectedShell = new[]
        {
            "bash", "Bash",
            "fs.read", "fs_read", "fs.read.toolchain", "fs_read_toolchain",
            "fs.write", "fs_write",
            "run_tests", "run_lint", "shell.run.local", "shell_run_local",
            "net.request.local", "net.request.send",
            "git.read", "git_read", "git.commit", "git_commit", "git.branch.create",
            "deps.add", "deps.install",
            "forge.read", "forge_read",
            "tracker.read", "tracker_read",
            "web.fetch", "web_fetch",
        };
        foreach (var name in expectedShell)
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(name).Should().BeTrue($"'{name}' grants Bash in Desktop v0.1.81");
            BrainFlowDeliveryAudit.CanProviderToolChangeFiles(name).Should().BeTrue($"'{name}' can change files via shell");
            BrainFlowDeliveryAudit.ReasonForProviderTool(name).Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Shell, name);
        }

        // Expected edit-without-shell names.
        var expectedEditOnly = new[] { "edit", "edit_file", "write", "fs.write.ci", "fs.write.lockfile" };
        foreach (var name in expectedEditOnly)
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(name).Should().BeFalse($"'{name}' does not grant Bash");
            BrainFlowDeliveryAudit.GrantsDesktopWrite(name).Should().BeTrue($"'{name}' grants file edits");
            BrainFlowDeliveryAudit.CanProviderToolChangeFiles(name).Should().BeTrue($"'{name}' can edit files");
            BrainFlowDeliveryAudit.ReasonForProviderTool(name).Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Edit, name);
        }

        // Expected clean read-only names.
        var expectedClean = new[]
        {
            "read", "read_file", "grep", "glob", "search", "web_search", "project.read", "data.read",
        };
        foreach (var name in expectedClean)
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(name).Should().BeFalse(name);
            BrainFlowDeliveryAudit.GrantsDesktopWrite(name).Should().BeFalse(name);
            BrainFlowDeliveryAudit.CanProviderToolChangeFiles(name).Should().BeFalse($"'{name}' is clean");
            BrainFlowDeliveryAudit.ReasonForProviderTool(name).Should().BeNull(name);
        }

        // Unsupported (no_tool_yet) and absent names must be unknown and count as able to change files.
        var expectedUnknown = new[]
        {
            "access.change", "access_change", "cloud_read_nonprod", "deploy_production",
            "env_observe_read", "pkg_publish_private", "secret_rotate", "totally_unknown_tool",
        };
        foreach (var name in expectedUnknown)
        {
            BrainFlowDeliveryAudit.IsProviderToolUnknown(name).Should().BeTrue($"'{name}' must be unknown");
            BrainFlowDeliveryAudit.CanProviderToolChangeFiles(name).Should().BeTrue($"'{name}' must count as able to change files");
            BrainFlowDeliveryAudit.ReasonForProviderTool(name).Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Unknown, name);
        }
    }

    [Test]
    public void Pinned_desktop_call_keys_contract_matches_sha256_and_governs_typed_calls_and_empty_call_lists()
    {
        const string expectedCallKeysSha = "8e65562f9684a1dbca0c7ebf1bb4d4e2cb5ebea4266e67a8e1a099b0042c09b6";
        BrainFlowDeliveryAudit.DesktopCallKeysSha256.Should().Be(expectedCallKeysSha);

        var callKeysPath = Path.Combine(ContractsDir, "brain-call-keys.v1.json");
        File.Exists(callKeysPath).Should().BeTrue($"checked-in Desktop call-keys contract must exist at {callKeysPath}");
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(callKeysPath))).ToLowerInvariant().Should().Be(expectedCallKeysSha);

        static (List<BrainFlowDeliveryAudit.FileChange> Changes, List<BrainFlowDeliveryAudit.UnknownEntry> Unknowns) Classify(string flowId, params InternalStep[] steps)
        {
            var changes = new List<BrainFlowDeliveryAudit.FileChange>();
            var unknowns = new List<BrainFlowDeliveryAudit.UnknownEntry>();
            foreach (var s in steps) BrainFlowDeliveryAudit.InspectStep(flowId, s, changes, unknowns);
            return (changes, unknowns);
        }

        // 1. Empty ExactCalls -> Desktop default_turn: sync stage routes to sync_branch (git); non-sync grants zero tools (clean).
        var (emptySyncChanges, emptySyncUnknowns) = Classify("sample-flow", new InternalStep
        {
            StageId = DesktopCyclePolicy.Sync,
            Role = BrainRole.Developer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "sync",
            ExactCalls = new List<ExactCall>(),
        });
        emptySyncUnknowns.Should().BeEmpty();
        emptySyncChanges.Should().ContainSingle(c => c.Stage == DesktopCyclePolicy.Sync && c.Tool == DesktopCyclePolicy.Sync && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);

        var (emptyOtherChanges, emptyOtherUnknowns) = Classify("sample-flow", new InternalStep
        {
            StageId = "record_note",
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "note",
            ExactCalls = new List<ExactCall>(),
        });
        emptyOtherUnknowns.Should().BeEmpty();
        emptyOtherChanges.Should().BeEmpty();

        // 2. Supported typed calls from brain-call-keys.v1.json.
        var (supChanges, supUnknowns) = Classify("sample-flow",
            new InternalStep
            {
                StageId = "check_git",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "status and diff",
                ExactCalls = new List<ExactCall> { new ExactCall.GitAction("status"), new ExactCall.GitAction("diff_stat") },
            },
            new InternalStep
            {
                StageId = "verify",
                Role = BrainRole.Developer,
                RecommendedTier = ModelTier.Balanced,
                Brief = "verify",
                ExactCalls = new List<ExactCall> { new ExactCall.VerifyGate("verify", new[] { "build", "lint", "test", "tests" }) },
            },
            new InternalStep
            {
                StageId = "clean_calls",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "supported read-only calls",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction(CatalogCalls.FileIssue),
                    new ExactCall.McpTool("github", "get_pull_request_diff", "schema"),
                },
            });
        supUnknowns.Should().BeEmpty();
        supChanges.Should().Contain(c => c.Stage == "check_git" && c.Tool == "status" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        supChanges.Should().Contain(c => c.Stage == "check_git" && c.Tool == "diff_stat" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        supChanges.Should().Contain(c => c.Stage == "verify" && c.Tool == CatalogCalls.VerifyGate && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Check);
        supChanges.Should().NotContain(c => c.Stage == "clean_calls");

        // 3. Unsupported call types & keys per brain-call-keys.v1.json -> unknown.
        var (unkChanges, unkUnknowns) = Classify("sample-flow",
            new InternalStep { StageId = "s_probe", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "probe", ExactCalls = new List<ExactCall> { new ExactCall.ProjectProbe(new[] { ProjectProbeKind.ProjectType }) } },
            new InternalStep { StageId = "s_hyg", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "hyg", ExactCalls = new List<ExactCall> { new ExactCall.HygieneAction(HygieneOp.Scan), new ExactCall.HygieneAction(HygieneOp.Apply) } },
            new InternalStep { StageId = "s_done", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "done", ExactCalls = new List<ExactCall> { new ExactCall.DoneFacts(new[] { "ok" }) } },
            new InternalStep { StageId = "s_doc", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "doc", ExactCalls = new List<ExactCall> { new ExactCall.TrackerAction("tracker.doc.publish") } },
            new InternalStep { StageId = "s_lf", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "lf", ExactCalls = new List<ExactCall> { new ExactCall.TrackerAction(CatalogCalls.LocalFlowRun, new Dictionary<string, JsonElement> { [CatalogCalls.LocalFlow] = JsonSerializer.SerializeToElement(CatalogCalls.PrepareWorktrees) }) } },
            new InternalStep { StageId = "s_mcp", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "mcp", ExactCalls = new List<ExactCall> { new ExactCall.McpTool("github", "merge_pull_request", "schema") } },
            new InternalStep { StageId = "s_vg", Role = BrainRole.Developer, RecommendedTier = ModelTier.Balanced, Brief = "vg", ExactCalls = new List<ExactCall> { new ExactCall.VerifyGate("vg", new[] { "unknown_check" }) } });

        unkUnknowns.Should().Contain(u => u.Stage == "s_probe" && u.Tool == CatalogCalls.ProjectProbe);
        unkUnknowns.Should().Contain(u => u.Stage == "s_hyg" && u.Tool == "hygiene_action:Scan");
        unkUnknowns.Should().Contain(u => u.Stage == "s_hyg" && u.Tool == "hygiene_action:Apply");
        unkUnknowns.Should().Contain(u => u.Stage == "s_done" && u.Tool == "done_facts");
        unkUnknowns.Should().Contain(u => u.Stage == "s_doc" && u.Tool == "tracker_action:tracker.doc.publish");
        unkUnknowns.Should().Contain(u => u.Stage == "s_lf" && u.Tool == "tracker_action:local_flow.run");
        unkUnknowns.Should().Contain(u => u.Stage == "s_mcp" && u.Tool == "mcp_tool:github/merge_pull_request");
        unkUnknowns.Should().Contain(u => u.Stage == "s_vg" && u.Tool == "verify_gate:unknown_check");
        // Known file-changing diagnostics are preserved alongside unknown entries.
        unkChanges.Should().Contain(c => c.Stage == "s_hyg" && c.Tool == "apply" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        unkChanges.Should().Contain(c => c.Stage == "s_lf" && c.Tool == CatalogCalls.PrepareWorktrees && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.LocalFlow);

        // 4. Per-workflow overrides from brain-call-keys.v1.json.
        var (codingPushChanges, codingPushUnknowns) = Classify("desktop-coding",
            new InternalStep { StageId = "p", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "push", ExactCalls = new List<ExactCall> { new ExactCall.GitAction("push") } },
            new InternalStep { StageId = "m", Role = BrainRole.Reviewer, RecommendedTier = ModelTier.Fast, Brief = "mcp", ExactCalls = new List<ExactCall> { new ExactCall.McpTool("github", "get_pull_request_diff", "schema") } });
        codingPushUnknowns.Should().Contain(u => u.Stage == "p" && u.Tool == "git_action:push");
        codingPushUnknowns.Should().Contain(u => u.Stage == "m" && u.Tool == "mcp_tool:github/get_pull_request_diff");
        codingPushChanges.Should().Contain(c => c.Stage == "p" && c.Tool == "push" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);

        var (_, reqGitUnknowns) = Classify("desktop-requirements",
            new InternalStep { StageId = "g", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "commit", ExactCalls = new List<ExactCall> { new ExactCall.GitAction("commit") } });
        reqGitUnknowns.Should().Contain(u => u.Stage == "g" && u.Tool == "git_action:commit");
    }

    [Test]
    public void Pinned_templates_allow_reviewed_coded_and_catalog_shapes_and_reject_any_wiring_change()
    {
        BrainFlowDeliveryAudit.KnownTemplates.Should().HaveCount(11);

        static BrainFlowFile MaterializeCoded(string templateName, string flowId, string version, Dictionary<string, string>? reqFlows = null, Action<JsonObject>? mutate = null)
        {
            var doc = BrainFlowDeliveryAudit.CloneKnownTemplate(templateName);
            doc["definitionId"] = flowId;
            doc["name"] = $"{flowId} {version}";
            doc["description"] = "Sample description that may differ.";
            doc["version"] = 1;
            var requires = new JsonObject { ["engine"] = ">=1" };
            if (reqFlows is { Count: > 0 })
            {
                var flowsObj = new JsonObject();
                foreach (var (k, v) in reqFlows) flowsObj[k] = v;
                requires["flows"] = flowsObj;
            }
            doc["requires"] = requires;
            doc["customProperties"] = new JsonObject
            {
                [BrainFlowKeys.FlowVersion] = version,
                [BrainFlowKeys.Pools] = new JsonArray("desktop"),
            };
            mutate?.Invoke(doc);
            return BrainFlowCatalog.Parse(doc.ToJsonString());
        }

        // Clean coded definitions (with designer positions added, which normalization strips).
        var req10 = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.0", mutate: d =>
        {
            d["root"]!["activities"]![0]!["metadata"] = new JsonObject
            {
                ["designer"] = new JsonObject { ["position"] = new JsonObject { ["x"] = 42, ["y"] = 84 } },
            };
        });
        var req11 = MaterializeCoded("desktop-requirements@1.1.0", DesktopRequirementsPolicy.WorkflowId, "1.1.0");
        var triage10 = MaterializeCoded("desktop-triage@1.0.0", DesktopTriagePolicy.WorkflowId, "1.0.0");

        // Known file-changing coded definitions.
        var coding10 = MaterializeCoded("desktop-coding@1.0.0", DesktopCodingPolicy.WorkflowId, "1.0.0");
        var debug10 = MaterializeCoded("desktop-debug@1.0.0", DesktopDebugPolicy.WorkflowId, "1.0.0");
        var subtask10 = MaterializeCoded("desktop-subtask@1.0.0", DesktopCyclePolicy.ChildWorkflowId, "1.0.0");
        var cycle10 = MaterializeCoded("desktop-issue-cycle@1.0.0", DesktopCyclePolicy.RootWorkflowId, "1.0.0",
            reqFlows: new() { [DesktopCodingPolicy.WorkflowId] = "^1.0.0", [DesktopCyclePolicy.ChildWorkflowId] = "^1.0.0" });

        // Build coded definitions with different activities and inputs.
        // 1. Input binding mutation on WaitForDesktopStepActivity.stepJson.
        var reqInputMut = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.2", mutate: d =>
        {
            var waitAct = d["root"]!["activities"]!.AsArray().OfType<JsonObject>()
                .First(a => a["type"]?.GetValue<string>() == "Tamma.BrainCell.WaitForDesktopStepActivity");
            waitAct["stepJson"] = new JsonObject
            {
                ["typeName"] = "String",
                ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = "{}" },
            };
        });

        // 2. Connection mutation.
        var reqConnMut = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.3", mutate: d =>
        {
            d["root"]!["connections"]!.AsArray().RemoveAt(0);
        });

        // 3. Activity type mutation.
        var reqActTypeMut = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.4", mutate: d =>
        {
            d["root"]!["activities"]!.AsArray().OfType<JsonObject>().Last()["type"] = "Elsa.RunJavaScript";
        });

        // 4. Variable default mutation.
        var reqVarDefaultMut = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.5", mutate: d =>
        {
            d["variables"]!.AsArray().OfType<JsonObject>().First()["value"] = "non-default";
        });

        // 5. Unknown customProperties key.
        var reqCustomPropMut = MaterializeCoded("desktop-requirements@1.0.0", DesktopRequirementsPolicy.WorkflowId, "1.0.6", mutate: d =>
        {
            d["customProperties"]!["extra:flag"] = true;
        });

        // 6. Coded template reused under a different flow id (e.g. desktop-subtask template under desktop-issue-cycle).
        var cycleWrongTemplate = MaterializeCoded("desktop-subtask@1.0.0", DesktopCyclePolicy.RootWorkflowId, "1.0.1");

        var files = new[]
        {
            req10, req11, triage10, coding10, debug10, subtask10, cycle10,
            reqInputMut, reqConnMut, reqActTypeMut, reqVarDefaultMut, reqCustomPropMut, cycleWrongTemplate,
        };
        var results = BrainFlowDeliveryAudit.InspectAll(files).ToDictionary(r => $"{r.FlowId}@{r.Version}", StringComparer.Ordinal);

        // Reviewed clean coded templates pass with 0 changes and 0 unknowns.
        foreach (var cleanKey in new[] { "desktop-requirements@1.0.0", "desktop-requirements@1.1.0", "desktop-triage@1.0.0" })
        {
            results[cleanKey].CanChangeFiles.Should().BeFalse(cleanKey);
            results[cleanKey].Unknown.Should().BeEmpty(cleanKey);
        }

        // Known file-changing coded templates are refused with 0 unknowns.
        foreach (var refusedKey in new[] { "desktop-coding@1.0.0", "desktop-debug@1.0.0", "desktop-subtask@1.0.0", "desktop-issue-cycle@1.0.0" })
        {
            results[refusedKey].CanChangeFiles.Should().BeTrue(refusedKey);
            results[refusedKey].Unknown.Should().BeEmpty(refusedKey);
        }

        // Every mutated or mismatched coded definition is unknown and refused.
        foreach (var unkKey in new[]
        {
            "desktop-requirements@1.0.2",
            "desktop-requirements@1.0.3",
            "desktop-requirements@1.0.4",
            "desktop-requirements@1.0.5",
            "desktop-requirements@1.0.6",
            "desktop-issue-cycle@1.0.1",
        })
        {
            results[unkKey].CanChangeFiles.Should().BeTrue(unkKey);
            results[unkKey].Unknown.Should().Contain(u => u.Tool.StartsWith("unrecognized_template:", StringComparison.Ordinal), unkKey);
        }
    }

    [Test]
    public void Offered_only_next_flow_is_not_started_and_is_excluded_from_effective_started_pins()
    {
        var offeredJson = CatalogFlowPolicy.BuildFlowDefinitionJson(
            "sample-next", "sample-next", new[] { "desktop", "saas" },
            new CatalogFlowSpec
            {
                Stages = new() { new() { StageId = "e", Title = "E", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } } },
            }, "1.0.0");
        var readerJson = CatalogFlowPolicy.BuildFlowDefinitionJson(
            "reader-with-offer", "reader-with-offer", new[] { "desktop", "saas" },
            new CatalogFlowSpec
            {
                Stages = new()
                {
                    new()
                    {
                        StageId = "read",
                        Title = "Read",
                        Role = "developer",
                        Kind = CatalogStageKinds.Work,
                        AllowedTools = new() { "read" },
                        Routes = new() { ["pass"] = new CatalogRoute { Kind = CatalogRouteKind.End, Target = "completed", NextFlow = "sample-next" } },
                    },
                },
            }, "1.0.0");
        var readerObj = JsonNode.Parse(readerJson)!.AsObject();
        readerObj["requires"]!["engine"] = ">=16";
        readerObj["requires"]!["flows"] = new JsonObject { ["sample-next"] = "^1.0.0" };

        var offered = BrainFlowCatalog.Parse(offeredJson);
        var reader = BrainFlowCatalog.Parse(readerObj.ToJsonString()) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-next"] = FlowSemVer.Parse("1.0.0") },
        };

        var results = BrainFlowDeliveryAudit.InspectAll(new[] { offered, reader })
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results["sample-next"].CanChangeFiles.Should().BeTrue();
        results["reader-with-offer"].CanChangeFiles.Should().BeFalse();
        results["reader-with-offer"].ChangesFiles.Should().BeEmpty();
        results["reader-with-offer"].TransitiveStartedFlows.Should().BeEmpty();
        BrainFlowDeliveryAudit.EffectiveStartedPinsOf(reader).Should().BeEmpty();
    }

    [Test]
    public void Catalog_flow_with_any_file_change_is_refused_even_when_followed_by_commit_push_or_merge()
    {
        var json = CatalogFlowPolicy.BuildFlowDefinitionJson(
            "edit-and-merge", "edit-and-merge", new[] { "desktop", "saas" },
            new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "edit_step", Title = "Edit", Role = "developer", Kind = CatalogStageKinds.Work, AllowedTools = new() { "read", "edit" } },
                    new() { StageId = "commit_step", Title = "Commit", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "commit" } },
                    new() { StageId = "push_step", Title = "Push", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "push" } },
                    new() { StageId = "merge_step", Title = "Merge", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.GitAction, Key = "merge" } },
                },
            }, "1.0.0");
        var file = BrainFlowCatalog.Parse(json);

        var result = BrainFlowDeliveryAudit.InspectAll(new[] { file }).Single();
        result.CanChangeFiles.Should().BeTrue();
        result.DeliversChanges.Should().BeTrue("informational delivers_changes comes directly from BrainFlowDelivery.InspectOwn");
        result.ChangesFiles.Should().Contain(c => c.Stage == "edit_step" && c.Tool == "edit" && c.Effect == "can edit files");
        result.ChangesFiles.Should().Contain(c => c.Stage == "commit_step" && c.Tool == "commit" && c.Effect == "runs a git operation");
    }
}
