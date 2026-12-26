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
/// <para>File-change detection uses one closed list of names and typed calls that <em>cannot</em>
/// change files in the checkout (pure file reading without shell backing, web search, read-only
/// context/MCP tools, pure tracker/message/deploy/production-database actions, and document
/// approvals). Every other tool, action, typed call (including <c>verify_gate</c>, implicit checks
/// from <c>proof_kind</c>, <c>git_action/status</c>, <c>git_action/diff_stat</c>, worktree calls,
/// <c>run.worktrees.prepare</c>, hygiene apply, merges, and syncs), coded step, implicit
/// <c>sync</c> provider turn, and unknown name counts as able to change files with an explicit
/// reason code (<see cref="FileChangeReasons"/>).</para>
///
/// <para>For refusal decisions, delivery counts only from calls that <see cref="CatalogFlowPolicy.StepFor"/>
/// actually dispatches (never <c>human_approval_action</c> or <c>action_key</c> on a work stage)
/// on a normal (non-failure) path whose <c>when</c> conditions are provably satisfied. Delivery
/// gated by an undecided condition is reported in <c>unproven_delivery</c> and does not prove
/// delivery. Refusals are decided per pool before merging the report.</para>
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
        bool RefusedInPool);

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
        IReadOnlyList<string> Errors);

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

    /// <summary>
    /// Closed list of tool, action and approval names that cannot change files in the checkout and
    /// do not grant shell or file-edit tools in the Desktop runtime. Every name not in this set
    /// counts as able to change files.
    /// </summary>
    private static readonly HashSet<string> s_cannotChangeFilesNames = new(StringComparer.Ordinal)
    {
        // Pure file reading and read-only local/env/cloud/db/probe tools (no shell backing)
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

        // Read-only probe/hygiene/PR diff tools (no shell backing, no checkout creation)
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

        // Read-only context and MCP tools (no shell backing)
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

        // Pure tracker and forge non-checkout actions (no shell backing)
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
    /// True when <paramref name="name"/> can change files in the checkout: any name whose Desktop
    /// tools include <c>Bash</c>, <c>Edit</c>, <c>Write</c>, or <c>MultiEdit</c>, or any name not
    /// on the closed cannot-change-files list (including unknown names).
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

    /// <summary>
    /// Reads and validates every definition file in <paramref name="definitionsDir"/> strictly as
    /// UTF-8 using <see cref="BrainFlowCatalog.DecodeUtf8"/> and the server's
    /// <see cref="BrainFlowValidator.Read"/> boundary, attaches sub-flow lock pins from
    /// <c>../subflows/lock.json</c>, and rejects empty folders, duplicate <c>id@version</c> entries,
    /// null stages, and null or blank tool names.
    /// </summary>
    public static DirectoryReadResult ReadDirectory(string definitionsDir, IServiceProvider services)
    {
        var errors = new List<string>();
        string fullDir;
        string[] jsonPaths;
        try
        {
            fullDir = Path.GetFullPath(definitionsDir);
            if (!Directory.Exists(fullDir))
                return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read the flows: folder does not exist: '{definitionsDir}'" });
            jsonPaths = Directory.GetFiles(fullDir, "*.json", SearchOption.AllDirectories)
                .OrderBy(p => Path.GetRelativePath(fullDir, p).Replace('\\', '/'), StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read the flows: {ex.Message}" });
        }

        if (jsonPaths.Length == 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { "cannot read the flows: folder contains no flow definitions" });

        JsonObject? lockCalls = null;
        try
        {
            var lockFile = Path.Combine(fullDir, "..", "subflows", "lock.json");
            if (File.Exists(lockFile))
            {
                var lockText = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(lockFile));
                JsonNames.RequireUnique(lockText);
                lockCalls = JsonNode.Parse(lockText)?["calls"] as JsonObject;
            }
        }
        catch (Exception ex)
        {
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), new[] { $"cannot read subflows/lock.json: {ex.Message}" });
        }

        var files = new List<BrainFlowFile>(jsonPaths.Length);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in jsonPaths)
        {
            var relative = Path.GetRelativePath(fullDir, path).Replace('\\', '/');
            string text;
            try
            {
                text = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(path));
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

            IReadOnlyDictionary<string, FlowSemVer> calls;
            try
            {
                calls = BrainFlowCatalog.ReadCalls(lockCalls?[$"brain/{file.Path}"]);
            }
            catch (Exception ex)
            {
                errors.Add($"{file.Key}: invalid lock entry: {ex.Message}");
                continue;
            }

            var withCalls = file with { Calls = calls };
            foreach (var shapeErr in PreClassificationProblems(withCalls))
                errors.Add($"{file.Key}: invalid_catalog_spec: {shapeErr}");
            files.Add(withCalls);
        }

        if (errors.Count > 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), errors);

        var sorted = files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();
        return new DirectoryReadResult(sorted, Array.Empty<string>());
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

    /// <summary>
    /// Classifies one flow version on its own for proven delivery and file-changing capabilities.
    /// </summary>
    public static FlowResult InspectOwn(BrainFlowFile file)
        => InspectOwn(file, CatalogFlowPolicy.EffectiveSpecOf(file));

    internal static FlowResult InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
    {
        var own = InspectOwnParts(
            file.FlowId,
            file.Version,
            spec,
            spec is null ? BrainFlowFacts.CodedStepsOf(file.FlowId, protocolVersion: null) : null,
            fixedInputs: null,
            parentNormal: true,
            parentUndecided: null,
            via: Array.Empty<string>());

        var reasons = SortAndDeduplicateReasons(own.Reasons);
        var unproven = SortAndDeduplicateUnproven(own.UnprovenDelivery);
        var changesFiles = SortAndDeduplicateChanges(own.ChangesFiles);
        var delivers = reasons.Count > 0;
        var refused = changesFiles.Count > 0 && !delivers;
        var pools = Enum.GetValues<CellPool>()
            .Where(file.RunsIn)
            .Where(p => !BrainCellFlowRegistry.IsCodedRoot(file.FlowId) || BrainCellFlowRegistry.CodedRootRunsIn(file.FlowId, p))
            .Select(p => new PoolResult(p, delivers, reasons, unproven, changesFiles, refused))
            .ToList();
        return MergePoolResults(file.FlowId, file.Version, own.Unknown, pools);
    }

    internal static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> codedSteps)
    {
        var own = InspectOwnParts(
            flowId,
            FlowSemVer.Parse("1.0.0"),
            spec: null,
            codedSteps,
            fixedInputs: null,
            parentNormal: true,
            parentUndecided: null,
            via: Array.Empty<string>());

        var reasons = SortAndDeduplicateReasons(own.Reasons);
        var unproven = SortAndDeduplicateUnproven(own.UnprovenDelivery);
        var changesFiles = SortAndDeduplicateChanges(own.ChangesFiles);
        var delivers = reasons.Count > 0;
        var pool = new PoolResult(CellPool.Desktop, delivers, reasons, unproven, changesFiles, changesFiles.Count > 0 && !delivers);
        return MergePoolResults(flowId, FlowSemVer.Parse("1.0.0"), own.Unknown, new[] { pool });
    }

    internal static FlowResult MergePoolResults(
        string flowId,
        FlowSemVer version,
        IReadOnlyList<BrainFlowDelivery.UnknownName> unknowns,
        IReadOnlyList<PoolResult> poolResults)
    {
        var allReasons = SortAndDeduplicateReasons(poolResults.SelectMany(p => p.Reasons).ToList());
        var allUnproven = SortAndDeduplicateUnproven(poolResults.SelectMany(p => p.UnprovenDelivery).ToList());
        var allChanges = SortAndDeduplicateChanges(poolResults.SelectMany(p => p.ChangesFiles).ToList());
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
            unknowns,
            refusedPools,
            poolResults);
    }

    private sealed record OwnParts(
        List<BrainFlowDelivery.Reason> Reasons,
        List<UnprovenDelivery> UnprovenDelivery,
        List<FileChange> ChangesFiles,
        IReadOnlyList<BrainFlowDelivery.UnknownName> Unknown);

    private static OwnParts InspectOwnParts(
        string flowId,
        FlowSemVer version,
        CatalogFlowSpec? spec,
        IReadOnlyList<InternalStep>? codedSteps,
        IReadOnlyDictionary<string, string>? fixedInputs,
        bool parentNormal,
        string? parentUndecided,
        IReadOnlyList<string> via)
    {
        // Unknown-name collection still runs through BrainFlowDelivery so unknown names everywhere
        // trigger exit 3 consistently with the server classifier.
        var serverDelivery = spec is not null
            ? BrainFlowDelivery.InspectOwn(new BrainFlowFile
            {
                FlowId = flowId, Version = version, RequiresEngine = 1,
                Subflows = new Dictionary<string, FlowVersionRange>(),
                Pools = new[] { "desktop" }, ElsaVersion = 1, Json = "{}", Path = $"{flowId}/{version}.json", Sha256 = "",
            }, spec)
            : codedSteps is not null
                ? BrainFlowDelivery.InspectSteps(flowId, codedSteps)
                : BrainFlowDelivery.InspectOwn(new BrainFlowFile
                {
                    FlowId = flowId, Version = version, RequiresEngine = 1,
                    Subflows = new Dictionary<string, FlowVersionRange>(),
                    Pools = new[] { "desktop" }, ElsaVersion = 1, Json = "{}", Path = $"{flowId}/{version}.json", Sha256 = "",
                }, null);

        var reasons = new List<BrainFlowDelivery.Reason>();
        var unproven = new List<UnprovenDelivery>();
        var changesFiles = new List<FileChange>();

        void RecordLanding(string stage, string tool, bool isNormalPath, string? undecidedCondition)
        {
            if (!isNormalPath) return;
            if (undecidedCondition is not null)
            {
                unproven.Add(new UnprovenDelivery(stage, tool, undecidedCondition, via));
                return;
            }
            reasons.Add(new BrainFlowDelivery.Reason(stage, tool, via));
        }

        void RecordFileChange(string stage, string tool, string reason)
            => changesFiles.Add(new FileChange(stage, tool, reason, via));

        void CheckDispatchedName(string stage, string name, bool isNormalPath, string? undecidedCondition)
        {
            if (BrainFlowDelivery.LandingNames.Contains(name))
                RecordLanding(stage, name, isNormalPath, undecidedCondition);
            if (CanChangeFiles(name))
                RecordFileChange(stage, name, ReasonForName(name));
        }

        void CheckLocalFlow(string stage, string? localFlowId, bool isNormalPath, string? undecidedCondition)
        {
            if (string.IsNullOrWhiteSpace(localFlowId))
            {
                RecordFileChange(stage, $"{CatalogCalls.LocalFlowRun}:(missing)", FileChangeReasons.Unknown);
                return;
            }
            if (BrainFlowDelivery.LandingLocalFlows.Contains(localFlowId))
                RecordLanding(stage, localFlowId, isNormalPath, undecidedCondition);
            if (!s_cannotChangeFilesLocalFlows.Contains(localFlowId))
                RecordFileChange(stage, localFlowId, ReasonForLocalFlow(localFlowId));
        }

        void CheckCall(string stage, string type, string? key, IReadOnlyDictionary<string, JsonElement>? callParams, bool isNormalPath, string? undecidedCondition)
        {
            if (type == CatalogCalls.VerifyGate)
            {
                RecordFileChange(stage, CatalogCalls.VerifyGate, FileChangeReasons.Check);
                return;
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                RecordFileChange(stage, type, FileChangeReasons.Unknown);
                return;
            }
            var pair = (type, key);
            if (BrainFlowDelivery.LandingCalls.Contains(pair))
                RecordLanding(stage, key, isNormalPath, undecidedCondition);

            if (s_cannotChangeFilesCalls.Contains(pair))
            {
                if (type == CatalogCalls.TrackerAction && key == CatalogCalls.LocalFlowRun)
                {
                    string? localFlowId = callParams is not null
                        && callParams.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                        && elem.ValueKind == JsonValueKind.String
                            ? elem.GetString()
                            : null;
                    CheckLocalFlow(stage, localFlowId, isNormalPath, undecidedCondition);
                }
                return;
            }
            var label = BrainFlowDelivery.LandingCalls.Contains(pair) || BrainFlowDelivery.NonLandingCalls.Contains(pair)
                ? key
                : $"{type}:{key}";
            RecordFileChange(stage, label, ReasonForCall(type, key));
        }

        if (spec is not null)
        {
            if (spec.Stages is null || spec.Stages.Count == 0 || spec.Stages.Any(s => s is null))
            {
                RecordFileChange(string.Empty, "unreadable", FileChangeReasons.Unknown);
            }
            else
            {
                var (whenEvals, normalReachable) = AnalyzeStages(spec, fixedInputs);
                for (var i = 0; i < spec.Stages.Count; i++)
                {
                    var stage = spec.Stages[i];
                    var whenEval = whenEvals[i];
                    if (whenEval.Truth == WhenTruth.AlwaysFalse) continue;

                    // Gate stages only emit a human wait; sub_flow stages run the child instead of StepFor.
                    if (stage.IsGate || stage.SubFlow is not null) continue;

                    var stageId = stage.StageId ?? string.Empty;
                    var isNormalPath = parentNormal && !stage.OnlyOnFail && normalReachable.Contains(i);
                    var undecided = parentUndecided ?? (whenEval.Truth == WhenTruth.Undecided ? whenEval.Detail : null);

                    // Match CatalogFlowPolicy.StepFor (lines 1063-1073) exactly:
                    // - AI stages (work / review_vote): ProviderTurn(allowed_tools) + implicit sync + proof_kind VerifyGate.
                    // - Bookkeeping stages: TrackerAction(action_key).
                    // - Both: CallsOf(stage) (call + after).
                    // - human_approval_action never dispatches a call; action_key on work is not dispatched.
                    if (stage.IsAiStage)
                    {
                        if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                        {
                            RecordLanding(stageId, DesktopCyclePolicy.Sync, isNormalPath, undecided);
                            RecordFileChange(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git);
                        }
                        if (stage.AllowedTools is { Count: > 0 } tools)
                        {
                            foreach (var tool in tools)
                                if (!string.IsNullOrWhiteSpace(tool)) CheckDispatchedName(stageId, tool, isNormalPath, undecided);
                        }
                        if (stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint)
                            RecordFileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check);
                    }
                    else if (stage.IsBookkeeping && !string.IsNullOrWhiteSpace(stage.ActionKey))
                    {
                        CheckDispatchedName(stageId, stage.ActionKey!, isNormalPath, undecided);
                    }

                    if (stage.Call is { } call)
                        CheckCall(stageId, call.Type, call.Key, call.Params, isNormalPath, undecided);
                    if (stage.After is { } after)
                    {
                        foreach (var afterCall in after)
                            if (afterCall is not null) CheckCall(stageId, afterCall.Type, afterCall.Key, afterCall.Params, isNormalPath, undecided);
                    }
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
                    RecordLanding(stageId, DesktopCyclePolicy.Sync, parentNormal, parentUndecided);
                    RecordFileChange(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git);
                }

                foreach (var call in step.ExactCalls)
                {
                    switch (call)
                    {
                        case ExactCall.ProviderTurn turn:
                            foreach (var tool in turn.AllowedTools)
                                if (!string.IsNullOrWhiteSpace(tool)) CheckDispatchedName(stageId, tool, parentNormal, parentUndecided);
                            break;
                        case ExactCall.VerifyGate:
                            RecordFileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check);
                            break;
                        case ExactCall.DoneFacts:
                            RecordFileChange(stageId, "done_facts", FileChangeReasons.Check);
                            break;
                        case ExactCall.VerifyRefusal:
                            RecordFileChange(stageId, "verify_refusal", FileChangeReasons.Check);
                            break;
                        case ExactCall.GitAction git:
                            CheckCall(stageId, CatalogCalls.GitAction, git.ActionKey, git.Params, parentNormal, parentUndecided);
                            break;
                        case ExactCall.ForgeAction forge:
                            CheckCall(stageId, CatalogCalls.ForgeAction, forge.Action, forge.Params, parentNormal, parentUndecided);
                            break;
                        case ExactCall.TrackerAction tracker:
                            CheckCall(stageId, CatalogCalls.TrackerAction, tracker.Action, tracker.Params, parentNormal, parentUndecided);
                            break;
                        case ExactCall.HygieneAction hygiene:
                            CheckCall(stageId, CatalogCalls.HygieneAction, JsonNamingPolicy.SnakeCaseLower.ConvertName(hygiene.Action.ToString()), null, parentNormal, parentUndecided);
                            break;
                        case ExactCall.ProjectProbe probe:
                            foreach (var p in probe.Probes)
                                CheckCall(stageId, CatalogCalls.ProjectProbe, JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString()), null, parentNormal, parentUndecided);
                            break;
                        case ExactCall.FileIssue:
                            CheckCall(stageId, CatalogCalls.TrackerAction, CatalogCalls.FileIssue, null, parentNormal, parentUndecided);
                            break;
                        case ExactCall.McpTool mcp:
                            CheckDispatchedName(stageId, mcp.Tool, parentNormal, parentUndecided);
                            break;
                        default:
                            CheckDispatchedName(stageId, call.GetType().Name, parentNormal, parentUndecided);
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
            RecordFileChange(string.Empty, marker, FileChangeReasons.Unknown);
            RecordLanding(string.Empty, marker, parentNormal, parentUndecided);
        }

        return new OwnParts(reasons, unproven, changesFiles, serverDelivery.Unknown);
    }

    private static (WhenEval[] WhenEvals, HashSet<int> NormalReachable) AnalyzeStages(
        CatalogFlowSpec spec,
        IReadOnlyDictionary<string, string>? fixedInputs)
    {
        var stages = spec.Stages;
        var whenEvals = new WhenEval[stages.Count];
        var stageIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < stages.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(stages[i].StageId))
                stageIndexById[stages[i].StageId] = i;
            whenEvals[i] = EvaluateWhen(spec, i, whenEvals, stageIndexById, fixedInputs);
        }

        var normalReachable = new HashSet<int>();
        if (!spec.UsesRoutes)
        {
            for (var i = 0; i < stages.Count; i++)
            {
                if (!stages[i].OnlyOnFail && whenEvals[i].Truth != WhenTruth.AlwaysFalse)
                    normalReachable.Add(i);
            }
            return (whenEvals, normalReachable);
        }

        int NextNormal(int from)
        {
            for (var j = from + 1; j < stages.Count; j++)
                if (!stages[j].OnlyOnFail && !stages[j].Finally) return j;
            return -1;
        }

        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        var first = NextNormal(-1);
        if (first >= 0) queue.Enqueue(first);

        while (queue.Count > 0)
        {
            var idx = queue.Dequeue();
            if (idx < 0 || idx >= stages.Count || !visited.Add(idx)) continue;
            var stage = stages[idx];
            if (stage.OnlyOnFail) continue;

            if (whenEvals[idx].Truth == WhenTruth.AlwaysFalse)
            {
                var next = NextNormal(idx);
                if (next >= 0) queue.Enqueue(next);
                continue;
            }

            normalReachable.Add(idx);

            // If conditional and undecided, the stage may also be skipped.
            if (whenEvals[idx].Truth == WhenTruth.Undecided)
            {
                var skipNext = NextNormal(idx);
                if (skipNext >= 0) queue.Enqueue(skipNext);
            }

            void FollowRoute(CatalogRoute? route)
            {
                if (route is null) return;
                if (route.Kind == CatalogRouteKind.Goto && route.Target is { } target && stageIndexById.TryGetValue(target, out var targetIdx))
                    queue.Enqueue(targetIdx);
                else if (route.Kind == CatalogRouteKind.Next)
                {
                    var next = NextNormal(idx);
                    if (next >= 0) queue.Enqueue(next);
                }
                if (route.Else is not null) FollowRoute(route.Else);
                if (route.Ask?.Choices is { Count: > 0 } askChoices)
                {
                    foreach (var choiceRoute in askChoices.Values)
                        FollowRoute(choiceRoute);
                }
            }

            if (stage.Routes is { Count: > 0 })
            {
                foreach (var (key, route) in stage.Routes)
                {
                    if (IsFailureRouteKey(key)) continue;
                    FollowRoute(route);
                }
            }

            // Default pass fallthrough when no explicit routes block it.
            var hasPassRoute = stage.Routes?.ContainsKey(CatalogRouteKeys.Pass) == true;
            if (!hasPassRoute && stage.Result is null && stage.SubFlow is null && stage.Choices is null)
            {
                var next = NextNormal(idx);
                if (next >= 0) queue.Enqueue(next);
            }
        }

        // Finally stages execute on normal completion as well as failure endings.
        for (var i = 0; i < stages.Count; i++)
        {
            if (stages[i].Finally && whenEvals[i].Truth != WhenTruth.AlwaysFalse)
                normalReachable.Add(i);
        }

        return (whenEvals, normalReachable);
    }

    private static bool IsFailureRouteKey(string key)
        => key is CatalogRouteKeys.Failed
            or CatalogRouteKeys.Blocked
            or CatalogRouteKeys.Denied
            or CatalogRouteKeys.NeedsApproval
            or CatalogRouteKeys.TimedOut
            or CatalogRouteKeys.HashChanged
            or CatalogRouteKeys.DepthLimit
            or CatalogFlowPolicy.OutcomeEscalated
            or CatalogFlowPolicy.OutcomeHalted;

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
        var serverUnknownsByKey = ordered.ToDictionary(
            f => f.Key,
            f => BrainFlowDelivery.InspectOwn(f, specs[f.Key]).Unknown,
            StringComparer.Ordinal);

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
                var poolReasons = new List<BrainFlowDelivery.Reason>();
                var poolUnproven = new List<UnprovenDelivery>();
                var poolChangesFiles = new List<FileChange>();
                var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };

                CollectFlowInPool(
                    pool, poolByKey, poolById, file,
                    fixedInputs: null,
                    parentNormal: true,
                    parentUndecided: null,
                    viaPrefix: Array.Empty<string>(),
                    depth: 1,
                    refusalFlowsOnly: false,
                    visited,
                    poolReasons,
                    poolUnproven,
                    poolChangesFiles);

                var sortedReasons = SortAndDeduplicateReasons(poolReasons);
                var sortedUnproven = SortAndDeduplicateUnproven(poolUnproven);
                var sortedChanges = SortAndDeduplicateChanges(poolChangesFiles);
                var poolDelivers = sortedReasons.Count > 0;
                var refusedInPool = sortedChanges.Count > 0 && !poolDelivers;
                poolResults.Add(new PoolResult(pool, poolDelivers, sortedReasons, sortedUnproven, sortedChanges, refusedInPool));
            }

            results.Add(MergePoolResults(file.FlowId, file.Version, serverUnknownsByKey[file.Key], poolResults));
        }

        return results;

        void CollectFlowInPool(
            CellPool pool,
            Dictionary<string, BrainFlowFile> poolByKey,
            ILookup<string, BrainFlowFile> poolById,
            BrainFlowFile current,
            IReadOnlyDictionary<string, string>? fixedInputs,
            bool parentNormal,
            string? parentUndecided,
            IReadOnlyList<string> viaPrefix,
            int depth,
            bool refusalFlowsOnly,
            HashSet<string> visited,
            List<BrainFlowDelivery.Reason> intoReasons,
            List<UnprovenDelivery> intoUnproven,
            List<FileChange> intoChangesFiles)
        {
            var spec = specs[current.Key];
            var own = InspectOwnParts(
                current.FlowId,
                current.Version,
                spec,
                spec is null ? BrainFlowFacts.CodedStepsOf(current.FlowId, protocolVersion: null) : null,
                fixedInputs,
                parentNormal,
                parentUndecided,
                viaPrefix);
            intoReasons.AddRange(own.Reasons);
            intoUnproven.AddRange(own.UnprovenDelivery);
            intoChangesFiles.AddRange(own.ChangesFiles);

            var refusalFlows = refusalFlowsByKey[current.Key];
            foreach (var inv in ResolvePoolInvocations(pool, poolByKey, poolById, current, spec, refusalFlows, fixedInputs, parentNormal, parentUndecided, depth, refusalFlowsOnly))
            {
                if (!visited.Add(inv.Child.Key))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {current.Key}: a cycle back to {inv.Child.FlowId}");
                try
                {
                    var nextVia = viaPrefix.Concat(new[] { inv.Child.Key }).ToArray();
                    CollectFlowInPool(
                        pool, poolByKey, poolById, inv.Child,
                        inv.ChildInputs,
                        inv.ChildNormal,
                        inv.ChildUndecided,
                        nextVia,
                        depth + 1,
                        inv.ChildRefusalFlowsOnly,
                        visited,
                        intoReasons,
                        intoUnproven,
                        intoChangesFiles);
                }
                finally
                {
                    visited.Remove(inv.Child.Key);
                }
            }
        }
    }

    /// <summary>
    /// Computes one deterministic content fingerprint per flow version (<c>id@version</c>) covering:
    /// the flow definition bytes, its lock pins, any prompt files it references under
    /// <c>../prompts/&lt;name&gt;.md</c> (read strictly as UTF-8), and the full transitive closure of
    /// every child flow version it can start in each pool (including their definitions, lock pins,
    /// and referenced prompt files). Used by <c>--baseline</c> to detect any change in a flow or
    /// anything it starts.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ComputeContentFingerprints(
        string definitionsDir,
        IReadOnlyList<BrainFlowFile> files)
    {
        var fullDir = Path.GetFullPath(definitionsDir);
        var promptsDir = Path.GetFullPath(Path.Combine(fullDir, "..", "prompts"));
        var ordered = files
            .OrderBy(f => f.FlowId, StringComparer.Ordinal)
            .ThenBy(f => f.Version)
            .ToList();

        var specs = ordered.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var refusalFlowsByKey = ordered.ToDictionary(f => f.Key, BrainFlowValidator.RefusalFlowsOf, StringComparer.Ordinal);

        // Read every prompt file referenced by any flow strictly as UTF-8.
        var promptHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in ordered)
        {
            foreach (var name in BrainPrompts.NamesIn(specs[file.Key]))
            {
                if (promptHashes.ContainsKey(name)) continue;
                var promptPath = Path.Combine(promptsDir, name.Replace('/', Path.DirectorySeparatorChar) + ".md");
                if (File.Exists(promptPath))
                {
                    var promptText = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(promptPath));
                    promptHashes[name] = BrainFlowCatalog.Sha256Of(promptText);
                }
                else
                {
                    promptHashes[name] = "missing";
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
                sb.Append(prefix).Append('|').Append(f.Key).Append('|').Append(f.Sha256).Append('\n');
                foreach (var (k, v) in f.Calls.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    sb.Append(prefix).Append("|call|").Append(k).Append('=').Append(v).Append('\n');
                foreach (var name in BrainPrompts.NamesIn(specs[f.Key]).OrderBy(n => n, StringComparer.Ordinal))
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
            foreach (var inv in ResolvePoolInvocations(pool, poolByKey, poolById, parent, spec, refusalFlows, fixedInputs, parentNormal: true, parentUndecided: null, depth, refusalFlowsOnly))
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
        string? ChildUndecided,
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

    private static IEnumerable<ChildInvocation> ResolvePoolInvocations(
        CellPool pool,
        Dictionary<string, BrainFlowFile> poolByKey,
        ILookup<string, BrainFlowFile> poolById,
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        IReadOnlySet<string> refusalFlows,
        IReadOnlyDictionary<string, string>? parentFixedInputs,
        bool parentNormal,
        string? parentUndecided,
        int depth,
        bool refusalFlowsOnly)
    {
        var invocations = new List<ChildInvocation>();

        if (parentSpec is not null && !refusalFlowsOnly)
        {
            var (whenEvals, normalReachable) = AnalyzeStages(parentSpec, parentFixedInputs);
            for (var i = 0; i < parentSpec.Stages.Count; i++)
            {
                var stage = parentSpec.Stages[i];
                if (stage.SubFlow is not { } sub) continue;
                var whenEval = whenEvals[i];

                var subId = sub.WorkflowId;
                if (depth >= BrainFlowSubflows.MaxDepth)
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: starting '{subId}' exceeds max depth ({BrainFlowSubflows.MaxDepth} levels)");
                if (BrainCellFlowRegistry.IsCodedRoot(subId) && !BrainCellFlowRegistry.CodedRootRunsIn(subId, pool))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: coded root '{subId}' does not run in pool '{pool.ToWire()}'");
                if (BrainFlowSubflows.PinOf(parent, parentSpec, subId) is not { } pin)
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: no pinned version of '{subId}' for '{sub.Version}'");

                var key = $"{subId}@{pin}";
                if (!poolByKey.TryGetValue(key, out var pinned))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: missing child flow '{key}' in pool '{pool.ToWire()}'");

                // Impossible when condition on the sub_flow stage itself: child is never started here.
                if (whenEval.Truth == WhenTruth.AlwaysFalse) continue;

                var childNormal = parentNormal && !stage.OnlyOnFail && normalReachable.Contains(i);
                var childUndecided = parentUndecided ?? (whenEval.Truth == WhenTruth.Undecided ? whenEval.Detail : null);
                invocations.Add(new ChildInvocation(pinned, sub.Inputs, childNormal, childUndecided, ChildRefusalFlowsOnly: false, EdgeLabel: $"sub:{stage.StageId}"));
            }
        }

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

            // Refusal routes only run on a failure/refusal path, so they never prove normal delivery.
            var childNormal = ofRefusal ? false : parentNormal;
            var childUndecided = ofRefusal ? null : parentUndecided;
            invocations.Add(new ChildInvocation(match, ChildInputs: null, childNormal, childUndecided, ChildRefusalFlowsOnly: !ofRefusal, EdgeLabel: ofRefusal ? "refusal" : "fanout"));
        }

        return invocations;
    }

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
