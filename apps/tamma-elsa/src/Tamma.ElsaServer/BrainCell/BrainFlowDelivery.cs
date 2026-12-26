using System.Text.Json;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Decides whether a flow version (or a flow it starts at any depth) lands code in the repository:
/// commits, pushes, opens or merges a pull request, publishes a release from the repository,
/// rewrites its history, or applies repository git-hygiene changes.
///
/// <para>Every call key, action key and tool name known to the engine or the Desktop client's lists
/// belongs to exactly one of <see cref="LandingNames"/> or <see cref="NonLandingNames"/>. Any name
/// on neither list counts as landing (<c>true</c>) and is reported in <see cref="FlowResult.Unknown"/>.</para>
///
/// <para>Shared by <see cref="BrainFlowFacts"/> (runtime catalog and start responses) and the
/// <c>Tamma.FlowRunner delivers-changes</c> command.</para>
/// </summary>
public static class BrainFlowDelivery
{
    public sealed record Reason(string Stage, string Tool, IReadOnlyList<string> Via);

    public sealed record UnknownName(string Stage, string Tool);

    public sealed record FlowResult(
        string FlowId,
        FlowSemVer Version,
        bool DeliversChanges,
        IReadOnlyList<Reason> Reasons,
        IReadOnlyList<UnknownName> Unknown);

    /// <summary>Thrown when a flow version references a started child flow version absent from the folder.</summary>
    public sealed class MissingChildFlowException(string message) : Exception(message);

    /// <summary>
    /// Call keys, action keys and tool names that land code in the repository (commit, push, open or
    /// merge a pull request, publish a repository release, rewrite repository history, or apply repo hygiene).
    /// </summary>
    private static readonly HashSet<string> s_landsCode = new(StringComparer.Ordinal)
    {
        // Commits
        "commit",
        "commit_work_in_progress",
        "git-commit-push.commit",
        "git.commit",
        "git_commit",

        // Pushes
        "push",
        "git-commit-push.push",
        "git.push",
        "git.push.force.shared",

        // Pull requests and merges
        "open_pull_request",
        "merge",
        "merge_pull_request",
        "sync",
        "forge.pr.create",
        "forge.pr.merge.default",
        "forge.pr.merge.non_default",
        "forge.pr.merge.others",
        "forge_pr_merge_others",
        "git.merge.local",
        "git_merge_local",

        // Releases from the repository
        "git.release.publish",
        "git_release_publish",
        "release.publish",
        "release_publish",
        "effect:git.release.create",
        "effect:git_release_create",

        // Repository history rewrites
        "git.history.rewrite",
        "git_history_rewrite",

        // Repository hygiene apply (.gitignore / untrack in git index) and generic git write tool
        "apply",
        "tool:git_operations.write",
        "tool:git_operations_write",
    };

