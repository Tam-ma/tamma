using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Audits a directory of Brain flow definitions for <c>delivers_changes</c> and <c>changes_files</c>
/// across started child flows per pool. Used by <c>Tamma.FlowRunner delivers-changes</c>.
///
/// <para>File-change detection uses one closed list of names/calls that <em>cannot</em> change files
/// in the checkout (reading files, git/forge/tracker reading, web reading, read-only context tools,
/// pure tracker/message/deploy/production-database actions and document approvals). Every other tool,
/// action, typed call (including <c>verify_gate</c>, worktree calls, <c>run.worktrees.prepare</c>,
/// hygiene apply, merges, syncs), implicit <c>sync</c> provider turn, and unknown name counts as
/// able to change files. Stages marked <c>read_only</c> are currently counted too; future declared,
/// client-enforced properties (a step that shows the person the files, an enforced read-only step,
/// or an enforced throwaway copy) will provide explicit ways for a flow to pass once implemented.</para>
/// </summary>
public static class BrainFlowDeliveryAudit
{
    public sealed record FlowResult(
        string FlowId,
        FlowSemVer Version,
        bool DeliversChanges,
        IReadOnlyList<BrainFlowDelivery.Reason> Reasons,
        IReadOnlyList<BrainFlowDelivery.Reason> ChangesFiles,
        IReadOnlyList<BrainFlowDelivery.UnknownName> Unknown);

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

