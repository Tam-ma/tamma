using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Audits a directory of Brain flow definitions for proven code delivery (<c>delivers_changes</c>)
/// and file-changing capabilities (<c>changes_files</c>) across started child flows per pool.
/// Used by <c>Tamma.FlowRunner delivers-changes</c>.
///
/// <para>Provider tools (<c>allowed_tools</c>) are resolved strictly against the pinned Desktop
/// <c>v0.1.81</c> tool table (<c>brain-allowed-tools.v1.json</c>). Any provider tool that is absent,
/// unsupported (<c>no_tool_yet</c>), grants <c>Bash</c>, or grants file edits counts as able to
/// change files; absent and unsupported provider tools are also reported as unknown. Provider tools
/// are permissions only and never prove delivery.</para>
///
/// <para>Delivery is decided by a single control-flow graph rule: every path from a file-changing
/// stage to a normal completion must pass an unconditional, non-failure, non-<c>for_each</c> stage
/// that executes a real Desktop <c>v0.1.81</c> landing operation (or starts a child that itself
/// lands on every normal completion), within the effective step budget (including any init activity
/// override), with no file changes afterwards.</para>
/// </summary>
public static class BrainFlowDeliveryAudit
{
    public static class FileChangeReasons
    {
        public const string Edit = "edit";
        public const string Shell = "shell";
        public const string Check = "check";
        public const string Git = "git";
        public const string LocalFlow = "local_flow";
        public const string Unknown = "unknown";
    }

    public sealed record FileChange(
        string Stage,
        string Tool,
        string Reason,
        IReadOnlyList<string> Via);

    public sealed record UnprovenDelivery(
        string Stage,
        string Tool,
        string Condition,
        IReadOnlyList<string> Via);

    public sealed record PoolResult(
        CellPool Pool,
        bool DeliversChanges,
        IReadOnlyList<BrainFlowDelivery.Reason> Reasons,
        IReadOnlyList<UnprovenDelivery> UnprovenDelivery,
        IReadOnlyList<FileChange> ChangesFiles,
        bool RefusedInPool,
        IReadOnlyList<BrainFlowDelivery.UnknownName>? Unknown = null);

    public sealed record FlowResult(
        string FlowId,
        FlowSemVer Version,
        bool DeliversChanges,
        IReadOnlyList<BrainFlowDelivery.Reason> Reasons,
        IReadOnlyList<UnprovenDelivery> UnprovenDelivery,
        IReadOnlyList<FileChange> ChangesFiles,
        IReadOnlyList<BrainFlowDelivery.UnknownName> Unknown,
        IReadOnlyList<string> RefusedPools,
        IReadOnlyList<PoolResult> Pools);

    public sealed record DirectoryReadResult(
        IReadOnlyList<BrainFlowFile> Files,
        IReadOnlyList<string> Errors,
        IReadOnlyDictionary<string, string>? RawFileHashes = null,
        IReadOnlyDictionary<string, string>? RawPromptHashes = null);

    /// <summary>
    /// Thrown when child-flow graph validation fails (cycle, excess depth, uncallable child,
    /// pool mismatch, unused dependency, missing child, or unlocked/inconsistent child pin).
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

    private enum WhenTruth
    {
        AlwaysTrue,
        AlwaysFalse,
        Undecided,
    }

    private readonly record struct WhenEval(WhenTruth Truth, string? Detail);

    private enum DeliveryState
    {
        CleanNotLanded = 0,
        Dirty = 1,
        CleanAndLanded = 2,
    }

    private readonly record struct OutcomeReachability(
        bool CanBeCleanNotLanded,
        bool CanBeDirty,
        bool CanBeCleanAndLanded)
    {
        public OutcomeReachability Merge(OutcomeReachability other)
            => new(
                CanBeCleanNotLanded || other.CanBeCleanNotLanded,
                CanBeDirty || other.CanBeDirty,
                CanBeCleanAndLanded || other.CanBeCleanAndLanded);

        public OutcomeReachability WithState(DeliveryState state) => state switch
        {
            DeliveryState.CleanNotLanded => this with { CanBeCleanNotLanded = true },
            DeliveryState.Dirty => this with { CanBeDirty = true },
            DeliveryState.CleanAndLanded => this with { CanBeCleanAndLanded = true },
            _ => this,
        };
    }

    private sealed record FlowOutcomeSummary(
        Dictionary<string, OutcomeReachability> PerOutcome,
        List<BrainFlowDelivery.Reason> Reasons,
        List<UnprovenDelivery> UnprovenDelivery,
        List<FileChange> ChangesFiles,
        List<BrainFlowDelivery.UnknownName> Unknown)
    {
        public bool AnyNormalEndDirty => PerOutcome.Values.Any(v => v.CanBeDirty);
        public bool AnyNormalEndLanded => PerOutcome.Values.Any(v => v.CanBeCleanAndLanded);
        public bool AlwaysLandsOnEveryNormalEnd
            => PerOutcome.Count > 0
               && PerOutcome.Values.All(v => v.CanBeCleanAndLanded && !v.CanBeDirty && !v.CanBeCleanNotLanded);
    }

    /// <summary>
    /// Typed <c>(type, key)</c> calls executed as code-landing operations by Desktop <c>v0.1.81</c>
    /// (<c>crates/tammad/src/brain_exec.rs</c>: <c>SUPPORTED_GIT_ACTION_KEYS</c> excluding
    /// read-only <c>status</c>/<c>diff_stat</c>; <c>SUPPORTED_TRACKER_ACTION_KEYS</c> contains only
    /// <c>file_issue</c>, which does not land code; <c>hygiene_action</c> returns unsupported).
    /// </summary>
    public static readonly IReadOnlySet<(string Type, string Key)> DesktopLandingExecutors =
        new HashSet<(string Type, string Key)>(CallPairComparer.Ordinal)
        {
            (CatalogCalls.GitAction, "commit"),
            (CatalogCalls.GitAction, "commit_work_in_progress"),
            (CatalogCalls.GitAction, "push"),
            (CatalogCalls.GitAction, "open_pull_request"),
            (CatalogCalls.GitAction, "merge"),
            (CatalogCalls.GitAction, "sync"),
        };