    /// <summary>
    /// Call keys, action keys and tool names that do not land code in the repository: reading, web,
    /// editing files in the worktree only, tests, gates, a shell by itself, and actions outside the
    /// repository (tracker, messages, documents, deploys, infrastructure, databases, secrets).
    /// </summary>
    private static readonly HashSet<string> s_doesNotLandCode = new(StringComparer.Ordinal)
    {
        // Reading, search, worktree edits, shells, checks and tests
        "Bash",
        "Edit",
        "Glob",
        "Grep",
        "MultiEdit",
        "Read",
        "Write",
        "bash",
        "edit",
        "edit_file",
        "glob",
        "grep",
        "read",
        "read_file",
        "search",
        "write",
        "shell.run.local",
        "shell_run_local",
        "env.shell",
        "env_shell",
        "run_lint",
        "run_tests",
        "test.run",
        "test_run",
        "verify_gate",
        "xcode_build",
        "xcode.signing.change",
        "xcode_signing_change",

        // Worktree filesystem & local dependency/process/container/network tools
        "container.run.host",
        "container_run_host",
        "data.read",
        "data_read",
        "deps.add",
        "deps.install",
        "deps_add",
        "deps_install",
        "fs.delete",
        "fs.delete.untracked",
        "fs.read",
        "fs.read.toolchain",
        "fs.write",
        "fs.write.agent_instructions",
        "fs.write.ci",
        "fs.write.env",
        "fs.write.git_hooks",
        "fs.write.infra",
        "fs.write.lockfile",
        "fs_delete",
        "fs_delete_untracked",
        "fs_read",
        "fs_read_toolchain",
        "fs_write",
        "fs_write_agent_instructions",
        "fs_write_ci",
        "fs_write_env",
        "fs_write_git_hooks",
        "fs_write_infra",
        "fs_write_lockfile",
        "net.expose",
        "net.request.local",
        "net.request.local.other",
        "net.request.local.project",
        "net.request.local.service",
        "net.request.local.write",
        "net.request.send",
        "net_expose",
        "net_request_local",
        "net_request_local_other",
        "net_request_local_project",
        "net_request_local_service",
        "net_request_local_write",
        "net_request_send",
        "process.server",
        "process.stop.own",
        "process_server",
        "process_stop_own",
        "project.read",
        "project_read",
        "system.package.install",
        "system.service.control",
        "system_package_install",
        "system_service_control",
        "browser_open_local",
        "device_simulator_input",
        "design_read",

        // Web reading
        "WebFetch",
        "WebSearch",
        "web.fetch",
        "web.search",
        "web_fetch",
        "web_search",

        // Tamma read-only MCP tools
        "mcp__tamma__tamma_connector_list",
        "mcp__tamma__tamma_document_list",
        "mcp__tamma__tamma_provider_status",
        "mcp__tamma__tamma_thread_list",
        "mcp__tamma__tamma_thread_messages",
        "mcp__tamma__tamma_thread_read",
        "mcp__tamma__tamma_workflow_status",

        // Git reading, local branch/ref/worktree/staging/probe/hygiene-check operations (do not land code)
        "diff_stat",
        "status",
        "stage",
        "hygiene-check",
        "scan",
        "propose",
        "git_status",
        "git_remote",
        "project_type",
        "agent_instructions",
        "check_discovery",
        "hygiene_scan",
        "git.branch.create",
        "git.branch.delete.local",
        "git.branch.delete.local.unmerged",
        "git.config.local",
        "git.fetch",
        "git.pull",
        "git.read",
        "git.restore.file",
        "git.stash",
        "git.switch.ref",
        "git_branch_create",
        "git_branch_delete_local",
        "git_branch_delete_local_unmerged",
        "git_config_local",
        "git_fetch",
        "git_pull",
        "git_read",
        "git_restore_file",
        "git_stash",
        "git_switch_ref",
        "worktree.create",
        "worktree.remove.clean",
        "worktree.remove.dirty",
        "worktree_create",
        "worktree_remove_dirty",
        "effect:worktree.create",
        "effect:worktree_create",
        "local_flow.run",
        "run.worktrees.prepare",

        // Forge reading, comments, PR checks, non-merging PR actions
        "forge.read",
        "forge_read",
        "forge.pr.checks.wait",
        "forge.pr.comment",
        "forge.pr.review.comment",
        "forge.pr.approve.others",
        "forge.pr.close.others",
        "forge.repo.create",
        "forge_pr_approve_others",
        "forge_pr_close_others",
        "forge_repo_create",

        // Tracker, triage, issues, documents and diagrams
        "file_issue",
        "triage.mark",
        "labels.write",
        "split.create",
        "triage.labels.write",
        "triage.children.create",
        "triage.unmark",
        "tracker.read",
        "tracker_read",
        "tracker.backlog.apply",
        "tracker.doc.publish",
        "tracker_doc_publish",
        "tracker.issue.comment",
        "tracker.issue.create",
        "tracker.issue.label",
        "tracker.item.archive",
        "tracker.iteration.apply_plan",
        "tracker.iteration.create",
        "tracker.iteration.scope",
        "tracker.iteration.update",
        "tracker.project.create",
        "diagram.render",

        // Messages
        "message.send.outside",
        "message.send.team",
        "message_send_outside",
        "message_send_team",

        // Deploys, infrastructure, cloud, databases, secrets, packages, ops outside the repository
        "access.change",
        "access_change",
        "cert.renew",
        "cert_renew",
        "change_freeze.toggle",
        "checks.weaken",
        "cloud.resource.restart.nonprod",
        "cloud.resource.restart.production",
        "cloud_read_nonprod",
        "cloud_read_production",
        "cloud_resource_restart_nonprod",
        "cloud_resource_restart_production",
        "db.migrate.production",
        "db.restore.scratch",
        "db_migrate_local",
        "db_migrate_production",
        "db_read_local",
        "db_read_production",
        "db_read_shared",
        "db_write_production",
        "deploy.dev",
        "deploy.production",
        "deploy.rollback.production",
        "deploy.staging",
        "deploy_dev",
        "deploy_production",
        "deploy_rollback_production",
        "deploy_staging",
        "dns.apply",
        "dns_apply",
        "env.config.change",
        "env.userdata.read",
        "env_config_change",
        "env_observe_read",
        "env_userdata_read",
        "flag.ramp",
        "host.patch.production",
        "host_patch_production",
        "iac.state.apply",
        "infra.apply",
        "infra.apply.production",
        "infra.destroy",
        "infra_apply",
        "infra_destroy",
        "oncall.approve_rotation",
        "pkg.publish.private",
        "pkg.publish.public",
        "pkg_publish_private",
        "preview.teardown",
        "runbook.step_gate",
        "runbook_step_gate",
        "schedule.create",
        "schedule_create",
        "secret.rotate",
        "secret_rotate",
        "slo.approve_policy",

        // Gate approval keys (never count on gate stages; classified here too if referenced elsewhere)
        "charter.accept",
        "coverage.approve_threshold",
        "design_principles.confirm",
        "doc.accept.backlog_ordering",
        "doc.accept.design",
        "doc.accept.plan",
        "doc.accept.prose",
        "doc.accept.sprint_plan",
        "doc.accept.test_plan",
        "doc.accept.threat_model",
        "doc.accept.ux_spec",
        "golden.approve_each_file",
        "load_test.env_gate",
        "orc.answer.scope",
        "release_train.go_no_go",
        "resilience.env_gate",
        "roadmap.accept",
        "shift_handover.ack",

        // Desktop tool:* names (read/context/test/worktree/chat/tracker)
        "tool:chat.history",
        "tool:chat_history",
        "tool:context.recall",
        "tool:context.search",
        "tool:context_recall",
        "tool:context_search",
        "tool:document_get",
        "tool:document_lineage",
        "tool:file_read",
        "tool:file_write",
        "tool:get_acceptance_rules",
        "tool:git_operations.read",
        "tool:git_operations_read",
        "tool:git_read",
        "tool:git_status",
        "tool:issue.find",
        "tool:issue.read",
        "tool:issue_find",
        "tool:issue_read",
        "tool:kb_search",
        "tool:project.list",
        "tool:project_list",
        "tool:providers.limits",
        "tool:providers.models",
        "tool:providers_limits",
        "tool:providers_models",
        "tool:rag_query",
        "tool:run_tests",
        "tool:search_code",
        "tool:test_run",
        "tool:thread.history",
        "tool:thread.read",
        "tool:thread.wait",
        "tool:thread_history",
        "tool:thread_read",
        "tool:thread_wait",
        "tool:watch.list",
        "tool:watch_list",
    };

