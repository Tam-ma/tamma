using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit tests for <see cref="BrainFlowDeliveryAudit"/>: independent expected tables for every known
/// tool/action name and registered catalog call, typed call and local-flow file-change coverage,
/// per-pool graph checking, unused dependency rejection, and <c>next_flow</c> isolation.
/// </summary>
[TestFixture]
public class BrainFlowDeliveryAuditTests
{
    [Test]
    public void Every_known_name_matches_the_independent_file_change_expected_table()
    {
        // Independent expected table: name -> true if it can change files in the checkout, false if it cannot.
        // Adding a name to BrainFlowDelivery without updating this table fails this test.
        var expectedCanChangeFiles = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            // Reading files and read-only local/env/cloud/db/probe tools -> false
            ["Glob"] = false,
            ["Grep"] = false,
            ["Read"] = false,
            ["glob"] = false,
            ["grep"] = false,
            ["read"] = false,
            ["read_file"] = false,
            ["search"] = false,
            ["fs.read"] = true,
            ["fs_read"] = true,
            ["fs.read.toolchain"] = true,
            ["fs_read_toolchain"] = true,
            ["project.read"] = false,
            ["project_read"] = false,
            ["design_read"] = false,
            ["data.read"] = false,
            ["data_read"] = false,
            ["env.userdata.read"] = false,
            ["env_userdata_read"] = false,
            ["env_observe_read"] = false,
            ["cloud_read_nonprod"] = false,
            ["cloud_read_production"] = false,
            ["db_read_local"] = false,
            ["db_read_production"] = false,
            ["db_read_shared"] = false,
            ["agent_instructions"] = false,
            ["check_discovery"] = false,
            ["hygiene_scan"] = false,
            ["project_type"] = false,

            // Git, forge and tracker reading -> shell-backed or checkout-creating names are true
            ["git.read"] = true,
            ["git_read"] = true,
            ["git.fetch"] = true,
            ["git_fetch"] = true,
            ["git_remote"] = false,
            ["git_status"] = false,
            ["diff_stat"] = true,
            ["status"] = true,
            ["hygiene-check"] = false,
            ["scan"] = false,
            ["propose"] = false,
            ["forge.read"] = true,
            ["forge_read"] = true,
            ["tracker.read"] = true,
            ["tracker_read"] = true,
            ["get_pull_request_diff"] = false,

            // Web reading -> web.fetch / web_fetch grant shell in Desktop v0.1.81
            ["WebFetch"] = false,
            ["WebSearch"] = false,
            ["web.fetch"] = true,
            ["web.search"] = false,
            ["web_fetch"] = true,
            ["web_search"] = false,

            // Read-only context and MCP tools -> false
            ["mcp__tamma__tamma_connector_list"] = false,
            ["mcp__tamma__tamma_document_list"] = false,
            ["mcp__tamma__tamma_provider_status"] = false,
            ["mcp__tamma__tamma_thread_list"] = false,
            ["mcp__tamma__tamma_thread_messages"] = false,
            ["mcp__tamma__tamma_thread_read"] = false,
            ["mcp__tamma__tamma_workflow_status"] = false,
            ["tool:chat.history"] = false,
            ["tool:chat_history"] = false,
            ["tool:context.recall"] = false,
            ["tool:context.search"] = false,
            ["tool:context_recall"] = false,
            ["tool:context_search"] = false,
            ["tool:document_get"] = false,
            ["tool:document_lineage"] = false,
            ["tool:file_read"] = true,
            ["tool:get_acceptance_rules"] = false,
            ["tool:git_operations.read"] = true,
            ["tool:git_operations_read"] = true,
            ["tool:git_read"] = true,
            ["tool:git_status"] = true,
            ["tool:issue.find"] = true,
            ["tool:issue.read"] = true,
            ["tool:issue_find"] = true,
            ["tool:issue_read"] = true,
            ["tool:kb_search"] = false,
            ["tool:project.list"] = false,
            ["tool:project_list"] = false,
            ["tool:providers.limits"] = false,
            ["tool:providers.models"] = false,
            ["tool:providers_limits"] = false,
            ["tool:providers_models"] = false,
            ["tool:rag_query"] = false,
            ["tool:search_code"] = true,
            ["tool:thread.history"] = false,
            ["tool:thread.read"] = false,
            ["tool:thread.wait"] = false,
            ["tool:thread_history"] = false,
            ["tool:thread_read"] = false,
            ["tool:thread_wait"] = false,
            ["tool:watch.list"] = false,
            ["tool:watch_list"] = false,

            // Pure tracker and forge non-checkout actions -> false
            ["close_issue"] = false,
            ["file_issue"] = false,
            ["labels.write"] = false,
            ["split.create"] = false,
            ["triage.mark"] = false,
            ["triage.labels.write"] = false,
            ["triage.children.create"] = false,
            ["triage.unmark"] = false,
            ["tracker.backlog.apply"] = false,
            ["tracker.doc.publish"] = false,
            ["tracker_doc_publish"] = false,
            ["tracker.issue.comment"] = false,
            ["tracker.issue.create"] = false,
            ["tracker.issue.label"] = false,
            ["tracker.item.archive"] = false,
            ["tracker.iteration.apply_plan"] = false,
            ["tracker.iteration.create"] = false,
            ["tracker.iteration.scope"] = false,
            ["tracker.iteration.update"] = false,
            ["tracker.project.create"] = false,
            ["forge.pr.approve.others"] = true,
            ["forge.pr.checks.wait"] = false,
            ["forge.pr.close.others"] = true,
            ["forge.pr.comment"] = false,
            ["forge.pr.review.comment"] = false,
            ["forge_pr_approve_others"] = true,
            ["forge_pr_close_others"] = true,

            // Pure messages -> false
            ["message.send.outside"] = false,
            ["message.send.team"] = false,
            ["message_send_outside"] = false,
            ["message_send_team"] = false,

            // Pure remote deploys, cloud, production db, secrets, access, ops -> false
            ["access.change"] = false,
            ["access_change"] = false,
            ["cert.renew"] = false,
            ["cert_renew"] = false,
            ["change_freeze.toggle"] = false,
            ["checks.weaken"] = false,
            ["cloud.resource.restart.nonprod"] = false,
            ["cloud.resource.restart.production"] = false,
            ["cloud_resource_restart_nonprod"] = false,
            ["cloud_resource_restart_production"] = false,
            ["db.migrate.production"] = false,
            ["db_migrate_production"] = false,
            ["db_write_production"] = false,
            ["deploy.dev"] = false,
            ["deploy.production"] = false,
            ["deploy.rollback.production"] = false,
            ["deploy.staging"] = false,
            ["deploy_dev"] = false,
            ["deploy_production"] = false,
            ["deploy_rollback_production"] = false,
            ["deploy_staging"] = false,
            ["dns.apply"] = false,
            ["dns_apply"] = false,
            ["env.config.change"] = false,
            ["env_config_change"] = false,
            ["flag.ramp"] = false,
            ["host.patch.production"] = false,
            ["host_patch_production"] = false,
            ["iac.state.apply"] = false,
            ["infra.apply"] = false,
            ["infra.apply.production"] = false,
            ["infra.destroy"] = false,
            ["infra_apply"] = false,
            ["infra_destroy"] = false,
            ["oncall.approve_rotation"] = false,
            ["pkg.publish.private"] = false,
            ["pkg.publish.public"] = false,
            ["pkg_publish_private"] = false,
            ["preview.teardown"] = false,
            ["runbook.step_gate"] = false,
            ["runbook_step_gate"] = false,
            ["schedule.create"] = false,
            ["schedule_create"] = false,
            ["secret.rotate"] = false,
            ["secret_rotate"] = false,
            ["slo.approve_policy"] = false,

            // Document & gate approvals -> false
            ["charter.accept"] = false,
            ["coverage.approve_threshold"] = false,
            ["design_principles.confirm"] = false,
            ["doc.accept.acceptance_criteria"] = false,
            ["doc.accept.backlog_ordering"] = false,
            ["doc.accept.design"] = false,
            ["doc.accept.diagnosis"] = false,
            ["doc.accept.plan"] = false,
            ["doc.accept.prose"] = false,
            ["doc.accept.review"] = false,
            ["doc.accept.sprint_plan"] = false,
            ["doc.accept.test_plan"] = false,
            ["doc.accept.threat_model"] = false,
            ["doc.accept.ux_spec"] = false,
            ["golden.approve_each_file"] = false,
            ["load_test.env_gate"] = false,
            ["orc.answer.scope"] = false,
            ["release_train.go_no_go"] = false,
            ["resilience.env_gate"] = false,
            ["roadmap.accept"] = false,
            ["shift_handover.ack"] = false,

            // Editors, shells, tests/linters/builds, deps, local git/worktree, process/container/local ops, repo writes -> true
            ["Bash"] = true,
            ["Edit"] = true,
            ["MultiEdit"] = true,
            ["Write"] = true,
            ["apply"] = true,
            ["bash"] = true,
            ["browser_open_local"] = true,
            ["commit"] = true,
            ["commit_work_in_progress"] = true,
            ["container.run.host"] = true,
            ["container_run_host"] = true,
            ["db.restore.scratch"] = true,
            ["db_migrate_local"] = true,
            ["deps.add"] = true,
            ["deps.install"] = true,
            ["deps_add"] = true,
            ["deps_install"] = true,
            ["device_simulator_input"] = true,
            ["diagram.render"] = true,
            ["edit"] = true,
            ["edit_file"] = true,
            ["effect:git.release.create"] = true,
            ["effect:git_release_create"] = true,
            ["effect:worktree.create"] = true,
            ["effect:worktree_create"] = true,
            ["env.shell"] = true,
            ["env_shell"] = true,
            ["forge.pr.create"] = true,
            ["forge.pr.merge.default"] = true,
            ["forge.pr.merge.non_default"] = true,
            ["forge.pr.merge.others"] = true,
            ["forge.repo.create"] = true,
            ["forge_pr_merge_others"] = true,
            ["forge_repo_create"] = true,
            ["fs.delete"] = true,
            ["fs.delete.untracked"] = true,
            ["fs.write"] = true,
            ["fs.write.agent_instructions"] = true,
            ["fs.write.ci"] = true,
            ["fs.write.env"] = true,
            ["fs.write.git_hooks"] = true,
            ["fs.write.infra"] = true,
            ["fs.write.lockfile"] = true,
            ["fs_delete"] = true,
            ["fs_delete_untracked"] = true,
            ["fs_write"] = true,
            ["fs_write_agent_instructions"] = true,
            ["fs_write_ci"] = true,
            ["fs_write_env"] = true,
            ["fs_write_git_hooks"] = true,
            ["fs_write_infra"] = true,
            ["fs_write_lockfile"] = true,
            ["git-commit-push.commit"] = true,
            ["git-commit-push.push"] = true,
            ["git.branch.create"] = true,
            ["git.branch.delete.local"] = true,
            ["git.branch.delete.local.unmerged"] = true,
            ["git.commit"] = true,
            ["git.config.local"] = true,
            ["git.history.rewrite"] = true,
            ["git.merge.local"] = true,
            ["git.pull"] = true,
            ["git.push"] = true,
            ["git.push.force.shared"] = true,
            ["git.release.publish"] = true,
            ["git.restore.file"] = true,
            ["git.stash"] = true,
            ["git.switch.ref"] = true,
            ["git_branch_create"] = true,
            ["git_branch_delete_local"] = true,
            ["git_branch_delete_local_unmerged"] = true,
            ["git_commit"] = true,
            ["git_config_local"] = true,
            ["git_history_rewrite"] = true,
            ["git_merge_local"] = true,
            ["git_pull"] = true,
            ["git_release_publish"] = true,
            ["git_restore_file"] = true,
            ["git_stash"] = true,
            ["git_switch_ref"] = true,
            ["local_flow.run"] = true,
            ["merge"] = true,
            ["merge_pull_request"] = true,
            ["multi_edit"] = true,
            ["net.expose"] = true,
            ["net.request.local"] = true,
            ["net.request.local.other"] = true,
            ["net.request.local.project"] = true,
            ["net.request.local.service"] = true,
            ["net.request.local.write"] = true,
            ["net.request.send"] = true,
            ["net_expose"] = true,
            ["net_request_local"] = true,
            ["net_request_local_other"] = true,
            ["net_request_local_project"] = true,
            ["net_request_local_service"] = true,
            ["net_request_local_write"] = true,
            ["net_request_send"] = true,
            ["open_pull_request"] = true,
            ["process.server"] = true,
            ["process.stop.own"] = true,
            ["process_server"] = true,
            ["process_stop_own"] = true,
            ["push"] = true,
            ["release.publish"] = true,
            ["release_publish"] = true,
            ["repo.commit"] = true,
            ["repo.untrack"] = true,
            ["run.worktrees.prepare"] = true,
            ["run_lint"] = true,
            ["run_tests"] = true,
            ["shell.run.local"] = true,
            ["shell_run_local"] = true,
            ["stage"] = true,
            ["sync"] = true,
            ["system.package.install"] = true,
            ["system.service.control"] = true,
            ["system_package_install"] = true,
            ["system_service_control"] = true,
            ["test.run"] = true,
            ["test_run"] = true,
            ["tool:file_write"] = true,
            ["tool:git_operations.write"] = true,
            ["tool:git_operations_write"] = true,
            ["tool:run_tests"] = true,
            ["tool:test_run"] = true,
            ["verify_gate"] = true,
            ["worktree.create"] = true,
            ["worktree.remove.clean"] = true,
            ["worktree.remove.dirty"] = true,
            ["worktree_create"] = true,
            ["worktree_remove_dirty"] = true,
            ["write"] = true,
            ["xcode.signing.change"] = true,
            ["xcode_build"] = true,
            ["xcode_signing_change"] = true,
        };