    /// <summary>
    /// Required Elsa init activity type for each coded flow id. A definition without a catalog spec
    /// is recognized as coded only when its id matches and its root contains the corresponding init
    /// activity (and no other coded policy's init activity).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> s_codedInitActivityByFlow =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DesktopCodingPolicy.WorkflowId] = BrainEngine.CodingInitTypeName,
            [DesktopDebugPolicy.WorkflowId] = "Tamma.BrainCell.DesktopDebugInitActivity",
            [DesktopCyclePolicy.RootWorkflowId] = "Tamma.BrainCell.DesktopCycleInitActivity",
            [DesktopCyclePolicy.ChildWorkflowId] = "Tamma.BrainCell.DesktopCycleInitActivity",
            [DesktopRequirementsPolicy.WorkflowId] = BrainEngine.RequirementsInitTypeName,
            [DesktopTriagePolicy.WorkflowId] = "Tamma.BrainCell.DesktopTriageInitActivity",
            [RepoGitPolicy.GitCommitPushId] = "Tamma.BrainCell.RepoGitInitActivity",
            [RepoGitPolicy.RepoHygieneId] = "Tamma.BrainCell.RepoGitInitActivity",
        };

    private static readonly IReadOnlySet<string> s_allCodedInitActivities =
        s_codedInitActivityByFlow.Values.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Closed list of non-provider action and approval names that cannot change files in the
    /// checkout. Provider tools (<c>allowed_tools</c>) never consult this set; they are resolved
    /// strictly against the pinned Desktop <c>v0.1.81</c> tool table.
    /// </summary>
    private static readonly HashSet<string> s_cannotChangeFilesNames = new(StringComparer.Ordinal)
    {
        // Pure file reading and read-only local/env/cloud/db/probe names
        "Glob",
        "Grep",
        "Read",
        "glob",
        "grep",
        "read",
        "read_file",
        "search",
        "project.read",
        "project_read",
        "design_read",
        "data.read",
        "data_read",
        "env.userdata.read",
        "env_userdata_read",
        "env_observe_read",
        "cloud_read_nonprod",
        "cloud_read_production",
        "db_read_local",
        "db_read_production",
        "db_read_shared",
        "agent_instructions",
        "check_discovery",
        "hygiene_scan",
        "project_type",

        // Read-only probe/hygiene/PR diff names
        "git_remote",
        "git_status",
        "hygiene-check",
        "scan",
        "propose",
        "get_pull_request_diff",

        // Web reading without shell backing
        "WebFetch",
        "WebSearch",
        "web.search",
        "web_search",

        // Read-only context and MCP names
        "mcp__tamma__tamma_connector_list",
        "mcp__tamma__tamma_document_list",
        "mcp__tamma__tamma_provider_status",
        "mcp__tamma__tamma_thread_list",
        "mcp__tamma__tamma_thread_messages",
        "mcp__tamma__tamma_thread_read",
        "mcp__tamma__tamma_workflow_status",
        "tool:chat.history",
        "tool:chat_history",
        "tool:context.recall",
        "tool:context.search",
        "tool:context_recall",
        "tool:context_search",
        "tool:document_get",
        "tool:document_lineage",
        "tool:get_acceptance_rules",
        "tool:kb_search",
        "tool:project.list",
        "tool:project_list",
        "tool:providers.limits",
        "tool:providers.models",
        "tool:providers_limits",
        "tool:providers_models",
        "tool:rag_query",
        "tool:thread.history",
        "tool:thread.read",
        "tool:thread.wait",
        "tool:thread_history",
        "tool:thread_read",
        "tool:thread_wait",
        "tool:watch.list",
        "tool:watch_list",

        // Pure tracker and forge non-checkout actions
        "close_issue",
        "file_issue",
        "labels.write",
        "split.create",
        "triage.mark",
        "triage.labels.write",
        "triage.children.create",
        "triage.unmark",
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
        "forge.pr.checks.wait",
        "forge.pr.comment",
        "forge.pr.review.comment",

        // Pure messages
        "message.send.outside",
        "message.send.team",
        "message_send_outside",
        "message_send_team",

        // Pure remote deploys, cloud, production database, secrets, access and ops outside the checkout
        "access.change",
        "access_change",
        "cert.renew",
        "cert_renew",
        "change_freeze.toggle",
        "checks.weaken",
        "cloud.resource.restart.nonprod",
        "cloud.resource.restart.production",
        "cloud_resource_restart_nonprod",
        "cloud_resource_restart_production",
        "db.migrate.production",
        "db_migrate_production",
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
        "env_config_change",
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

        // Document and gate approval actions
        "charter.accept",
        "coverage.approve_threshold",
        "design_principles.confirm",
        DesktopRequirementsPolicy.ApproveActionKey,
        "doc.accept.backlog_ordering",
        "doc.accept.design",
        WaitActions.AcceptDiagnosis,
        WaitActions.AcceptPlan,
        "doc.accept.prose",
        WaitActions.AcceptReview,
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
    };

    /// <summary>
    /// Closed list of typed <c>(type, key)</c> calls that cannot change files in the checkout.
    /// Every other typed call (including <c>verify_gate</c>, <c>git_action/status</c>,
    /// <c>git_action/diff_stat</c>, hygiene apply, worktree calls, commits, merges, syncs,
    /// and unknown calls) counts as able to change files.
    /// </summary>
    private static readonly HashSet<(string Type, string Key)> s_cannotChangeFilesCalls = new(CallPairComparer.Ordinal)
    {
        (CatalogCalls.GitAction, RepoGitPolicy.HygieneCheck),
        (CatalogCalls.GitAction, RepoGitPolicy.Propose),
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
        (CatalogCalls.TrackerAction, CatalogCalls.PrChecksWait),
        (CatalogCalls.TrackerAction, CatalogCalls.PreviewTeardown),
        (CatalogCalls.TrackerAction, CatalogCalls.LocalFlowRun),
        (CatalogCalls.HygieneAction, "scan"),
        (CatalogCalls.HygieneAction, "propose"),
        (CatalogCalls.ProjectProbe, "project_type"),
        (CatalogCalls.ProjectProbe, "agent_instructions"),
        (CatalogCalls.ProjectProbe, "check_discovery"),
        (CatalogCalls.ProjectProbe, "hygiene_scan"),
        (CatalogCalls.ProjectProbe, "git_status"),
        (CatalogCalls.ProjectProbe, "git_remote"),
    };

    /// <summary>
    /// Closed list of client local-flow ids (<see cref="CatalogCalls.LocalFlowRun"/>) that cannot
    /// change files in the checkout. Empty today, so <c>run.worktrees.prepare</c> and unknown local
    /// flows count as able to change files.
    /// </summary>
    private static readonly HashSet<string> s_cannotChangeFilesLocalFlows = new(StringComparer.Ordinal);

    private static readonly HashSet<string> s_editNames = new(StringComparer.Ordinal)
    {
        "Edit",
        "MultiEdit",
        "Write",
        "edit",
        "edit_file",
        "fs.delete",
        "fs.delete.untracked",
        "fs.write",
        "fs.write.agent_instructions",
        "fs.write.ci",
        "fs.write.env",
        "fs.write.git_hooks",
        "fs.write.infra",
        "fs.write.lockfile",
        "fs_delete",
        "fs_delete_untracked",
        "fs_write",
        "fs_write_agent_instructions",
        "fs_write_ci",
        "fs_write_env",
        "fs_write_git_hooks",
        "fs_write_infra",
        "fs_write_lockfile",
        "multi_edit",
        "tool:file_write",
        "write",
    };

    private static readonly HashSet<string> s_checkNames = new(StringComparer.Ordinal)
    {
        "done_facts",
        "run_lint",
        "run_tests",
        "test.run",
        "test_run",
        "tool:run_tests",
        "tool:test_run",
        "verify_gate",
        "verify_refusal",
    };

    private static readonly HashSet<string> s_gitNames = new(StringComparer.Ordinal)
    {
        "apply",
        "commit",
        "commit_work_in_progress",
        "diff_stat",
        "effect:git.release.create",
        "effect:git_release_create",
        "effect:worktree.create",
        "effect:worktree_create",
        "forge.pr.create",
        "forge.pr.merge.default",
        "forge.pr.merge.non_default",
        "forge.pr.merge.others",
        "forge.repo.create",
        "forge_pr_merge_others",
        "forge_repo_create",
        "git-commit-push.commit",
        "git-commit-push.push",
        "git.branch.create",
        "git.branch.delete.local",
        "git.branch.delete.local.unmerged",
        "git.commit",
        "git.config.local",
        "git.history.rewrite",
        "git.merge.local",
        "git.pull",
        "git.push",
        "git.push.force.shared",
        "git.release.publish",
        "git.restore.file",
        "git.stash",
        "git.switch.ref",
        "git_branch_create",
        "git_branch_delete_local",
        "git_branch_delete_local_unmerged",
        "git_commit",
        "git_config_local",
        "git_history_rewrite",
        "git_merge_local",
        "git_pull",
        "git_release_publish",
        "git_restore_file",
        "git_stash",
        "git_switch_ref",
        "merge",
        "merge_pull_request",
        "open_pull_request",
        "push",
        "release.publish",
        "release_publish",
        "repo.commit",
        "repo.untrack",
        "stage",
        "status",
        "sync",
        "tool:git_operations.write",
        "tool:git_operations_write",
        "worktree.create",
        "worktree.remove.clean",
        "worktree.remove.dirty",
        "worktree_create",
        "worktree_remove_dirty",
    };

    public readonly record struct DesktopToolInfo(
        bool Found,
        bool Supported,
        bool GrantsShell,
        bool GrantsWrite,
        IReadOnlyList<string> Tools);

    private sealed class DesktopToolCatalog
    {
        public required string Sha256 { get; init; }
        public required IReadOnlyDictionary<string, DesktopToolInfo> HarnessByName { get; init; }
        public required IReadOnlyDictionary<string, DesktopToolInfo> MatrixByName { get; init; }

        public DesktopToolInfo Resolve(string name)
        {
            // Mirrors Desktop crates/tamma-workflows/src/brain_tools.rs resolve_step_tools:
            // 1. exact match in harness_tools by name
            // 2. exact match in matrix_actions by action_id, underscore name, or alias
            // 3. otherwise unknown (not found)
            if (HarnessByName.TryGetValue(name, out var harness)) return harness;
            if (MatrixByName.TryGetValue(name, out var matrix)) return matrix;
            return default;
        }
    }

    private static readonly Lazy<DesktopToolCatalog> s_desktopTools = new(LoadDesktopToolCatalog);

    private static DesktopToolCatalog LoadDesktopToolCatalog()
    {
        const string resourceName = "brain-allowed-tools.v1.json";
        using var stream = typeof(BrainFlowDeliveryAudit).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{resourceName}'.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var doc = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidOperationException($"Embedded '{resourceName}' is not a JSON object.");

        static DesktopToolInfo MakeInfo(JsonArray? toolsArray, bool supported)
        {
            var tools = toolsArray?.Select(t => t!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            var hasShell = tools.Contains("Bash", StringComparer.Ordinal);
            var hasWrite = tools.Any(t => t is "Edit" or "Write" or "MultiEdit");
            return new DesktopToolInfo(Found: true, Supported: supported, GrantsShell: hasShell, GrantsWrite: hasWrite, Tools: tools);
        }

        var harnessByName = new Dictionary<string, DesktopToolInfo>(StringComparer.Ordinal);
        foreach (var entry in doc["harness_tools"]!.AsArray().OfType<JsonObject>())
        {
            var name = entry["name"]!.GetValue<string>();
            harnessByName[name] = MakeInfo(entry["tools"] as JsonArray, supported: true);
        }

        var matrixByName = new Dictionary<string, DesktopToolInfo>(StringComparer.Ordinal);
        foreach (var entry in doc["matrix_actions"]!.AsArray().OfType<JsonObject>())
        {
            var supported = string.Equals(entry["status"]?.GetValue<string>(), "supported", StringComparison.Ordinal);
            var info = MakeInfo(entry["tools"] as JsonArray, supported);
            var keys = new List<string>();
            if (entry["action_id"]?.GetValue<string>() is { } actionId) keys.Add(actionId);
            if (entry["name"]?.GetValue<string>() is { } underscoreName) keys.Add(underscoreName);
            if (entry["aliases"] is JsonArray aliases)
            {
                foreach (var alias in aliases)
                    if (alias?.GetValue<string>() is { } a) keys.Add(a);
            }
            foreach (var key in keys)
                matrixByName[key] = info;
        }

        return new DesktopToolCatalog
        {
            Sha256 = sha256,
            HarnessByName = harnessByName,
            MatrixByName = matrixByName,
        };
    }

    /// <summary>SHA-256 of the checked-in Desktop <c>brain-allowed-tools.v1.json</c> embedded in this assembly.</summary>
    public static string DesktopAllowedToolsSha256 => s_desktopTools.Value.Sha256;

    /// <summary>Resolves <paramref name="name"/> against the pinned Desktop tool catalog using Desktop's <c>resolve_step_tools</c> rules.</summary>
    public static DesktopToolInfo ResolveDesktopTool(string name) => s_desktopTools.Value.Resolve(name);

    /// <summary>True when Desktop's pinned tool table maps <paramref name="name"/> to a tool list containing <c>Bash</c>.</summary>
    public static bool GrantsDesktopShell(string name) => ResolveDesktopTool(name).GrantsShell;

    /// <summary>True when Desktop's pinned tool table maps <paramref name="name"/> to a tool list containing <c>Edit</c>, <c>Write</c>, or <c>MultiEdit</c>.</summary>
    public static bool GrantsDesktopWrite(string name) => ResolveDesktopTool(name).GrantsWrite;

    /// <summary>
    /// True when <paramref name="name"/> in provider context (<c>allowed_tools</c>) can change files:
    /// only entries that are found, supported, and grant neither shell nor file-edit tools are harmless.
    /// </summary>
    public static bool CanProviderToolChangeFiles(string name)
    {
        var resolved = ResolveDesktopTool(name);
        return !(resolved.Found && resolved.Supported && !resolved.GrantsShell && !resolved.GrantsWrite);
    }

    /// <summary>True when <paramref name="name"/> is absent or unsupported (<c>no_tool_yet</c>) in the pinned Desktop provider tool table.</summary>
    public static bool IsProviderToolUnknown(string name)
    {
        var resolved = ResolveDesktopTool(name);
        return !(resolved.Found && resolved.Supported);
    }

    internal static string? ReasonForProviderTool(string name)
    {
        var resolved = ResolveDesktopTool(name);
        if (!resolved.Found || !resolved.Supported) return FileChangeReasons.Unknown;
        if (resolved.GrantsShell) return FileChangeReasons.Shell;
        if (resolved.GrantsWrite) return FileChangeReasons.Edit;
        return null;
    }

    /// <summary>
    /// True when <paramref name="name"/> (in non-provider context) can change files in the checkout.
    /// </summary>
    public static bool CanChangeFiles(string name)
    {
        var resolved = ResolveDesktopTool(name);
        if (resolved.Found && (resolved.GrantsShell || resolved.GrantsWrite))
            return true;
        return !s_cannotChangeFilesNames.Contains(name);
    }

    public static IReadOnlySet<string> NonFileChangingNames => s_cannotChangeFilesNames;
    public static IReadOnlySet<(string Type, string Key)> NonFileChangingCalls => s_cannotChangeFilesCalls;
    public static IReadOnlySet<string> NonFileChangingLocalFlows => s_cannotChangeFilesLocalFlows;

    internal static string ReasonForName(string name)
    {
        var resolved = ResolveDesktopTool(name);
        if (resolved.Found)
        {
            if (resolved.GrantsShell) return FileChangeReasons.Shell;
            if (resolved.GrantsWrite) return FileChangeReasons.Edit;
        }
        if (s_editNames.Contains(name)) return FileChangeReasons.Edit;
        if (s_checkNames.Contains(name)) return FileChangeReasons.Check;
        if (s_gitNames.Contains(name)) return FileChangeReasons.Git;
        if (name is CatalogCalls.LocalFlowRun or CatalogCalls.PrepareWorktrees) return FileChangeReasons.LocalFlow;
        return FileChangeReasons.Unknown;
    }

    private static string ReasonForCall(string type, string key)
    {
        if (type == CatalogCalls.VerifyGate) return FileChangeReasons.Check;
        var pair = (type, key);
        if (!BrainFlowDelivery.LandingCalls.Contains(pair) && !BrainFlowDelivery.NonLandingCalls.Contains(pair))
            return FileChangeReasons.Unknown;
        return ReasonForName(key);
    }

    private static string ReasonForLocalFlow(string? localFlowId)
        => !string.IsNullOrWhiteSpace(localFlowId)
           && CatalogCalls.AllLocalFlowIds().Contains(localFlowId, StringComparer.Ordinal)
            ? FileChangeReasons.LocalFlow
            : FileChangeReasons.Unknown;

    // ── Path safety, symlink rejection, and strict repository reading ───

    public static bool IsSymlink(string path)
    {
        if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            return fi.LinkTarget is not null || (fi.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        if (Directory.Exists(path))
        {
            var di = new DirectoryInfo(path);
            return di.LinkTarget is not null || (di.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        return false;
    }

    /// <summary>
    /// Resolves every symlinked ancestor and leaf component along <paramref name="path"/> to its
    /// canonical physical filesystem path.
    /// </summary>
    public static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var rest = full[root.Length..];
        var segments = rest.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        var hops = 0;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (hops < 40 && (Directory.Exists(current) || File.Exists(current)))
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                    {
                        current = Path.GetFullPath(target.FullName);
                        hops++;
                    }
                }
            }
        }
        return TrimTrailingSeparator(current);
    }

    private static string TrimTrailingSeparator(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        return path.Length > root.Length
            ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : path;
    }

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(candidate, ancestor, cmp)) return true;
        var prefix = ancestor.EndsWith(Path.DirectorySeparatorChar)
            ? ancestor
            : ancestor + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, cmp);
    }

    private static bool PathsOverlap(string a, string b)
        => IsSameOrDescendant(a, b) || IsSameOrDescendant(b, a);

    /// <summary>
    /// Validates that input roots are not symlinks and that <paramref name="baselineDir"/> does not
    /// physically equal, lie inside, or enclose <paramref name="definitionsDir"/> or its repository root.
    /// </summary>
    public static string? ValidateInputPaths(string definitionsDir, string? enabledPath, string? baselineDir)
    {
        var fullFlows = Path.GetFullPath(definitionsDir);
        if (IsSymlink(fullFlows))
            return $"cannot read the flows: symlink is not allowed: '{definitionsDir}'";

        if (enabledPath is not null)
        {
            var fullEnabled = Path.GetFullPath(enabledPath);
            if (IsSymlink(fullEnabled))
                return $"cannot read --enabled: symlink is not allowed: '{enabledPath}'";
        }

        if (baselineDir is not null)
        {
            var fullBaseline = Path.GetFullPath(baselineDir);
            if (IsSymlink(fullBaseline))
                return $"cannot read --baseline: symlink is not allowed: '{baselineDir}'";
            if (!Directory.Exists(fullBaseline))
                return $"cannot read --baseline: folder does not exist: '{baselineDir}'";

            var baselineReal = ResolveRealPath(fullBaseline);
            var targetBrainReal = ResolveRealPath(fullFlows);
            var targetRepoReal = ResolveRealPath(Path.GetFullPath(Path.Combine(fullFlows, "..")));
            if (PathsOverlap(baselineReal, targetBrainReal) || PathsOverlap(baselineReal, targetRepoReal))
                return "cannot read --baseline: baseline path must be separate from the target flows checkout";
        }

        return null;
    }

    private static void CollectFilesWithoutFollowingSymlinks(string dir, string rootDir, List<string> jsonPaths, List<string> errors)
    {
        if (IsSymlink(dir))
        {
            var rel = Path.GetRelativePath(rootDir, dir).Replace('\\', '/');
            errors.Add($"symlink is not allowed: '{rel}'");
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (IsSymlink(entry))
            {
                var rel = Path.GetRelativePath(rootDir, entry).Replace('\\', '/');
                errors.Add($"symlink is not allowed: '{rel}'");
                continue;
            }
            if (Directory.Exists(entry))
            {
                CollectFilesWithoutFollowingSymlinks(entry, rootDir, jsonPaths, errors);
            }
            else if (entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                jsonPaths.Add(entry);
            }
        }
    }

    /// <summary>
    /// Reads and validates every definition file in <paramref name="definitionsDir"/> strictly as
    /// UTF-8 using <see cref="BrainFlowCatalog.DecodeUtf8"/> and <see cref="BrainFlowValidator.Read"/>,
    /// requires and strictly validates <c>../subflows/lock.json</c> and every referenced prompt under
    /// <c>../prompts/&lt;name&gt;.md</c>, and rejects symlinks, empty folders, duplicate
    /// <c>id@version</c> entries, null stages, and null or blank tool names.
    /// </summary>
    public static DirectoryReadResult ReadDirectory(string definitionsDir, IServiceProvider services)
    {
        var errors = new List<string>();
        string fullDir;
        var jsonPaths = new List<string>();
        try
        {
            fullDir = Path.GetFullPath(definitionsDir);
            if (IsSymlink(fullDir))
                return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read the flows: symlink is not allowed: '{definitionsDir}'" });
            if (!Directory.Exists(fullDir))
                return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read the flows: folder does not exist: '{definitionsDir}'" });
            CollectFilesWithoutFollowingSymlinks(fullDir, fullDir, jsonPaths, errors);
            jsonPaths.Sort((a, b) => StringComparer.Ordinal.Compare(
                Path.GetRelativePath(fullDir, a).Replace('\\', '/'),
                Path.GetRelativePath(fullDir, b).Replace('\\', '/')));
        }
        catch (Exception ex)
        {
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read the flows: {ex.Message}" });
        }

        if (errors.Count > 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), errors);

        if (jsonPaths.Count == 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { "cannot read the flows: folder contains no flow definitions" });

        var repoRoot = Path.GetFullPath(Path.Combine(fullDir, ".."));

        // Strictly require and validate ../subflows/lock.json (no silent ignoring of missing or malformed pins).
        Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>> parsedLockCalls;
        try
        {
            parsedLockCalls = ReadStrictLockFile(repoRoot);
        }
        catch (Exception ex)
        {
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read subflows/lock.json: {ex.Message}" });
        }

        var files = new List<BrainFlowFile>(jsonPaths.Count);
        var rawFileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in jsonPaths)
        {
            var relative = Path.GetRelativePath(fullDir, path).Replace('\\', '/');
            byte[] rawBytes;
            string text;
            try
            {
                rawBytes = File.ReadAllBytes(path);
                text = BrainFlowCatalog.DecodeUtf8(rawBytes);
            }
            catch (Exception ex)
            {
                errors.Add($"{relative}: unreadable: {ex.Message}");
                continue;
            }

            var (file, problems) = BrainFlowValidator.Read(text, relative, services);
            if (problems.Count > 0 || file is null)
            {
                foreach (var p in problems)
                    errors.Add($"{relative}: {p.Rule}: {p.Detail}");
                continue;
            }

            if (!seenKeys.Add(file.Key))
            {
                errors.Add($"duplicate flow definition '{file.Key}'");
                continue;
            }

            var calls = parsedLockCalls.TryGetValue($"brain/{file.Path}", out var pinned)
                ? pinned
                : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);

            var withCalls = file with { Calls = calls };
            foreach (var shapeErr in PreClassificationProblems(withCalls))
                errors.Add($"{file.Key}: invalid_catalog_spec: {shapeErr}");
            rawFileHashes[withCalls.Key] = BrainFlowCatalog.Sha256Of(rawBytes);
            files.Add(withCalls);
        }

        // Strictly read and validate every referenced prompt file before returning (exit 2 before graph exit 1).
        var rawPromptHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var referencedPrompts = files
            .SelectMany(f => BrainPrompts.NamesIn(CatalogFlowPolicy.EffectiveSpecOf(f)))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        if (referencedPrompts.Count > 0)
        {
            var promptsDir = Path.Combine(repoRoot, "prompts");
            if (IsSymlink(promptsDir))
            {
                errors.Add("cannot read prompts: symlink is not allowed on prompts directory");
            }
            else if (!Directory.Exists(promptsDir))
            {
                errors.Add("cannot read prompts: prompts directory does not exist");
            }
            else
            {
                foreach (var name in referencedPrompts)
                {
                    if (ReadStrictPromptHash(promptsDir, name, out var hash, out var promptError))
                        rawPromptHashes[name] = hash!;
                    else
                        errors.Add($"cannot read prompt '{name}': {promptError}");
                }
            }
        }

        if (errors.Count > 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), errors);

        var sorted = files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();
        return new DirectoryReadResult(sorted, Array.Empty<string>(), rawFileHashes, rawPromptHashes);
    }

    private static Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>> ReadStrictLockFile(string repoRoot)
    {
        var subflowsDir = Path.Combine(repoRoot, "subflows");
        if (IsSymlink(subflowsDir))
            throw new FormatException("symlink is not allowed on subflows directory");
        var lockFile = Path.Combine(subflowsDir, "lock.json");
        if (IsSymlink(lockFile))
            throw new FormatException("symlink is not allowed on subflows/lock.json");
        if (!File.Exists(lockFile))
            throw new FormatException("file does not exist");

        var lockText = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(lockFile));
        JsonNames.RequireUnique(lockText);
        var root = JsonNode.Parse(lockText) as JsonObject
            ?? throw new FormatException("lock.json root must be a JSON object");

        foreach (var (topKey, topVal) in root)
        {
            if (topKey == "calls") continue;
            if (topKey == "schema")
            {
                if (topVal is not JsonValue sv || !sv.TryGetValue<string>(out var schemaText) || string.IsNullOrWhiteSpace(schemaText))
                    throw new FormatException("lock.json schema must be a non-empty string");
                continue;
            }
            throw new FormatException($"lock.json contains unknown top-level property '{topKey}'");
        }

        if (!root.TryGetPropertyValue("calls", out var callsNode) || callsNode is not JsonObject callsObj)
            throw new FormatException("lock.json must contain a 'calls' JSON object");

        var result = new Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>>(StringComparer.Ordinal);
        foreach (var (fileKey, entryNode) in callsObj)
        {
            if (string.IsNullOrWhiteSpace(fileKey))
                throw new FormatException("lock.json calls contains an empty file key");
            if (entryNode is not JsonObject pinsObj)
                throw new FormatException($"lock.json calls['{fileKey}'] must be a JSON object of child id -> semver");

            var pins = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
            foreach (var (childId, verNode) in pinsObj)
            {
                if (string.IsNullOrWhiteSpace(childId))
                    throw new FormatException($"lock.json calls['{fileKey}'] contains an empty child flow id");
                if (verNode is not JsonValue jv
                    || !jv.TryGetValue<string>(out var verText)
                    || !FlowSemVer.TryParse(verText, out var parsed)
                    || !string.Equals(parsed.ToString(), verText, StringComparison.Ordinal))
                {
                    throw new FormatException($"lock.json calls['{fileKey}']['{childId}'] must be an exact semver string");
                }
                pins[childId] = parsed;
            }
            result[fileKey] = pins;
        }
        return result;
    }

    private static bool ReadStrictPromptHash(string promptsDir, string name, out string? sha256, out string? error)
    {
        sha256 = null;
        error = null;
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\\'))
        {
            error = "invalid prompt path";
            return false;
        }
        var segments = name.Split('/');
        if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
        {
            error = "invalid prompt path segment";
            return false;
        }

        var current = promptsDir;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (IsSymlink(current))
            {
                error = $"symlink is not allowed: '{segments[i]}'";
                return false;
            }
            if (!Directory.Exists(current))
            {
                error = "prompt file does not exist";
                return false;
            }
        }

        var promptPath = Path.Combine(current, segments[^1] + ".md");
        if (IsSymlink(promptPath))
        {
            error = "symlink is not allowed";
            return false;
        }
        if (!File.Exists(promptPath))
        {
            error = "prompt file does not exist";
            return false;
        }

        try
        {
            var rawBytes = File.ReadAllBytes(promptPath);
            _ = BrainFlowCatalog.DecodeUtf8(rawBytes);
            sha256 = BrainFlowCatalog.Sha256Of(rawBytes);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static IReadOnlyList<string> PreClassificationProblems(BrainFlowFile file)
    {
        var problems = new List<string>();
        CatalogFlowSpec? spec;
        try
        {
            spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        }
        catch (Exception ex)
        {
            problems.Add($"spec could not be parsed: {ex.Message}");
            return problems;
        }
        if (spec is null) return problems;

        if (spec.Stages is null || spec.Stages.Count == 0)
        {
            problems.Add("catalog spec must define at least one stage");
            return problems;
        }

        foreach (var stage in spec.Stages)
        {
            if (stage is null)
            {
                problems.Add("catalog spec contains a null stage");
                continue;
            }
            if (stage.AllowedTools is { } tools && tools.Any(string.IsNullOrWhiteSpace))
                problems.Add($"stage '{stage.StageId}': allowed_tools contains a null or blank tool name");
        }
        return problems;
    }

    // ── Effective step budget & coded-definition validation ─────────────

    internal static (int? EffectiveMaxSteps, bool HasDynamicOverride) EffectiveMaxStepsOf(BrainFlowFile file, CatalogFlowSpec spec)
    {
        if (string.IsNullOrWhiteSpace(file.Json) || file.Json == "{}")
            return (spec.MaxSteps, false);

        JsonNode? root;
        try { root = JsonNode.Parse(file.Json)?["root"]; }
        catch (JsonException) { return (spec.MaxSteps, false); }

        foreach (var act in ActivitiesIn(root))
        {
            if (!string.Equals(act["type"]?.GetValue<string>(), CatalogFlowActivities.InitTypeName, StringComparison.Ordinal))
                continue;
            foreach (var (propName, propVal) in act)
            {
                if (!string.Equals(propName, "maxSteps", StringComparison.OrdinalIgnoreCase) || propVal is null)
                    continue;
                if (propVal is JsonObject inputObj
                    && inputObj["expression"] is JsonObject expr
                    && string.Equals(expr["type"]?.GetValue<string>(), "Literal", StringComparison.Ordinal)
                    && expr["value"] is JsonValue val)
                {
                    if (val.TryGetValue<int>(out var n))
                        return (n > 0 ? Math.Clamp(n, 1, CatalogFlowPolicy.MaxStepBudget) : spec.MaxSteps, false);
                    if (val.TryGetValue<string>(out var s) && int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        return (parsed > 0 ? Math.Clamp(parsed, 1, CatalogFlowPolicy.MaxStepBudget) : spec.MaxSteps, false);
                }
                return (null, true);
            }
        }
        return (spec.MaxSteps, false);
    }

    private static (int? EffectiveMaxSteps, bool HasDynamicOverride) EffectiveCodedMaxStepsOf(BrainFlowFile file, string initTypeName, int defaultMaxSteps)
    {
        if (string.IsNullOrWhiteSpace(file.Json) || file.Json == "{}")
            return (defaultMaxSteps, false);

        JsonNode? root;
        try { root = JsonNode.Parse(file.Json)?["root"]; }
        catch (JsonException) { return (defaultMaxSteps, false); }

        foreach (var act in ActivitiesIn(root))
        {
            if (!string.Equals(act["type"]?.GetValue<string>(), initTypeName, StringComparison.Ordinal))
                continue;
            foreach (var (propName, propVal) in act)
            {
                if (!string.Equals(propName, "maxSteps", StringComparison.OrdinalIgnoreCase) || propVal is null)
                    continue;
                if (propVal is JsonObject inputObj
                    && inputObj["expression"] is JsonObject expr
                    && string.Equals(expr["type"]?.GetValue<string>(), "Literal", StringComparison.Ordinal)
                    && expr["value"] is JsonValue val)
                {
                    if (val.TryGetValue<int>(out var n))
                        return (n > 0 ? n : defaultMaxSteps, false);
                    if (val.TryGetValue<string>(out var s) && int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        return (parsed > 0 ? parsed : defaultMaxSteps, false);
                }
                return (null, true);
            }
        }
        return (defaultMaxSteps, false);
    }

    private static bool TryGetVerifiedCodedSteps(BrainFlowFile file, out IReadOnlyList<InternalStep> steps)
    {
        steps = Array.Empty<InternalStep>();
        if (!s_codedInitActivityByFlow.TryGetValue(file.FlowId, out var expectedInit))
            return false;

        if (!string.IsNullOrWhiteSpace(file.Json) && file.Json != "{}")
        {
            JsonNode? root;
            try { root = JsonNode.Parse(file.Json)?["root"]; }
            catch (JsonException) { return false; }

            var foundExpected = false;
            foreach (var act in ActivitiesIn(root))
            {
                var type = act["type"]?.GetValue<string>();
                if (type is null) continue;
                if (type == expectedInit) foundExpected = true;
                else if (s_allCodedInitActivities.Contains(type)) return false;
            }
            if (!foundExpected) return false;
        }

        if (BrainFlowFacts.CodedStepsOf(file.FlowId, protocolVersion: null) is not { } coded)
            return false;
        steps = coded;
        return true;
    }

    private static IEnumerable<JsonObject> ActivitiesIn(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            if (o["type"] is JsonValue t && t.TryGetValue<string>(out _) && o.ContainsKey("id")) yield return o;
            foreach (var (_, child) in o)
                foreach (var found in ActivitiesIn(child)) yield return found;
        }
        else if (node is JsonArray a)
        {
            foreach (var child in a)
                foreach (var found in ActivitiesIn(child)) yield return found;
        }
    }

    // ── Single-flow and step inspection ─────────────────────────────────

    /// <summary>
    /// Classifies one flow version on its own for proven delivery and file-changing capabilities.
    /// </summary>
    public static FlowResult InspectOwn(BrainFlowFile file)
        => InspectOwn(file, CatalogFlowPolicy.EffectiveSpecOf(file));

    internal static FlowResult InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
    {
        FlowOutcomeSummary summary;
        if (spec is not null)
        {
            summary = AnalyzeCatalogFlow(file, spec, fixedInputs: null, via: Array.Empty<string>(), resolveChild: null);
        }
        else if (TryGetVerifiedCodedSteps(file, out var codedSteps))
        {
            summary = AnalyzeCodedFlow(file, codedSteps, via: Array.Empty<string>(), childSummaries: null);
        }
        else
        {
            summary = UnclassifiedSummary(Array.Empty<string>());
        }

        var reasons = SortAndDeduplicateReasons(summary.Reasons);
        var unproven = SortAndDeduplicateUnproven(summary.UnprovenDelivery);
        var changesFiles = SortAndDeduplicateChanges(summary.ChangesFiles);
        var unknowns = SortAndDeduplicateUnknowns(summary.Unknown);
        var delivers = IsDelivered(summary, changesFiles);
        var refused = changesFiles.Count > 0 && !delivers;
        var pools = Enum.GetValues<CellPool>()
            .Where(file.RunsIn)
            .Where(p => !BrainCellFlowRegistry.IsCodedRoot(file.FlowId) || BrainCellFlowRegistry.CodedRootRunsIn(file.FlowId, p))
            .Select(p => new PoolResult(p, delivers, reasons, unproven, changesFiles, refused, unknowns))
            .ToList();
        return MergePoolResults(file.FlowId, file.Version, unknowns, pools);
    }

    internal static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> codedSteps)
    {
        var stubFile = new BrainFlowFile
        {
            FlowId = flowId, Version = FlowSemVer.Parse("1.0.0"), RequiresEngine = 1,
            Subflows = new Dictionary<string, FlowVersionRange>(),
            Pools = new[] { "desktop" }, ElsaVersion = 1, Json = "{}", Path = $"{flowId}/1.0.0.json", Sha256 = "",
        };
        var summary = AnalyzeCodedFlow(stubFile, codedSteps, via: Array.Empty<string>(), childSummaries: null);
        var reasons = SortAndDeduplicateReasons(summary.Reasons);
        var unproven = SortAndDeduplicateUnproven(summary.UnprovenDelivery);
        var changesFiles = SortAndDeduplicateChanges(summary.ChangesFiles);
        var unknowns = SortAndDeduplicateUnknowns(summary.Unknown);
        var delivers = IsDelivered(summary, changesFiles);
        var pool = new PoolResult(CellPool.Desktop, delivers, reasons, unproven, changesFiles, changesFiles.Count > 0 && !delivers, unknowns);
        return MergePoolResults(flowId, FlowSemVer.Parse("1.0.0"), unknowns, new[] { pool });
    }

    private static bool IsDelivered(FlowOutcomeSummary summary, IReadOnlyList<FileChange> changesFiles)
        => changesFiles.Count == 0
            ? summary.AlwaysLandsOnEveryNormalEnd
            : !summary.AnyNormalEndDirty && summary.AnyNormalEndLanded;

    private static FlowOutcomeSummary UnclassifiedSummary(IReadOnlyList<string> via)
        => new(
            new Dictionary<string, OutcomeReachability>(StringComparer.Ordinal)
            {
                [CatalogFlowPolicy.OutcomeCompleted] = new(CanBeCleanNotLanded: false, CanBeDirty: true, CanBeCleanAndLanded: false),
            },
            new List<BrainFlowDelivery.Reason>(),
            new List<UnprovenDelivery>(),
            new List<FileChange> { new(string.Empty, "unclassified", FileChangeReasons.Unknown, via) },
            new List<BrainFlowDelivery.UnknownName> { new(string.Empty, "unclassified") });

    internal static FlowResult MergePoolResults(
        string flowId,
        FlowSemVer version,
        IReadOnlyList<BrainFlowDelivery.UnknownName> unknowns,
        IReadOnlyList<PoolResult> poolResults)
    {
        var allReasons = SortAndDeduplicateReasons(poolResults.SelectMany(p => p.Reasons).ToList());
        var allUnproven = SortAndDeduplicateUnproven(poolResults.SelectMany(p => p.UnprovenDelivery).ToList());
        var allChanges = SortAndDeduplicateChanges(poolResults.SelectMany(p => p.ChangesFiles).ToList());
        var allUnknowns = SortAndDeduplicateUnknowns(
            unknowns.Concat(poolResults.SelectMany(p => p.Unknown ?? Array.Empty<BrainFlowDelivery.UnknownName>())).ToList());
        var refusedPools = poolResults
            .Where(p => p.RefusedInPool)
            .Select(p => p.Pool.ToWire())
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var deliversChanges = poolResults.Count > 0 && poolResults.All(p => p.DeliversChanges);
        return new FlowResult(
            flowId,
            version,
            deliversChanges,
            allReasons,
            allUnproven,
            allChanges,
            allUnknowns,
            refusedPools,
            poolResults);
    }

    // ── Stage-level call classification (within-stage execution order) ──

    private sealed class StageEffects
    {
        public bool HasAnyFileChange { get; set; }
        public bool HasAnyLandingCall { get; set; }
        public bool DirtyAfterLastLanding { get; set; }
        public List<string> LandingTools { get; } = new();
        public List<FileChange> FileChanges { get; } = new();
        public List<BrainFlowDelivery.UnknownName> Unknowns { get; } = new();

        public void RecordFileChange(string stage, string tool, string reason, IReadOnlyList<string> via)
        {
            HasAnyFileChange = true;
            DirtyAfterLastLanding = true;
            FileChanges.Add(new FileChange(stage, tool, reason, via));
        }

        public void RecordLanding(string stage, string tool, string fileChangeReason, IReadOnlyList<string> via)
        {
            HasAnyFileChange = true;
            HasAnyLandingCall = true;
            DirtyAfterLastLanding = false;
            LandingTools.Add(tool);
            FileChanges.Add(new FileChange(stage, tool, fileChangeReason, via));
        }

        public void RecordUnknown(string stage, string tool)
            => Unknowns.Add(new BrainFlowDelivery.UnknownName(stage, tool));
    }

    private static void InspectProviderTool(StageEffects fx, string stageId, string tool, IReadOnlyList<string> via)
    {
        // Provider tools are looked up ONLY in the pinned Desktop v0.1.81 catalog.
        // Absent or unsupported (no_tool_yet) = unknown + file-changing. Never proves delivery.
        var resolved = ResolveDesktopTool(tool);
        if (!resolved.Found || !resolved.Supported)
        {
            fx.RecordUnknown(stageId, tool);
            fx.RecordFileChange(stageId, tool, FileChangeReasons.Unknown, via);
            return;
        }
        if (resolved.GrantsShell)
        {
            fx.RecordFileChange(stageId, tool, FileChangeReasons.Shell, via);
            return;
        }
        if (resolved.GrantsWrite)
        {
            fx.RecordFileChange(stageId, tool, FileChangeReasons.Edit, via);
        }
    }

    private static void InspectTypedCall(
        StageEffects fx,
        string stageId,
        string type,
        string? key,
        IReadOnlyDictionary<string, JsonElement>? callParams,
        IReadOnlyList<string> via,
        bool isLegacyActionKey = false)
    {
        if (type == CatalogCalls.VerifyGate)
        {
            fx.RecordFileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, via);
            return;
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            fx.RecordUnknown(stageId, type);
            fx.RecordFileChange(stageId, type, FileChangeReasons.Unknown, via);
            return;
        }

        var pair = (type, key);
        var isKnownCall = BrainFlowDelivery.LandingCalls.Contains(pair) || BrainFlowDelivery.NonLandingCalls.Contains(pair);
        if (!isKnownCall)
        {
            var isKnownLegacyName = isLegacyActionKey
                && (BrainFlowDelivery.LandingNames.Contains(key) || BrainFlowDelivery.NonLandingNames.Contains(key));
            if (!isKnownLegacyName)
                fx.RecordUnknown(stageId, isLegacyActionKey ? key : $"{type}:{key}");
        }

        // Only real Desktop v0.1.81 landing executors count as landing.
        if (DesktopLandingExecutors.Contains(pair))
        {
            fx.RecordLanding(stageId, key, FileChangeReasons.Git, via);
            return;
        }

        if (s_cannotChangeFilesCalls.Contains(pair))
        {
            if (type == CatalogCalls.TrackerAction && key == CatalogCalls.LocalFlowRun)
            {
                string? localFlowId = callParams is not null
                    && callParams.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                    && elem.ValueKind == JsonValueKind.String
                        ? elem.GetString()
                        : null;
                if (string.IsNullOrWhiteSpace(localFlowId))
                {
                    fx.RecordUnknown(stageId, $"{CatalogCalls.LocalFlowRun}:(missing)");
                    fx.RecordFileChange(stageId, $"{CatalogCalls.LocalFlowRun}:(missing)", FileChangeReasons.Unknown, via);
                    return;
                }
                var knownLocal = CatalogCalls.AllLocalFlowIds().Contains(localFlowId, StringComparer.Ordinal);
                if (!knownLocal)
                    fx.RecordUnknown(stageId, localFlowId);
                if (!s_cannotChangeFilesLocalFlows.Contains(localFlowId))
                    fx.RecordFileChange(stageId, localFlowId, ReasonForLocalFlow(localFlowId), via);
            }
            return;
        }

        var label = isKnownCall || isLegacyActionKey ? key : $"{type}:{key}";
        var reason = isLegacyActionKey ? ReasonForName(key) : ReasonForCall(type, key);
        fx.RecordFileChange(stageId, label, reason, via);
    }

    private static StageEffects InspectCatalogStageCalls(CatalogStageSpec stage, IReadOnlyList<string> via)
    {
        var fx = new StageEffects();
        if (stage.IsGate || stage.SubFlow is not null) return fx;
        var stageId = stage.StageId ?? string.Empty;

        // Match CatalogFlowPolicy.StepFor execution order:
        // 1. AI stages: ProviderTurn (allowed_tools, or implicit sync) -> proof_kind VerifyGate
        // 2. Bookkeeping stages: TrackerAction(action_key)
        // 3. Call / After calls in exact order
        if (stage.IsAiStage)
        {
            if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
            {
                // Desktop brain_exec.rs:3891 runs sync_branch for ProviderTurn on stage_id == "sync".
                fx.RecordLanding(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git, via);
            }
            else if (stage.AllowedTools is { Count: > 0 } tools)
            {
                foreach (var tool in tools)
                    if (!string.IsNullOrWhiteSpace(tool)) InspectProviderTool(fx, stageId, tool, via);
            }
            if (stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint)
                fx.RecordFileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, via);
        }
        else if (stage.IsBookkeeping && !string.IsNullOrWhiteSpace(stage.ActionKey))
        {
            InspectTypedCall(fx, stageId, CatalogCalls.TrackerAction, stage.ActionKey!, null, via, isLegacyActionKey: true);
        }

        if (stage.Call is { } call)
            InspectTypedCall(fx, stageId, call.Type, call.Key, call.Params, via);
        if (stage.After is { } after)
        {
            foreach (var afterCall in after)
                if (afterCall is not null) InspectTypedCall(fx, stageId, afterCall.Type, afterCall.Key, afterCall.Params, via);
        }

        return fx;
    }

    private static StageEffects InspectCodedStepCalls(InternalStep step, IReadOnlyList<string> via)
    {
        var fx = new StageEffects();
        var stageId = step.StageId ?? string.Empty;
        foreach (var call in step.ExactCalls)
        {
            switch (call)
            {
                case ExactCall.ProviderTurn turn:
                    if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                    {
                        fx.RecordLanding(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git, via);
                    }
                    else
                    {
                        foreach (var tool in turn.AllowedTools)
                            if (!string.IsNullOrWhiteSpace(tool)) InspectProviderTool(fx, stageId, tool, via);
                    }
                    break;
                case ExactCall.VerifyGate:
                    fx.RecordFileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, via);
                    break;
                case ExactCall.DoneFacts:
                    fx.RecordFileChange(stageId, "done_facts", FileChangeReasons.Check, via);
                    break;
                case ExactCall.VerifyRefusal:
                    fx.RecordFileChange(stageId, "verify_refusal", FileChangeReasons.Check, via);
                    break;
                case ExactCall.GitAction git:
                    InspectTypedCall(fx, stageId, CatalogCalls.GitAction, git.ActionKey, git.Params, via);
                    break;
                case ExactCall.ForgeAction forge:
                    InspectTypedCall(fx, stageId, CatalogCalls.ForgeAction, forge.Action, forge.Params, via);
                    break;
                case ExactCall.TrackerAction tracker:
                    InspectTypedCall(fx, stageId, CatalogCalls.TrackerAction, tracker.Action, tracker.Params, via);
                    break;
                case ExactCall.HygieneAction hygiene:
                    InspectTypedCall(fx, stageId, CatalogCalls.HygieneAction, JsonNamingPolicy.SnakeCaseLower.ConvertName(hygiene.Action.ToString()), null, via);
                    break;
                case ExactCall.ProjectProbe probe:
                    foreach (var p in probe.Probes)
                        InspectTypedCall(fx, stageId, CatalogCalls.ProjectProbe, JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString()), null, via);
                    break;
                case ExactCall.FileIssue:
                    InspectTypedCall(fx, stageId, CatalogCalls.TrackerAction, CatalogCalls.FileIssue, null, via);
                    break;
                case ExactCall.McpTool mcp:
                    if (string.Equals(mcp.Server, "github", StringComparison.Ordinal)
                        && string.Equals(mcp.Tool, "get_pull_request_diff", StringComparison.Ordinal))
                    {
                        break;
                    }
                    if (!BrainFlowDelivery.LandingNames.Contains(mcp.Tool) && !BrainFlowDelivery.NonLandingNames.Contains(mcp.Tool))
                        fx.RecordUnknown(stageId, mcp.Tool);
                    fx.RecordFileChange(stageId, mcp.Tool, ReasonForName(mcp.Tool), via);
                    break;
                default:
                    var typeName = call.GetType().Name;
                    fx.RecordUnknown(stageId, typeName);
                    fx.RecordFileChange(stageId, typeName, FileChangeReasons.Unknown, via);
                    break;
            }
        }
        return fx;
    }

    // ── Catalog flow graph analysis (one rule for delivery + step budget) ──

    private const int NormalEndNode = -1;
    private const int NonNormalEndNode = -2;

    private readonly record struct GraphEdge(
        int Target,
        string? Outcome,
        string? RouteKey,
        bool IsBypass,
        bool IsSuccess,
        int StepCost);

    private static FlowOutcomeSummary AnalyzeCatalogFlow(
        BrainFlowFile file,
        CatalogFlowSpec spec,
        IReadOnlyDictionary<string, string>? fixedInputs,
        IReadOnlyList<string> via,
        Func<CatalogStageSpec, int, FlowOutcomeSummary?>? resolveChild)
    {
        var reasons = new List<BrainFlowDelivery.Reason>();
        var unproven = new List<UnprovenDelivery>();
        var changesFiles = new List<FileChange>();
        var unknowns = new List<BrainFlowDelivery.UnknownName>();

        if (spec.Stages is null || spec.Stages.Count == 0 || spec.Stages.Any(s => s is null))
            return UnclassifiedSummary(via);

        var stages = spec.Stages;
        var stageCount = stages.Count;
        var stageIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var whenEvals = new WhenEval[stageCount];
        for (var i = 0; i < stageCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(stages[i].StageId))
                stageIndexById[stages[i].StageId] = i;
            whenEvals[i] = EvaluateWhen(spec, i, whenEvals, stageIndexById, fixedInputs);
        }

        int NextNormal(int from)
        {
            for (var j = from + 1; j < stageCount; j++)
                if (!stages[j].OnlyOnFail && !stages[j].Finally) return j;
            return NormalEndNode;
        }

        var (effectiveMaxSteps, hasDynamicBudget) = EffectiveMaxStepsOf(file, spec);
        var entry = NextNormal(-1);

        // Build control-flow edges for every normal stage.
        var outgoing = new List<GraphEdge>[stageCount];
        for (var i = 0; i < stageCount; i++) outgoing[i] = new List<GraphEdge>();

        for (var i = 0; i < stageCount; i++)
        {
            var stage = stages[i];
            if (stage.OnlyOnFail || stage.Finally) continue;

            var nextNormal = NextNormal(i);
            var whenTruth = whenEvals[i].Truth;
            if (whenTruth == WhenTruth.AlwaysFalse)
            {
                outgoing[i].Add(new GraphEdge(nextNormal, nextNormal == NormalEndNode ? CatalogFlowPolicy.OutcomeCompleted : null, null, IsBypass: true, IsSuccess: true, StepCost: 0));
                continue;
            }
            if (whenTruth == WhenTruth.Undecided)
            {
                outgoing[i].Add(new GraphEdge(nextNormal, nextNormal == NormalEndNode ? CatalogFlowPolicy.OutcomeCompleted : null, null, IsBypass: true, IsSuccess: true, StepCost: 0));
            }

            var stepCost = stage.IsGate ? 0 : 1;
            if (!spec.UsesRoutes)
            {
                outgoing[i].Add(new GraphEdge(nextNormal, nextNormal == NormalEndNode ? CatalogFlowPolicy.OutcomeCompleted : null, CatalogRouteKeys.Pass, IsBypass: false, IsSuccess: true, StepCost: stepCost));
                if (!stage.IsGate && !string.IsNullOrWhiteSpace(stage.OnReviseStage))
                {
                    if (stageIndexById.TryGetValue(stage.OnReviseStage, out var revIdx) && !stages[revIdx].OnlyOnFail && !stages[revIdx].Finally)
                        outgoing[i].Add(new GraphEdge(revIdx, null, CatalogRouteKeys.Revise, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                    else if (!stageIndexById.ContainsKey(stage.OnReviseStage))
                        outgoing[i].Add(new GraphEdge(NormalEndNode, CatalogFlowPolicy.OutcomeCompleted, CatalogRouteKeys.Revise, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                }
                continue;
            }

            void AddRouteEdges(CatalogRoute? route, string routeKey, bool isSuccess)
            {
                if (route is null || route.Kind == CatalogRouteKind.Invalid)
                {
                    outgoing[i].Add(new GraphEdge(NormalEndNode, CatalogFlowPolicy.OutcomeCompleted, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                    return;
                }

                switch (route.Kind)
                {
                    case CatalogRouteKind.Next:
                        outgoing[i].Add(new GraphEdge(nextNormal, nextNormal == NormalEndNode ? CatalogFlowPolicy.OutcomeCompleted : null, routeKey, IsBypass: false, IsSuccess: isSuccess, StepCost: stepCost));
                        break;

                    case CatalogRouteKind.Goto:
                        if (route.Target is { } target && stageIndexById.TryGetValue(target, out var targetIdx))
                        {
                            if (!stages[targetIdx].OnlyOnFail && !stages[targetIdx].Finally)
                                outgoing[i].Add(new GraphEdge(targetIdx, null, routeKey, IsBypass: false, IsSuccess: isSuccess, StepCost: stepCost));
                            else if (stages[targetIdx].OnlyOnFail)
                                outgoing[i].Add(new GraphEdge(NonNormalEndNode, null, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                            else
                                outgoing[i].Add(new GraphEdge(NormalEndNode, CatalogFlowPolicy.OutcomeCompleted, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                        }
                        else
                        {
                            // Unresolvable target: conservatively allow path to normal end without delivery.
                            outgoing[i].Add(new GraphEdge(NormalEndNode, CatalogFlowPolicy.OutcomeCompleted, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                        }
                        if (route.Else is not null)
                            AddRouteEdges(route.Else, routeKey, isSuccess);
                        break;

                    case CatalogRouteKind.End:
                        var outcome = route.Target ?? CatalogFlowPolicy.OutcomeCompleted;
                        if (IsCompleteOutcome(spec, outcome))
                            outgoing[i].Add(new GraphEdge(NormalEndNode, outcome, routeKey, IsBypass: false, IsSuccess: isSuccess, StepCost: stepCost));
                        else
                            outgoing[i].Add(new GraphEdge(NonNormalEndNode, null, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                        break;

                    case CatalogRouteKind.Ask:
                        if (route.Ask?.Choices is { Count: > 0 } askChoices)
                        {
                            foreach (var choiceRoute in askChoices.Values)
                                AddRouteEdges(choiceRoute, routeKey, isSuccess);
                        }
                        // Default ask choices are retry (stays on stage) and abort (escalates -> non-normal end).
                        break;

                    case CatalogRouteKind.Retry:
                        // Retrying stays on the same stage.
                        break;

                    case CatalogRouteKind.Halt:
                    case CatalogRouteKind.Escalate:
                        outgoing[i].Add(new GraphEdge(NonNormalEndNode, null, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                        break;

                    default:
                        outgoing[i].Add(new GraphEdge(NormalEndNode, CatalogFlowPolicy.OutcomeCompleted, routeKey, IsBypass: false, IsSuccess: false, StepCost: stepCost));
                        break;
                }
            }

            if (stage.Routes is { Count: > 0 })
            {
                foreach (var (key, route) in stage.Routes)
                {
                    var isSuccess = IsSuccessRouteKey(stage, key);
                    AddRouteEdges(route, key, isSuccess);
                }
            }

            // Default pass fallthrough when no explicit pass route exists and no closed result/choices/subflow routes replace it.
            var hasPassRoute = stage.Routes?.ContainsKey(CatalogRouteKeys.Pass) == true;
            if (!hasPassRoute && stage.Result is null && stage.SubFlow is null && stage.Choices is null)
            {
                outgoing[i].Add(new GraphEdge(nextNormal, nextNormal == NormalEndNode ? CatalogFlowPolicy.OutcomeCompleted : null, CatalogRouteKeys.Pass, IsBypass: false, IsSuccess: true, StepCost: stepCost));
            }
        }

        // Compute longest loop-free path cost from entry to each normal stage (excluding the stage itself).
        var maxStepsBefore = ComputeLongestSimplePathCostsBefore(stageCount, entry, outgoing, stages);

        // Inspect every non-AlwaysFalse stage (own calls or child summary).
        var stageEffects = new StageEffects?[stageCount];
        var childSummaries = new FlowOutcomeSummary?[stageCount];
        var stageWithinBudget = new bool[stageCount];
        var stageCertainlyLands = new bool[stageCount];

        for (var i = 0; i < stageCount; i++)
        {
            var stage = stages[i];
            if (whenEvals[i].Truth == WhenTruth.AlwaysFalse) continue;

            var cost = stage.IsGate || stage.Finally ? 0 : 1;
            var longestToStage = stage.Finally ? 0 : (maxStepsBefore[i] >= 0 ? maxStepsBefore[i] + cost : -1);
            stageWithinBudget[i] = stage.Finally
                || (!hasDynamicBudget && effectiveMaxSteps.HasValue && longestToStage >= 0 && longestToStage <= effectiveMaxSteps.Value);

            if (stage.SubFlow is not null)
            {
                var child = resolveChild?.Invoke(stage, i);
                childSummaries[i] = child;
                if (child is not null)
                {
                    changesFiles.AddRange(child.ChangesFiles);
                    unknowns.AddRange(child.Unknown);
                    unproven.AddRange(child.UnprovenDelivery);

                    var childUnconditional = !stage.OnlyOnFail
                                             && whenEvals[i].Truth == WhenTruth.AlwaysTrue
                                             && stage.ForEach is null
                                             && stageWithinBudget[i];
                    if (childUnconditional)
                    {
                        reasons.AddRange(child.Reasons);
                        stageCertainlyLands[i] = child.AlwaysLandsOnEveryNormalEnd;
                    }
                    else
                    {
                        var cond = BudgetOrConditionReason(whenEvals[i], stage, hasDynamicBudget, effectiveMaxSteps, longestToStage);
                        foreach (var r in child.Reasons)
                            unproven.Add(new UnprovenDelivery(r.Stage, r.Tool, cond, r.Via));
                    }
                }
                continue;
            }

            var fx = InspectCatalogStageCalls(stage, via);
            stageEffects[i] = fx;
            changesFiles.AddRange(fx.FileChanges);
            unknowns.AddRange(fx.Unknowns);

            if (fx.HasAnyLandingCall && !stage.OnlyOnFail)
            {
                var stageUnconditional = whenEvals[i].Truth == WhenTruth.AlwaysTrue
                                         && stage.ForEach is null
                                         && stageWithinBudget[i];
                if (stageUnconditional)
                {
                    foreach (var tool in fx.LandingTools)
                        reasons.Add(new BrainFlowDelivery.Reason(stage.StageId ?? string.Empty, tool, via));
                    stageCertainlyLands[i] = !fx.DirtyAfterLastLanding;
                }
                else
                {
                    var cond = BudgetOrConditionReason(whenEvals[i], stage, hasDynamicBudget, effectiveMaxSteps, longestToStage);
                    foreach (var tool in fx.LandingTools)
                        unproven.Add(new UnprovenDelivery(stage.StageId ?? string.Empty, tool, cond, via));
                }
            }
        }

        // Run the 3-state reachability BFS from (entry, CleanNotLanded) over normal stages.
        var normalEndStates = new Dictionary<string, OutcomeReachability>(StringComparer.Ordinal);
        if (entry == NormalEndNode)
        {
            normalEndStates[CatalogFlowPolicy.OutcomeCompleted] = new OutcomeReachability(CanBeCleanNotLanded: true, CanBeDirty: false, CanBeCleanAndLanded: false);
        }
        else
        {
            var seen = new HashSet<(int Node, DeliveryState State)>();
            var queue = new Queue<(int Node, DeliveryState State)>();
            if (seen.Add((entry, DeliveryState.CleanNotLanded)))
                queue.Enqueue((entry, DeliveryState.CleanNotLanded));

            while (queue.TryDequeue(out var current))
            {
                var (idx, state) = current;
                var stage = stages[idx];
                foreach (var edge in outgoing[idx])
                {
                    if (edge.Target == NonNormalEndNode) continue;

                    foreach (var nextState in TransitionStates(stage, state, edge, stageEffects[idx], childSummaries[idx], stageCertainlyLands[idx], stageWithinBudget[idx]))
                    {
                        if (edge.Target == NormalEndNode)
                        {
                            var outcome = edge.Outcome ?? CatalogFlowPolicy.OutcomeCompleted;
                            var prev = normalEndStates.GetValueOrDefault(outcome);
                            normalEndStates[outcome] = prev.WithState(nextState);
                        }
                        else if (seen.Add((edge.Target, nextState)))
                        {
                            queue.Enqueue((edge.Target, nextState));
                        }
                    }
                }
            }
        }

        // Apply finally stages sequentially to every normal completion outcome (finally runs before Close).
        var finallyIndices = Enumerable.Range(0, stageCount).Where(i => stages[i].Finally && whenEvals[i].Truth != WhenTruth.AlwaysFalse).ToList();
        if (finallyIndices.Count > 0 && normalEndStates.Count > 0)
        {
            var afterFinally = new Dictionary<string, OutcomeReachability>(StringComparer.Ordinal);
            foreach (var (outcome, reach) in normalEndStates)
            {
                var states = EnumerateStates(reach).ToHashSet();
                foreach (var fIdx in finallyIndices)
                {
                    var fx = stageEffects[fIdx];
                    var nextSet = new HashSet<DeliveryState>();
                    foreach (var s in states)
                    {
                        if (fx is null || !fx.HasAnyFileChange)
                            nextSet.Add(s);
                        else if (stageCertainlyLands[fIdx])
                            nextSet.Add(DeliveryState.CleanAndLanded);
                        else
                            nextSet.Add(DeliveryState.Dirty);
                    }
                    states = nextSet;
                }
                var finalReach = new OutcomeReachability();
                foreach (var s in states) finalReach = finalReach.WithState(s);
                afterFinally[outcome] = finalReach;
            }
            normalEndStates = afterFinally;
        }

        return new FlowOutcomeSummary(normalEndStates, reasons, unproven, changesFiles, unknowns);
    }

    private static IEnumerable<DeliveryState> EnumerateStates(OutcomeReachability r)
    {
        if (r.CanBeCleanNotLanded) yield return DeliveryState.CleanNotLanded;
        if (r.CanBeDirty) yield return DeliveryState.Dirty;
        if (r.CanBeCleanAndLanded) yield return DeliveryState.CleanAndLanded;
    }

    private static IEnumerable<DeliveryState> TransitionStates(
        CatalogStageSpec stage,
        DeliveryState incoming,
        GraphEdge edge,
        StageEffects? fx,
        FlowOutcomeSummary? child,
        bool stageCertainlyLands,
        bool stageWithinBudget)
    {
        if (edge.IsBypass)
        {
            yield return incoming;
            yield break;
        }

        if (stage.SubFlow is not null)
        {
            if (child is null)
            {
                // Standalone InspectOwn without resolved children: conservative.
                yield return incoming;
                yield break;
            }

            if (!edge.IsSuccess)
            {
                yield return child.ChangesFiles.Count > 0 ? DeliveryState.Dirty : incoming;
                yield break;
            }

            // If budget does not guarantee the sub_flow stage can even run, it cannot clear dirty state.
            if (!stageWithinBudget)
            {
                yield return incoming;
                if (child.ChangesFiles.Count > 0) yield return DeliveryState.Dirty;
                yield break;
            }

            // for_each with sub_flow may start 0 children (cannot clear Dirty, cannot upgrade CleanNotLanded).
            if (stage.ForEach is not null)
            {
                yield return incoming; // 0 children case
                if (child.AnyNormalEndDirty || (child.ChangesFiles.Count > 0 && !child.AlwaysLandsOnEveryNormalEnd))
                    yield return DeliveryState.Dirty;
                yield break;
            }

            // Exact child outcome for this route key when routed, else union of all normal child outcomes.
            OutcomeReachability childOutcome;
            if (edge.RouteKey is { } rk && child.PerOutcome.TryGetValue(rk, out var specific))
            {
                childOutcome = specific;
            }
            else
            {
                childOutcome = new OutcomeReachability();
                foreach (var r in child.PerOutcome.Values) childOutcome = childOutcome.Merge(r);
            }

            if (childOutcome.CanBeDirty) yield return DeliveryState.Dirty;
            if (childOutcome.CanBeCleanAndLanded) yield return DeliveryState.CleanAndLanded;
            if (childOutcome.CanBeCleanNotLanded) yield return incoming;
            // If child had no normal outcomes at all, conservative fallback:
            if (!childOutcome.CanBeDirty && !childOutcome.CanBeCleanAndLanded && !childOutcome.CanBeCleanNotLanded)
                yield return child.ChangesFiles.Count > 0 ? DeliveryState.Dirty : incoming;
            yield break;
        }

        // Own stage (work, review_vote, gate, bookkeeping):
        if (stage.IsGate || fx is null || !fx.HasAnyFileChange)
        {
            yield return incoming;
            yield break;
        }

        if (!edge.IsSuccess)
        {
            // Non-success edge (failed/blocked/denied/revise) does NOT grant landing credit.
            yield return DeliveryState.Dirty;
            yield break;
        }

        if (stageCertainlyLands)
        {
            yield return DeliveryState.CleanAndLanded;
            yield break;
        }

        // Either has file changes after its last landing call, or no unconditional in-budget landing call.
        yield return DeliveryState.Dirty;
    }

    private static string BudgetOrConditionReason(
        WhenEval whenEval,
        CatalogStageSpec stage,
        bool hasDynamicBudget,
        int? effectiveMaxSteps,
        int longestToStage)
    {
        var parts = new List<string>();
        if (whenEval.Truth == WhenTruth.Undecided && whenEval.Detail is not null)
            parts.Add(whenEval.Detail);
        if (stage.ForEach is not null)
            parts.Add("for_each may run zero targets");
        if (hasDynamicBudget)
            parts.Add("step budget override is not a literal");
        else if (effectiveMaxSteps.HasValue && longestToStage > effectiveMaxSteps.Value)
            parts.Add($"step budget ({effectiveMaxSteps.Value}) < longest path ({longestToStage})");
        else if (longestToStage < 0)
            parts.Add("stage is not reachable from entry");
        return parts.Count > 0 ? string.Join("; ", parts) : "unproven delivery";
    }

    private static bool IsSuccessRouteKey(CatalogStageSpec stage, string key)
    {
        if (key is CatalogRouteKeys.Failed
            or CatalogRouteKeys.Blocked
            or CatalogRouteKeys.Denied
            or CatalogRouteKeys.NeedsApproval
            or CatalogRouteKeys.TimedOut
            or CatalogRouteKeys.HashChanged
            or CatalogRouteKeys.DepthLimit
            or CatalogRouteKeys.Revise
            or CatalogFlowPolicy.OutcomeEscalated
            or CatalogFlowPolicy.OutcomeHalted)
        {
            return false;
        }
        return true;
    }

    private static bool IsCompleteOutcome(CatalogFlowSpec spec, string? outcome)
        => outcome == CatalogFlowPolicy.OutcomeCompleted
           || (outcome is not null && spec.Outcomes?.GetValueOrDefault(outcome) == "complete");

    /// <summary>
    /// Computes the longest loop-free (simple) path step cost from <paramref name="entry"/> to
    /// each normal stage (excluding the target stage's own cost), using the engine's step costs
    /// (1 per executed non-gate stage, 0 for gates and skipped stages). If a pathological cyclic
    /// graph hits the DFS visit cap, returns the conservative upper bound of all reachable non-gate
    /// stages so step-budget shortfalls are never underestimated.
    /// </summary>
    private static int[] ComputeLongestSimplePathCostsBefore(
        int stageCount,
        int entry,
        List<GraphEdge>[] outgoing,
        List<CatalogStageSpec> stages)
    {
        var result = new int[stageCount];
        Array.Fill(result, -1);
        if (entry < 0 || entry >= stageCount) return result;

        // First find all reachable nodes from entry and build distinct (target, maxCost) adjacency.
        var reachable = new HashSet<int> { entry };
        var bfs = new Queue<int>();
        bfs.Enqueue(entry);
        var adj = new List<(int To, int Cost)>[stageCount];
        for (var i = 0; i < stageCount; i++)
        {
            adj[i] = outgoing[i]
                .Where(e => e.Target >= 0 && e.Target < stageCount && e.Target != i)
                .GroupBy(e => e.Target)
                .Select(g => (To: g.Key, Cost: g.Max(e => e.StepCost)))
                .ToList();
        }
        while (bfs.TryDequeue(out var u))
        {
            foreach (var (v, _) in adj[u])
                if (reachable.Add(v)) bfs.Enqueue(v);
        }

        // Conservative upper bound if DFS cap is ever reached on a dense cyclic graph.
        var conservativeUpper = reachable.Count(i => !stages[i].IsGate && !stages[i].Finally);

        // Quick DAG check over reachable subgraph: if acyclic, O(V + E) exact DP!
        var indegree = new Dictionary<int, int>();
        foreach (var u in reachable) indegree[u] = 0;
        foreach (var u in reachable)
            foreach (var (v, _) in adj[u])
                indegree[v] = indegree[v] + 1;

        var topo = new List<int>(reachable.Count);
        var zeroQ = new Queue<int>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        while (zeroQ.TryDequeue(out var u))
        {
            topo.Add(u);
            foreach (var (v, _) in adj[u])
            {
                indegree[v]--;
                if (indegree[v] == 0) zeroQ.Enqueue(v);
            }
        }

        if (topo.Count == reachable.Count)
        {
            result[entry] = 0;
            foreach (var u in topo)
            {
                if (result[u] < 0) continue;
                foreach (var (v, cost) in adj[u])
                {
                    if (result[u] + cost > result[v])
                        result[v] = result[u] + cost;
                }
            }
            return result;
        }

        // Graph has cycles (loops): compute exact longest simple path from entry to all reachable nodes with visit cap.
        const int VisitCap = 50_000;
        var visits = 0;
        var capHit = false;
        var visited = new bool[stageCount];

        void Dfs(int u, int costSoFar)
        {
            if (costSoFar > result[u]) result[u] = costSoFar;
            if (++visits > VisitCap)
            {
                capHit = true;
                return;
            }
            visited[u] = true;
            foreach (var (v, edgeCost) in adj[u])
            {
                if (visited[v]) continue;
                Dfs(v, costSoFar + edgeCost);
                if (capHit) break;
            }
            visited[u] = false;
        }

        Dfs(entry, 0);
        if (capHit)
        {
            foreach (var u in reachable)
                result[u] = Math.Max(result[u], conservativeUpper);
        }
        return result;
    }

    // ── Coded flow graph analysis ───────────────────────────────────────

    private static FlowOutcomeSummary AnalyzeCodedFlow(
        BrainFlowFile file,
        IReadOnlyList<InternalStep> codedSteps,
        IReadOnlyList<string> via,
        IReadOnlyList<(FlowOutcomeSummary Summary, bool IsRefusalPath)>? childSummaries)
    {
        var reasons = new List<BrainFlowDelivery.Reason>();
        var unproven = new List<UnprovenDelivery>();
        var changesFiles = new List<FileChange>();
        var unknowns = new List<BrainFlowDelivery.UnknownName>();

        // Order steps along each coded flow's actual normal completion sequence.
        // For desktop-subtask, CodedStepsOf lists [implement, verify, repair], while repair always
        // returns to verify before completion.
        var orderedSteps = file.FlowId == DesktopCyclePolicy.ChildWorkflowId
            ? codedSteps.OrderBy(s => s.StageId switch
            {
                DesktopCyclePolicy.Implement => 0,
                DesktopCyclePolicy.Repair => 1,
                DesktopCyclePolicy.Verify => 2,
                _ => 3,
            }).ToList()
            : codedSteps;

        // Check step budget override on DesktopCycleInitActivity (for desktop-issue-cycle).
        var budgetSufficient = true;
        string? budgetReason = null;
        if (file.FlowId == DesktopCyclePolicy.RootWorkflowId)
        {
            var (maxSteps, isDynamic) = EffectiveCodedMaxStepsOf(file, "Tamma.BrainCell.DesktopCycleInitActivity", DesktopCyclePolicy.MaxSteps);
            var minStepsToDeliver = orderedSteps.Count;
            if (isDynamic)
            {
                budgetSufficient = false;
                budgetReason = "step budget override is not a literal";
            }
            else if (maxSteps.HasValue && maxSteps.Value < minStepsToDeliver)
            {
                budgetSufficient = false;
                budgetReason = $"step budget ({maxSteps.Value}) < longest path ({minStepsToDeliver})";
            }
        }

        var state = DeliveryState.CleanNotLanded;
        foreach (var step in orderedSteps)
        {
            var fx = InspectCodedStepCalls(step, via);
            changesFiles.AddRange(fx.FileChanges);
            unknowns.AddRange(fx.Unknowns);

            if (fx.HasAnyLandingCall)
            {
                if (budgetSufficient)
                {
                    foreach (var tool in fx.LandingTools)
                        reasons.Add(new BrainFlowDelivery.Reason(step.StageId ?? string.Empty, tool, via));
                    state = fx.DirtyAfterLastLanding ? DeliveryState.Dirty : DeliveryState.CleanAndLanded;
                }
                else
                {
                    foreach (var tool in fx.LandingTools)
                        unproven.Add(new UnprovenDelivery(step.StageId ?? string.Empty, tool, budgetReason!, via));
                    state = DeliveryState.Dirty;
                }
            }
            else if (fx.HasAnyFileChange)
            {
                state = DeliveryState.Dirty;
            }

            // For desktop-issue-cycle, fan-out children run at the implement stage (before sync/push/open_pr/merge).
            if (file.FlowId == DesktopCyclePolicy.RootWorkflowId
                && step.StageId == DesktopCyclePolicy.Implement
                && childSummaries is { Count: > 0 })
            {
                foreach (var (child, isRefusal) in childSummaries)
                {
                    changesFiles.AddRange(child.ChangesFiles);
                    unknowns.AddRange(child.Unknown);
                    unproven.AddRange(child.UnprovenDelivery);
                    if (!isRefusal)
                        reasons.AddRange(child.Reasons);
                    if (child.ChangesFiles.Count > 0 && (isRefusal || child.AnyNormalEndDirty || !child.AlwaysLandsOnEveryNormalEnd))
                        state = DeliveryState.Dirty;
                }
            }
        }

        // For other coded flows (e.g. desktop-coding with refusalRoutes children), collect refusal children too.
        if (file.FlowId != DesktopCyclePolicy.RootWorkflowId && childSummaries is { Count: > 0 })
        {
            foreach (var (child, _) in childSummaries)
            {
                changesFiles.AddRange(child.ChangesFiles);
                unknowns.AddRange(child.Unknown);
                unproven.AddRange(child.UnprovenDelivery);
                if (child.ChangesFiles.Count > 0)
                    state = DeliveryState.Dirty;
            }
        }

        var perOutcome = new Dictionary<string, OutcomeReachability>(StringComparer.Ordinal)
        {
            [CatalogFlowPolicy.OutcomeCompleted] = new OutcomeReachability().WithState(state),
        };
        return new FlowOutcomeSummary(perOutcome, reasons, unproven, changesFiles, unknowns);
    }

    private static WhenEval EvaluateWhen(
        CatalogFlowSpec spec,
        int stageIndex,
        WhenEval[] earlierEvals,
        Dictionary<string, int> stageIndexById,
        IReadOnlyDictionary<string, string>? fixedInputs)
    {
        var when = spec.Stages[stageIndex].When;
        if (when is null || when.Count == 0)
            return new WhenEval(WhenTruth.AlwaysTrue, null);

        // Pairwise contradiction check across clauses naming the same input or stage.
        var inputSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var stageSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var clause in when)
        {
            if (clause is null || clause.In is null || clause.In.Count == 0)
                return new WhenEval(WhenTruth.AlwaysFalse, null);

            if (clause.Input is { } inputName)
            {
                if (!inputSets.TryGetValue(inputName, out var allowed))
                    inputSets[inputName] = new HashSet<string>(clause.In, StringComparer.Ordinal);
                else
                    allowed.IntersectWith(clause.In);
                if (inputSets[inputName].Count == 0)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);
            }
            else if (clause.Stage is { } refStage)
            {
                if (!stageSets.TryGetValue(refStage, out var allowed))
                    stageSets[refStage] = new HashSet<string>(clause.In, StringComparer.Ordinal);
                else
                    allowed.IntersectWith(clause.In);
                if (stageSets[refStage].Count == 0)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);
            }
            else
            {
                return new WhenEval(WhenTruth.AlwaysFalse, null);
            }
        }

        var undecidedDetails = new List<string>();
        foreach (var clause in when)
        {
            if (clause.Input is { } inputName)
            {
                if (fixedInputs is not null && fixedInputs.TryGetValue(inputName, out var fixedValue))
                {
                    if (!clause.In.Contains(fixedValue, StringComparer.Ordinal))
                        return new WhenEval(WhenTruth.AlwaysFalse, null);
                    continue;
                }

                var declared = spec.Inputs?.GetValueOrDefault(inputName)?.Values;
                if (declared is null || declared.Count == 0)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);

                var matchingCount = declared.Count(v => clause.In.Contains(v, StringComparer.Ordinal));
                if (matchingCount == 0)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);
                if (matchingCount < declared.Count)
                    undecidedDetails.Add($"input '{inputName}' in [{string.Join(", ", clause.In)}]");
            }
            else if (clause.Stage is { } refStage)
            {
                if (!stageIndexById.TryGetValue(refStage, out var refIdx) || refIdx >= stageIndex)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);
                if (earlierEvals[refIdx].Truth == WhenTruth.AlwaysFalse)
                    return new WhenEval(WhenTruth.AlwaysFalse, null);
                undecidedDetails.Add($"stage '{refStage}' in [{string.Join(", ", clause.In)}]");
            }
        }

        return undecidedDetails.Count == 0
            ? new WhenEval(WhenTruth.AlwaysTrue, null)
            : new WhenEval(WhenTruth.Undecided, string.Join(" && ", undecidedDetails));
    }

    // ── Full repository inspection per pool ─────────────────────────────

    /// <summary>
    /// Classifies every flow version in <paramref name="files"/> across started child flows, checking
    /// each pool separately (filtering by pool first, as <see cref="BrainFlowStoreReader"/> does),
    /// deciding refusal per pool before merging, and refusing unused <c>requires.flows</c>
    /// dependencies, pool mismatches, cycles, excess depth, uncallable children, and
    /// missing/unlocked/inconsistent pins.
    /// </summary>
    public static IReadOnlyList<FlowResult> InspectAll(IReadOnlyList<BrainFlowFile> files)
    {
        var ordered = files
            .OrderBy(f => f.FlowId, StringComparer.Ordinal)
            .ThenBy(f => f.Version)
            .ToList();

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ordered)
            if (!seenKeys.Add(file.Key))
                throw new FormatException($"duplicate flow definition '{file.Key}'");

        var specs = ordered.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var refusalFlowsByKey = ordered.ToDictionary(f => f.Key, BrainFlowValidator.RefusalFlowsOf, StringComparer.Ordinal);

        // Reject unused requires.flows dependencies and undeclared sub_flows up front.
        foreach (var file in ordered)
            ValidateDeclaredDependencies(file, specs[file.Key], refusalFlowsByKey[file.Key]);

        // Check every pool separately (matching BrainFlowStoreReader: filter definitions by pool first).
        var poolContext = new Dictionary<CellPool, (Dictionary<string, BrainFlowFile> ByKey, ILookup<string, BrainFlowFile> ById)>();
        foreach (var pool in Enum.GetValues<CellPool>())
        {
            var poolFiles = ordered.Where(f => f.RunsIn(pool)).ToList();
            if (poolFiles.Count == 0) continue;

            var (_, refused) = BrainFlowSubflows.Check(poolFiles, pool);
            if (refused.Count > 0)
            {
                var details = string.Join("; ", refused.SelectMany(r => r.Problems.Select(p => $"{r.File.Key}: {p.Detail}")));
                throw new MissingChildFlowException($"pool '{pool.ToWire()}': invalid child-flow graph: {details}");
            }

            poolContext[pool] = (
                poolFiles.ToDictionary(f => f.Key, StringComparer.Ordinal),
                poolFiles.ToLookup(f => f.FlowId, StringComparer.Ordinal));
        }

        var results = new List<FlowResult>(ordered.Count);
        foreach (var file in ordered)
        {
            var poolResults = new List<PoolResult>();
            foreach (var pool in Enum.GetValues<CellPool>().Where(file.RunsIn))
            {
                // Coded roots only start in pools where CodedRootRunsIn permits them.
                if (BrainCellFlowRegistry.IsCodedRoot(file.FlowId) && !BrainCellFlowRegistry.CodedRootRunsIn(file.FlowId, pool))
                    continue;

                var (poolByKey, poolById) = poolContext[pool];
                var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };
                var summary = AnalyzeFlowInPool(
                    pool, poolByKey, poolById, file,
                    fixedInputs: null,
                    viaPrefix: Array.Empty<string>(),
                    depth: 1,
                    refusalFlowsOnly: false,
                    visited);

                var sortedReasons = SortAndDeduplicateReasons(summary.Reasons);
                var sortedUnproven = SortAndDeduplicateUnproven(summary.UnprovenDelivery);
                var sortedChanges = SortAndDeduplicateChanges(summary.ChangesFiles);
                var sortedUnknowns = SortAndDeduplicateUnknowns(summary.Unknown);
                var poolDelivers = IsDelivered(summary, sortedChanges);
                var refusedInPool = sortedChanges.Count > 0 && !poolDelivers;
                poolResults.Add(new PoolResult(pool, poolDelivers, sortedReasons, sortedUnproven, sortedChanges, refusedInPool, sortedUnknowns));
            }

            results.Add(MergePoolResults(file.FlowId, file.Version, Array.Empty<BrainFlowDelivery.UnknownName>(), poolResults));
        }

        return results;

        FlowOutcomeSummary AnalyzeFlowInPool(
            CellPool pool,
            Dictionary<string, BrainFlowFile> poolByKey,
            ILookup<string, BrainFlowFile> poolById,
            BrainFlowFile current,
            IReadOnlyDictionary<string, string>? fixedInputs,
            IReadOnlyList<string> viaPrefix,
            int depth,
            bool refusalFlowsOnly,
            HashSet<string> visited)
        {
            var spec = specs[current.Key];
            var refusalFlows = refusalFlowsByKey[current.Key];

            if (spec is not null)
            {
                // Validate every sub_flow stage pin and depth up front, even if refusalFlowsOnly is false.
                FlowOutcomeSummary? ResolveCatalogChild(CatalogStageSpec stage, int stageIndex)
                {
                    if (refusalFlowsOnly || stage.SubFlow is not { } sub) return null;
                    var subId = sub.WorkflowId;
                    if (depth >= BrainFlowSubflows.MaxDepth)
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: starting '{subId}' exceeds max depth ({BrainFlowSubflows.MaxDepth} levels)");
                    if (BrainCellFlowRegistry.IsCodedRoot(subId) && !BrainCellFlowRegistry.CodedRootRunsIn(subId, pool))
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: coded root '{subId}' does not run in pool '{pool.ToWire()}'");
                    if (BrainFlowSubflows.PinOf(current, spec, subId) is not { } pin)
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: no pinned version of '{subId}' for '{sub.Version}'");

                    var key = $"{subId}@{pin}";
                    if (!poolByKey.TryGetValue(key, out var pinned))
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: missing child flow '{key}' in pool '{pool.ToWire()}'");

                    if (!visited.Add(pinned.Key))
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: a cycle back to {pinned.FlowId}");
                    try
                    {
                        var nextVia = viaPrefix.Concat(new[] { pinned.Key }).ToArray();
                        return AnalyzeFlowInPool(pool, poolByKey, poolById, pinned, sub.Inputs, nextVia, depth + 1, refusalFlowsOnly: false, visited);
                    }
                    finally
                    {
                        visited.Remove(pinned.Key);
                    }
                }

                // Also validate pins for stages whose when is AlwaysFalse so graph errors are never hidden.
                if (!refusalFlowsOnly)
                {
                    foreach (var stage in spec.Stages)
                    {
                        if (stage.SubFlow is not { } sub) continue;
                        if (depth >= BrainFlowSubflows.MaxDepth)
                            throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: starting '{sub.WorkflowId}' exceeds max depth ({BrainFlowSubflows.MaxDepth} levels)");
                        if (BrainFlowSubflows.PinOf(current, spec, sub.WorkflowId) is not { } pin)
                            throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: no pinned version of '{sub.WorkflowId}' for '{sub.Version}'");
                        if (!poolByKey.ContainsKey($"{sub.WorkflowId}@{pin}"))
                            throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: missing child flow '{sub.WorkflowId}@{pin}' in pool '{pool.ToWire()}'");
                    }
                }

                return AnalyzeCatalogFlow(current, spec, fixedInputs, viaPrefix, ResolveCatalogChild);
            }

            if (TryGetVerifiedCodedSteps(current, out var codedSteps))
            {
                var childSummaries = new List<(FlowOutcomeSummary Summary, bool IsRefusalPath)>();
                foreach (var inv in ResolveCodedAndRefusalInvocations(pool, poolById, current, parentSpec: null, refusalFlows, depth, refusalFlowsOnly))
                {
                    if (!visited.Add(inv.Child.Key))
                        throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: a cycle back to {inv.Child.FlowId}");
                    try
                    {
                        var nextVia = viaPrefix.Concat(new[] { inv.Child.Key }).ToArray();
                        var childSummary = AnalyzeFlowInPool(pool, poolByKey, poolById, inv.Child, inv.ChildInputs, nextVia, depth + 1, inv.ChildRefusalFlowsOnly, visited);
                        childSummaries.Add((childSummary, IsRefusalPath: !inv.ChildNormal));
                    }
                    finally
                    {
                        visited.Remove(inv.Child.Key);
                    }
                }
                return AnalyzeCodedFlow(current, codedSteps, viaPrefix, childSummaries);
            }

            return UnclassifiedSummary(viaPrefix);
        }
    }

    // ── Server-shared startable version selection per pool ──────────────

    /// <summary>
    /// Computes the exact set of <c>flowId@version</c> entries a person can start in each pool using
    /// the server's own <see cref="BrainFlowSubflows.Check"/>, <see cref="BrainCellFlowRegistry.MayStart"/>,
    /// <see cref="ElsaBrainCellBridgeService.IsSwitchedOff"/>, <see cref="ElsaBrainCellBridgeService.SelectFile"/>,
    /// and <see cref="ElsaBrainCellBridgeService.SwitchedOffBelow"/> selection logic.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<CellPool>> SelectStartableVersions(
        IReadOnlyList<BrainFlowFile> files,
        IReadOnlyDictionary<string, bool> enabledBrain)
    {
        var disabled = enabledBrain
            .Where(kv => !kv.Value)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        var specs = files.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var entries = files.Select(f => new BrainFlowIndexEntry(
            f.FlowId, f.Version, f.Path, f.Sha256, f.Json.Length,
            new Dictionary<string, string?> { ["engine"] = $">={f.RequiresEngine}" })
        { Calls = f.Calls }).ToList();
        var flowIds = files.Select(f => f.FlowId).ToHashSet(StringComparer.Ordinal);
        var needNewer = entries.Where(e => e.RequiresEngine > BrainEngine.ApiVersion).ToList();

        var index = new BrainFlowIndex
        {
            Seq = 0,
            Commit = "local",
            PayloadSha256 = string.Empty,
            Envelope = string.Empty,
            Versions = entries,
            FlowIds = flowIds,
            Disabled = disabled,
        };

        var startable = new Dictionary<string, HashSet<CellPool>>(StringComparer.Ordinal);
        foreach (var pool in Enum.GetValues<CellPool>())
        {
            var inEngine = files.Where(f => f.RequiresEngine <= BrainEngine.ApiVersion).ToList();
            var poolFiles = inEngine.Where(f => f.RunsIn(pool)).ToList();
            var otherPool = inEngine.Where(f => !f.RunsIn(pool)).ToList();
            var (usable, refused) = BrainFlowSubflows.Check(poolFiles, pool);
            var set = new BrainFlowSet(index, usable, needNewer, Complete: true)
            {
                OtherPool = otherPool,
                LeftOut = refused,
            };

            foreach (var id in flowIds.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!BrainCellFlowRegistry.MayStart(set, id, pool)) continue;
                if (ElsaBrainCellBridgeService.IsSwitchedOff(set, id)) continue;

                foreach (var settlesRequirements in new[] { true, false })
                {
                    var selected = ElsaBrainCellBridgeService.SelectFile(set, id, range: null, pool, settlesRequirements: settlesRequirements);
                    if (selected is null) continue;
                    if (ElsaBrainCellBridgeService.SwitchedOffBelow(set, selected, pool, f => specs.GetValueOrDefault(f.Key), settlesRequirements: settlesRequirements) is not null)
                        continue;

                    if (!startable.TryGetValue(selected.Key, out var pools))
                        startable[selected.Key] = pools = new HashSet<CellPool>();
                    pools.Add(pool);
                }
            }
        }

        return startable.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<CellPool>)kv.Value, StringComparer.Ordinal);
    }

    // ── Content fingerprinting (raw bytes + effective started-child pins) ──

    /// <summary>
    /// Computes one deterministic content fingerprint per flow version (<c>id@version</c>) covering:
    /// the raw definition file bytes (without line-ending normalization), effective started-child
    /// lock pins (excluding offered-only <c>next_flow</c> pins), raw bytes of every referenced prompt
    /// under <c>../prompts/&lt;name&gt;.md</c> (read strictly as UTF-8), and the full transitive
    /// closure of every child flow version it can start in each pool.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ComputeContentFingerprints(
        string definitionsDir,
        IReadOnlyList<BrainFlowFile> files,
        IReadOnlyDictionary<string, string>? precomputedRawFileHashes = null,
        IReadOnlyDictionary<string, string>? precomputedRawPromptHashes = null)
    {
        var fullDir = Path.GetFullPath(definitionsDir);
        var promptsDir = Path.GetFullPath(Path.Combine(fullDir, "..", "prompts"));
        var ordered = files
            .OrderBy(f => f.FlowId, StringComparer.Ordinal)
            .ThenBy(f => f.Version)
            .ToList();

        var specs = ordered.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var refusalFlowsByKey = ordered.ToDictionary(f => f.Key, BrainFlowValidator.RefusalFlowsOf, StringComparer.Ordinal);

        // Hash raw bytes of every definition file (no CRLF normalization).
        var rawFileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in ordered)
        {
            if (precomputedRawFileHashes is not null && precomputedRawFileHashes.TryGetValue(file.Key, out var pre))
            {
                rawFileHashes[file.Key] = pre;
            }
            else
            {
                var defPath = Path.Combine(fullDir, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (IsSymlink(defPath))
                    throw new FormatException($"symlink is not allowed: '{file.Path}'");
                var rawBytes = File.ReadAllBytes(defPath);
                _ = BrainFlowCatalog.DecodeUtf8(rawBytes);
                rawFileHashes[file.Key] = BrainFlowCatalog.Sha256Of(rawBytes);
            }
        }

        // Hash raw bytes of every referenced prompt strictly (no "missing" placeholder, no CRLF normalization).
        var promptHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in ordered)
        {
            foreach (var name in BrainPrompts.NamesIn(specs[file.Key]))
            {
                if (promptHashes.ContainsKey(name)) continue;
                if (precomputedRawPromptHashes is not null && precomputedRawPromptHashes.TryGetValue(name, out var pre))
                {
                    promptHashes[name] = pre;
                }
                else
                {
                    if (!ReadStrictPromptHash(promptsDir, name, out var hash, out var promptError))
                        throw new FormatException($"cannot read prompt '{name}': {promptError}");
                    promptHashes[name] = hash!;
                }
            }
        }

        var poolContext = new Dictionary<CellPool, (Dictionary<string, BrainFlowFile> ByKey, ILookup<string, BrainFlowFile> ById)>();
        foreach (var pool in Enum.GetValues<CellPool>())
        {
            var poolFiles = ordered.Where(f => f.RunsIn(pool)).ToList();
            if (poolFiles.Count == 0) continue;
            poolContext[pool] = (
                poolFiles.ToDictionary(f => f.Key, StringComparer.Ordinal),
                poolFiles.ToLookup(f => f.FlowId, StringComparer.Ordinal));
        }

        var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in ordered)
        {
            var sb = new StringBuilder();
            void AppendFile(string prefix, BrainFlowFile f)
            {
                var spec = specs[f.Key];
                var startedSubflowIds = spec is not null
                    ? spec.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().ToHashSet(StringComparer.Ordinal)
                    : CodedFanOutChildrenOf(f.FlowId).Union(refusalFlowsByKey[f.Key], StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

                sb.Append(prefix).Append('|').Append(f.Key).Append('|').Append(rawFileHashes[f.Key]).Append('\n');
                // Hash only effective started-child pins (exclude offered-only next_flow pins).
                foreach (var (k, v) in f.Calls
                    .Where(kv => startedSubflowIds.Contains(kv.Key) && !BrainFlowSubflows.IsOnlyOffered(f, spec, kv.Key))
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    sb.Append(prefix).Append("|call|").Append(k).Append('=').Append(v).Append('\n');
                }
                foreach (var name in BrainPrompts.NamesIn(spec).OrderBy(n => n, StringComparer.Ordinal))
                    sb.Append(prefix).Append("|prompt|").Append(name).Append('=').Append(promptHashes[name]).Append('\n');
            }

            AppendFile("self", file);

            foreach (var pool in Enum.GetValues<CellPool>().Where(file.RunsIn).OrderBy(p => p.ToWire(), StringComparer.Ordinal))
            {
                if (BrainCellFlowRegistry.IsCodedRoot(file.FlowId) && !BrainCellFlowRegistry.CodedRootRunsIn(file.FlowId, pool))
                    continue;
                var (poolByKey, poolById) = poolContext[pool];
                var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };
                WalkClosure(pool, poolByKey, poolById, file, fixedInputs: null, pathPrefix: pool.ToWire(), depth: 1, refusalFlowsOnly: false, visited, sb, AppendFile);
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
            fingerprints[file.Key] = hash;
        }

        return fingerprints;

        void WalkClosure(
            CellPool pool,
            Dictionary<string, BrainFlowFile> poolByKey,
            ILookup<string, BrainFlowFile> poolById,
            BrainFlowFile parent,
            IReadOnlyDictionary<string, string>? fixedInputs,
            string pathPrefix,
            int depth,
            bool refusalFlowsOnly,
            HashSet<string> visited,
            StringBuilder sb,
            Action<string, BrainFlowFile> appendFile)
        {
            var spec = specs[parent.Key];
            var refusalFlows = refusalFlowsByKey[parent.Key];
            foreach (var inv in ResolveAllInvocationsForClosure(pool, poolByKey, poolById, parent, spec, refusalFlows, fixedInputs, depth, refusalFlowsOnly))
            {
                if (!visited.Add(inv.Child.Key)) continue;
                try
                {
                    var nextPrefix = $"{pathPrefix}>{inv.EdgeLabel}>{inv.Child.Key}";
                    appendFile(nextPrefix, inv.Child);
                    WalkClosure(pool, poolByKey, poolById, inv.Child, inv.ChildInputs, nextPrefix, depth + 1, inv.ChildRefusalFlowsOnly, visited, sb, appendFile);
                }
                finally
                {
                    visited.Remove(inv.Child.Key);
                }
            }
        }
    }

    private sealed record ChildInvocation(
        BrainFlowFile Child,
        IReadOnlyDictionary<string, string>? ChildInputs,
        bool ChildNormal,
        bool ChildRefusalFlowsOnly,
        string EdgeLabel);

    private static IReadOnlySet<string> CodedFanOutChildrenOf(string flowId)
        => flowId == DesktopCyclePolicy.RootWorkflowId
            ? new HashSet<string>(StringComparer.Ordinal) { DesktopCodingPolicy.WorkflowId, DesktopCyclePolicy.ChildWorkflowId }
            : new HashSet<string>(StringComparer.Ordinal);

    private static void ValidateDeclaredDependencies(BrainFlowFile file, CatalogFlowSpec? spec, IReadOnlySet<string> refusalFlows)
    {
        if (spec is not null)
        {
            var subFlowIds = spec.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var undeclared in subFlowIds.Where(id => !file.Subflows.ContainsKey(id)).OrderBy(id => id, StringComparer.Ordinal))
                throw new MissingChildFlowException($"{file.Key}: sub_flow '{undeclared}' is not declared in requires.flows");

            foreach (var subId in file.Subflows.Keys.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (subFlowIds.Contains(subId) || refusalFlows.Contains(subId) || BrainFlowSubflows.IsOnlyOffered(file, spec, subId))
                    continue;
                throw new MissingChildFlowException($"{file.Key}: requires.flows lists unused dependency '{subId}'");
            }
        }
        else
        {
            var codedChildren = CodedFanOutChildrenOf(file.FlowId);
            foreach (var subId in file.Subflows.Keys.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (codedChildren.Contains(subId) || refusalFlows.Contains(subId))
                    continue;
                throw new MissingChildFlowException($"{file.Key}: requires.flows lists unused dependency '{subId}'");
            }
        }
    }

    private static IEnumerable<ChildInvocation> ResolveCodedAndRefusalInvocations(
        CellPool pool,
        ILookup<string, BrainFlowFile> poolById,
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        IReadOnlySet<string> refusalFlows,
        int depth,
        bool refusalFlowsOnly)
    {
        var invocations = new List<ChildInvocation>();
        var subFlowIds = parentSpec?.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var codedChildren = parentSpec is null ? CodedFanOutChildrenOf(parent.FlowId) : null;

        foreach (var (subId, declaredRange) in parent.Subflows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, subId)) continue;
            if (subFlowIds?.Contains(subId) == true) continue;

            var ofRefusal = refusalFlows.Contains(subId);
            if (ofRefusal ? depth >= BrainFlowSubflows.MaxDepth : refusalFlowsOnly) continue;

            var isCodedChild = codedChildren?.Contains(subId) == true;
            if (!ofRefusal && !isCodedChild)
                throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: requires.flows lists unused dependency '{subId}'");

            var match = poolById[subId]
                .Where(f => declaredRange.Matches(f.Version)
                            && f.RequiresEngine <= BrainEngine.ApiVersion
                            && f.RequiresEngine <= parent.RequiresEngine)
                .MaxBy(f => f.Version);
            if (match is null)
                throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: missing child flow '{subId}' matching '{declaredRange}' in pool '{pool.ToWire()}'");

            invocations.Add(new ChildInvocation(match, ChildInputs: null, ChildNormal: !ofRefusal, ChildRefusalFlowsOnly: !ofRefusal, EdgeLabel: ofRefusal ? "refusal" : "fanout"));
        }
        return invocations;
    }

    private static IEnumerable<ChildInvocation> ResolveAllInvocationsForClosure(
        CellPool pool,
        Dictionary<string, BrainFlowFile> poolByKey,
        ILookup<string, BrainFlowFile> poolById,
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        IReadOnlySet<string> refusalFlows,
        IReadOnlyDictionary<string, string>? parentFixedInputs,
        int depth,
        bool refusalFlowsOnly)
    {
        var invocations = new List<ChildInvocation>();
        if (parentSpec is not null && !refusalFlowsOnly)
        {
            var stageIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
            var whenEvals = new WhenEval[parentSpec.Stages.Count];
            for (var i = 0; i < parentSpec.Stages.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(parentSpec.Stages[i].StageId))
                    stageIndexById[parentSpec.Stages[i].StageId] = i;
                whenEvals[i] = EvaluateWhen(parentSpec, i, whenEvals, stageIndexById, parentFixedInputs);
            }

            for (var i = 0; i < parentSpec.Stages.Count; i++)
            {
                var stage = parentSpec.Stages[i];
                if (stage.SubFlow is not { } sub) continue;
                if (whenEvals[i].Truth == WhenTruth.AlwaysFalse) continue;
                if (depth >= BrainFlowSubflows.MaxDepth) continue;
                if (BrainFlowSubflows.PinOf(parent, parentSpec, sub.WorkflowId) is not { } pin) continue;
                if (!poolByKey.TryGetValue($"{sub.WorkflowId}@{pin}", out var pinned)) continue;
                invocations.Add(new ChildInvocation(pinned, sub.Inputs, ChildNormal: !stage.OnlyOnFail, ChildRefusalFlowsOnly: false, EdgeLabel: $"sub:{stage.StageId}"));
            }
        }
        invocations.AddRange(ResolveCodedAndRefusalInvocations(pool, poolById, parent, parentSpec, refusalFlows, depth, refusalFlowsOnly));
        return invocations;
    }

    // ── Deterministic sorting & deduplication ───────────────────────────

    private static IReadOnlyList<BrainFlowDelivery.Reason> SortAndDeduplicateReasons(List<BrainFlowDelivery.Reason> reasons)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<BrainFlowDelivery.Reason>();
        foreach (var r in reasons)
        {
            var key = $"{r.Stage}\0{r.Tool}\0{string.Join('\0', r.Via)}";
            if (seen.Add(key)) unique.Add(r);
        }
        unique.Sort(CompareReason);
        return unique;
    }

    private static IReadOnlyList<UnprovenDelivery> SortAndDeduplicateUnproven(List<UnprovenDelivery> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<UnprovenDelivery>();
        foreach (var u in items)
        {
            var key = $"{u.Stage}\0{u.Tool}\0{u.Condition}\0{string.Join('\0', u.Via)}";
            if (seen.Add(key)) unique.Add(u);
        }
        unique.Sort((a, b) =>
        {
            var c = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.Condition, b.Condition);
            if (c != 0) return c;
            return CompareVia(a.Via, b.Via);
        });
        return unique;
    }

    internal static IReadOnlyList<FileChange> SortAndDeduplicateChanges(List<FileChange> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<FileChange>();
        foreach (var fc in items)
        {
            var key = $"{fc.Stage}\0{fc.Tool}\0{fc.Reason}\0{string.Join('\0', fc.Via)}";
            if (seen.Add(key)) unique.Add(fc);
        }
        unique.Sort((a, b) =>
        {
            var c = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.Reason, b.Reason);
            if (c != 0) return c;
            return CompareVia(a.Via, b.Via);
        });
        return unique;
    }

    internal static IReadOnlyList<BrainFlowDelivery.UnknownName> SortAndDeduplicateUnknowns(List<BrainFlowDelivery.UnknownName> items)
        => items
            .Distinct()
            .OrderBy(u => u.Stage, StringComparer.Ordinal)
            .ThenBy(u => u.Tool, StringComparer.Ordinal)
            .ToList();

    private static int CompareReason(BrainFlowDelivery.Reason a, BrainFlowDelivery.Reason b)
    {
        var c = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
        if (c != 0) return c;
        c = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
        if (c != 0) return c;
        return CompareVia(a.Via, b.Via);
    }

    private static int CompareVia(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var len = Math.Min(a.Count, b.Count);
        for (var i = 0; i < len; i++)
        {
            var c = StringComparer.Ordinal.Compare(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Count.CompareTo(b.Count);
    }
}