    public static IReadOnlySet<string> LandingNames => s_landsCode;
    public static IReadOnlySet<string> NonLandingNames => s_doesNotLandCode;

    /// <summary>
    /// Classifies one flow version on its own (without walking child flows). Used by both
    /// <see cref="BrainFlowFacts"/> and <see cref="InspectAll"/>.
    /// </summary>
    public static FlowResult InspectOwn(BrainFlowFile file) => InspectOwn(file, CatalogFlowPolicy.EffectiveSpecOf(file));

    /// <param name="spec">The flow's catalog spec when already parsed; null for coded or unreadable flows.</param>
    internal static FlowResult InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
    {
        var reasons = new List<Reason>();
        var unknowns = new List<UnknownName>();

        void Classify(string stage, string name)
        {
            if (s_landsCode.Contains(name))
            {
                reasons.Add(new Reason(stage, name, Array.Empty<string>()));
            }
            else if (!s_doesNotLandCode.Contains(name))
            {
                reasons.Add(new Reason(stage, name, Array.Empty<string>()));
                unknowns.Add(new UnknownName(stage, name));
            }
        }

        if (spec is not null)
        {
            foreach (var stage in spec.Stages)
            {
                if (stage is null) continue;
                var stageId = stage.StageId ?? string.Empty;

                if (stage.Call is { } call)
                    InspectCall(stageId, call);
                if (stage.After is { } after)
                {
                    foreach (var afterCall in after)
                        if (afterCall is not null) InspectCall(stageId, afterCall);
                }

                if (stage.IsGate) continue;

                if (!string.IsNullOrWhiteSpace(stage.ActionKey))
                    Classify(stageId, stage.ActionKey);
                if (!string.IsNullOrWhiteSpace(stage.HumanApprovalAction))
                    Classify(stageId, stage.HumanApprovalAction);
                if (stage.AllowedTools is { } tools)
                {
                    foreach (var tool in tools)
                        if (!string.IsNullOrWhiteSpace(tool)) Classify(stageId, tool);
                }
            }

            void InspectCall(string stageId, CatalogCall call)
            {
                if (call.Type == CatalogCalls.VerifyGate) return;
                var name = !string.IsNullOrWhiteSpace(call.Key) ? call.Key : call.Type;
                if (!string.IsNullOrWhiteSpace(name))
                    Classify(stageId, name);
            }
        }
        else if (BrainFlowFacts.CodedStepsOf(file.FlowId, protocolVersion: null) is { } codedSteps)
        {
            foreach (var step in codedSteps)
            {
                var stageId = step.StageId ?? string.Empty;
                foreach (var call in step.ExactCalls)
                {
                    switch (call)
                    {
                        case ExactCall.ProviderTurn turn:
                            foreach (var tool in turn.AllowedTools)
                                if (!string.IsNullOrWhiteSpace(tool)) Classify(stageId, tool);
                            break;
                        case ExactCall.VerifyGate:
                        case ExactCall.DoneFacts:
                        case ExactCall.VerifyRefusal:
                            break;
                        case ExactCall.GitAction git:
                            Classify(stageId, git.ActionKey);
                            break;
                        case ExactCall.ForgeAction forge:
                            Classify(stageId, forge.Action);
                            break;
                        case ExactCall.TrackerAction tracker:
                            Classify(stageId, tracker.Action);
                            break;
                        case ExactCall.HygieneAction hygiene:
                            Classify(stageId, JsonNamingPolicy.SnakeCaseLower.ConvertName(hygiene.Action.ToString()));
                            break;
                        case ExactCall.ProjectProbe probe:
                            foreach (var p in probe.Probes)
                                Classify(stageId, JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString()));
                            break;
                        case ExactCall.FileIssue:
                            Classify(stageId, CatalogCalls.FileIssue);
                            break;
                        default:
                            Classify(stageId, call.GetType().Name);
                            break;
                    }
                }
            }
        }
        else
        {
            var marker = BrainCellFlowRegistry.IsCodedRoot(file.FlowId)
                         || ElsaBrainCellBridgeService.ChildWorkflows.ContainsKey(file.FlowId)
                ? "coded"
                : "unreadable";
            reasons.Add(new Reason(string.Empty, marker, Array.Empty<string>()));
        }

