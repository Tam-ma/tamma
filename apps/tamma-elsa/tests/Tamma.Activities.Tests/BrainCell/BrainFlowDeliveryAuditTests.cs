using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit tests for <see cref="BrainFlowDeliveryAudit"/>: pinned Desktop v0.1.81 tool table integrity,
/// strict provider tool and typed call classification, verified coded/catalog activity checks,
/// per-pool started-child traversal, <c>next_flow</c> isolation, and conservative baseline rules.
/// </summary>
[TestFixture]
public class BrainFlowDeliveryAuditTests
{
    [Test]
    public void Pinned_desktop_tool_table_matches_embedded_file_and_expected_shell_and_write_classifications()
    {
        const string expectedSha256 = "5acd938d164a0f116296e199debf4093624625709dd6deb4b2c69f08286b58d4";
        BrainFlowDeliveryAudit.DesktopAllowedToolsSha256.Should().Be(expectedSha256);

        var resourcePath = Path.GetFullPath(Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "flows", "brain", "contract", "brain-allowed-tools.v1.json"));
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
    public void Typed_calls_and_implicit_sync_turns_are_classified_conservatively()
    {
        var steps = new List<InternalStep>
        {
            new()
            {
                StageId = "check_git",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "status and diff",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.GitAction("status"),
                    new ExactCall.GitAction("diff_stat"),
                },
            },
            new()
            {
                StageId = "verify",
                Role = BrainRole.Developer,
                RecommendedTier = ModelTier.Balanced,
                Brief = "verify",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.VerifyGate("verify", new[] { "tests" }),
                },
            },
            new()
            {
                StageId = DesktopCyclePolicy.Sync,
                Role = BrainRole.Developer,
                RecommendedTier = ModelTier.Balanced,
                Brief = "sync",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read" }),
                },
            },
            new()
            {
                StageId = "prep_wt",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "prep",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction(CatalogCalls.LocalFlowRun, new Dictionary<string, JsonElement>
                    {
                        [CatalogCalls.LocalFlow] = JsonSerializer.SerializeToElement(CatalogCalls.PrepareWorktrees),
                    }),
                },
            },
            new()
            {
                StageId = "tracker_only",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "file issue",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction(CatalogCalls.FileIssue),
                    new ExactCall.ProjectProbe(new[] { ProjectProbeKind.ProjectType }),
                    new ExactCall.HygieneAction(HygieneOp.Scan),
                },
            },
        };

        var result = BrainFlowDeliveryAudit.InspectSteps("typed-sample", steps);
        result.Unknown.Should().BeEmpty();
        result.Refused.Should().BeTrue();
        result.ChangesFiles.Should().Contain(c => c.Stage == "check_git" && c.Tool == "status" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        result.ChangesFiles.Should().Contain(c => c.Stage == "check_git" && c.Tool == "diff_stat" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        result.ChangesFiles.Should().Contain(c => c.Stage == "verify" && c.Tool == CatalogCalls.VerifyGate && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Check);
        result.ChangesFiles.Should().Contain(c => c.Stage == DesktopCyclePolicy.Sync && c.Tool == DesktopCyclePolicy.Sync && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Git);
        result.ChangesFiles.Should().Contain(c => c.Stage == "prep_wt" && c.Tool == CatalogCalls.PrepareWorktrees && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.LocalFlow);
        result.ChangesFiles.Should().NotContain(c => c.Stage == "tracker_only");

        // Unknown local flow and unknown tracker action must be reported as unknown.
        var unknownSteps = new List<InternalStep>
        {
            new()
            {
                StageId = "bad_lf",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "bad lf",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction(CatalogCalls.LocalFlowRun, new Dictionary<string, JsonElement>
                    {
                        [CatalogCalls.LocalFlow] = JsonSerializer.SerializeToElement("run.unknown.local"),
                    }),
                },
            },
            new()
            {
                StageId = "bad_ta",
                Role = BrainRole.Orchestrator,
                RecommendedTier = ModelTier.Fast,
                Brief = "bad ta",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction("not_a_known_tracker_action"),
                },
            },
        };
        var unkResult = BrainFlowDeliveryAudit.InspectSteps("unk-sample", unknownSteps);
        unkResult.Refused.Should().BeTrue();
        unkResult.Unknown.Should().Contain(u => u.Stage == "bad_lf" && u.Tool == "run.unknown.local");
        unkResult.Unknown.Should().Contain(u => u.Stage == "bad_ta" && u.Tool == "tracker_action:not_a_known_tracker_action");
    }

    [Test]
    public void Coded_definitions_are_clean_only_when_every_activity_and_mode_literal_is_verified_non_changing()
    {
        static BrainFlowFile MakeCodedFile(
            string id,
            string version,
            string initType,
            string[] familyRest,
            Dictionary<string, JsonNode?>? initLiterals = null,
            string[]? extraActivityTypes = null,
            Dictionary<string, string>? subflows = null)
        {
            var initObj = new JsonObject { ["id"] = "init", ["type"] = initType, ["version"] = 1 };
            if (initLiterals is not null)
            {
                foreach (var (k, v) in initLiterals)
                {
                    var isBool = v?.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
                    initObj[k] = new JsonObject
                    {
                        ["typeName"] = isBool ? "Boolean" : "String",
                        ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = v?.DeepClone() },
                    };
                }
            }
            var acts = new JsonArray { initObj };
            var idx = 0;
            foreach (var t in familyRest)
                acts.Add(new JsonObject { ["id"] = $"a{idx++}", ["type"] = t, ["version"] = 1 });
            acts.Add(new JsonObject { ["id"] = "wait-step", ["type"] = "Tamma.BrainCell.WaitForDesktopStepActivity", ["version"] = 1 });
            acts.Add(new JsonObject { ["id"] = "wait-human", ["type"] = "Tamma.BrainCell.WaitForHumanResponseActivity", ["version"] = 1 });
            if (extraActivityTypes is not null)
            {
                foreach (var t in extraActivityTypes)
                    acts.Add(new JsonObject { ["id"] = $"extra{idx++}", ["type"] = t, ["version"] = 1 });
            }
            acts.Add(new JsonObject { ["id"] = "finish", ["type"] = "Elsa.Finish", ["version"] = 1 });

            var props = new JsonObject
            {
                [BrainFlowKeys.FlowVersion] = version,
                [BrainFlowKeys.Pools] = new JsonArray("desktop"),
            };
            var requires = new JsonObject { ["engine"] = ">=1" };
            if (subflows is { Count: > 0 })
            {
                var sf = new JsonObject();
                foreach (var (k, v) in subflows) sf[k] = v;
                requires["flows"] = sf;
            }
            var doc = new JsonObject
            {
                ["definitionId"] = id,
                ["name"] = id,
                ["version"] = 1,
                ["requires"] = requires,
                ["customProperties"] = props,
                ["root"] = new JsonObject
                {
                    ["id"] = "root",
                    ["type"] = "Elsa.Flowchart",
                    ["activities"] = acts,
                },
            };
            return BrainFlowCatalog.Parse(doc.ToJsonString());
        }

        var reqRest = new[] { "Tamma.BrainCell.DesktopRequirementsPrepareStepActivity", "Tamma.BrainCell.DesktopRequirementsAdvanceActivity", "Tamma.BrainCell.DesktopRequirementsApplyHumanResponseActivity", "Tamma.BrainCell.DesktopRequirementsFinishActivity" };
        var triageRest = new[] { "Tamma.BrainCell.DesktopTriagePrepareStepActivity", "Tamma.BrainCell.DesktopTriageAdvanceActivity", "Tamma.BrainCell.DesktopTriageApplyHumanResponseActivity", "Tamma.BrainCell.DesktopTriageFinishActivity" };
        var codingRest = new[] { "Tamma.BrainCell.DesktopCodingPrepareStepActivity", "Tamma.BrainCell.DesktopCodingAdvanceActivity", "Tamma.BrainCell.DesktopCodingApplyHumanResponseActivity", "Tamma.BrainCell.DesktopCodingFinishActivity" };
        var debugRest = new[] { "Tamma.BrainCell.DesktopDebugPrepareStepActivity", "Tamma.BrainCell.DesktopDebugAdvanceActivity", "Tamma.BrainCell.DesktopDebugApplyHumanResponseActivity", "Tamma.BrainCell.DesktopDebugFinishActivity" };
        var cycleRest = new[] { "Tamma.BrainCell.DesktopCyclePrepareStepActivity", "Tamma.BrainCell.DesktopCycleAdvanceActivity", "Tamma.BrainCell.DesktopCycleApplyHumanResponseActivity", "Tamma.BrainCell.DesktopCycleFinishActivity" };

        var reqFile = MakeCodedFile(DesktopRequirementsPolicy.WorkflowId, "1.0.0", BrainEngine.RequirementsInitTypeName, reqRest,
            new() { ["untilAnswered"] = JsonValue.Create(true) });
        var triageFile = MakeCodedFile(DesktopTriagePolicy.WorkflowId, "1.0.0", "Tamma.BrainCell.DesktopTriageInitActivity", triageRest);
        var codingFile = MakeCodedFile(DesktopCodingPolicy.WorkflowId, "1.0.0", BrainEngine.CodingInitTypeName, codingRest);
        var debugFile = MakeCodedFile(DesktopDebugPolicy.WorkflowId, "1.0.0", "Tamma.BrainCell.DesktopDebugInitActivity", debugRest);
        var cycleFile = MakeCodedFile(DesktopCyclePolicy.RootWorkflowId, "1.0.0", "Tamma.BrainCell.DesktopCycleInitActivity", cycleRest,
            new() { ["isChild"] = JsonValue.Create(false) },
            subflows: new() { [DesktopCodingPolicy.WorkflowId] = "1.0.0", [DesktopCyclePolicy.ChildWorkflowId] = "1.0.0" });
        var subtaskFile = MakeCodedFile(DesktopCyclePolicy.ChildWorkflowId, "1.0.0", "Tamma.BrainCell.DesktopCycleInitActivity", cycleRest,
            new() { ["isChild"] = JsonValue.Create(true) });

        // Build tampered coded variants:
        // 1. desktop-issue-cycle with isChild=true -> must NOT come out clean (unknown mode_mismatch).
        var cycleIsChildFile = MakeCodedFile(DesktopCyclePolicy.RootWorkflowId, "1.0.1", "Tamma.BrainCell.DesktopCycleInitActivity", cycleRest,
            new() { ["isChild"] = JsonValue.Create(true) });

        // 2. desktop-requirements with an extra unknown activity in the flowchart -> must be unknown, NOT clean.
        var reqTamperedFile = MakeCodedFile(DesktopRequirementsPolicy.WorkflowId, "1.0.2", BrainEngine.RequirementsInitTypeName, reqRest,
            extraActivityTypes: new[] { "Elsa.RunJavaScript" });

        // 3. desktop-requirements with an unrecognized init input -> must be unknown, NOT clean.
        var reqUnknownInputFile = MakeCodedFile(DesktopRequirementsPolicy.WorkflowId, "1.0.3", BrainEngine.RequirementsInitTypeName, reqRest,
            new() { ["secretWriteMode"] = JsonValue.Create(true) });

        // 4. Unclassified empty flowchart -> must be unknown, NOT clean.
        var unclassifiedJson = new JsonObject
        {
            ["definitionId"] = "unclassified-demo",
            ["name"] = "Unclassified Demo",
            ["version"] = 1,
            ["requires"] = new JsonObject { ["engine"] = ">=1" },
            ["customProperties"] = new JsonObject
            {
                [BrainFlowKeys.FlowVersion] = "1.0.0",
                [BrainFlowKeys.Pools] = new JsonArray("desktop"),
            },
            ["root"] = new JsonObject
            {
                ["id"] = "root",
                ["type"] = "Elsa.Flowchart",
                ["activities"] = new JsonArray(new JsonObject { ["id"] = "finish", ["type"] = "Elsa.Finish" }),
            },
        }.ToJsonString();
        var unclassifiedFile = BrainFlowCatalog.Parse(unclassifiedJson);

        var files = new[]
        {
            reqFile, reqTamperedFile, reqUnknownInputFile,
            triageFile, codingFile, debugFile,
            cycleFile, cycleIsChildFile, subtaskFile,
            unclassifiedFile,
        };
        var results = BrainFlowDeliveryAudit.InspectAll(files).ToDictionary(r => $"{r.FlowId}@{r.Version}", StringComparer.Ordinal);

        // Verified non-changing coded definitions come out clean.
        results[$"{reqFile.FlowId}@{reqFile.Version}"].Refused.Should().BeFalse();
        results[$"{reqFile.FlowId}@{reqFile.Version}"].Unknown.Should().BeEmpty();
        results[$"{triageFile.FlowId}@{triageFile.Version}"].Refused.Should().BeFalse();
        results[$"{triageFile.FlowId}@{triageFile.Version}"].Unknown.Should().BeEmpty();

        // Known file-changing coded definitions are refused (not unknown).
        results[$"{codingFile.FlowId}@{codingFile.Version}"].Refused.Should().BeTrue();
        results[$"{codingFile.FlowId}@{codingFile.Version}"].Unknown.Should().BeEmpty();
        results[$"{debugFile.FlowId}@{debugFile.Version}"].Refused.Should().BeTrue();
        results[$"{debugFile.FlowId}@{debugFile.Version}"].Unknown.Should().BeEmpty();
        results[$"{cycleFile.FlowId}@{cycleFile.Version}"].Refused.Should().BeTrue();
        results[$"{cycleFile.FlowId}@{cycleFile.Version}"].Unknown.Should().BeEmpty();
        results[$"{subtaskFile.FlowId}@{subtaskFile.Version}"].Refused.Should().BeTrue();
        results[$"{subtaskFile.FlowId}@{subtaskFile.Version}"].Unknown.Should().BeEmpty();

        // Tampered or unclassified definitions are unknown and refused (never clean).
        results[$"{cycleIsChildFile.FlowId}@{cycleIsChildFile.Version}"].Unknown.Should().Contain(u => u.Tool == "mode_mismatch:isChild=true");
        results[$"{cycleIsChildFile.FlowId}@{cycleIsChildFile.Version}"].Refused.Should().BeTrue();

        results[$"{reqTamperedFile.FlowId}@{reqTamperedFile.Version}"].Unknown.Should().Contain(u => u.Tool.Contains("Elsa.RunJavaScript"));
        results[$"{reqTamperedFile.FlowId}@{reqTamperedFile.Version}"].Refused.Should().BeTrue();

        results[$"{reqUnknownInputFile.FlowId}@{reqUnknownInputFile.Version}"].Unknown.Should().Contain(u => u.Tool == "init_input:secretWriteMode");
        results[$"{reqUnknownInputFile.FlowId}@{reqUnknownInputFile.Version}"].Refused.Should().BeTrue();

        results["unclassified-demo@1.0.0"].Unknown.Should().Contain(u => u.Tool == "unclassified");
        results["unclassified-demo@1.0.0"].Refused.Should().BeTrue();
    }

    [Test]
    public void Offered_only_next_flow_is_not_started_and_is_excluded_from_effective_started_pins()
    {
        var offered = SampleSubFlows.File("sample-next", Flow("", S("e", """ "allowed_tools": ["read", "edit"] """)), version: "1.0.0");
        var reader = BrainCellNextFlowTests.Offering(
            "reader-with-offer",
            Flow("", S("read", $"\"allowed_tools\": [\"read\"], \"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer}}}")),
            next: "sample-next");
        var withEngines = SampleSubFlows.WithEngines(new[] { offered, reader })
            .Select(f => f.FlowId == "reader-with-offer"
                ? f with { Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-next"] = FlowSemVer.Parse("1.0.0") } }
                : f)
            .ToList();
        var readerWithCall = withEngines.Single(f => f.FlowId == "reader-with-offer");

        var results = BrainFlowDeliveryAudit.InspectAll(withEngines)
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results["sample-next"].Refused.Should().BeTrue();
        results["reader-with-offer"].Refused.Should().BeFalse();
        results["reader-with-offer"].ChangesFiles.Should().BeEmpty();
        results["reader-with-offer"].TransitiveStartedFlows.Should().BeEmpty();
        BrainFlowDeliveryAudit.EffectiveStartedPinsOf(readerWithCall).Should().BeEmpty();
    }

    [Test]
    public void Catalog_flow_with_any_file_change_is_refused_even_when_followed_by_commit_push_or_merge()
    {
        var editorAndDeliverer = SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("edit-and-merge", Flow("",
                S("edit_step", """ "allowed_tools": ["read", "edit"] """),
                """{"stage_id":"commit_step","title":"Commit","role":"orchestrator","kind":"bookkeeping","call":{"type":"git_action","key":"commit"}}""",
                """{"stage_id":"push_step","title":"Push","role":"orchestrator","kind":"bookkeeping","call":{"type":"git_action","key":"push"}}""",
                """{"stage_id":"merge_step","title":"Merge","role":"orchestrator","kind":"bookkeeping","call":{"type":"git_action","key":"merge"}}""")),
        }).Single();

        var result = BrainFlowDeliveryAudit.InspectAll(new[] { editorAndDeliverer }).Single();
        result.Refused.Should().BeTrue();
        result.CanChangeFiles.Should().BeTrue();
        result.DeliversChanges.Should().BeTrue("informational delivers_changes comes directly from BrainFlowDelivery.InspectOwn");
        result.ChangesFiles.Should().Contain(c => c.Stage == "edit_step" && c.Tool == "edit" && c.Effect == "can edit files");
        result.ChangesFiles.Should().Contain(c => c.Stage == "commit_step" && c.Tool == "commit" && c.Effect == "runs a git operation");
    }
}
