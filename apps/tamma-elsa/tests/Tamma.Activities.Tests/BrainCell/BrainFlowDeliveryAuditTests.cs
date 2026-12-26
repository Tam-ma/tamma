using System.Text.Json;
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
            ["fs.read"] = false,
            ["fs_read"] = false,
            ["fs.read.toolchain"] = false,
            ["fs_read_toolchain"] = false,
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

            // Git, forge and tracker reading -> false
            ["git.read"] = false,
            ["git_read"] = false,
            ["git.fetch"] = false,
            ["git_fetch"] = false,
            ["git_remote"] = false,
            ["git_status"] = false,
            ["diff_stat"] = false,
            ["status"] = false,
            ["hygiene-check"] = false,
            ["scan"] = false,
            ["propose"] = false,
            ["forge.read"] = false,
            ["forge_read"] = false,
            ["tracker.read"] = false,
            ["tracker_read"] = false,
            ["get_pull_request_diff"] = false,

            // Web reading -> false
            ["WebFetch"] = false,
            ["WebSearch"] = false,
            ["web.fetch"] = false,
            ["web.search"] = false,
            ["web_fetch"] = false,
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
            ["tool:file_read"] = false,
            ["tool:get_acceptance_rules"] = false,
            ["tool:git_operations.read"] = false,
            ["tool:git_operations_read"] = false,
            ["tool:git_read"] = false,
            ["tool:git_status"] = false,
            ["tool:issue.find"] = false,
            ["tool:issue.read"] = false,
            ["tool:issue_find"] = false,
            ["tool:issue_read"] = false,
            ["tool:kb_search"] = false,
            ["tool:project.list"] = false,
            ["tool:project_list"] = false,
            ["tool:providers.limits"] = false,
            ["tool:providers.models"] = false,
            ["tool:providers_limits"] = false,
            ["tool:providers_models"] = false,
            ["tool:rag_query"] = false,
            ["tool:search_code"] = false,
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
            ["forge.pr.approve.others"] = false,
            ["forge.pr.checks.wait"] = false,
            ["forge.pr.close.others"] = false,
            ["forge.pr.comment"] = false,
            ["forge.pr.review.comment"] = false,
            ["forge_pr_approve_others"] = false,
            ["forge_pr_close_others"] = false,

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
            [(CatalogCalls.GitAction, "push")] = true,
            [(CatalogCalls.GitAction, "open_pull_request")] = true,
            [(CatalogCalls.GitAction, "merge")] = true,
            [(CatalogCalls.GitAction, CatalogCalls.PrMerge)] = true,
            [(CatalogCalls.GitAction, RepoGitPolicy.Stage)] = true,
            [(CatalogCalls.GitAction, RepoGitPolicy.HygieneCheck)] = false,
            [(CatalogCalls.GitAction, RepoGitPolicy.Propose)] = false,
            [(CatalogCalls.GitAction, RepoGitPolicy.Apply)] = true,
            [(CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}")] = true,
            [(CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}")] = true,
            [(CatalogCalls.GitAction, CatalogCalls.BranchDeleteLocal)] = true,
            [(CatalogCalls.ForgeAction, CatalogCalls.PrComment)] = false,
            [(CatalogCalls.ForgeAction, CatalogCalls.PrReviewComment)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.Mark)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.WriteLabels)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.CreateChildren)] = false,
            [(CatalogCalls.TrackerAction, DesktopTriagePolicy.Unmark)] = false,
            [(CatalogCalls.TrackerAction, CatalogCalls.FileIssue)] = false,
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

        var registeredCalls = CatalogCalls.AllKeys().ToList();
        expectedCallChanges.Keys.Should().BeEquivalentTo(registeredCalls,
            "every registered CatalogCalls (type, key) pair must be in the expected file-change table");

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
        foreach (var (id, expectedCanChange) in expectedLocalFlows)
        {
            var actualCanChange = !BrainFlowDeliveryAudit.NonFileChangingLocalFlows.Contains(id);
            actualCanChange.Should().Be(expectedCanChange, $"file-change classification for local flow '{id}'");
        }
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