    /// <summary>
    /// Closed list of tool, action and approval names that cannot change files in the checkout.
    /// Every name not in this set (including test/lint runners, dependency installers, local git
    /// state changes, shells, process/container runners, and any unknown name) counts as able to
    /// change files.
    /// </summary>
    private static readonly HashSet<string> s_cannotChangeFilesNames = new(StringComparer.Ordinal)
    {
        // Reading files and read-only local/env/cloud/db/probe tools
        "Glob",
        "Grep",
        "Read",
        "glob",
        "grep",
        "read",
        "read_file",
        "search",
        "fs.read",
        "fs_read",
        "fs.read.toolchain",
        "fs_read_toolchain",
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

        // Git, forge and tracker reading
        "git.read",
        "git_read",
        "git.fetch",
        "git_fetch",
        "git_remote",
        "git_status",
        "diff_stat",
        "status",
        "hygiene-check",
        "scan",
        "propose",
        "forge.read",
        "forge_read",
        "tracker.read",
        "tracker_read",
        "get_pull_request_diff",

        // Web reading
        "WebFetch",
        "WebSearch",
        "web.fetch",
        "web.search",
        "web_fetch",
        "web_search",

        // Read-only context and MCP tools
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
        "tool:file_read",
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
        "tool:search_code",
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
        "forge.pr.approve.others",
        "forge.pr.checks.wait",
        "forge.pr.close.others",
        "forge.pr.comment",
        "forge.pr.review.comment",
        "forge_pr_approve_others",
        "forge_pr_close_others",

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
    /// Every other typed call (including <c>verify_gate</c>, hygiene apply, worktree calls, commits,
    /// merges, syncs, and unknown calls) counts as able to change files.
    /// </summary>
    private static readonly HashSet<(string Type, string Key)> s_cannotChangeFilesCalls = new(CallPairComparer.Ordinal)
    {
        (CatalogCalls.GitAction, RepoGitPolicy.HygieneCheck),
        (CatalogCalls.GitAction, RepoGitPolicy.Propose),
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

    public static IReadOnlySet<string> NonFileChangingNames => s_cannotChangeFilesNames;
    public static IReadOnlySet<(string Type, string Key)> NonFileChangingCalls => s_cannotChangeFilesCalls;
    public static IReadOnlySet<string> NonFileChangingLocalFlows => s_cannotChangeFilesLocalFlows;

    /// <summary>
    /// Reads and validates every definition file in <paramref name="definitionsDir"/> using the
    /// server's own <see cref="BrainFlowValidator.Read"/> boundary (catching all exceptions, including
    /// loader errors), attaches sub-flow lock pins from <c>../subflows/lock.json</c>, rejects
    /// empty folders, duplicate <c>id@version</c> entries, null stages, and null or blank tool names.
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
                var lockText = File.ReadAllText(lockFile);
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
                text = File.ReadAllText(path);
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
    /// Classifies one flow version on its own for both <c>delivers_changes</c> and <c>changes_files</c>.
    /// </summary>
    public static FlowResult InspectOwn(BrainFlowFile file)
        => InspectOwn(file, CatalogFlowPolicy.EffectiveSpecOf(file));

    internal static FlowResult InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
        => InspectOwnCore(file.FlowId, file.Version, spec, spec is null ? BrainFlowFacts.CodedStepsOf(file.FlowId, protocolVersion: null) : null);

    internal static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> codedSteps)
        => InspectOwnCore(flowId, FlowSemVer.Parse("1.0.0"), spec: null, codedSteps);

    private static FlowResult InspectOwnCore(
        string flowId,
        FlowSemVer version,
        CatalogFlowSpec? spec,
        IReadOnlyList<InternalStep>? codedSteps)
    {
        var delivery = spec is not null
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

        var changesFiles = new List<BrainFlowDelivery.Reason>();

        void CheckName(string stage, string name)
        {
            if (!s_cannotChangeFilesNames.Contains(name))
                changesFiles.Add(new BrainFlowDelivery.Reason(stage, name, Array.Empty<string>()));
        }

        void CheckLocalFlow(string stage, string? localFlowId)
        {
            if (string.IsNullOrWhiteSpace(localFlowId))
            {
                changesFiles.Add(new BrainFlowDelivery.Reason(stage, $"{CatalogCalls.LocalFlowRun}:(missing)", Array.Empty<string>()));
                return;
            }
            if (!s_cannotChangeFilesLocalFlows.Contains(localFlowId))
                changesFiles.Add(new BrainFlowDelivery.Reason(stage, localFlowId, Array.Empty<string>()));
        }

        void CheckCall(string stage, string type, string? key, IReadOnlyDictionary<string, JsonElement>? callParams = null)
        {
            if (type == CatalogCalls.VerifyGate)
            {
                changesFiles.Add(new BrainFlowDelivery.Reason(stage, CatalogCalls.VerifyGate, Array.Empty<string>()));
                return;
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                changesFiles.Add(new BrainFlowDelivery.Reason(stage, type, Array.Empty<string>()));
                return;
            }
            var pair = (type, key);
            if (s_cannotChangeFilesCalls.Contains(pair))
            {
                if (type == CatalogCalls.TrackerAction && key == CatalogCalls.LocalFlowRun)
                {
                    string? localFlowId = callParams is not null
                        && callParams.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                        && elem.ValueKind == JsonValueKind.String
                            ? elem.GetString()
                            : null;
                    CheckLocalFlow(stage, localFlowId);
                }
                return;
            }
            var label = BrainFlowDelivery.LandingCalls.Contains(pair) || BrainFlowDelivery.NonLandingCalls.Contains(pair)
                ? key
                : $"{type}:{key}";
            changesFiles.Add(new BrainFlowDelivery.Reason(stage, label, Array.Empty<string>()));
        }

        if (spec is not null)
        {
            if (spec.Stages is null || spec.Stages.Count == 0 || spec.Stages.Any(s => s is null))
            {
                changesFiles.Add(new BrainFlowDelivery.Reason(string.Empty, "unreadable", Array.Empty<string>()));
            }
            else
            {
                foreach (var stage in spec.Stages)
                {
                    var stageId = stage.StageId ?? string.Empty;
                    if (stage.Call is { } call)
                        CheckCall(stageId, call.Type, call.Key, call.Params);
                    if (stage.After is { } after)
                    {
                        foreach (var afterCall in after)
                            if (afterCall is not null) CheckCall(stageId, afterCall.Type, afterCall.Key, afterCall.Params);
                    }

                    if (stage.IsGate) continue;

                    if (stage.IsAiStage && stage.SubFlow is null && string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                        changesFiles.Add(new BrainFlowDelivery.Reason(stageId, DesktopCyclePolicy.Sync, Array.Empty<string>()));

                    if (!string.IsNullOrWhiteSpace(stage.ActionKey))
                        CheckName(stageId, stage.ActionKey);
                    if (!string.IsNullOrWhiteSpace(stage.HumanApprovalAction))
                        CheckName(stageId, stage.HumanApprovalAction);
                    if (stage.AllowedTools is { Count: > 0 } tools)
                    {
                        foreach (var tool in tools)
                            if (!string.IsNullOrWhiteSpace(tool)) CheckName(stageId, tool);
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
                    changesFiles.Add(new BrainFlowDelivery.Reason(stageId, DesktopCyclePolicy.Sync, Array.Empty<string>()));
                }

                foreach (var call in step.ExactCalls)
                {
                    switch (call)
                    {
                        case ExactCall.ProviderTurn turn:
                            foreach (var tool in turn.AllowedTools)
                                if (!string.IsNullOrWhiteSpace(tool)) CheckName(stageId, tool);
                            break;
                        case ExactCall.VerifyGate:
                            changesFiles.Add(new BrainFlowDelivery.Reason(stageId, CatalogCalls.VerifyGate, Array.Empty<string>()));
                            break;
                        case ExactCall.DoneFacts:
                            changesFiles.Add(new BrainFlowDelivery.Reason(stageId, "done_facts", Array.Empty<string>()));
                            break;
                        case ExactCall.VerifyRefusal:
                            changesFiles.Add(new BrainFlowDelivery.Reason(stageId, "verify_refusal", Array.Empty<string>()));
                            break;
                        case ExactCall.GitAction git:
                            CheckCall(stageId, CatalogCalls.GitAction, git.ActionKey, git.Params);
                            break;
                        case ExactCall.ForgeAction forge:
                            CheckCall(stageId, CatalogCalls.ForgeAction, forge.Action, forge.Params);
                            break;
                        case ExactCall.TrackerAction tracker:
                            CheckCall(stageId, CatalogCalls.TrackerAction, tracker.Action, tracker.Params);
                            break;
                        case ExactCall.HygieneAction hygiene:
                            CheckCall(stageId, CatalogCalls.HygieneAction, JsonNamingPolicy.SnakeCaseLower.ConvertName(hygiene.Action.ToString()));
                            break;
                        case ExactCall.ProjectProbe probe:
                            foreach (var p in probe.Probes)
                                CheckCall(stageId, CatalogCalls.ProjectProbe, JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString()));
                            break;
                        case ExactCall.FileIssue:
                            CheckCall(stageId, CatalogCalls.TrackerAction, CatalogCalls.FileIssue);
                            break;
                        case ExactCall.McpTool mcp:
                            CheckName(stageId, mcp.Tool);
                            break;
                        default:
                            CheckName(stageId, call.GetType().Name);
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
            changesFiles.Add(new BrainFlowDelivery.Reason(string.Empty, marker, Array.Empty<string>()));
        }

        return new FlowResult(
            delivery.FlowId,
            delivery.Version,
            delivery.DeliversChanges,
            delivery.Reasons,
            SortAndDeduplicate(changesFiles),
            delivery.Unknown);
    }

    /// <summary>
    /// Classifies every flow version in <paramref name="files"/> across started child flows, checking
    /// each pool separately (filtering by pool first, as <see cref="BrainFlows.Store.BrainFlowStoreReader"/>
    /// does) and refusing unused <c>requires.flows</c> dependencies, pool mismatches, cycles, excess
    /// depth, uncallable children, and missing/unlocked/inconsistent pins.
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
        var ownByKey = ordered.ToDictionary(f => f.Key, f => InspectOwn(f, specs[f.Key]), StringComparer.Ordinal);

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
            var own = ownByKey[file.Key];
            var allReasons = new List<BrainFlowDelivery.Reason>(own.Reasons);
            var allChangesFiles = new List<BrainFlowDelivery.Reason>(own.ChangesFiles);

            foreach (var pool in Enum.GetValues<CellPool>().Where(file.RunsIn))
            {
                // Coded roots only start in pools where CodedRootRunsIn permits them.
                if (BrainCellFlowRegistry.IsCodedRoot(file.FlowId) && !BrainCellFlowRegistry.CodedRootRunsIn(file.FlowId, pool))
                    continue;

                var (poolByKey, poolById) = poolContext[pool];
                var visited = new HashSet<string>(StringComparer.Ordinal) { file.Key };
                CollectPoolFacts(pool, poolByKey, poolById, file, Array.Empty<string>(), depth: 1, refusalFlowsOnly: false, visited, allReasons, allChangesFiles);
            }

            var sortedReasons = SortAndDeduplicate(allReasons);
            var sortedChangesFiles = SortAndDeduplicate(allChangesFiles);
            results.Add(new FlowResult(file.FlowId, file.Version, sortedReasons.Count > 0, sortedReasons, sortedChangesFiles, own.Unknown));
        }

        return results;

        void CollectPoolFacts(
            CellPool pool,
            Dictionary<string, BrainFlowFile> poolByKey,
            ILookup<string, BrainFlowFile> poolById,
            BrainFlowFile parent,
            IReadOnlyList<string> viaPrefix,
            int depth,
            bool refusalFlowsOnly,
            HashSet<string> visited,
            List<BrainFlowDelivery.Reason> intoReasons,
            List<BrainFlowDelivery.Reason> intoChangesFiles)
        {
            var parentSpec = specs[parent.Key];
            var refusalFlows = refusalFlowsByKey[parent.Key];
            foreach (var (child, childRefusalFlowsOnly) in ResolvePoolChildren(pool, poolByKey, poolById, parent, parentSpec, refusalFlows, depth, refusalFlowsOnly))
            {
                if (!visited.Add(child.Key))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: a cycle back to {child.FlowId}");
                try
                {
                    var nextVia = viaPrefix.Concat(new[] { child.Key }).ToArray();
                    var childOwn = ownByKey[child.Key];
                    foreach (var reason in childOwn.Reasons)
                        intoReasons.Add(new BrainFlowDelivery.Reason(reason.Stage, reason.Tool, nextVia));
                    foreach (var cf in childOwn.ChangesFiles)
                        intoChangesFiles.Add(new BrainFlowDelivery.Reason(cf.Stage, cf.Tool, nextVia));
                    CollectPoolFacts(pool, poolByKey, poolById, child, nextVia, depth + 1, childRefusalFlowsOnly, visited, intoReasons, intoChangesFiles);
                }
                finally
                {
                    visited.Remove(child.Key);
                }
            }
        }
    }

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

    private static IEnumerable<(BrainFlowFile Child, bool ChildRefusalFlowsOnly)> ResolvePoolChildren(
        CellPool pool,
        Dictionary<string, BrainFlowFile> poolByKey,
        ILookup<string, BrainFlowFile> poolById,
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        IReadOnlySet<string> refusalFlows,
        int depth,
        bool refusalFlowsOnly)
    {
        var subFlowIds = parentSpec?.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var codedChildren = parentSpec is null ? CodedFanOutChildrenOf(parent.FlowId) : null;

        foreach (var (subId, declaredRange) in parent.Subflows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, subId)) continue;
            var ofRefusal = refusalFlows.Contains(subId);
            if (ofRefusal ? depth >= BrainFlowSubflows.MaxDepth : refusalFlowsOnly) continue;

            var hasDeclaredSubFlow = subFlowIds?.Contains(subId) == true;
            var isCodedChild = codedChildren?.Contains(subId) == true;
            if (!hasDeclaredSubFlow && !ofRefusal && !isCodedChild)
                throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: requires.flows lists unused dependency '{subId}'");

            if (hasDeclaredSubFlow)
            {
                if (depth >= BrainFlowSubflows.MaxDepth)
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: starting '{subId}' exceeds max depth ({BrainFlowSubflows.MaxDepth} levels)");

                if (BrainCellFlowRegistry.IsCodedRoot(subId) && !BrainCellFlowRegistry.CodedRootRunsIn(subId, pool))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: coded root '{subId}' does not run in pool '{pool.ToWire()}'");

                if (BrainFlowSubflows.PinOf(parent, parentSpec, subId) is not { } pin)
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: no pinned version of '{subId}' for '{declaredRange}'");
                var key = $"{subId}@{pin}";
                if (!poolByKey.TryGetValue(key, out var pinned))
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: missing child flow '{key}' in pool '{pool.ToWire()}'");
                yield return (pinned, false);
            }
            else
            {
                var match = poolById[subId]
                    .Where(f => declaredRange.Matches(f.Version)
                                && f.RequiresEngine <= BrainEngine.ApiVersion
                                && f.RequiresEngine <= parent.RequiresEngine)
                    .MaxBy(f => f.Version);
                if (match is null)
                    throw new MissingChildFlowException($"pool '{pool.ToWire()}': {parent.Key}: missing child flow '{subId}' matching '{declaredRange}' in pool '{pool.ToWire()}'");
                yield return (match, !ofRefusal);
            }
        }
    }

    private static IReadOnlyList<BrainFlowDelivery.Reason> SortAndDeduplicate(List<BrainFlowDelivery.Reason> reasons)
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

    private static int CompareReason(BrainFlowDelivery.Reason a, BrainFlowDelivery.Reason b)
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
}
