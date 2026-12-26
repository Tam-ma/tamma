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
    public void Landing_and_non_landing_lists_are_disjoint_and_classify_every_CatalogCalls_key()
    {
        BrainFlowDelivery.LandingNames.Intersect(BrainFlowDelivery.NonLandingNames, StringComparer.Ordinal)
            .Should().BeEmpty("every known name must appear on exactly one list");

        var unclassified = CatalogCalls.AllKeys()
            .Where(k => !BrainFlowDelivery.LandingNames.Contains(k.Key) && !BrainFlowDelivery.NonLandingNames.Contains(k.Key))
            .Select(k => $"{k.Type}:{k.Key}")
            .ToList();

        unclassified.Should().BeEmpty("every CatalogCalls key must be classified as landing or non-landing");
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
    public void Child_flows_propagate_through_two_levels_while_next_flow_does_not()
    {
        var leaf = SampleSubFlows.File("leaf", Flow("", S("deliver", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping")));
        var mid = SampleSubFlows.File("mid", Flow("", S("run_leaf", SubFields("leaf"))));
        var top = SampleSubFlows.File("top", Flow("", S("run_mid", SubFields("mid"))));
        var offerer = BrainCellNextFlowTests.Offering(
            "offerer",
            Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer.Replace("sample-next", "leaf")}}}")),
            next: "leaf");

        var results = BrainFlowDelivery.InspectAll(new[] { top, mid, leaf, offerer })
            .ToDictionary(r => r.FlowId, StringComparer.Ordinal);

        results["leaf"].DeliversChanges.Should().BeTrue();
        var leafReason = results["leaf"].Reasons.Should().ContainSingle().Subject;
        (leafReason.Stage, leafReason.Tool).Should().Be(("deliver", "push"));
        leafReason.Via.Should().BeEmpty();

        results["mid"].DeliversChanges.Should().BeTrue();
        var midReason = results["mid"].Reasons.Should().ContainSingle().Subject;
        (midReason.Stage, midReason.Tool).Should().Be(("deliver", "push"));
        midReason.Via.Should().Equal("leaf@1.0.0");

        results["top"].DeliversChanges.Should().BeTrue();
        var topReason = results["top"].Reasons.Should().ContainSingle().Subject;
        (topReason.Stage, topReason.Tool).Should().Be(("deliver", "push"));
        topReason.Via.Should().Equal("mid@1.0.0", "leaf@1.0.0");

        results["offerer"].DeliversChanges.Should().BeFalse("next_flow is only offered and does not count");
        results["offerer"].Reasons.Should().BeEmpty();
    }

    [Test]
    public void Missing_child_flow_throws_instead_of_returning_false()
    {
        var parent = SampleSubFlows.File("parent", Flow("", S("run_missing", SubFields("missing-child"))));

        FluentActions.Invoking(() => BrainFlowDelivery.InspectAll(new[] { parent }))
            .Should().Throw<BrainFlowDelivery.MissingChildFlowException>()
            .WithMessage("*missing-child*");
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
        results[DesktopCyclePolicy.ChildWorkflowId].Reasons.Should().ContainSingle(r => r.Stage == "" && r.Tool == "coded");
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
