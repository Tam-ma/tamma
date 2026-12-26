using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit tests for <see cref="BrainFlowDelivery"/>: verifies that <c>delivers_changes</c> means
/// landing code in the repository, that every <see cref="CatalogCalls"/> key is classified in
/// exactly one list, that unknown names default to true and are reported, that child flows
/// propagate across multiple depths while <c>next_flow</c> does not, and that missing children
/// fail loudly.
/// </summary>
[TestFixture]
public class BrainFlowDeliveryTests
{
    [Test]
    public void Landing_and_non_landing_lists_are_disjoint_and_classify_every_CatalogCalls_key_and_local_flow_and_contract_name()
    {
        BrainFlowDelivery.LandingNames.Intersect(BrainFlowDelivery.NonLandingNames, StringComparer.Ordinal)
            .Should().BeEmpty("every known tool/action name must appear on exactly one list");
        BrainFlowDelivery.LandingCalls.Intersect(BrainFlowDelivery.NonLandingCalls)
            .Should().BeEmpty("every known (type, key) call must appear on exactly one list");
        BrainFlowDelivery.LandingLocalFlows.Intersect(BrainFlowDelivery.NonLandingLocalFlows, StringComparer.Ordinal)
            .Should().BeEmpty("every known local-flow id must appear on exactly one list");
        BrainFlowDelivery.FileChangingTools
            .Except(BrainFlowDelivery.LandingNames.Union(BrainFlowDelivery.NonLandingNames, StringComparer.Ordinal), StringComparer.Ordinal)
            .Should().BeEmpty("every file-changing tool must also be classified in the landing or non-landing list");

        var unclassifiedCalls = CatalogCalls.AllKeys()
            .Where(k => !BrainFlowDelivery.LandingCalls.Contains(k) && !BrainFlowDelivery.NonLandingCalls.Contains(k))
            .Select(k => $"{k.Type}:{k.Key}")
            .ToList();
        unclassifiedCalls.Should().BeEmpty("every CatalogCalls (type, key) pair must be classified");

        var unclassifiedLocalFlows = CatalogCalls.AllLocalFlowIds()
            .Where(id => !BrainFlowDelivery.LandingLocalFlows.Contains(id) && !BrainFlowDelivery.NonLandingLocalFlows.Contains(id))
            .ToList();
        unclassifiedLocalFlows.Should().BeEmpty("every CatalogCalls local-flow id must be classified");

        // Typed (type, key) separation: tracker_action:apply must NOT inherit hygiene_action:apply.
        BrainFlowDelivery.LandingCalls.Should().Contain((CatalogCalls.HygieneAction, "apply"));
        BrainFlowDelivery.LandingCalls.Should().NotContain((CatalogCalls.TrackerAction, "apply"));
        BrainFlowDelivery.NonLandingCalls.Should().NotContain((CatalogCalls.TrackerAction, "apply"));

        // Every non-synthetic call/tool name in the client contract fixtures must be classified.
        var contractDir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "contract");
        foreach (var fileName in new[] { "brain-protocol-contract.v1.json", "server-steps.v1.json" })
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(Path.Combine(contractDir, fileName)))!;
            CheckContractNode(root, fileName);
        }

        static void CheckContractNode(System.Text.Json.Nodes.JsonNode? node, string source)
        {
            if (node is System.Text.Json.Nodes.JsonObject obj)
            {
                var type = obj["type"] is System.Text.Json.Nodes.JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
                if (type == "provider_turn" && obj["allowed_tools"] is System.Text.Json.Nodes.JsonArray tools)
                {
                    foreach (var item in tools.Select(x => x?.GetValue<string>()).OfType<string>())
                        (BrainFlowDelivery.LandingNames.Contains(item) || BrainFlowDelivery.NonLandingNames.Contains(item))
                            .Should().BeTrue($"{source}: provider_turn tool '{item}' must be classified");
                }
                else if (type == CatalogCalls.GitAction && obj["action_key"]?.GetValue<string>() is { } gitKey)
                {
                    (BrainFlowDelivery.LandingCalls.Contains((type, gitKey)) || BrainFlowDelivery.NonLandingCalls.Contains((type, gitKey)))
                        .Should().BeTrue($"{source}: ({type}, {gitKey}) must be classified");
                }
                else if (type is CatalogCalls.ForgeAction or CatalogCalls.TrackerAction or CatalogCalls.HygieneAction
                         && obj["action"]?.GetValue<string>() is { } actKey)
                {
                    (BrainFlowDelivery.LandingCalls.Contains((type, actKey)) || BrainFlowDelivery.NonLandingCalls.Contains((type, actKey)))
                        .Should().BeTrue($"{source}: ({type}, {actKey}) must be classified");
                }
                else if (type == CatalogCalls.ProjectProbe && obj["probes"] is System.Text.Json.Nodes.JsonArray probes)
                {
                    foreach (var p in probes.Select(x => x?.GetValue<string>()).OfType<string>())
                        (BrainFlowDelivery.LandingCalls.Contains((type, p)) || BrainFlowDelivery.NonLandingCalls.Contains((type, p)))
                            .Should().BeTrue($"{source}: ({type}, {p}) must be classified");
                }
                foreach (var (_, child) in obj) CheckContractNode(child, source);
            }
            else if (node is System.Text.Json.Nodes.JsonArray arr)
            {
                foreach (var child in arr) CheckContractNode(child, source);
            }
        }
    }

    [Test]
    public void Tracker_action_apply_is_unknown_and_does_not_inherit_hygiene_apply()
    {
        var spec = new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "step", Title = "Step", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping, Call = new() { Type = CatalogCalls.TrackerAction, Key = "apply" } },
            },
        };
        var dummy = SampleSubFlows.File("sample", Flow("", S("a")));
        var result = BrainFlowDelivery.InspectOwn(dummy, spec);

        result.DeliversChanges.Should().BeTrue();
        result.Unknown.Should().ContainSingle(u => u.Stage == "step" && u.Tool == "tracker_action:apply");
    }

    [Test]
    public void Local_flow_id_and_mcp_tool_classification_work_accurately()
    {
        var dummy = SampleSubFlows.File("sample", Flow("", S("a")));

        var knownLocal = new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "prep", Title = "Prep", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping,
                    Call = new()
                    {
                        Type = CatalogCalls.TrackerAction, Key = CatalogCalls.LocalFlowRun,
                        Params = new() { [CatalogCalls.LocalFlow] = System.Text.Json.JsonSerializer.SerializeToElement(CatalogCalls.PrepareWorktrees) },
                    },
                },
            },
        };
        var knownRes = BrainFlowDelivery.InspectOwn(dummy, knownLocal);
        knownRes.DeliversChanges.Should().BeFalse();
        knownRes.Unknown.Should().BeEmpty();

        var unknownLocal = new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "prep", Title = "Prep", Role = "orchestrator", Kind = CatalogStageKinds.Bookkeeping,
                    Call = new()
                    {
                        Type = CatalogCalls.TrackerAction, Key = CatalogCalls.LocalFlowRun,
                        Params = new() { [CatalogCalls.LocalFlow] = System.Text.Json.JsonSerializer.SerializeToElement("run.future.release") },
                    },
                },
            },
        };
        var unknownRes = BrainFlowDelivery.InspectOwn(dummy, unknownLocal);
        unknownRes.DeliversChanges.Should().BeTrue();
        unknownRes.Unknown.Should().ContainSingle(u => u.Stage == "prep" && u.Tool == "run.future.release");

        // ExactCall.McpTool reports its real tool name (not "McpTool").
        var mcpStep = new InternalStep
        {
            StageId = "diff", Role = BrainRole.Reviewer, RecommendedTier = ModelTier.Fast, Brief = "Check",
            ExactCalls = new List<ExactCall>
            {
                new ExactCall.McpTool("github", "get_pull_request_diff", "schema"),
                new ExactCall.McpTool("custom", "custom_mcp_write", "schema"),
            },
        };
        var mcpRes = BrainFlowDelivery.InspectSteps("mcp-test", new[] { mcpStep });
        mcpRes.DeliversChanges.Should().BeTrue();
        mcpRes.Unknown.Should().ContainSingle(u => u.Stage == "diff" && u.Tool == "custom_mcp_write");
        mcpRes.Reasons.Should().ContainSingle(r => r.Stage == "diff" && r.Tool == "custom_mcp_write");
    }

    [Test]
    public void Changes_files_tracks_editors_shells_read_only_stages_and_unknowns_while_ignoring_gates_and_next_flow()
    {
        var readOnlyShell = SampleSubFlows.File("ro-shell", Flow("", S("scan", """ "read_only": true, "allowed_tools": ["read", "bash"] """)));
        var roRes = BrainFlowDelivery.InspectOwn(readOnlyShell);
        roRes.DeliversChanges.Should().BeFalse();
        roRes.ChangesFiles.Should().ContainSingle(c => c.Stage == "scan" && c.Tool == "bash");

        var gateWithTools = SampleSubFlows.File("gate-tools", Flow("", S("a"), S("g", """ "allowed_tools": ["edit", "bash"], "human_approval_action": "doc.accept.plan" """, "gate")));
        var gateRes = BrainFlowDelivery.InspectOwn(gateWithTools);
        gateRes.ChangesFiles.Should().BeEmpty();

        var duplicateA = SampleSubFlows.File("dup", Flow("", S("a")));
        var duplicateB = SampleSubFlows.File("dup", Flow("", S("b")));
        FluentActions.Invoking(() => BrainFlowDelivery.InspectAll(new[] { duplicateA, duplicateB }))
            .Should().Throw<FormatException>().WithMessage("*duplicate*");
    }

    [TestCase(""" "call": {"type": "git_action", "key": "commit"} """, "bookkeeping", "commit", TestName = "Call_commit_lands")]
    [TestCase(""" "call": {"type": "git_action", "key": "push"} """, "bookkeeping", "push", TestName = "Call_push_lands")]
    [TestCase(""" "call": {"type": "git_action", "key": "open_pull_request"} """, "bookkeeping", "open_pull_request", TestName = "Call_open_pr_lands")]
    [TestCase(""" "call": {"type": "git_action", "key": "merge"} """, "bookkeeping", "merge", TestName = "Call_merge_lands")]
    [TestCase(""" "call": {"type": "git_action", "key": "merge_pull_request"} """, "bookkeeping", "merge_pull_request", TestName = "Call_merge_pr_lands")]
    [TestCase(""" "reads_stages": ["first"], "call": {"type": "tracker_action", "key": "git.release.publish", "params": {"items": {"from": "first.items"}}} """, "bookkeeping", "git.release.publish", TestName = "Call_release_publish_lands")]
    [TestCase(""" "call": {"type": "hygiene_action", "key": "apply"} """, "bookkeeping", "apply", TestName = "Call_hygiene_apply_lands")]
    [TestCase(""" "after": [{"type": "git_action", "key": "commit"}] """, "work", "commit", TestName = "After_commit_lands")]
    [TestCase(""" "action_key": "git.commit" """, "bookkeeping", "git.commit", TestName = "ActionKey_git_commit_lands")]
    [TestCase(""" "action_key": "git.push" """, "bookkeeping", "git.push", TestName = "ActionKey_git_push_lands")]
    [TestCase(""" "action_key": "forge.pr.create" """, "bookkeeping", "forge.pr.create", TestName = "ActionKey_pr_create_lands")]
    [TestCase(""" "action_key": "forge.pr.merge.default" """, "bookkeeping", "forge.pr.merge.default", TestName = "ActionKey_pr_merge_lands")]
    [TestCase(""" "action_key": "git.release.publish" """, "bookkeeping", "git.release.publish", TestName = "ActionKey_release_publish_lands")]
    [TestCase(""" "human_approval_action": "git.history.rewrite" """, "work", "git.history.rewrite", TestName = "NonGate_approval_history_rewrite_lands")]
    [TestCase(""" "human_approval_action": "git.merge.local" """, "work", "git.merge.local", TestName = "NonGate_approval_merge_local_lands")]
    [TestCase(""" "action_key": "git.pull" """, "bookkeeping", "git.pull", TestName = "ActionKey_git_pull_lands")]
    [TestCase(""" "allowed_tools": ["git_pull"] """, "work", "git_pull", TestName = "Tool_git_pull_lands")]
    [TestCase(""" "action_key": "forge.repo.create" """, "bookkeeping", "forge.repo.create", TestName = "ActionKey_forge_repo_create_lands")]
    [TestCase(""" "allowed_tools": ["forge_repo_create"] """, "work", "forge_repo_create", TestName = "Tool_forge_repo_create_lands")]
    [TestCase(""" "allowed_tools": ["read", "git_commit"] """, "work", "git_commit", TestName = "Tool_git_commit_lands")]
    [TestCase(""" "allowed_tools": ["git_merge_local"] """, "work", "git_merge_local", TestName = "Tool_git_merge_local_lands")]
    [TestCase(""" "allowed_tools": ["git_history_rewrite"] """, "work", "git_history_rewrite", TestName = "Tool_git_history_rewrite_lands")]
    public void Landing_kinds_are_true_with_reason_and_no_unknowns(string fields, string kind, string expectedTool)
    {
        var file = SampleSubFlows.File("sample", Flow("", S("first"), S("land", fields, kind)));
        new BrainFlowFacts(file).Spec.Should().NotBeNull("test fixture must be a valid spec");
        var result = BrainFlowDelivery.InspectOwn(file);

        result.DeliversChanges.Should().BeTrue();
        result.Unknown.Should().BeEmpty();
        result.Reasons.Should().ContainSingle(r => r.Stage == "land" && r.Tool == expectedTool && r.Via.Count == 0);
    }

    [TestCase(""" "allowed_tools": ["read", "grep", "glob", "git_read", "forge_read", "tracker_read"] """, "work", TestName = "Reading_does_not_land")]
    [TestCase(""" "allowed_tools": ["web_fetch", "web_search"] """, "work", TestName = "Web_does_not_land")]
    [TestCase(""" "allowed_tools": ["read", "edit", "write", "fs_write_ci", "fs_write_infra", "fs_delete_untracked"] """, "work", TestName = "Worktree_edits_do_not_land")]
    [TestCase(""" "allowed_tools": ["read", "test_run", "run_tests", "run_lint"], "after": [{"type": "verify_gate", "checks": ["tests", "lint"]}] """, "work", TestName = "Tests_and_verify_gate_do_not_land")]
    [TestCase(""" "human_approval_action": "forge.pr.merge.default" """, "gate", TestName = "Gate_does_not_land_even_for_merge")]
    [TestCase(""" "human_approval_action": "release.publish" """, "gate", TestName = "Gate_does_not_land_even_for_release")]
    [TestCase(""" "allowed_tools": ["read", "bash"] """, "work", TestName = "Shell_by_itself_does_not_land")]
    [TestCase(""" "reads_stages": ["first"], "call": {"type": "tracker_action", "key": "tracker.issue.create", "params": {"items": {"from": "first.items"}}} """, "bookkeeping", TestName = "Tracker_does_not_land")]
    [TestCase(""" "reads_stages": ["first"], "call": {"type": "forge_action", "key": "forge.pr.comment", "params": {"items": {"from": "first.items"}}} """, "bookkeeping", TestName = "Pr_comment_does_not_land")]
    [TestCase(""" "reads_stages": ["first"], "call": {"type": "git_action", "key": "git.branch.delete.local", "params": {"items": {"from": "first.items"}}} """, "bookkeeping", TestName = "Local_branch_delete_does_not_land")]
    [TestCase(""" "action_key": "message.send.team" """, "bookkeeping", TestName = "Messages_do_not_land")]
    [TestCase(""" "action_key": "tracker.doc.publish" """, "bookkeeping", TestName = "Documents_do_not_land")]
    [TestCase(""" "action_key": "deploy.production" """, "bookkeeping", TestName = "Deploys_do_not_land")]
    [TestCase(""" "human_approval_action": "infra.apply", "allowed_tools": ["infra_apply", "infra_destroy"] """, "work", TestName = "Infrastructure_does_not_land")]
    [TestCase(""" "human_approval_action": "db.migrate.production", "allowed_tools": ["db_migrate_production", "db_write_production"] """, "work", TestName = "Databases_do_not_land")]
    [TestCase(""" "action_key": "secret.rotate", "allowed_tools": ["secret_rotate"] """, "bookkeeping", TestName = "Secrets_do_not_land")]
    [TestCase(""" "action_key": "git.fetch" """, "bookkeeping", TestName = "ActionKey_git_fetch_does_not_land")]
    [TestCase(""" "allowed_tools": ["git_fetch"] """, "work", TestName = "Tool_git_fetch_does_not_land")]
    [TestCase(""" "proof_kind": "action_done", "allowed_tools": ["read", "bash"] """, "work", TestName = "Bare_action_done_proof_with_shell_does_not_land")]
    public void Non_landing_kinds_are_false_with_no_reasons_or_unknowns(string fields, string kind)
    {
        var file = SampleSubFlows.File("sample", Flow("", S("first"), S("step", fields, kind)));
        new BrainFlowFacts(file).Spec.Should().NotBeNull("test fixture must be a valid spec");
        var result = BrainFlowDelivery.InspectOwn(file);

        result.DeliversChanges.Should().BeFalse();
        result.Reasons.Should().BeEmpty();
        result.Unknown.Should().BeEmpty();
    }

    [TestCase(""" "allowed_tools": ["unclassified_tool"] """, "work", "unclassified_tool", TestName = "Unknown_tool_lands_and_reports_unknown")]
    [TestCase(""" "action_key": "unclassified.action" """, "bookkeeping", "unclassified.action", TestName = "Unknown_action_key_lands_and_reports_unknown")]
    [TestCase(""" "human_approval_action": "unclassified.approval" """, "work", "unclassified.approval", TestName = "Unknown_approval_action_lands_and_reports_unknown")]
    public void Unknown_names_count_as_landing_and_are_reported_in_unknown(string fields, string kind, string name)
    {
        var file = SampleSubFlows.File("sample", Flow("", S("first"), S("step", fields, kind)));
        new BrainFlowFacts(file).Spec.Should().NotBeNull("test fixture must be a valid spec");
        var result = BrainFlowDelivery.InspectOwn(file);

        result.DeliversChanges.Should().BeTrue();
        result.Reasons.Should().ContainSingle(r => r.Stage == "step" && r.Tool == name && r.Via.Count == 0);
        result.Unknown.Should().ContainSingle(u => u.Stage == "step" && u.Tool == name);
    }

    [Test]
    public void Provider_turn_named_sync_lands_while_other_names_and_sync_gate_do_not()
    {
        var syncWork = SampleSubFlows.File("sample-sync", Flow("", S("first"), S("sync", """ "allowed_tools": ["read", "grep", "glob"] """, "work")));
        var otherWork = SampleSubFlows.File("sample-other", Flow("", S("first"), S("prepare", """ "allowed_tools": ["read", "grep", "glob"] """, "work")));
        var syncGate = SampleSubFlows.File("sample-gate", Flow("", S("first"), S("sync", """ "human_approval_action": "doc.accept.plan" """, "gate")));

        var syncRes = BrainFlowDelivery.InspectOwn(syncWork);
        syncRes.DeliversChanges.Should().BeTrue();
        syncRes.Unknown.Should().BeEmpty();
        syncRes.Reasons.Should().ContainSingle(r => r.Stage == "sync" && r.Tool == "sync" && r.Via.Count == 0);

        var otherRes = BrainFlowDelivery.InspectOwn(otherWork);
        otherRes.DeliversChanges.Should().BeFalse();
        otherRes.Reasons.Should().BeEmpty();

        var gateRes = BrainFlowDelivery.InspectOwn(syncGate);
        gateRes.DeliversChanges.Should().BeFalse();
        gateRes.Reasons.Should().BeEmpty();
    }

    [Test]
    public void Child_flows_propagate_through_two_levels_while_next_flow_does_not()
    {
        var leaf = SampleSubFlows.File("sample-leaf", Flow("", S("deliver", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping")));
        var mid = SampleSubFlows.File("sample-mid", Flow("", S("prep"), S("run_leaf", SubFields("sample-leaf"))));
        var top = SampleSubFlows.File("top", Flow("", S("prep"), S("run_mid", SubFields("sample-mid"))));
        var offerer = BrainCellNextFlowTests.Offering(
            "offerer",
            Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer.Replace("sample-next", "sample-leaf")}}}")),
            next: "sample-leaf");

        var files = SampleSubFlows.WithEngines(new[] { top, mid, leaf, offerer });
        BrainFlowSubflows.Check(files).Refused.Should().BeEmpty("test graph must be accepted by the server");

        var results = BrainFlowDelivery.InspectAll(files)
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results["sample-leaf"].DeliversChanges.Should().BeTrue();
        var leafReason = results["sample-leaf"].Reasons.Should().ContainSingle().Subject;
        (leafReason.Stage, leafReason.Tool).Should().Be(("deliver", "push"));
        leafReason.Via.Should().BeEmpty();

        results["sample-mid"].DeliversChanges.Should().BeTrue();
        var midReason = results["sample-mid"].Reasons.Should().ContainSingle().Subject;
        (midReason.Stage, midReason.Tool).Should().Be(("deliver", "push"));
        midReason.Via.Should().Equal("sample-leaf@1.0.0");

        results["top"].DeliversChanges.Should().BeTrue();
        var topReason = results["top"].Reasons.Should().ContainSingle().Subject;
        (topReason.Stage, topReason.Tool).Should().Be(("deliver", "push"));
        topReason.Via.Should().Equal("sample-mid@1.0.0", "sample-leaf@1.0.0");

        results["offerer"].DeliversChanges.Should().BeFalse("next_flow is only offered and does not count");
        results["offerer"].Reasons.Should().BeEmpty();
    }

    [Test]
    public void Subflow_pin_rules_match_BrainFlowSubflows_Check()
    {
        var reader = SampleSubFlows.File("sample-child", Flow("", S("look", """ "allowed_tools": ["read"] """)), version: "1.0.0");
        var committer = SampleSubFlows.File("sample-child", Flow("", S("commit_it", """ "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")), version: "1.1.0");

        // 1. Unlocked ^1.0.0 -> both server check and delivery inspection refuse.
        var unlockedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "^1.0.0")));
        var unlockedSet = SampleSubFlows.WithEngines(new[] { unlockedParent, reader, committer });
        BrainFlowSubflows.Check(unlockedSet).Refused.Should().NotBeEmpty();
        FluentActions.Invoking(() => BrainFlowDelivery.InspectAll(unlockedSet))
            .Should().Throw<BrainFlowDelivery.MissingChildFlowException>();

        // 2. Exact 1.0.0 locked to 1.1.0 -> inconsistent lock, both refuse.
        var mismatchedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "1.0.0")))
            with { Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-child"] = FlowSemVer.Parse("1.1.0") } };
        var mismatchedSet = SampleSubFlows.WithEngines(new[] { mismatchedParent, reader, committer });
        BrainFlowSubflows.Check(mismatchedSet).Refused.Should().NotBeEmpty();
        FluentActions.Invoking(() => BrainFlowDelivery.InspectAll(mismatchedSet))
            .Should().Throw<BrainFlowDelivery.MissingChildFlowException>();

        // 3. ^1.0.0 validly locked to 1.0.0 -> both accept and parent evaluates to false (does not pick 1.1.0).
        var lockedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "^1.0.0")))
            with { Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-child"] = FlowSemVer.Parse("1.0.0") } };
        var lockedSet = SampleSubFlows.WithEngines(new[] { lockedParent, reader, committer });
        BrainFlowSubflows.Check(lockedSet).Refused.Should().BeEmpty();
        var results = BrainFlowDelivery.InspectAll(lockedSet).ToDictionary(r => $"{r.FlowId}@{r.Version}", StringComparer.Ordinal);
        results["parent@1.0.0"].DeliversChanges.Should().BeFalse("locked to reading child 1.0.0, not committing 1.1.0");
    }

    [Test]
    public void Missing_child_flow_throws_instead_of_returning_false()
    {
        var parent = SampleSubFlows.File("parent", Flow("", S("first"), S("run_missing", SubFields("sample-missing"))));

        FluentActions.Invoking(() => BrainFlowDelivery.InspectAll(new[] { parent }))
            .Should().Throw<BrainFlowDelivery.MissingChildFlowException>()
            .WithMessage("*sample-missing*");
    }

    [Test]
    public void Coded_flows_and_unreadable_flows_match_the_rule()
    {
        var results = BrainFlowDelivery.InspectAll(SampleFlowCell.Flows.ToList())
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results[DesktopCodingPolicy.WorkflowId].DeliversChanges.Should().BeTrue();
        results[DesktopDebugPolicy.WorkflowId].DeliversChanges.Should().BeTrue();
        results[DesktopCyclePolicy.RootWorkflowId].DeliversChanges.Should().BeTrue();
        results[DesktopRequirementsPolicy.WorkflowId].DeliversChanges.Should().BeFalse();
        results[DesktopTriagePolicy.WorkflowId].DeliversChanges.Should().BeFalse("desktop-triage changes the tracker, not the repository");
        results[RepoGitPolicy.GitCommitPushId].DeliversChanges.Should().BeTrue();
        results[RepoGitPolicy.RepoHygieneId].DeliversChanges.Should().BeTrue();
        results[DesktopCyclePolicy.ChildWorkflowId].DeliversChanges.Should().BeTrue();
        results[DesktopCyclePolicy.ChildWorkflowId].Reasons.Should().Contain(r => r.Stage == DesktopCyclePolicy.Implement && r.Tool == "commit");
        results[DesktopCyclePolicy.ChildWorkflowId].Reasons.Should().Contain(r => r.Stage == DesktopCyclePolicy.Repair && r.Tool == "commit");
        results[DesktopCyclePolicy.ChildWorkflowId].Reasons.Should().NotContain(r => r.Tool == "coded");
        results.Values.Should().OnlyContain(r => r.Unknown.Count == 0);

        var unreadable = SampleSubFlows.File("opaque", Flow("", S("a")), change: d =>
        {
            d["customProperties"]!.AsObject().Remove("tamma:catalogSpec");
            d["root"]!["activities"]!.AsArray().Clear();
        });
        var unreadableResult = BrainFlowDelivery.InspectOwn(unreadable);
        unreadableResult.DeliversChanges.Should().BeTrue();
        unreadableResult.Reasons.Should().ContainSingle(r => r.Stage == "" && r.Tool == "unreadable");
    }

    private static string SubFields(string childId)
        => $"\"sub_flow\": {{\"workflow_id\": \"{childId}\", \"version\": \"1.0.0\"}}, \"routes\": {{\"completed\": \"next\", \"escalated\": \"escalate\", \"halted\": \"halt\"}}";
}
