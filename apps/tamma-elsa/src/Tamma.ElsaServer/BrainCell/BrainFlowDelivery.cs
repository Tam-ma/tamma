using System.Text.Json;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Decides whether a flow version (or a flow it starts at any depth) lands code in the repository:
/// commits, pushes, opens or merges a pull request, publishes a release from the repository,
/// rewrites its history, pulls or syncs a branch, creates a repository with initial commits, or
/// applies repository git-hygiene changes.
///
/// <para>Registered catalog call <c>(type, key)</c> pairs, client local-flow ids, and supported
/// Desktop tool and action names each belong to exactly one of a landing or non-landing list.
/// Any unclassified name counts as landing (<c>true</c>), as able to change files, and is reported
/// in <see cref="FlowResult.Unknown"/>.</para>
///
/// <para>Also reports <see cref="FlowResult.ChangesFiles"/> for non-gate stages (own or of started
/// child flows at any depth, excluding <c>next_flow</c>) that declare an editing tool, a shell, or
/// an unclassified name. Stages marked <c>read_only</c> are currently counted too; future declared,
/// client-enforced properties (a step that shows the person the files, an enforced read-only step,
/// or an enforced throwaway copy) will provide explicit ways for a flow to pass once implemented.</para>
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
        IReadOnlyList<Reason> ChangesFiles,
        IReadOnlyList<UnknownName> Unknown);

    /// <summary>
    /// Thrown when child-flow graph validation fails (cycle, excess depth, uncallable child,
    /// missing child, or unlocked/inconsistent child pin).
    /// </summary>
    public sealed class MissingChildFlowException(string message) : Exception(message);

    private sealed class CallPairComparer : IEqualityComparer<(string Type, string Key)>
    {
        public static readonly CallPairComparer Ordinal = new();

        public bool Equals((string Type, string Key) x, (string Type, string Key) y)
            => StringComparer.Ordinal.Equals(x.Type, y.Type)
               && StringComparer.Ordinal.Equals(x.Key, y.Key);

        public int GetHashCode((string Type, string Key) obj)
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Type),
                StringComparer.Ordinal.GetHashCode(obj.Key));
    }

    /// <summary>
    /// Catalog and wire <c>(type, key)</c> calls that land code in the repository.
    /// </summary>
    private static readonly HashSet<(string Type, string Key)> s_landingCalls = new(CallPairComparer.Ordinal)
    {
        (CatalogCalls.GitAction, "commit"),
        (CatalogCalls.GitAction, "commit_work_in_progress"),
        (CatalogCalls.GitAction, "push"),
        (CatalogCalls.GitAction, "open_pull_request"),
        (CatalogCalls.GitAction, "merge"),
        (CatalogCalls.GitAction, CatalogCalls.PrMerge),
        (CatalogCalls.GitAction, "sync"),
        (CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}"),
        (CatalogCalls.GitAction, $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}"),
        (CatalogCalls.GitAction, RepoGitPolicy.Apply),
        (CatalogCalls.HygieneAction, "apply"),
        (CatalogCalls.TrackerAction, CatalogCalls.ReleasePublish),
        (CatalogCalls.ForgeAction, CatalogCalls.ReleasePublish),
    };

    /// <summary>
    /// Catalog and wire <c>(type, key)</c> calls that do not land code in the repository.
    /// </summary>
    private static readonly HashSet<(string Type, string Key)> s_nonLandingCalls = new(CallPairComparer.Ordinal)
    {
        (CatalogCalls.GitAction, RepoGitPolicy.Stage),
        (CatalogCalls.GitAction, RepoGitPolicy.HygieneCheck),
        (CatalogCalls.GitAction, RepoGitPolicy.Propose),
        (CatalogCalls.GitAction, CatalogCalls.BranchDeleteLocal),
        (CatalogCalls.GitAction, "diff_stat"),
        (CatalogCalls.GitAction, "status"),
        (CatalogCalls.ForgeAction, CatalogCalls.PrComment),
        (CatalogCalls.ForgeAction, CatalogCalls.PrReviewComment),
        (CatalogCalls.TrackerAction, DesktopTriagePolicy.Mark),
        (CatalogCalls.TrackerAction, DesktopTriagePolicy.WriteLabels),
        (CatalogCalls.TrackerAction, DesktopTriagePolicy.CreateChildren),
        (CatalogCalls.TrackerAction, DesktopTriagePolicy.Unmark),
        (CatalogCalls.TrackerAction, CatalogCalls.FileIssue),
        (CatalogCalls.TrackerAction, "close_issue"),
        (CatalogCalls.TrackerAction, "tracker.issue.create"),
        (CatalogCalls.TrackerAction, "tracker.issue.comment"),
        (CatalogCalls.TrackerAction, "tracker.issue.label"),
        (CatalogCalls.TrackerAction, "tracker.doc.publish"),
        (CatalogCalls.TrackerAction, CatalogCalls.PrComment),
        (CatalogCalls.TrackerAction, CatalogCalls.PrReviewComment),
        (CatalogCalls.TrackerAction, CatalogCalls.BranchDeleteLocal),
        (CatalogCalls.TrackerAction, CatalogCalls.PrChecksWait),
        (CatalogCalls.TrackerAction, CatalogCalls.PreviewTeardown),
        (CatalogCalls.TrackerAction, CatalogCalls.LocalFlowRun),
        (CatalogCalls.TrackerAction, "worktree.create"),
        (CatalogCalls.TrackerAction, "worktree.remove.clean"),
        (CatalogCalls.HygieneAction, "scan"),
        (CatalogCalls.HygieneAction, "propose"),
        (CatalogCalls.ProjectProbe, "project_type"),
        (CatalogCalls.ProjectProbe, "agent_instructions"),
        (CatalogCalls.ProjectProbe, "check_discovery"),
        (CatalogCalls.ProjectProbe, "hygiene_scan"),
        (CatalogCalls.ProjectProbe, "git_status"),
        (CatalogCalls.ProjectProbe, "git_remote"),
    };

    /// <summary>Client local-flow ids (<see cref="CatalogCalls.LocalFlowRun"/>) that land code in the repository.</summary>
    private static readonly HashSet<string> s_landingLocalFlows = new(StringComparer.Ordinal);

    /// <summary>Client local-flow ids (<see cref="CatalogCalls.LocalFlowRun"/>) that do not land code in the repository.</summary>
    private static readonly HashSet<string> s_nonLandingLocalFlows = new(StringComparer.Ordinal)
    {
        CatalogCalls.PrepareWorktrees,
    };

    /// <summary>
    /// Action keys, approval actions and tool names that land code in the repository (commit, push,
    /// pull/sync, open or merge a pull request, create a repository with initial commits, publish a
    /// repository release, rewrite repository history, or generic git write).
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

        // Pulls, syncs, pull requests, merges and repository creation
        "open_pull_request",
        "merge",
        "merge_pull_request",
        "sync",
        "forge.pr.create",
        "forge.pr.merge.default",
        "forge.pr.merge.non_default",
        "forge.pr.merge.others",
        "forge_pr_merge_others",
        "forge.repo.create",
        "forge_repo_create",
        "git.merge.local",
        "git_merge_local",
        "git.pull",
        "git_pull",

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
    /// Action keys, approval actions and tool names that do not land code in the repository:
    /// reading, web, editing files in the worktree only, tests, gates, a shell by itself, and
    /// actions outside the repository (tracker, messages, documents, deploys, infrastructure,
    /// databases, secrets).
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
        "multi_edit",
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

        // Read-only MCP tools
        "get_pull_request_diff",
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
        "git.read",
        "git.restore.file",
        "git.stash",
        "git.switch.ref",
        "git_branch_create",
        "git_branch_delete_local",
        "git_branch_delete_local_unmerged",
        "git_config_local",
        "git_fetch",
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
        "forge_pr_approve_others",
        "forge_pr_close_others",

        // Tracker, triage, issues, documents and diagrams
        "file_issue",
        "close_issue",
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

    /// <summary>
    /// Closed list of editing tools and shells (both dot/snake and harness spellings) that can change
    /// files in the checkout. Any name unknown to the classification lists also counts as able to
    /// change files.
    /// </summary>
    private static readonly HashSet<string> s_changesFilesTools = new(StringComparer.Ordinal)
    {
        // Harness and direct file editors
        "Edit",
        "Write",
        "MultiEdit",
        "edit",
        "write",
        "edit_file",
        "multi_edit",
        "tool:file_write",

        // Filesystem writes, deletes and working-tree file modifications
        "fs.write",
        "fs_write",
        "fs.write.agent_instructions",
        "fs_write_agent_instructions",
        "fs.write.ci",
        "fs_write_ci",
        "fs.write.env",
        "fs_write_env",
        "fs.write.git_hooks",
        "fs_write_git_hooks",
        "fs.write.infra",
        "fs_write_infra",
        "fs.write.lockfile",
        "fs_write_lockfile",
        "fs.delete",
        "fs_delete",
        "fs.delete.untracked",
        "fs_delete_untracked",
        "xcode.signing.change",
        "xcode_signing_change",
        "git.restore.file",
        "git_restore_file",

        // Shells
        "Bash",
        "bash",
        "shell.run.local",
        "shell_run_local",
        "env.shell",
        "env_shell",
    };

    public static IReadOnlySet<(string Type, string Key)> LandingCalls => s_landingCalls;
    public static IReadOnlySet<(string Type, string Key)> NonLandingCalls => s_nonLandingCalls;
    public static IReadOnlySet<string> LandingLocalFlows => s_landingLocalFlows;
    public static IReadOnlySet<string> NonLandingLocalFlows => s_nonLandingLocalFlows;
    public static IReadOnlySet<string> LandingNames => s_landsCode;
    public static IReadOnlySet<string> NonLandingNames => s_doesNotLandCode;
    public static IReadOnlySet<string> FileChangingTools => s_changesFilesTools;

    /// <summary>
    /// Classifies one flow version on its own (without walking child flows). Used by both
    /// <see cref="BrainFlowFacts"/> and <see cref="InspectAll"/>.
    /// </summary>
    public static FlowResult InspectOwn(BrainFlowFile file) => InspectOwn(file, CatalogFlowPolicy.EffectiveSpecOf(file));

    /// <param name="spec">The flow's catalog spec when already parsed; null for coded or unreadable flows.</param>
    internal static FlowResult InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
        => InspectOwnCore(file.FlowId, file.Version, spec, spec is null ? BrainFlowFacts.CodedStepsOf(file.FlowId, protocolVersion: null) : null);

    /// <summary>Classifies an explicit list of coded <see cref="InternalStep"/>s.</summary>
    internal static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> codedSteps)
        => InspectOwnCore(flowId, FlowSemVer.Parse("1.0.0"), spec: null, codedSteps);

    private static FlowResult InspectOwnCore(string flowId, FlowSemVer version, CatalogFlowSpec? spec, IReadOnlyList<InternalStep>? codedSteps)
    {
        var reasons = new List<Reason>();
        var changesFiles = new List<Reason>();
        var unknowns = new List<UnknownName>();

        void ClassifyName(string stage, string name, bool checkFileChanges = true)
        {
            if (s_landsCode.Contains(name))
            {
                reasons.Add(new Reason(stage, name, Array.Empty<string>()));
                if (checkFileChanges && s_changesFilesTools.Contains(name))
                    changesFiles.Add(new Reason(stage, name, Array.Empty<string>()));
            }
            else if (s_doesNotLandCode.Contains(name))
            {
                if (checkFileChanges && s_changesFilesTools.Contains(name))
                    changesFiles.Add(new Reason(stage, name, Array.Empty<string>()));
            }
            else
            {
                reasons.Add(new Reason(stage, name, Array.Empty<string>()));
                unknowns.Add(new UnknownName(stage, name));
                if (checkFileChanges)
                    changesFiles.Add(new Reason(stage, name, Array.Empty<string>()));
            }
        }

        void ClassifyLocalFlow(string stage, string? localFlowId)
        {
            if (string.IsNullOrWhiteSpace(localFlowId))
            {
                var label = $"{CatalogCalls.LocalFlowRun}:(missing)";
                reasons.Add(new Reason(stage, label, Array.Empty<string>()));
                unknowns.Add(new UnknownName(stage, label));
                return;
            }
            if (s_landingLocalFlows.Contains(localFlowId))
            {
                reasons.Add(new Reason(stage, localFlowId, Array.Empty<string>()));
            }
            else if (!s_nonLandingLocalFlows.Contains(localFlowId))
            {
                reasons.Add(new Reason(stage, localFlowId, Array.Empty<string>()));
                unknowns.Add(new UnknownName(stage, localFlowId));
            }
        }

        void ClassifyCall(string stage, string type, string? key, IReadOnlyDictionary<string, JsonElement>? callParams = null)
        {
            if (type == CatalogCalls.VerifyGate) return;
            if (string.IsNullOrWhiteSpace(key))
            {
                reasons.Add(new Reason(stage, type, Array.Empty<string>()));
                unknowns.Add(new UnknownName(stage, type));
                return;
            }
            var pair = (type, key);
            if (s_landingCalls.Contains(pair))
            {
                reasons.Add(new Reason(stage, key, Array.Empty<string>()));
                return;
            }
            if (s_nonLandingCalls.Contains(pair))
            {
                if (type == CatalogCalls.TrackerAction && key == CatalogCalls.LocalFlowRun)
                {
                    string? localFlowId = callParams is not null
                        && callParams.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                        && elem.ValueKind == JsonValueKind.String
                            ? elem.GetString()
                            : null;
                    ClassifyLocalFlow(stage, localFlowId);
                }
                return;
            }
            var label = $"{type}:{key}";
            reasons.Add(new Reason(stage, label, Array.Empty<string>()));
            unknowns.Add(new UnknownName(stage, label));
        }

        void InspectCatalogCall(string stage, CatalogCall call)
            => ClassifyCall(stage, call.Type, call.Key, call.Params);

        if (spec is not null)
        {
            foreach (var stage in spec.Stages)
            {
                if (stage is null) continue;
                var stageId = stage.StageId ?? string.Empty;

                if (stage.Call is { } call)
                    InspectCatalogCall(stageId, call);
                if (stage.After is { } after)
                {
                    foreach (var afterCall in after)
                        if (afterCall is not null) InspectCatalogCall(stageId, afterCall);
                }

                if (stage.IsGate) continue;

                // Desktop executes a provider-turn stage with id "sync" as a branch sync (merge).
                if (stage.IsAiStage && stage.SubFlow is null && string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                    reasons.Add(new Reason(stageId, DesktopCyclePolicy.Sync, Array.Empty<string>()));

                if (!string.IsNullOrWhiteSpace(stage.ActionKey))
                    ClassifyName(stageId, stage.ActionKey);
                if (!string.IsNullOrWhiteSpace(stage.HumanApprovalAction))
                    ClassifyName(stageId, stage.HumanApprovalAction);
                if (stage.AllowedTools is { Count: > 0 } tools)
                {
                    foreach (var tool in tools)
                        if (!string.IsNullOrWhiteSpace(tool)) ClassifyName(stageId, tool);
                }
            }
        }
        else if (codedSteps is not null)
        {
            foreach (var step in codedSteps)
            {
                var stageId = step.StageId ?? string.Empty;
                if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal)
                    && step.ExactCalls.Any(c => c is ExactCall.ProviderTurn))
                {
                    reasons.Add(new Reason(stageId, DesktopCyclePolicy.Sync, Array.Empty<string>()));
                }

                foreach (var call in step.ExactCalls)
                {
                    switch (call)
                    {
                        case ExactCall.ProviderTurn turn:
                            foreach (var tool in turn.AllowedTools)
                                if (!string.IsNullOrWhiteSpace(tool)) ClassifyName(stageId, tool);
                            break;
                        case ExactCall.VerifyGate:
                        case ExactCall.DoneFacts:
                        case ExactCall.VerifyRefusal:
                            break;
                        case ExactCall.GitAction git:
                            ClassifyCall(stageId, CatalogCalls.GitAction, git.ActionKey, git.Params);
                            break;
                        case ExactCall.ForgeAction forge:
                            ClassifyCall(stageId, CatalogCalls.ForgeAction, forge.Action, forge.Params);
                            break;
                        case ExactCall.TrackerAction tracker:
                            ClassifyCall(stageId, CatalogCalls.TrackerAction, tracker.Action, tracker.Params);
                            break;
                        case ExactCall.HygieneAction hygiene:
                            ClassifyCall(stageId, CatalogCalls.HygieneAction, JsonNamingPolicy.SnakeCaseLower.ConvertName(hygiene.Action.ToString()));
                            break;
                        case ExactCall.ProjectProbe probe:
                            foreach (var p in probe.Probes)
                                ClassifyCall(stageId, CatalogCalls.ProjectProbe, JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString()));
                            break;
                        case ExactCall.FileIssue:
                            ClassifyCall(stageId, CatalogCalls.TrackerAction, CatalogCalls.FileIssue);
                            break;
                        case ExactCall.McpTool mcp:
                            ClassifyName(stageId, mcp.Tool);
                            break;
                        default:
                            ClassifyName(stageId, call.GetType().Name);
                            break;
                    }
                }
            }
        }
        else
        {
            var marker = BrainCellFlowRegistry.IsCodedRoot(flowId)
                         || ElsaBrainCellBridgeService.ChildWorkflows.ContainsKey(flowId)
                ? "coded"
                : "unreadable";
            reasons.Add(new Reason(string.Empty, marker, Array.Empty<string>()));
        }

        var sortedReasons = SortAndDeduplicate(reasons);
        var sortedChangesFiles = SortAndDeduplicate(changesFiles);
        var sortedUnknowns = SortAndDeduplicate(unknowns);
        return new FlowResult(flowId, version, sortedReasons.Count > 0, sortedReasons, sortedChangesFiles, sortedUnknowns);
    }

    /// <summary>
    /// Classifies every flow version in <paramref name="files"/>, including child flows at any depth
    /// (excluding <c>next_flow</c> offers). Validates the child graph with <see cref="BrainFlowSubflows.Check"/>
    /// and resolves children using the server's own pinning, pool, engine and refusal rules.
    /// Throws <see cref="FormatException"/> on duplicate flow keys and <see cref="MissingChildFlowException"/>
    /// when child-graph validation fails or a required child version cannot be resolved.
    /// </summary>
    public static IReadOnlyList<FlowResult> InspectAll(IReadOnlyList<BrainFlowFile> files)
    {
        var ordered = files
            .OrderBy(f => f.FlowId, StringComparer.Ordinal)
            .ThenBy(f => f.Version)
            .ToList();

        var byKey = new Dictionary<string, BrainFlowFile>(StringComparer.Ordinal);
        foreach (var file in ordered)
            if (!byKey.TryAdd(file.Key, file))
                throw new FormatException($"duplicate flow definition '{file.Key}'");

        var (_, refused) = BrainFlowSubflows.Check(ordered);
        if (refused.Count > 0)
        {
            var details = string.Join("; ", refused.SelectMany(r => r.Problems.Select(p => $"{r.File.Key}: {p.Detail}")));
            throw new MissingChildFlowException($"invalid child-flow graph: {details}");
        }

        var byId = ordered.ToLookup(f => f.FlowId, StringComparer.Ordinal);
        var specs = ordered.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var refusalFlowsByKey = ordered.ToDictionary(f => f.Key, BrainFlowValidator.RefusalFlowsOf, StringComparer.Ordinal);
        var ownByKey = ordered.ToDictionary(f => f.Key, f => InspectOwn(f, specs[f.Key]), StringComparer.Ordinal);

        var results = new List<FlowResult>(ordered.Count);
        foreach (var file in ordered)
        {
            var own = ownByKey[file.Key];
            var allReasons = new List<Reason>(own.Reasons);
            var allChangesFiles = new List<Reason>(own.ChangesFiles);
            var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };
            CollectChildFacts(file, Array.Empty<string>(), depth: 1, refusalFlowsOnly: false, visited, allReasons, allChangesFiles);
            var sortedReasons = SortAndDeduplicate(allReasons);
            var sortedChangesFiles = SortAndDeduplicate(allChangesFiles);
            results.Add(new FlowResult(file.FlowId, file.Version, sortedReasons.Count > 0, sortedReasons, sortedChangesFiles, own.Unknown));
        }
        return results;

        void CollectChildFacts(
            BrainFlowFile parent,
            IReadOnlyList<string> viaPrefix,
            int depth,
            bool refusalFlowsOnly,
            HashSet<string> visited,
            List<Reason> intoReasons,
            List<Reason> intoChangesFiles)
        {
            var parentSpec = specs[parent.Key];
            var refusalFlows = refusalFlowsByKey[parent.Key];
            foreach (var (child, childRefusalFlowsOnly) in ResolveStartedChildren(parent, parentSpec, refusalFlows, depth, refusalFlowsOnly))
            {
                if (!visited.Add(child.Key)) continue;
                try
                {
                    var nextVia = viaPrefix.Concat(new[] { child.Key }).ToArray();
                    var childOwn = ownByKey[child.Key];
                    foreach (var reason in childOwn.Reasons)
                        intoReasons.Add(new Reason(reason.Stage, reason.Tool, nextVia));
                    foreach (var cf in childOwn.ChangesFiles)
                        intoChangesFiles.Add(new Reason(cf.Stage, cf.Tool, nextVia));
                    CollectChildFacts(child, nextVia, depth + 1, childRefusalFlowsOnly, visited, intoReasons, intoChangesFiles);
                }
                finally
                {
                    visited.Remove(child.Key);
                }
            }
        }

        IEnumerable<(BrainFlowFile Child, bool ChildRefusalFlowsOnly)> ResolveStartedChildren(
            BrainFlowFile parent,
            CatalogFlowSpec? parentSpec,
            IReadOnlySet<string> refusalFlows,
            int depth,
            bool refusalFlowsOnly)
        {
            var subFlowIds = parentSpec?.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (subFlowIds is not null)
            {
                foreach (var undeclared in subFlowIds.Where(id => !parent.Subflows.ContainsKey(id)).OrderBy(id => id, StringComparer.Ordinal))
                    throw new MissingChildFlowException($"{parent.Key}: sub_flow '{undeclared}' is not declared in requires.flows");
            }
            foreach (var (subId, declaredRange) in parent.Subflows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, subId)) continue;
                var ofRefusal = refusalFlows.Contains(subId);
                if (ofRefusal ? depth >= BrainFlowSubflows.MaxDepth : refusalFlowsOnly) continue;

                var hasDeclaredSubFlow = subFlowIds?.Contains(subId) == true;
                if (hasDeclaredSubFlow)
                {
                    if (BrainFlowSubflows.PinOf(parent, parentSpec, subId) is not { } pin)
                        throw new MissingChildFlowException($"{parent.Key}: no pinned version of '{subId}' for '{declaredRange}'");
                    var key = $"{subId}@{pin}";
                    if (!byKey.TryGetValue(key, out var pinned))
                        throw new MissingChildFlowException($"{parent.Key}: missing child flow '{key}'");
                    yield return (pinned, false);
                }
                else
                {
                    // Range resolution is used only where the bridge itself resolves by range (coded children and refusal routes),
                    // matching the bridge's pool, engine and refusal rules.
                    var resolved = new Dictionary<string, BrainFlowFile>(StringComparer.Ordinal);
                    foreach (var pool in Enum.GetValues<CellPool>().Where(parent.RunsIn))
                    {
                        var match = byId[subId]
                            .Where(f => declaredRange.Matches(f.Version)
                                        && f.RunsIn(pool)
                                        && f.RequiresEngine <= BrainEngine.ApiVersion
                                        && f.RequiresEngine <= parent.RequiresEngine)
                            .MaxBy(f => f.Version);
                        if (match is null)
                            throw new MissingChildFlowException($"{parent.Key}: missing child flow '{subId}' matching '{declaredRange}' for pool '{pool.ToWire()}'");
                        resolved[match.Key] = match;
                    }
                    foreach (var child in resolved.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
                        yield return (child, !ofRefusal);
                }
            }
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