        var allKnownNames = BrainFlowDelivery.LandingNames
            .Union(BrainFlowDelivery.NonLandingNames, StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        expectedCanChangeFiles.Keys.Should().BeEquivalentTo(allKnownNames,
            "the independent expected table must cover every known name with no missing or extra entries");

        BrainFlowDeliveryAudit.NonFileChangingNames.Except(allKnownNames, StringComparer.Ordinal)
            .Should().BeEmpty("NonFileChangingNames must contain only known names");

        foreach (var (name, expectedCanChange) in expectedCanChangeFiles)
        {
            var actualCanChange = !BrainFlowDeliveryAudit.NonFileChangingNames.Contains(name);
            actualCanChange.Should().Be(expectedCanChange, $"file-change classification for '{name}'");
        }
    }

    [Test]
    public void Every_registered_call_and_local_flow_matches_the_independent_file_change_table()
    {
        var expectedCallChanges = new Dictionary<(string Type, string Key), bool>
        {
            [(CatalogCalls.GitAction, "commit")] = true,
            [(CatalogCalls.GitAction, "commit_work_in_progress")] = true,
            [(CatalogCalls.GitAction, "push")] = true,
            [(CatalogCalls.GitAction, "open_pull_request")] = true,
            [(CatalogCalls.GitAction, "merge")] = true,
            [(CatalogCalls.GitAction, CatalogCalls.PrMerge)] = true,
            [(CatalogCalls.GitAction, "sync")] = true,
            [(CatalogCalls.GitAction, RepoGitPolicy.Stage)] = true,
            [(CatalogCalls.GitAction, RepoGitPolicy.HygieneCheck)] = false,
            [(CatalogCalls.GitAction, RepoGitPolicy.Propose)] = false,
            [(CatalogCalls.GitAction, RepoGitPolicy.Apply)] = true,
            [(CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}")] = true,
            [(CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}")] = true,
            [(CatalogCalls.GitAction, CatalogCalls.BranchDeleteLocal)] = true,
            [(CatalogCalls.GitAction, "status")] = true,
            [(CatalogCalls.GitAction, "diff_stat")] = true,
            [(CatalogCalls.ForgeAction, CatalogCalls.PrComment)] = false,
            [(CatalogCalls.ForgeAction, CatalogCalls.PrReviewComment)] = false,
            [(CatalogCalls.ForgeAction, CatalogCalls.ReleasePublish)] = true,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.Mark)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.WriteLabels)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.CreateChildren)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.Unmark)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.FileIssue)] = false,
            [(CatalogCalls.TrackerAction, "close_issue")] = false,
            [(CatalogCalls.TrackerAction, "tracker.issue.create")] = false,
            [(CatalogCalls.TrackerAction, "tracker.issue.comment")] = false,
            [(CatalogCalls.TrackerAction, "tracker.issue.label")] = false,
            [(CatalogCalls.TrackerAction, "tracker.doc.publish")] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.PrComment)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.PrReviewComment)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.BranchDeleteLocal)] = true,
            [(CatalogCalls.TrackerAction, CatalogCalls.ReleasePublish)] = true,
            [(CatalogCalls.TrackerAction, CatalogCalls.PrChecksWait)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.PreviewTeardown)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.LocalFlowRun)] = false, // delegates to local-flow id
            [(CatalogCalls.TrackerAction, "worktree.create")] = true,
            [(CatalogCalls.TrackerAction, "worktree.remove.clean")] = true,
            [(CatalogCalls.HygieneAction, "scan")] = false,
            [(CatalogCalls.HygieneAction, "propose")] = false,
            [(CatalogCalls.HygieneAction, "apply")] = true,
            [(CatalogCalls.ProjectProbe, "project_type")] = false,
            [(CatalogCalls.ProjectProbe, "agent_instructions")] = false,
            [(CatalogCalls.ProjectProbe, "check_discovery")] = false,
            [(CatalogCalls.ProjectProbe, "hygiene_scan")] = false,
            [(CatalogCalls.ProjectProbe, "git_status")] = false,
            [(CatalogCalls.ProjectProbe, "git_remote")] = false,
        };

        var allKnownCalls = CatalogCalls.AllKeys()
            .Union(BrainFlowDelivery.LandingCalls)
            .Union(BrainFlowDelivery.NonLandingCalls)
            .ToList();
        expectedCallChanges.Keys.Should().BeEquivalentTo(allKnownCalls,
            "every registered CatalogCalls and BrainFlowDelivery (type, key) pair must be in the expected file-change table");

        BrainFlowDeliveryAudit.NonFileChangingCalls.Except(expectedCallChanges.Keys)
            .Should().BeEmpty("no production call exemption may exist without an entry in the expected table");

        foreach (var (pair, expectedCanChange) in expectedCallChanges)
        {
            var actualCanChange = !BrainFlowDeliveryAudit.NonFileChangingCalls.Contains(pair);
            actualCanChange.Should().Be(expectedCanChange, $"file-change classification for ({pair.Type}, {pair.Key})");
        }

        var expectedLocalFlows = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [CatalogCalls.PrepareWorktrees] = true,
        };
        expectedLocalFlows.Keys.Should().BeEquivalentTo(CatalogCalls.AllLocalFlowIds());
        BrainFlowDeliveryAudit.NonFileChangingLocalFlows.Except(expectedLocalFlows.Keys, StringComparer.Ordinal)
            .Should().BeEmpty("no production local-flow exemption may exist without an entry in the expected table");
        foreach (var (id, expectedCanChange) in expectedLocalFlows)
        {
            var actualCanChange = !BrainFlowDeliveryAudit.NonFileChangingLocalFlows.Contains(id);
            actualCanChange.Should().Be(expectedCanChange, $"file-change classification for local flow '{id}'");
        }
    }

    [Test]
    public void Desktop_v0_1_81_pinned_table_drives_shell_write_and_closed_list_with_zero_drift()
    {
        // Pinned copy of crates/tamma-workflows/flows/brain-allowed-tools.v1.json from Tam-ma/tamma-desktop tag v0.1.81.
        const string PinnedTag = "v0.1.81";
        const string PinnedSha256 = "5acd938d164a0f116296e199debf4093624625709dd6deb4b2c69f08286b58d4";
        BrainFlowDeliveryAudit.DesktopAllowedToolsSha256.Should().Be(PinnedSha256,
            $"embedded brain-allowed-tools.v1.json must match Desktop {PinnedTag}");

        using var stream = typeof(BrainFlowDeliveryAudit).Assembly.GetManifestResourceStream("brain-allowed-tools.v1.json")!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Should().Be(PinnedSha256);

        var doc = JsonNode.Parse(bytes)!.AsObject();
        var shellNamesInFile = new HashSet<string>(StringComparer.Ordinal);
        var writeNamesInFile = new HashSet<string>(StringComparer.Ordinal);
        var allNamesInFile = new HashSet<string>(StringComparer.Ordinal);

        void RecordEntry(IEnumerable<string> names, JsonArray toolsArray)
        {
            var tools = toolsArray.Select(t => t!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var hasShell = tools.Contains("Bash");
            var hasWrite = tools.Contains("Edit") || tools.Contains("Write") || tools.Contains("MultiEdit");
            foreach (var n in names)
            {
                allNamesInFile.Add(n);
                if (hasShell) shellNamesInFile.Add(n);
                if (hasWrite) writeNamesInFile.Add(n);
            }
        }

        foreach (var entry in doc["harness_tools"]!.AsArray().OfType<JsonObject>())
            RecordEntry(new[] { entry["name"]!.GetValue<string>() }, entry["tools"]!.AsArray());

        foreach (var entry in doc["matrix_actions"]!.AsArray().OfType<JsonObject>())
        {
            var names = new List<string>();
            if (entry["action_id"]?.GetValue<string>() is { } actionId) names.Add(actionId);
            if (entry["name"]?.GetValue<string>() is { } underscoreName) names.Add(underscoreName);
            if (entry["aliases"] is JsonArray aliases)
            {
                foreach (var alias in aliases)
                    if (alias?.GetValue<string>() is { } a) names.Add(a);
            }
            RecordEntry(names, entry["tools"]!.AsArray());
        }

        // Every name in the pinned file must resolve with identical shell/write flags, and none granting
        // Bash, Edit, Write, or MultiEdit may appear in NonFileChangingNames.
        foreach (var name in allNamesInFile)
        {
            var expectedShell = shellNamesInFile.Contains(name);
            var expectedWrite = writeNamesInFile.Contains(name);
            BrainFlowDeliveryAudit.GrantsDesktopShell(name).Should().Be(expectedShell, $"shell flag for '{name}'");
            BrainFlowDeliveryAudit.GrantsDesktopWrite(name).Should().Be(expectedWrite, $"write flag for '{name}'");
            if (expectedShell || expectedWrite)
            {
                BrainFlowDeliveryAudit.CanChangeFiles(name).Should().BeTrue($"'{name}' grants Bash or file edit");
                BrainFlowDeliveryAudit.NonFileChangingNames.Should().NotContain(name);
            }
        }

        // Expected names WITH shell (including both dot and underscore spellings):
        foreach (var shellName in new[]
        {
            "fs.read", "fs_read", "fs.read.toolchain", "fs_read_toolchain",
            "fs.write", "fs_write", "run_tests", "run_lint",
            "shell.run.local", "shell_run_local",
            "git.read", "git_read", "forge.read", "forge_read",
            "tracker.read", "tracker_read", "web.fetch", "web_fetch",
            "deps.add", "deps_add", "deps.install", "deps_install",
            "net.request.local", "net_request_local", "net.request.local.other", "net.request.local.project",
            "net.request.local.service", "net.request.local.write", "net.request.send",
            "git.branch.create", "git.branch.delete.local", "git.branch.delete.local.unmerged",
            "git.commit", "git.config.local", "git.fetch", "git.merge.local", "git.pull",
            "git.release.publish", "git.restore.file", "git.stash", "git.switch.ref",
        })
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(shellName).Should().BeTrue($"'{shellName}' must grant shell per Desktop {PinnedTag}");
            BrainFlowDeliveryAudit.CanChangeFiles(shellName).Should().BeTrue();
            BrainFlowDeliveryAudit.ReasonForName(shellName).Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Shell);
        }

        // Expected read-only names WITHOUT shell (cannot change files):
        foreach (var readName in new[] { "read", "read_file", "grep", "glob", "search", "web_search", "project.read", "project_read", "data.read", "data_read" })
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(readName).Should().BeFalse($"'{readName}' must not grant shell");
            BrainFlowDeliveryAudit.GrantsDesktopWrite(readName).Should().BeFalse($"'{readName}' must not grant write");
            BrainFlowDeliveryAudit.CanChangeFiles(readName).Should().BeFalse($"'{readName}' cannot change files");
        }

        // Expected write-only names WITHOUT shell (no shell, still count as can change files with reason "edit"):
        foreach (var writeOnly in new[] { "edit", "edit_file", "write", "fs.write.ci", "fs_write_ci", "fs.write.lockfile", "fs_write_lockfile" })
        {
            BrainFlowDeliveryAudit.GrantsDesktopShell(writeOnly).Should().BeFalse($"'{writeOnly}' has no shell in Desktop {PinnedTag}");
            BrainFlowDeliveryAudit.GrantsDesktopWrite(writeOnly).Should().BeTrue($"'{writeOnly}' writes files");
            BrainFlowDeliveryAudit.CanChangeFiles(writeOnly).Should().BeTrue($"'{writeOnly}' still changes files without a shell");
            BrainFlowDeliveryAudit.ReasonForName(writeOnly).Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Edit);
        }

        // Unknown name is always refused (can change files, reason "unknown"), never harmless:
        BrainFlowDeliveryAudit.ResolveDesktopTool("totally_unknown_tool_xyz").Found.Should().BeFalse();
        BrainFlowDeliveryAudit.CanChangeFiles("totally_unknown_tool_xyz").Should().BeTrue();
        BrainFlowDeliveryAudit.ReasonForName("totally_unknown_tool_xyz").Should().Be(BrainFlowDeliveryAudit.FileChangeReasons.Unknown);
    }

    [TestCase(CatalogProofKinds.TestsPassed)]
    [TestCase(CatalogProofKinds.LintPassed)]
    [TestCase(CatalogProofKinds.TestsAndLint)]
    public void Proof_kind_checks_count_as_verify_gate_on_own_stages_and_through_children(string proofKind)
    {
        var child = SampleSubFlows.File("child-check", Flow("", S("check", $$""" "allowed_tools": ["read"], "proof_kind": "{{proofKind}}" """)), contract: NoInputs);
        var parent = SampleSubFlows.File("parent-check", Flow("", S("first", """ "allowed_tools": ["read"] """), Sub("run", "child-check", Plain)));
        var set = SampleSubFlows.WithEngines(new[] { child, parent });
        BrainFlowSubflows.Check(set).Refused.Should().BeEmpty();

        var results = BrainFlowDeliveryAudit.InspectAll(set).ToDictionary(r => r.FlowId, StringComparer.Ordinal);
        results["child-check"].ChangesFiles.Should().Contain(c => c.Stage == "check" && c.Tool == CatalogCalls.VerifyGate && c.Via.Count == 0);
        results["child-check"].DeliversChanges.Should().BeFalse();
        results["parent-check"].ChangesFiles.Should().Contain(c =>
            c.Stage == "check" && c.Tool == CatalogCalls.VerifyGate && c.Via.SequenceEqual(new[] { "child-check@1.0.0" }));
        results["parent-check"].DeliversChanges.Should().BeFalse();
    }

    [Test]
    public void Declared_action_on_work_stage_or_human_approval_action_does_not_prove_delivery()
    {
        var workActionKey = SampleSubFlows.File("work-ak", Flow("", S("do_it", """ "allowed_tools": ["read", "edit"], "action_key": "git.commit" """)));
        var workHaa = SampleSubFlows.File("work-haa", Flow("", S("do_it", """ "allowed_tools": ["read", "edit"], "human_approval_action": "git.commit" """)));
        var bookHaa = SampleSubFlows.File("book-haa", Flow("",
            S("do_it", """ "allowed_tools": ["read", "edit"] """),
            S("wait_it", """ "human_approval_action": "git.commit" """, "bookkeeping")));
        var bookAk = SampleSubFlows.File("book-ak", Flow("",
            S("do_it", """ "allowed_tools": ["read", "edit"] """),
            S("land_it", """ "action_key": "git.commit" """, "bookkeeping")));

        var results = BrainFlowDeliveryAudit.InspectAll(SampleSubFlows.WithEngines(new[] { workActionKey, workHaa, bookHaa, bookAk }))
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results["work-ak"].DeliversChanges.Should().BeFalse("action_key on a work stage is not dispatched by CatalogFlowPolicy.StepFor");
        results["work-haa"].DeliversChanges.Should().BeFalse("human_approval_action is an approval wait, not a dispatched call");
        results["book-haa"].DeliversChanges.Should().BeFalse("human_approval_action on bookkeeping is not a dispatched call");
        results["book-ak"].DeliversChanges.Should().BeTrue("action_key on bookkeeping dispatches ExactCall.TrackerAction");
        results["book-ak"].Reasons.Should().ContainSingle(r => r.Stage == "land_it" && r.Tool == "git.commit");
    }

    [Test]
    public void Conditional_impossible_and_failure_path_delivery_is_not_proven()
    {
        // Child with closed input "mode": ["apply", "dry_run"]; commit stage runs only when mode == "apply".
        var condChild = SampleSubFlows.File("cond-child", Flow(
            """ "inputs": {"mode": ["apply", "dry_run"]} """,
            S("edit_step", """ "allowed_tools": ["read", "edit"] """),
            S("commit_step", """ "when": [{"input": "mode", "in": ["apply"]}], "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")),
            contract: """{"inputs":[{"name":"mode","meaning":"Mode","required":true}],"outputs":[{"name":"status","meaning":"How it ended.","codes":["done"]}]}""");

        // Parent passing mode = "dry_run" -> child's commit stage condition is always false -> NOT delivery!
        var dryParent = SampleSubFlows.File("dry-parent", Flow("",
            S("prep", """ "allowed_tools": ["read"] """),
            Sub("run", "cond-child", Plain, inputs: """{"mode": "dry_run"}""")));

        // Parent passing mode = "apply" -> child's commit stage condition is always true -> PROVEN delivery!
        var applyParent = SampleSubFlows.File("apply-parent", Flow("",
            S("prep", """ "allowed_tools": ["read"] """),
            Sub("run", "cond-child", Plain, inputs: """{"mode": "apply"}""")));

        // Stage with contradictory when clauses -> can never be true -> NOT delivery!
        var impossible = SampleSubFlows.File("impossible-cond", Flow(
            """ "inputs": {"mode": ["apply", "dry_run"]} """,
            S("edit_step", """ "allowed_tools": ["read", "edit"] """),
            S("commit_step", """ "when": [{"input": "mode", "in": ["apply"]}, {"input": "mode", "in": ["dry_run"]}], "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")));

        // Landing stage only on failure path (only_on_fail: true) -> NOT delivery!
        var failOnly = SampleSubFlows.File("fail-only-land", Flow("",
            S("edit_step", """ "allowed_tools": ["read", "edit"], "on_fail": {"goto": "undo_commit"} """),
            S("undo_commit", """ "only_on_fail": true, "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")));

        // Undecided stage-result condition -> delivery NOT proven!
        var undecided = SampleSubFlows.File("undecided-cond", Flow("",
            S("decide", """ "allowed_tools": ["read", "edit"], "result": ["yes", "no"], "routes": {"yes": {"goto": "commit_step"}, "no": {"goto": "commit_step"}} """),
            S("commit_step", """ "when": [{"stage": "decide", "in": ["yes"]}], "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")));

        var set = SampleSubFlows.WithEngines(new[] { condChild, dryParent, applyParent, impossible, failOnly, undecided });
        BrainFlowSubflows.Check(set).Refused.Should().BeEmpty();

        var results = BrainFlowDeliveryAudit.InspectAll(set).ToDictionary(r => r.FlowId, StringComparer.Ordinal);
        results["dry-parent"].DeliversChanges.Should().BeFalse("parent passes mode=dry_run so child commit never runs");
        results["dry-parent"].UnprovenDelivery.Should().BeEmpty();
        results["apply-parent"].DeliversChanges.Should().BeTrue("parent passes mode=apply so child commit always runs");
        results["impossible-cond"].DeliversChanges.Should().BeFalse("contradictory when clauses can never be true");
        results["fail-only-land"].DeliversChanges.Should().BeFalse("only_on_fail landing stage only runs on failure");
        results["undecided-cond"].DeliversChanges.Should().BeFalse("undecided stage-result condition does not prove delivery");
        results["undecided-cond"].UnprovenDelivery.Should().ContainSingle(u => u.Stage == "commit_step" && u.Tool == "commit");
    }

    [Test]
    public void Refusal_is_decided_per_pool_before_merging_report()
    {
        // Per-pool masking check: desktop delivers while saas changes files without landing.
        // Merging reasons across pools first would falsely mark delivers_changes=true and clear the refusal;
        // deciding per pool first keeps saas in RefusedPools.
        var editChange = new BrainFlowDeliveryAudit.FileChange("work", "edit", BrainFlowDeliveryAudit.FileChangeReasons.Edit, Array.Empty<string>());
        var commitReason = new BrainFlowDelivery.Reason("land", "commit", new[] { "child@2.0.0" });
        var desktopPool = new BrainFlowDeliveryAudit.PoolResult(
            CellPool.Desktop, DeliversChanges: true,
            new[] { commitReason }, Array.Empty<BrainFlowDeliveryAudit.UnprovenDelivery>(), new[] { editChange }, RefusedInPool: false);
        var saasPool = new BrainFlowDeliveryAudit.PoolResult(
            CellPool.Saas, DeliversChanges: false,
            Array.Empty<BrainFlowDelivery.Reason>(), Array.Empty<BrainFlowDeliveryAudit.UnprovenDelivery>(), new[] { editChange }, RefusedInPool: true);

        var merged = BrainFlowDeliveryAudit.MergePoolResults(
            "masked-flow", FlowSemVer.Parse("1.0.0"), Array.Empty<BrainFlowDelivery.UnknownName>(), new[] { desktopPool, saasPool });
        merged.RefusedPools.Should().Equal("saas");
        merged.DeliversChanges.Should().BeFalse("failing to deliver in saas must not be masked by desktop");
        merged.Reasons.Should().ContainSingle(r => r.Tool == "commit");
        merged.ChangesFiles.Should().ContainSingle(c => c.Tool == "edit" && c.Reason == BrainFlowDeliveryAudit.FileChangeReasons.Edit);

        // End-to-end InspectAll per-pool resolution: desktop-issue-cycle runs in both pools;
        // desktop-coding@1.1.0 (desktop-only) has a refusalRoutes child with bash, whereas
        // desktop-coding@1.0.0 (desktop+saas) does not. InspectAll evaluates each pool's graph separately.
        var refusalHelper = SampleSubFlows.File("tool-availability", Flow("", S("sh", """ "allowed_tools": ["read", "bash"] """)),
            change: d => d["customProperties"]!["tamma:pools"] = new JsonArray("desktop"));
        var coding1 = SampleFlowCell.Flow(DesktopCodingPolicy.WorkflowId);
        var coding2Json = JsonNode.Parse(coding1.Json)!.AsObject();
        coding2Json["customProperties"]!["tamma:flowVersion"] = "1.1.0";
        coding2Json["customProperties"]!["tamma:pools"] = new JsonArray("desktop");
        coding2Json["requires"]!["flows"] = new JsonObject { ["tool-availability"] = "^1.0.0" };
        var codingInit = coding2Json["root"]!["activities"]!.AsArray().OfType<JsonObject>()
            .First(a => a["type"]!.GetValue<string>() == BrainEngine.CodingInitTypeName);
        codingInit["refusalRoutes"] = new JsonObject
        {
            ["expression"] = new JsonObject
            {
                ["type"] = "Literal",
                ["value"] = """{"tool_missing": "flow:tool-availability"}""",
            },
        };
        var coding2 = BrainFlowCatalog.Parse(coding2Json.ToJsonString());
        var subtask = SampleFlowCell.Flow(DesktopCyclePolicy.ChildWorkflowId);
        var cycle = SampleFlowCell.Flow(DesktopCyclePolicy.RootWorkflowId);

        var results = BrainFlowDeliveryAudit.InspectAll(SampleSubFlows.WithEngines(new[] { refusalHelper, coding1, coding2, subtask, cycle }))
            .ToDictionary(r => $"{r.FlowId}@{r.Version}", StringComparer.Ordinal);
        var cycleRes = results[$"{DesktopCyclePolicy.RootWorkflowId}@1.0.0"];
        cycleRes.Pools.Single(p => p.Pool == CellPool.Desktop).ChangesFiles
            .Should().Contain(c => c.Stage == "sh" && c.Tool == "bash" && c.Via.SequenceEqual(new[] { "desktop-coding@1.1.0", "tool-availability@1.0.0" }));
        cycleRes.Pools.Single(p => p.Pool == CellPool.Saas).ChangesFiles
            .Should().NotContain(c => c.Via.Contains("tool-availability@1.0.0"));
    }

    [Test]
    public void Coded_verify_gate_unknown_calls_and_unknown_local_flows_count_in_changes_files()
    {
        var steps = new[]
        {
            new InternalStep
            {
                StageId = "verify", Role = BrainRole.Tester, RecommendedTier = ModelTier.Fast, Brief = "Run checks",
                ExactCalls = new List<ExactCall> { new ExactCall.VerifyGate("verify", new[] { "test" }) },
            },
            new InternalStep
            {
                StageId = "prep", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "Prep",
                ExactCalls = new List<ExactCall>
                {
                    new ExactCall.TrackerAction(CatalogCalls.LocalFlowRun, new Dictionary<string, JsonElement>
                    {
                        [CatalogCalls.LocalFlow] = JsonSerializer.SerializeToElement("run.unknown.op"),
                    }),
                    new ExactCall.McpTool("custom", "unknown_mcp_tool", "schema"),
                },
            },
        };

        var res = BrainFlowDeliveryAudit.InspectSteps("coded-sample", steps);
        res.ChangesFiles.Should().Contain(c => c.Stage == "verify" && c.Tool == CatalogCalls.VerifyGate);
        res.ChangesFiles.Should().Contain(c => c.Stage == "prep" && c.Tool == "run.unknown.op");
        res.ChangesFiles.Should().Contain(c => c.Stage == "prep" && c.Tool == "unknown_mcp_tool");
    }

    [Test]
    public void Subflow_pin_rules_match_BrainFlowSubflows_Check_and_next_flow_is_excluded()
    {
        var reader = SampleSubFlows.File("sample-child", Flow("", S("look", """ "allowed_tools": ["read"] """)), version: "1.0.0");
        var committer = SampleSubFlows.File("sample-child", Flow("", S("commit_it", """ "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")), version: "1.1.0");

        var unlockedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "^1.0.0")));
        var unlockedSet = SampleSubFlows.WithEngines(new[] { unlockedParent, reader, committer });
        BrainFlowSubflows.Check(unlockedSet).Refused.Should().NotBeEmpty();
        FluentActions.Invoking(() => BrainFlowDeliveryAudit.InspectAll(unlockedSet))
            .Should().Throw<BrainFlowDeliveryAudit.MissingChildFlowException>();

        var mismatchedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "1.0.0")))
            with { Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-child"] = FlowSemVer.Parse("1.1.0") } };
        var mismatchedSet = SampleSubFlows.WithEngines(new[] { mismatchedParent, reader, committer });
        BrainFlowSubflows.Check(mismatchedSet).Refused.Should().NotBeEmpty();
        FluentActions.Invoking(() => BrainFlowDeliveryAudit.InspectAll(mismatchedSet))
            .Should().Throw<BrainFlowDeliveryAudit.MissingChildFlowException>();

        var lockedParent = SampleSubFlows.File("parent", Flow("", S("first"), Sub("run", "sample-child", Plain, version: "^1.0.0")))
            with { Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal) { ["sample-child"] = FlowSemVer.Parse("1.0.0") } };
        var offerer = BrainCellNextFlowTests.Offering(
            "offerer",
            Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer.Replace("sample-next", "sample-committer")}}}")),
            next: "sample-committer");
        var offeredCommitter = SampleSubFlows.File("sample-committer", Flow("", S("commit_it", """ "call": {"type": "git_action", "key": "commit"} """, "bookkeeping")), version: "1.0.0");
        var lockedSet = SampleSubFlows.WithEngines(new[] { lockedParent, offerer, offeredCommitter, reader, committer });
        BrainFlowSubflows.Check(lockedSet).Refused.Should().BeEmpty();
        var results = BrainFlowDeliveryAudit.InspectAll(lockedSet).ToDictionary(r => $"{r.FlowId}@{r.Version}", StringComparer.Ordinal);
        results["parent@1.0.0"].DeliversChanges.Should().BeFalse();
        results["parent@1.0.0"].ChangesFiles.Should().BeEmpty();
        results["offerer@1.0.0"].DeliversChanges.Should().BeFalse("next_flow must not propagate delivers_changes");
        results["offerer@1.0.0"].ChangesFiles.Should().BeEmpty("next_flow must not propagate changes_files");
    }
}