        var sortedReasons = SortAndDeduplicate(reasons);
        var sortedUnknowns = SortAndDeduplicate(unknowns);
        return new FlowResult(file.FlowId, file.Version, sortedReasons.Count > 0, sortedReasons, sortedUnknowns);
    }

    /// <summary>
    /// Classifies every flow version in <paramref name="files"/>, including child flows at any depth
    /// (excluding <c>next_flow</c> offers). Throws <see cref="MissingChildFlowException"/> when a
    /// required child version cannot be found in <paramref name="files"/>.
    /// </summary>
    public static IReadOnlyList<FlowResult> InspectAll(IReadOnlyList<BrainFlowFile> files)
    {
        var ordered = files
            .OrderBy(f => f.FlowId, StringComparer.Ordinal)
            .ThenBy(f => f.Version)
            .ToList();
        var byKey = ordered.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var byId = ordered.ToLookup(f => f.FlowId, StringComparer.Ordinal);
        var specs = ordered.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var ownByKey = ordered.ToDictionary(f => f.Key, f => InspectOwn(f, specs[f.Key]), StringComparer.Ordinal);

        var results = new List<FlowResult>(ordered.Count);
        foreach (var file in ordered)
        {
            var own = ownByKey[file.Key];
            var allReasons = new List<Reason>(own.Reasons);
            var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };
            CollectChildReasons(file, Array.Empty<string>(), visited, allReasons);
            var sortedReasons = SortAndDeduplicate(allReasons);
            results.Add(new FlowResult(file.FlowId, file.Version, sortedReasons.Count > 0, sortedReasons, own.Unknown));
        }
        return results;

        void CollectChildReasons(BrainFlowFile parent, IReadOnlyList<string> viaPrefix, HashSet<string> visited, List<Reason> into)
        {
            var parentSpec = specs[parent.Key];
            foreach (var child in ResolveStartedChildren(parent, parentSpec))
            {
                if (!visited.Add(child.Key)) continue;
                try
                {
                    var nextVia = viaPrefix.Concat(new[] { child.Key }).ToArray();
                    foreach (var reason in ownByKey[child.Key].Reasons)
                        into.Add(new Reason(reason.Stage, reason.Tool, nextVia));
                    CollectChildReasons(child, nextVia, visited, into);
                }
                finally
                {
                    visited.Remove(child.Key);
                }
            }
        }

        IEnumerable<BrainFlowFile> ResolveStartedChildren(BrainFlowFile parent, CatalogFlowSpec? parentSpec)
        {
            var seenChildIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (subId, declaredRange) in parent.Subflows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, subId)) continue;
                seenChildIds.Add(subId);
                yield return ResolveChild(parent, parentSpec, subId, declaredRange);
            }

            if (parentSpec is null) yield break;
            foreach (var sub in parentSpec.Stages.Select(s => s.SubFlow).OfType<CatalogSubFlow>())
            {
                if (!seenChildIds.Add(sub.WorkflowId)) continue;
                if (!FlowVersionRange.TryParse(sub.Version, out var range))
                    throw new MissingChildFlowException($"{parent.Key}: invalid child version range '{sub.Version}' for '{sub.WorkflowId}'");
                yield return ResolveChild(parent, parentSpec, sub.WorkflowId, range);
            }
        }

        BrainFlowFile ResolveChild(BrainFlowFile parent, CatalogFlowSpec? parentSpec, string subId, FlowVersionRange declaredRange)
        {
            if (BrainFlowSubflows.PinOf(parent, parentSpec, subId) is { } pin)
            {
                var key = $"{subId}@{pin}";
                if (byKey.TryGetValue(key, out var pinned)) return pinned;
                throw new MissingChildFlowException($"{parent.Key}: missing child flow '{key}'");
            }

            if (parent.Calls.TryGetValue(subId, out var lockPin))
            {
                var key = $"{subId}@{lockPin}";
                if (byKey.TryGetValue(key, out var locked)) return locked;
                throw new MissingChildFlowException($"{parent.Key}: missing child flow '{key}'");
            }

            var matched = byId[subId].Where(f => declaredRange.Matches(f.Version)).MaxBy(f => f.Version);
            if (matched is not null) return matched;
            throw new MissingChildFlowException($"{parent.Key}: missing child flow '{subId}' matching '{declaredRange}'");
        }
    }

    private static IReadOnlyList<Reason> SortAndDeduplicate(List<Reason> reasons)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<Reason>();
        foreach (var r in reasons)
        {
            var key = $"{r.Stage}\0{r.Tool}\0{string.Join('\0', r.Via)}";
            if (seen.Add(key)) unique.Add(r);
        }
        unique.Sort(CompareReason);
        return unique;
    }

    private static int CompareReason(Reason a, Reason b)
    {
        var c = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
        if (c != 0) return c;
        c = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
        if (c != 0) return c;
        var len = Math.Min(a.Via.Count, b.Via.Count);
        for (var i = 0; i < len; i++)
        {
            c = StringComparer.Ordinal.Compare(a.Via[i], b.Via[i]);
            if (c != 0) return c;
        }
        return a.Via.Count.CompareTo(b.Via.Count);
    }

    private static IReadOnlyList<UnknownName> SortAndDeduplicate(List<UnknownName> unknowns)
        => unknowns
            .Distinct()
            .OrderBy(u => u.Stage, StringComparer.Ordinal)
            .ThenBy(u => u.Tool, StringComparer.Ordinal)
            .ToList();
}
