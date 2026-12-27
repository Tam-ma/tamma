using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Audits a directory of Brain flow definitions for file-changing capabilities (<c>changes_files</c>)
/// and unknown or unsupported tools, calls, or definition structures (<c>unknown</c>) across started
/// child flows per pool. Used by <c>Tamma.FlowRunner delivers-changes</c>.
///
/// <para>Provider tools (<c>allowed_tools</c>) are resolved strictly against the pinned Desktop
/// <c>v0.1.81</c> tool table (<c>brain-allowed-tools.v1.json</c>). Any provider tool that is absent,
/// unsupported (<c>no_tool_yet</c>), grants <c>Bash</c>, or grants file edits counts as able to
/// change files; absent and unsupported provider tools are also reported as unknown.</para>
///
/// <para>Any flow version that can change files — directly or through any flow it can start — is
/// refused. Informational <c>delivers_changes</c> is read directly from
/// <see cref="BrainFlowDelivery.InspectOwn"/> and never affects the refusal verdict.</para>
/// </summary>
public static class BrainFlowDeliveryAudit
{
    public const string MissingCapabilityMessage =
        "This flow can change files, and the app can't yet show the person files that are left over at the end, so it can't be switched on.";

    public static class FileChangeReasons
    {
        public const string Edit = "edit";
        public const string Shell = "shell";
        public const string Check = "check";
        public const string Git = "git";
        public const string LocalFlow = "local_flow";
        public const string Unknown = "unknown";

        public static string EffectOf(string reason) => reason switch
        {
            Shell => "allows a shell",
            Edit => "can edit files",
            Check => "runs repository checks",
            Git => "runs a git operation",
            LocalFlow => "runs a local flow that changes files",
            _ => "is unknown or unsupported",
        };
    }

    public sealed record FileChange(string Stage, string Tool, string Reason, IReadOnlyList<string> Via)
    {
        public string Effect => FileChangeReasons.EffectOf(Reason);
    }

    public sealed record UnknownEntry(string Stage, string Tool, IReadOnlyList<string> Via)
    {
        public string Effect => FileChangeReasons.EffectOf(FileChangeReasons.Unknown);
    }

    public sealed record PoolResult(
        CellPool Pool,
        IReadOnlyList<FileChange> ChangesFiles,
        IReadOnlyList<UnknownEntry> Unknown,
        bool RefusedInPool,
        IReadOnlySet<string> TransitiveStartedFlows);

    public sealed record FlowResult(
        string FlowId,
        FlowSemVer Version,
        bool DeliversChanges,
        IReadOnlyList<FileChange> ChangesFiles,
        IReadOnlyList<UnknownEntry> Unknown,
        IReadOnlyList<PoolResult> Pools)
    {
        public bool CanChangeFiles => ChangesFiles.Count > 0 || Unknown.Count > 0;
        public bool Refused => IsRefused(ChangesFiles, Unknown);
        public IReadOnlyList<string> RefusedPools => Pools.Where(p => p.RefusedInPool).Select(p => p.Pool.ToWire()).ToArray();
        public IReadOnlySet<string> TransitiveStartedFlows => Pools.SelectMany(p => p.TransitiveStartedFlows).ToHashSet(StringComparer.Ordinal);
    }

    public sealed record DirectoryReadResult(
        IReadOnlyList<BrainFlowFile> Files,
        IReadOnlyList<string> Errors,
        IReadOnlyDictionary<string, string> RawFileHashes,
        IReadOnlyDictionary<string, string> RawPromptHashes,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ReferencedPromptsByKey);

    /// <summary>
    /// Thrown when child-flow graph validation fails (cycle, excess depth, uncallable child,
    /// pool mismatch, unused dependency, missing child, or unlocked/inconsistent child pin).
    /// </summary>
    public sealed class MissingChildFlowException(string message) : Exception(message);

    /// <summary>
    /// Decides whether a flow version is refused from its file-changing and unknown findings.
    /// Every version that can change files or contains an unknown is refused.
    /// </summary>
    internal static bool IsRefused(IReadOnlyList<FileChange> changesFiles, IReadOnlyList<UnknownEntry> unknown)
        => changesFiles.Count > 0 || unknown.Count > 0;

    /// <summary>Formats one file-changing finding in plain words.</summary>
    public static string DescribeFileChange(FileChange change)
        => FormatFinding(change.Via, change.Stage, change.Tool, change.Effect);

    /// <summary>Formats one unknown finding in plain words.</summary>
    public static string DescribeUnknown(UnknownEntry entry)
        => FormatFinding(entry.Via, entry.Stage, entry.Tool, entry.Effect);

    private static string FormatFinding(IReadOnlyList<string> via, string stage, string tool, string effect)
    {
        var prefix = via.Count > 0 ? $"via started flow {string.Join(" -> ", via)}: " : string.Empty;
        return string.IsNullOrEmpty(stage)
            ? $"{prefix}definition '{tool}' {effect}"
            : $"{prefix}stage {stage} uses '{tool}', which {effect}";
    }

    // ── Pinned Desktop v0.1.81 provider tool catalog ────────────────────

    public readonly record struct DesktopToolInfo(bool Found, bool Supported, bool GrantsShell, bool GrantsWrite, IReadOnlyList<string> Tools);

    private sealed class DesktopToolCatalog
    {
        public required string Sha256 { get; init; }
        public required IReadOnlyDictionary<string, DesktopToolInfo> HarnessByName { get; init; }
        public required IReadOnlyDictionary<string, DesktopToolInfo> MatrixByName { get; init; }

        // Mirrors Desktop crates/tamma-workflows/src/brain_tools.rs resolve_step_tools:
        // 1. exact match in harness_tools by name
        // 2. exact match in matrix_actions by action_id, underscore name, or alias
        public DesktopToolInfo Resolve(string name)
            => HarnessByName.TryGetValue(name, out var h) ? h
                : MatrixByName.TryGetValue(name, out var m) ? m : default;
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
        var doc = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidOperationException($"Embedded '{resourceName}' is not a JSON object.");

        static DesktopToolInfo MakeInfo(JsonArray? toolsArray, bool supported)
        {
            var tools = toolsArray?.Select(t => t!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            return new DesktopToolInfo(
                Found: true,
                Supported: supported,
                GrantsShell: tools.Contains("Bash", StringComparer.Ordinal),
                GrantsWrite: tools.Any(t => t is "Edit" or "Write" or "MultiEdit"),
                Tools: tools);
        }

        var harness = new Dictionary<string, DesktopToolInfo>(StringComparer.Ordinal);
        foreach (var entry in doc["harness_tools"]!.AsArray().OfType<JsonObject>())
            harness[entry["name"]!.GetValue<string>()] = MakeInfo(entry["tools"] as JsonArray, supported: true);

        var matrix = new Dictionary<string, DesktopToolInfo>(StringComparer.Ordinal);
        foreach (var entry in doc["matrix_actions"]!.AsArray().OfType<JsonObject>())
        {
            var info = MakeInfo(entry["tools"] as JsonArray, string.Equals(entry["status"]?.GetValue<string>(), "supported", StringComparison.Ordinal));
            if (entry["action_id"]?.GetValue<string>() is { } actionId) matrix[actionId] = info;
            if (entry["name"]?.GetValue<string>() is { } underscoreName) matrix[underscoreName] = info;
            if (entry["aliases"] is JsonArray aliases)
                foreach (var alias in aliases)
                    if (alias?.GetValue<string>() is { } a) matrix[a] = info;
        }

        return new DesktopToolCatalog
        {
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            HarnessByName = harness,
            MatrixByName = matrix,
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

    /// <summary>True when <paramref name="name"/> in provider context (<c>allowed_tools</c>) can change files or is unknown/unsupported.</summary>
    public static bool CanProviderToolChangeFiles(string name) => ReasonForProviderTool(name) is not null;

    /// <summary>True when <paramref name="name"/> is absent or unsupported (<c>no_tool_yet</c>) in the pinned Desktop provider tool table.</summary>
    public static bool IsProviderToolUnknown(string name) => ReasonForProviderTool(name) == FileChangeReasons.Unknown;

    internal static string? ReasonForProviderTool(string name)
    {
        var r = ResolveDesktopTool(name);
        if (!r.Found || !r.Supported) return FileChangeReasons.Unknown;
        if (r.GrantsShell) return FileChangeReasons.Shell;
        if (r.GrantsWrite) return FileChangeReasons.Edit;
        return null;
    }

    // ── Non-provider ExactCall tables & verified activity families ──────

    private static readonly HashSet<string> s_knownGitActionKeys = new(StringComparer.Ordinal)
    {
        "commit", "commit_work_in_progress", "push", "open_pull_request", "merge", CatalogCalls.PrMerge,
        "sync", RepoGitPolicy.Stage, RepoGitPolicy.HygieneCheck, RepoGitPolicy.Propose, RepoGitPolicy.Apply,
        $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}", $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}",
        CatalogCalls.BranchDeleteLocal, "diff_stat", "status",
    };

    private static readonly HashSet<string> s_cleanTrackerActionKeys = new(StringComparer.Ordinal)
    {
        DesktopTriagePolicy.Mark, DesktopTriagePolicy.WriteLabels, DesktopTriagePolicy.CreateChildren, DesktopTriagePolicy.Unmark,
        CatalogCalls.FileIssue, "close_issue", "tracker.issue.create", "tracker.issue.comment", "tracker.issue.label",
        "tracker.doc.publish", CatalogCalls.PrComment, CatalogCalls.PrReviewComment, CatalogCalls.PrChecksWait, CatalogCalls.PreviewTeardown,
    };

    private static readonly HashSet<string> s_gitTrackerActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.BranchDeleteLocal, CatalogCalls.ReleasePublish, "worktree.create", "worktree.remove.clean",
    };

    private static readonly HashSet<string> s_cleanForgeActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.PrComment, CatalogCalls.PrReviewComment,
    };

    private static readonly HashSet<string> s_gitForgeActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.ReleasePublish,
    };

    private static readonly HashSet<string> s_structuralActivities = new(StringComparer.Ordinal)
    {
        "Elsa.Flowchart", "Elsa.Finish", "Tamma.BrainCell.WaitForDesktopStepActivity", "Tamma.BrainCell.WaitForHumanResponseActivity",
    };

    private static readonly HashSet<string> s_catalogActivities = new(StringComparer.Ordinal)
    {
        CatalogFlowActivities.InitTypeName, CatalogFlowActivities.PrepareTypeName,
        CatalogFlowActivities.AdvanceTypeName, CatalogFlowActivities.FinishTypeName,
    };

    private static readonly HashSet<string> s_elsaEnvelopeProps = new(StringComparer.Ordinal)
    {
        "id", "nodeId", "name", "type", "version", "customProperties", "metadata", "canStartWorkflow", "runAsynchronously",
    };

    private sealed record CodedFamily(
        string InitType,
        HashSet<string> Activities,
        HashSet<string> AllowedInitInputs,
        Func<BrainFlowFile, JsonObject, (string? PolicyFlowId, string? UnknownReason)> ResolvePolicy);

    private static readonly CodedFamily[] s_codedFamilies =
    {
        new(
            BrainEngine.RequirementsInitTypeName,
            new(StringComparer.Ordinal)
            {
                BrainEngine.RequirementsInitTypeName, "Tamma.BrainCell.DesktopRequirementsPrepareStepActivity",
                "Tamma.BrainCell.DesktopRequirementsAdvanceActivity", "Tamma.BrainCell.DesktopRequirementsApplyHumanResponseActivity",
                "Tamma.BrainCell.DesktopRequirementsFinishActivity",
            },
            new(StringComparer.Ordinal) { "maxRounds", "waitTimeoutSeconds", "maxRetries", "untilAnswered", "maxChangeRounds", "requirementsStateJson" },
            (_, init) => TryReadLiteral<bool>(init, "untilAnswered", out bool _)
                ? (DesktopRequirementsPolicy.WorkflowId, null) : (null, "init_literal:untilAnswered")),
        new(
            "Tamma.BrainCell.DesktopTriageInitActivity",
            new(StringComparer.Ordinal)
            {
                "Tamma.BrainCell.DesktopTriageInitActivity", "Tamma.BrainCell.DesktopTriagePrepareStepActivity",
                "Tamma.BrainCell.DesktopTriageAdvanceActivity", "Tamma.BrainCell.DesktopTriageApplyHumanResponseActivity",
                "Tamma.BrainCell.DesktopTriageFinishActivity",
            },
            new(StringComparer.Ordinal) { "maxSteps", "maxReviewRounds", "maxRetries", "triageStateJson" },
            (_, _) => (DesktopTriagePolicy.WorkflowId, null)),
        new(
            BrainEngine.CodingInitTypeName,
            new(StringComparer.Ordinal)
            {
                BrainEngine.CodingInitTypeName, "Tamma.BrainCell.DesktopCodingPrepareStepActivity",
                "Tamma.BrainCell.DesktopCodingAdvanceActivity", "Tamma.BrainCell.DesktopCodingApplyHumanResponseActivity",
                "Tamma.BrainCell.DesktopCodingFinishActivity",
            },
            new(StringComparer.Ordinal)
            {
                "maxGreenAttempts", "maxReviewRounds", "debugWorkflowAvailable", "waitTimeoutSeconds",
                "maxSteps", "maxDebugRounds", "refusalRoutes", "codingStateJson",
            },
            (_, init) => TryReadLiteral<string>(init, "refusalRoutes", out string? _)
                ? (DesktopCodingPolicy.WorkflowId, null) : (null, "init_literal:refusalRoutes")),
        new(
            "Tamma.BrainCell.DesktopDebugInitActivity",
            new(StringComparer.Ordinal)
            {
                "Tamma.BrainCell.DesktopDebugInitActivity", "Tamma.BrainCell.DesktopDebugPrepareStepActivity",
                "Tamma.BrainCell.DesktopDebugAdvanceActivity", "Tamma.BrainCell.DesktopDebugApplyHumanResponseActivity",
                "Tamma.BrainCell.DesktopDebugFinishActivity",
            },
            new(StringComparer.Ordinal)
            {
                "maxReproAttempts", "maxRounds", "maxFixRounds", "maxReviewRounds",
                "maxInstrumentRounds", "waitTimeoutSeconds", "maxIntakeRounds", "maxRetries", "debugStateJson",
            },
            (_, _) => (DesktopDebugPolicy.WorkflowId, null)),
        new(
            "Tamma.BrainCell.DesktopCycleInitActivity",
            new(StringComparer.Ordinal)
            {
                "Tamma.BrainCell.DesktopCycleInitActivity", "Tamma.BrainCell.DesktopCyclePrepareStepActivity",
                "Tamma.BrainCell.DesktopCycleAdvanceActivity", "Tamma.BrainCell.DesktopCycleApplyHumanResponseActivity",
                "Tamma.BrainCell.DesktopCycleFinishActivity",
            },
            new(StringComparer.Ordinal)
            {
                "isChild", "defaultHumanWaitTimeoutSeconds", "maxReviewRounds", "maxSteps",
                "fanOutDefaultWidth", "fanOutLabelsJson", "stageRetriesJson", "cycleStateJson",
            },
            (file, init) =>
            {
                if (!TryReadLiteral<bool>(init, "isChild", out var childMode)) return (null, "init_literal:isChild");
                var expected = childMode ? DesktopCyclePolicy.ChildWorkflowId : DesktopCyclePolicy.RootWorkflowId;
                return string.Equals(file.FlowId, expected, StringComparison.Ordinal)
                    ? (expected, null) : (null, $"mode_mismatch:isChild={childMode.ToString().ToLowerInvariant()}");
            }),
        new(
            "Tamma.BrainCell.RepoGitInitActivity",
            new(StringComparer.Ordinal)
            {
                "Tamma.BrainCell.RepoGitInitActivity", "Tamma.BrainCell.RepoGitPrepareStepActivity",
                "Tamma.BrainCell.RepoGitAdvanceActivity", "Tamma.BrainCell.RepoGitReportActivity",
            },
            new(StringComparer.Ordinal) { "workflowId", "repoGitStateJson" },
            (file, init) =>
            {
                if (!TryReadLiteral<string>(init, "workflowId", out var wfLiteral)) return (null, "init_literal:workflowId");
                var target = string.IsNullOrWhiteSpace(wfLiteral) ? RepoGitPolicy.GitCommitPushId : wfLiteral!;
                return target is RepoGitPolicy.GitCommitPushId or RepoGitPolicy.RepoHygieneId
                    && string.Equals(file.FlowId, target, StringComparison.Ordinal)
                    ? (target, null) : (null, $"mode_mismatch:workflowId={target}");
            }),
    };

    private static readonly string[] s_allProtocols = { BrainCellProtocolVersion.V1, BrainCellProtocolVersion.V2, BrainCellProtocolVersion.V3 };

    // ── Path safety, symlink rejection, and strict repository reading ───

    private static FileSystemInfo? EntryInfo(string path)
        => File.Exists(path) ? new FileInfo(path) : Directory.Exists(path) ? new DirectoryInfo(path) : null;

    public static bool IsSymlink(string path)
        => EntryInfo(path) is { } info && (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0);

    public static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        var hops = 0;
        foreach (var seg in full[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, seg);
            if (hops < 40 && EntryInfo(current) is { LinkTarget: not null } info && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                current = Path.GetFullPath(target.FullName);
                hops++;
            }
        }
        var curRoot = Path.GetPathRoot(current) ?? string.Empty;
        return current.Length > curRoot.Length ? current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : current;
    }

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, ancestor, cmp)) return true;
        var prefix = ancestor.EndsWith(Path.DirectorySeparatorChar) ? ancestor : ancestor + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, cmp);
    }

    /// <summary>Rejects symlinks on input roots and overlapping target/baseline checkouts.</summary>
    public static string? ValidateInputPaths(string definitionsDir, string? enabledPath, string? baselineDir)
    {
        var fullFlows = Path.GetFullPath(definitionsDir);
        if (IsSymlink(fullFlows)) return $"cannot read the flows: symlink is not allowed: '{definitionsDir}'";
        if (enabledPath is not null && IsSymlink(Path.GetFullPath(enabledPath)))
            return $"cannot read --enabled: symlink is not allowed: '{enabledPath}'";
        if (baselineDir is null) return null;

        var fullBaseline = Path.GetFullPath(baselineDir);
        if (IsSymlink(fullBaseline)) return $"cannot read --baseline: symlink is not allowed: '{baselineDir}'";
        if (!Directory.Exists(fullBaseline)) return $"cannot read --baseline: folder does not exist: '{baselineDir}'";

        var baseReal = ResolveRealPath(fullBaseline);
        var brainReal = ResolveRealPath(fullFlows);
        var repoReal = ResolveRealPath(Path.GetFullPath(Path.Combine(fullFlows, "..")));
        if (IsSameOrDescendant(baseReal, brainReal) || IsSameOrDescendant(brainReal, baseReal)
            || IsSameOrDescendant(baseReal, repoReal) || IsSameOrDescendant(repoReal, baseReal))
            return "cannot read --baseline: baseline path must be separate from the target flows checkout";
        return null;
    }

    private static void CollectFilesWithoutFollowingSymlinks(string dir, string rootDir, List<string> jsonPaths, List<string> errors)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (IsSymlink(entry))
                errors.Add($"symlink is not allowed: '{Path.GetRelativePath(rootDir, entry).Replace('\\', '/')}'");
            else if (Directory.Exists(entry))
                CollectFilesWithoutFollowingSymlinks(entry, rootDir, jsonPaths, errors);
            else if (entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                jsonPaths.Add(entry);
        }
    }

    private static DirectoryReadResult FailedRead(params string[] errors)
        => new(Array.Empty<BrainFlowFile>(), errors,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

    /// <summary>
    /// Reads and validates every definition file strictly as UTF-8 (<see cref="BrainFlowCatalog.DecodeUtf8"/>,
    /// <see cref="BrainFlowValidator.Read"/>), requires strict <c>../subflows/lock.json</c> and every
    /// referenced <c>../prompts/&lt;name&gt;.md</c> (<see cref="BrainPrompts.BodyOf"/> and size limits),
    /// and rejects symlinks, empty folders, duplicates, and null/blank tool or call entries.
    /// </summary>
    public static DirectoryReadResult ReadDirectory(string definitionsDir, IServiceProvider services)
    {
        var errors = new List<string>();
        var jsonPaths = new List<string>();
        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(definitionsDir);
            if (IsSymlink(fullDir)) return FailedRead($"cannot read the flows: symlink is not allowed: '{definitionsDir}'");
            if (!Directory.Exists(fullDir)) return FailedRead($"cannot read the flows: folder does not exist: '{definitionsDir}'");
            CollectFilesWithoutFollowingSymlinks(fullDir, fullDir, jsonPaths, errors);
            jsonPaths.Sort((a, b) => StringComparer.Ordinal.Compare(
                Path.GetRelativePath(fullDir, a).Replace('\\', '/'),
                Path.GetRelativePath(fullDir, b).Replace('\\', '/')));
        }
        catch (Exception ex) { return FailedRead($"cannot read the flows: {ex.Message}"); }

        if (errors.Count > 0) return FailedRead(errors.ToArray());
        if (jsonPaths.Count == 0) return FailedRead("cannot read the flows: folder contains no flow definitions");

        var repoRoot = Path.GetFullPath(Path.Combine(fullDir, ".."));
        Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>> parsedLockCalls;
        try { parsedLockCalls = ReadStrictLockFile(repoRoot); }
        catch (Exception ex) { return FailedRead($"cannot read subflows/lock.json: {ex.Message}"); }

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
            catch (Exception ex) { errors.Add($"{relative}: unreadable: {ex.Message}"); continue; }

            var (file, problems) = BrainFlowValidator.Read(text, relative, services);
            if (problems.Count > 0 || file is null)
            {
                foreach (var p in problems) errors.Add($"{relative}: {p.Rule}: {p.Detail}");
                continue;
            }
            if (!seenKeys.Add(file.Key)) { errors.Add($"duplicate flow definition '{file.Key}'"); continue; }

            var calls = parsedLockCalls.TryGetValue($"brain/{file.Path}", out var pinned)
                ? pinned : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
            var withCalls = file with { Calls = calls };

            // Catch null/blank entries inside allowed_tools or after that ValidateSpec does not check.
            if (CatalogFlowPolicy.EffectiveSpecOf(withCalls) is { } spec)
            {
                for (var i = 0; i < spec.Stages.Count; i++)
                {
                    var st = spec.Stages[i];
                    if (st is null) { errors.Add($"{withCalls.Key}: invalid_catalog_spec: stage[{i}] is null"); continue; }
                    if (st.AllowedTools?.Any(string.IsNullOrWhiteSpace) == true)
                        errors.Add($"{withCalls.Key}: invalid_catalog_spec: stage '{st.StageId}' has a null or blank allowed_tools entry");
                    if (st.After?.Any(a => a is null) == true)
                        errors.Add($"{withCalls.Key}: invalid_catalog_spec: stage '{st.StageId}' has a null after entry");
                }
            }

            rawFileHashes[withCalls.Key] = BrainFlowCatalog.Sha256Of(rawBytes);
            files.Add(withCalls);
        }

        var rawPromptHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var referencedPromptsByKey = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        ValidateAndHashPrompts(repoRoot, files, rawPromptHashes, referencedPromptsByKey, errors);

        if (errors.Count > 0) return FailedRead(errors.ToArray());
        var sorted = files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();
        return new DirectoryReadResult(sorted, Array.Empty<string>(), rawFileHashes, rawPromptHashes, referencedPromptsByKey);
    }

    private static Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>> ReadStrictLockFile(string repoRoot)
    {
        var subflowsDir = Path.Combine(repoRoot, "subflows");
        var lockFile = Path.Combine(subflowsDir, "lock.json");
        if (IsSymlink(subflowsDir)) throw new FormatException("symlink is not allowed on subflows directory");
        if (IsSymlink(lockFile)) throw new FormatException("symlink is not allowed on subflows/lock.json");
        if (!File.Exists(lockFile)) throw new FormatException("file does not exist");

        var lockText = BrainFlowCatalog.DecodeUtf8(File.ReadAllBytes(lockFile));
        JsonNames.RequireUnique(lockText);
        var root = JsonNode.Parse(lockText) as JsonObject ?? throw new FormatException("lock.json root must be a JSON object");

        foreach (var (topKey, topVal) in root)
        {
            if (topKey == "calls") continue;
            if (topKey == "schema" && topVal is JsonValue sv && sv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) continue;
            throw new FormatException(topKey == "schema" ? "lock.json schema must be a non-empty string" : $"lock.json contains unknown top-level property '{topKey}'");
        }
        if (root["calls"] is not JsonObject callsObj) throw new FormatException("lock.json must contain a 'calls' JSON object");

        var result = new Dictionary<string, IReadOnlyDictionary<string, FlowSemVer>>(StringComparer.Ordinal);
        foreach (var (fileKey, entryNode) in callsObj)
        {
            if (string.IsNullOrWhiteSpace(fileKey)) throw new FormatException("lock.json calls contains an empty file key");
            if (entryNode is not JsonObject pinsObj) throw new FormatException($"lock.json calls['{fileKey}'] must be a JSON object of child id -> semver");

            var pins = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
            foreach (var (childId, verNode) in pinsObj)
            {
                if (string.IsNullOrWhiteSpace(childId)) throw new FormatException($"lock.json calls['{fileKey}'] contains an empty child flow id");
                if (verNode is not JsonValue vv || !vv.TryGetValue<string>(out var verText) || !FlowSemVer.TryParse(verText, out var parsedVer))
                    throw new FormatException($"lock.json calls['{fileKey}']['{childId}'] must be an exact semver string");
                pins[childId] = parsedVer;
            }
            result[fileKey] = pins;
        }
        return result;
    }

    private static void ValidateAndHashPrompts(
        string repoRoot,
        List<BrainFlowFile> files,
        Dictionary<string, string> rawPromptHashes,
        Dictionary<string, IReadOnlyList<string>> referencedPromptsByKey,
        List<string> errors)
    {
        var specByKey = new Dictionary<string, CatalogFlowSpec?>(StringComparer.Ordinal);
        var allNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
            specByKey[file.Key] = spec;
            var names = BrainPrompts.NamesIn(spec).OrderBy(n => n, StringComparer.Ordinal).ToList();
            referencedPromptsByKey[file.Key] = names;
            foreach (var n in names) allNames.Add(n);
        }
        if (allNames.Count == 0) return;

        var promptsDir = Path.Combine(repoRoot, "prompts");
        if (IsSymlink(promptsDir)) { errors.Add("cannot read prompts: symlink is not allowed on prompts directory"); return; }
        if (!Directory.Exists(promptsDir)) { errors.Add("cannot read prompts: prompts directory does not exist"); return; }

        var promptBodySizes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in allNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (ReadStrictPrompt(promptsDir, name, out var hash, out var bodyBytes, out var promptError))
            {
                rawPromptHashes[name] = hash!;
                promptBodySizes[name] = bodyBytes;
            }
            else
            {
                errors.Add($"cannot read prompt '{name}': {promptError}");
            }
        }

        // Enforce BrainPrompts.ResolveAsync combined per-stage limit (brief + system + action <= MaxStepBytes).
        foreach (var file in files)
        {
            if (specByKey[file.Key] is not { } spec) continue;
            foreach (var stage in spec.Stages)
            {
                if (stage.Prompt is not { } prompt) continue;
                if (!promptBodySizes.TryGetValue(BrainPrompts.SystemOf(prompt), out var sysBytes)
                    || !promptBodySizes.TryGetValue(BrainPrompts.ActionOf(prompt), out var actBytes)) continue;
                var briefBytes = Encoding.UTF8.GetByteCount(CatalogFlowPolicy.LongestBriefOf(spec, stage));
                if (briefBytes > BrainPrompts.MaxTextBytes)
                    errors.Add($"{file.Key}, stage '{stage.StageId}': brief exceeds {BrainPrompts.MaxTextBytes} bytes");
                else if (briefBytes + sysBytes + actBytes > BrainPrompts.MaxStepBytes)
                    errors.Add($"{file.Key}, stage '{stage.StageId}': combined prompt exceeds {BrainPrompts.MaxStepBytes} bytes");
            }
        }
    }

    private static bool ReadStrictPrompt(string promptsDir, string name, out string? hash, out int bodyBytes, out string? error)
    {
        hash = null;
        bodyBytes = 0;
        error = null;
        var rootFull = Path.GetFullPath(promptsDir);
        var full = Path.GetFullPath(Path.Combine(promptsDir, name.Replace('/', Path.DirectorySeparatorChar) + ".md"));
        if (!IsSameOrDescendant(full, rootFull)) { error = "prompt path escapes prompts directory"; return false; }

        for (var parent = Path.GetDirectoryName(full); parent is not null && IsSameOrDescendant(parent, rootFull); parent = Path.GetDirectoryName(parent))
        {
            if (IsSymlink(parent)) { error = "symlink is not allowed on prompt directory"; return false; }
            if (string.Equals(parent, rootFull, StringComparison.Ordinal)) break;
        }
        if (IsSymlink(full)) { error = "symlink is not allowed on prompt file"; return false; }
        if (!File.Exists(full)) { error = "prompt file does not exist"; return false; }

        byte[] rawBytes;
        string text;
        try
        {
            rawBytes = File.ReadAllBytes(full);
            if (rawBytes.Length is < 1 or > BrainPrompts.MaxTextBytes)
            {
                error = $"prompt file size {rawBytes.Length} bytes is outside 1..{BrainPrompts.MaxTextBytes}";
                return false;
            }
            text = BrainFlowCatalog.DecodeUtf8(rawBytes);
        }
        catch (Exception ex) { error = ex.Message; return false; }

        if (BrainPrompts.BodyOf(text) is not { } body) { error = "prompt has missing front matter or empty body"; return false; }
        bodyBytes = Encoding.UTF8.GetByteCount(body);
        hash = BrainFlowCatalog.Sha256Of(rawBytes);
        return true;
    }

    // ── Single-flow inspection (engine StepFor & verified coded families) ──

    private sealed record OwnInspection(bool DeliversChangesInfo, IReadOnlyList<FileChange> ChangesFiles, IReadOnlyList<UnknownEntry> Unknown);

    private static List<(string Type, JsonObject Node)> CollectActivities(JsonNode? node)
    {
        var list = new List<(string Type, JsonObject Node)>();
        void Walk(JsonNode? cur)
        {
            if (cur is JsonObject o)
            {
                if (o["type"] is JsonValue tv && tv.TryGetValue<string>(out var type) && o.ContainsKey("id")) list.Add((type, o));
                foreach (var (_, child) in o) Walk(child);
            }
            else if (cur is JsonArray a)
            {
                foreach (var child in a) Walk(child);
            }
        }
        Walk(node);
        return list;
    }

    private static bool TryReadLiteral<T>(JsonObject activity, string propName, out T? value)
    {
        value = default;
        if (!activity.TryGetPropertyValue(propName, out var node) || node is null) return true;
        if (node is not JsonObject obj || obj["expression"] is not JsonObject expr || expr["type"]?.GetValue<string>() != "Literal")
            return false;
        if (!expr.TryGetPropertyValue("value", out var val) || val is null) return true;
        if (val is JsonValue jv && jv.TryGetValue<T>(out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static void InspectExactCall(string stageId, ExactCall call, List<FileChange> changes, List<UnknownEntry> unknowns)
    {
        void RecordUnknown(string tool)
        {
            unknowns.Add(new UnknownEntry(stageId, tool, Array.Empty<string>()));
            changes.Add(new FileChange(stageId, tool, FileChangeReasons.Unknown, Array.Empty<string>()));
        }

        void ClassifyProviderTool(string tool)
        {
            if (string.IsNullOrWhiteSpace(tool)) { RecordUnknown("(blank)"); return; }
            var reason = ReasonForProviderTool(tool);
            if (reason == FileChangeReasons.Unknown) RecordUnknown(tool);
            else if (reason is not null) changes.Add(new FileChange(stageId, tool, reason, Array.Empty<string>()));
        }

        switch (call)
        {
            case ExactCall.ProviderTurn turn:
                if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                    changes.Add(new FileChange(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git, Array.Empty<string>()));
                foreach (var tool in turn.AllowedTools) ClassifyProviderTool(tool);
                break;

            case ExactCall.VerifyGate:
                changes.Add(new FileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, Array.Empty<string>()));
                break;

            case ExactCall.GitAction git:
                if (string.IsNullOrWhiteSpace(git.ActionKey)) RecordUnknown(CatalogCalls.GitAction);
                else if (s_knownGitActionKeys.Contains(git.ActionKey))
                    changes.Add(new FileChange(stageId, git.ActionKey, FileChangeReasons.Git, Array.Empty<string>()));
                else RecordUnknown($"{CatalogCalls.GitAction}:{git.ActionKey}");
                break;

            case ExactCall.HygieneAction hygiene:
                if (hygiene.Action == HygieneOp.Apply) changes.Add(new FileChange(stageId, "apply", FileChangeReasons.Git, Array.Empty<string>()));
                else if (hygiene.Action is not (HygieneOp.Scan or HygieneOp.Propose)) RecordUnknown($"{CatalogCalls.HygieneAction}:{hygiene.Action}");
                break;

            case ExactCall.TrackerAction tracker:
                if (string.IsNullOrWhiteSpace(tracker.Action)) { RecordUnknown(CatalogCalls.TrackerAction); break; }
                if (tracker.Action == CatalogCalls.LocalFlowRun)
                {
                    var localFlowId = tracker.Params is not null && tracker.Params.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                        && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;
                    if (localFlowId == CatalogCalls.PrepareWorktrees)
                        changes.Add(new FileChange(stageId, localFlowId, FileChangeReasons.LocalFlow, Array.Empty<string>()));
                    else RecordUnknown(string.IsNullOrWhiteSpace(localFlowId) ? $"{CatalogCalls.LocalFlowRun}:(missing)" : localFlowId);
                }
                else if (s_gitTrackerActionKeys.Contains(tracker.Action))
                    changes.Add(new FileChange(stageId, tracker.Action, FileChangeReasons.Git, Array.Empty<string>()));
                else if (!s_cleanTrackerActionKeys.Contains(tracker.Action))
                    RecordUnknown($"{CatalogCalls.TrackerAction}:{tracker.Action}");
                break;

            case ExactCall.ForgeAction forge:
                if (string.IsNullOrWhiteSpace(forge.Action)) RecordUnknown(CatalogCalls.ForgeAction);
                else if (s_gitForgeActionKeys.Contains(forge.Action))
                    changes.Add(new FileChange(stageId, forge.Action, FileChangeReasons.Git, Array.Empty<string>()));
                else if (!s_cleanForgeActionKeys.Contains(forge.Action))
                    RecordUnknown($"{CatalogCalls.ForgeAction}:{forge.Action}");
                break;

            case ExactCall.ProjectProbe probe:
                foreach (var p in probe.Probes)
                    if (!Enum.IsDefined(p)) RecordUnknown($"{CatalogCalls.ProjectProbe}:{p}");
                break;

            case ExactCall.FileIssue or ExactCall.DoneFacts or ExactCall.VerifyRefusal:
                break;

            case ExactCall.McpTool mcp:
                ClassifyProviderTool(mcp.Tool);
                break;

            default:
                RecordUnknown(call.GetType().Name);
                break;
        }
    }

    private static OwnInspection InspectOwn(BrainFlowFile file, CatalogFlowSpec? spec)
    {
        var deliversInfo = BrainFlowDelivery.InspectOwn(file, spec).DeliversChanges;
        var changes = new List<FileChange>();
        var unknowns = new List<UnknownEntry>();

        void RecordUnknown(string stage, string tool)
        {
            unknowns.Add(new UnknownEntry(stage, tool, Array.Empty<string>()));
            changes.Add(new FileChange(stage, tool, FileChangeReasons.Unknown, Array.Empty<string>()));
        }

        void InspectStep(InternalStep step)
        {
            foreach (var call in step.ExactCalls) InspectExactCall(step.StageId ?? string.Empty, call, changes, unknowns);
        }

        JsonNode? root;
        try { root = JsonNode.Parse(file.Json)?["root"]; }
        catch (JsonException)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        var activities = CollectActivities(root);
        if (activities.Count == 0)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        if (spec is not null)
        {
            foreach (var ua in activities.Where(a => !s_structuralActivities.Contains(a.Type) && !s_catalogActivities.Contains(a.Type))
                .Select(a => a.Type).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal))
                RecordUnknown(string.Empty, $"activity:{ua}");

            var baseState = new CatalogFlowState { WorkflowId = file.FlowId, Spec = spec, ProtocolVersion = BrainCellProtocolVersion.V3 };
            for (var i = 0; i < spec.Stages.Count; i++)
            {
                var stage = spec.Stages[i];
                if (stage.IsGate || stage.SubFlow is not null)
                {
                    if (stage.Call is { } strayCall) InspectExactCall(stage.StageId, CatalogCalls.ToWire(strayCall, stage.StageId), changes, unknowns);
                    if (stage.After is { } strayAfter)
                        foreach (var ac in strayAfter) if (ac is not null) InspectExactCall(stage.StageId, CatalogCalls.ToWire(ac, stage.StageId), changes, unknowns);
                    continue;
                }
                try { InspectStep(CatalogFlowPolicy.StepFor(baseState with { StageIndex = i })); }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
                {
                    RecordUnknown(stage.StageId, $"step_emit_failed:{stage.StageId}");
                }
            }
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        // Coded definition: never trust workflowId alone; verify EVERY activity, init input, and mode literal.
        var nonStructural = activities.Where(a => !s_structuralActivities.Contains(a.Type)).ToList();
        if (nonStructural.Count == 0)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        var matched = s_codedFamilies.FirstOrDefault(f =>
            nonStructural.All(a => f.Activities.Contains(a.Type))
            && nonStructural.Count(a => a.Type == f.InitType) == 1);

        if (matched is null)
        {
            var types = nonStructural.Select(a => a.Type).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal);
            RecordUnknown(string.Empty, $"unclassified:{string.Join(",", types)}");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        var initNode = nonStructural.Single(a => a.Type == matched.InitType).Node;
        var unknownInput = initNode.Select(kv => kv.Key).FirstOrDefault(k => !s_elsaEnvelopeProps.Contains(k) && !matched.AllowedInitInputs.Contains(k));
        if (unknownInput is not null)
        {
            RecordUnknown(string.Empty, $"init_input:{unknownInput}");
        }
        else
        {
            var (policyFlowId, reason) = matched.ResolvePolicy(file, initNode);
            if (reason is not null || policyFlowId is null)
                RecordUnknown(string.Empty, reason ?? "unclassified");
            else
                foreach (var pv in s_allProtocols)
                {
                    if (BrainFlowFacts.CodedStepsOf(policyFlowId, pv) is not { } steps) { RecordUnknown(string.Empty, "unclassified"); break; }
                    foreach (var step in steps) InspectStep(step);
                }
        }

        return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
    }

    /// <summary>Inspects an explicit list of <see cref="InternalStep"/>s (used by unit tests).</summary>
    public static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> steps)
    {
        var changes = new List<FileChange>();
        var unknowns = new List<UnknownEntry>();
        foreach (var step in steps)
            foreach (var call in step.ExactCalls)
                InspectExactCall(step.StageId ?? string.Empty, call, changes, unknowns);

        var sortedChanges = SortChanges(changes);
        var sortedUnknowns = SortUnknowns(unknowns);
        var pool = new PoolResult(CellPool.Desktop, sortedChanges, sortedUnknowns, IsRefused(sortedChanges, sortedUnknowns), new HashSet<string>(StringComparer.Ordinal));
        return new FlowResult(flowId, FlowSemVer.Parse("1.0.0"), BrainFlowDelivery.InspectSteps(flowId, steps).DeliversChanges, sortedChanges, sortedUnknowns, new[] { pool });
    }

    // ── Child-flow graph validation & per-pool traversal ────────────────

    /// <summary>Returns the effective started-child pins of <paramref name="file"/>, excluding offered-only <c>next_flow</c> pins.</summary>
    public static IReadOnlyDictionary<string, FlowSemVer> EffectiveStartedPinsOf(BrainFlowFile file)
    {
        var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        var pins = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        if (spec is not null)
            foreach (var stage in spec.Stages)
                if (stage.SubFlow is { } sub && BrainFlowSubflows.PinOf(file, spec, sub.WorkflowId) is { } pin)
                    pins[sub.WorkflowId] = pin;

        foreach (var (childId, pin) in file.Calls)
            if (!BrainFlowSubflows.IsOnlyOffered(file, spec, childId))
                pins.TryAdd(childId, pin);
        return pins;
    }

    private static List<BrainFlowFile> ResolveStartedChildrenInPool(
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        CellPool pool,
        IReadOnlyDictionary<string, BrainFlowFile> poolByKey,
        ILookup<string, BrainFlowFile> poolById)
    {
        var children = new List<BrainFlowFile>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var referencedIds = new HashSet<string>(StringComparer.Ordinal);
        void AddChild(BrainFlowFile child) { if (seenKeys.Add(child.Key)) children.Add(child); }

        // 1. Catalog sub_flow stages (pin & pool existence already validated by BrainFlowSubflows.Check).
        if (parentSpec is not null)
        {
            foreach (var stage in parentSpec.Stages)
            {
                if (stage.SubFlow is not { } sub) continue;
                referencedIds.Add(sub.WorkflowId);
                var pin = BrainFlowSubflows.PinOf(parent, parentSpec, sub.WorkflowId)!.Value;
                AddChild(poolByKey[$"{sub.WorkflowId}@{pin}"]);
            }
        }

        // 2. Coded children, refusalRoutes, and unused requires.flows validation.
        var refusalFlows = BrainFlowValidator.RefusalFlowsOf(parent);
        foreach (var childId in refusalFlows) referencedIds.Add(childId);

        foreach (var (childId, range) in parent.Subflows)
        {
            if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, childId)) { referencedIds.Add(childId); continue; }
            if (parentSpec is not null && !refusalFlows.Contains(childId) && !parentSpec.Stages.Any(s => s.SubFlow?.WorkflowId == childId))
                throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): requires.flows names '{childId}', which is neither started nor offered.");
            referencedIds.Add(childId);

            if (parent.Calls.TryGetValue(childId, out var pinned))
            {
                if (!range.Matches(pinned))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): lock pin '{childId}@{pinned}' does not match declared range '{range}'.");
                if (!poolByKey.TryGetValue($"{childId}@{pinned}", out var child))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): pinned child '{childId}@{pinned}' is not available in this pool.");
                AddChild(child);
            }
            else if (parentSpec is null || refusalFlows.Contains(childId))
            {
                var matching = poolById[childId].Where(c => range.Matches(c.Version)).OrderByDescending(c => c.Version).FirstOrDefault();
                if (matching is not null) AddChild(matching);
                else if (!refusalFlows.Contains(childId))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): no version of '{childId}' matching '{range}' in this pool.");
            }
        }

        // 3. Refusal flows not listed in requires.flows (e.g. desktop-coding -> desktop-debug).
        foreach (var childId in refusalFlows.OrderBy(id => id, StringComparer.Ordinal))
            if (!parent.Subflows.ContainsKey(childId) && poolById[childId].OrderByDescending(c => c.Version).FirstOrDefault() is { } newest)
                AddChild(newest);

        // 4. Reject stray lock.json pins for flows neither started nor offered.
        foreach (var pinnedId in parent.Calls.Keys.OrderBy(k => k, StringComparer.Ordinal))
            if (!referencedIds.Contains(pinnedId) && !parent.Subflows.ContainsKey(pinnedId))
                throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): lock pin names '{pinnedId}', which is not declared by this flow.");

        return children;
    }

    /// <summary>Validates child-flow graphs per pool via <see cref="BrainFlowSubflows.Check"/> and inspects every flow version and all transitively started flows.</summary>
    public static IReadOnlyList<FlowResult> InspectAll(IReadOnlyList<BrainFlowFile> files)
    {
        var specs = files.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var own = files.ToDictionary(f => f.Key, f => InspectOwn(f, specs[f.Key]), StringComparer.Ordinal);

        var poolContext = new Dictionary<CellPool, (Dictionary<string, BrainFlowFile> ByKey, ILookup<string, BrainFlowFile> ById)>();
        foreach (var pool in Enum.GetValues<CellPool>())
        {
            var poolFiles = files.Where(f => f.RunsIn(pool)).ToList();
            var (_, refusedSubflows) = BrainFlowSubflows.Check(poolFiles, pool);
            if (refusedSubflows.Count > 0)
            {
                var first = refusedSubflows[0];
                throw new MissingChildFlowException($"{first.File.Key} (pool '{pool.ToWire()}'): {string.Join("; ", first.Problems.Select(p => $"{p.Rule}: {p.Detail}"))}");
            }
            poolContext[pool] = (poolFiles.ToDictionary(f => f.Key, StringComparer.Ordinal), poolFiles.ToLookup(f => f.FlowId, StringComparer.Ordinal));
        }

        var results = new List<FlowResult>(files.Count);
        foreach (var file in files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version))
        {
            var poolResults = new List<PoolResult>();
            var allChanges = new List<FileChange>();
            var allUnknowns = new List<UnknownEntry>();

            foreach (var pool in Enum.GetValues<CellPool>().Where(file.RunsIn).OrderBy(p => p.ToWire(), StringComparer.Ordinal))
            {
                var (byKey, byId) = poolContext[pool];
                var changes = new List<FileChange>(own[file.Key].ChangesFiles);
                var unknowns = new List<UnknownEntry>(own[file.Key].Unknown);
                var startedFlows = new HashSet<string>(StringComparer.Ordinal);
                var visiting = new HashSet<string>(StringComparer.Ordinal) { file.Key };

                void WalkChildren(BrainFlowFile cur, IReadOnlyList<string> via)
                {
                    foreach (var child in ResolveStartedChildrenInPool(cur, specs[cur.Key], pool, byKey, byId))
                    {
                        startedFlows.Add(child.FlowId);
                        var nextVia = via.Append(child.Key).ToArray();
                        foreach (var c in own[child.Key].ChangesFiles) changes.Add(c with { Via = nextVia });
                        foreach (var u in own[child.Key].Unknown) unknowns.Add(u with { Via = nextVia });
                        if (visiting.Add(child.Key)) { WalkChildren(child, nextVia); visiting.Remove(child.Key); }
                    }
                }

                WalkChildren(file, Array.Empty<string>());
                var sc = SortChanges(changes);
                var su = SortUnknowns(unknowns);
                poolResults.Add(new PoolResult(pool, sc, su, IsRefused(sc, su), startedFlows));
                allChanges.AddRange(sc);
                allUnknowns.AddRange(su);
            }

            results.Add(new FlowResult(file.FlowId, file.Version, own[file.Key].DeliversChangesInfo, SortChanges(allChanges), SortUnknowns(allUnknowns), poolResults));
        }
        return results;
    }

    // ── Conservative baseline comparison (rules a, b, c, d, e) ──────────

    public sealed record RepoSnapshot(
        IReadOnlyList<BrainFlowFile> Files,
        IReadOnlyDictionary<string, BrainFlowFile> ByKey,
        ILookup<string, BrainFlowFile> ByFlowId,
        IReadOnlyDictionary<string, string> RawFileHashes,
        IReadOnlyDictionary<string, string> RawPromptHashes,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ReferencedPromptsByKey,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, FlowSemVer>> EffectivePinsByKey,
        IReadOnlyDictionary<string, bool> EnabledBrain)
    {
        public bool IsEnabled(string flowId) => !EnabledBrain.TryGetValue(flowId, out var on) || on;

        public static RepoSnapshot From(DirectoryReadResult read, IReadOnlyDictionary<string, bool> enabledBrain)
            => new(
                read.Files,
                read.Files.ToDictionary(f => f.Key, StringComparer.Ordinal),
                read.Files.ToLookup(f => f.FlowId, StringComparer.Ordinal),
                read.RawFileHashes,
                read.RawPromptHashes,
                read.ReferencedPromptsByKey,
                read.Files.ToDictionary(f => f.Key, EffectiveStartedPinsOf, StringComparer.Ordinal),
                enabledBrain);
    }

    /// <summary>
    /// Evaluates whether a refused or unknown version <paramref name="result"/> of an enabled flow
    /// blocks against <paramref name="baseline"/>. Returns an empty list only when ALL hold:
    /// (a) the flow was enabled in the baseline;
    /// (b) V is in the baseline, byte-identical, with the same prompts and effective started-child pins;
    /// (c) every baseline version of that flow still exists byte-identical with the same prompts and effective pins;
    /// (d) for every flow V can start transitively, its enabled state matches the baseline and (c) and (e) hold for it too;
    /// (e) if versions were added to the flow (or a transitively started flow), every baseline version of that flow
    ///     is directly startable (not <c>only_for_flows</c>) and all baseline versions share an identical pool set.
    /// </summary>
    public static IReadOnlyList<string> BaselineBlockingReasons(FlowResult result, RepoSnapshot head, RepoSnapshot baseline)
    {
        var reasons = new List<string>();
        var flowId = result.FlowId;
        var key = $"{flowId}@{result.Version}";

        // (a) Flow was enabled in baseline.
        if (!baseline.ByFlowId.Contains(flowId)) reasons.Add($"flow '{flowId}' was absent in baseline");
        else if (!baseline.IsEnabled(flowId)) reasons.Add($"flow '{flowId}' was not enabled in baseline");

        // (b) V is in baseline, byte-identical, with the same prompts and effective pins.
        if (!baseline.ByKey.ContainsKey(key))
        {
            reasons.Add($"version {result.Version} was added");
        }
        else
        {
            CompareVersionBytesPromptsPins(key, result.Version, string.Empty, head, baseline, reasons);
            // (e) If other versions were added to this flow, baseline versions must be directly startable and pool-uniform.
            CheckAddedVersionsRequireUniformBaseline(flowId, string.Empty, head, baseline, reasons);
        }

        // (c) Every baseline version of flowId still exists byte-identical with the same prompts and effective pins.
        CheckAllBaselineVersionsIntact(flowId, skipKey: key, prefix: string.Empty, head, baseline, reasons);

        // (d) + (e) For every flow V can start transitively: same enabled state, (c) intact, and (e) uniform baseline if versions were added.
        foreach (var childFlowId in result.TransitiveStartedFlows.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (string.Equals(childFlowId, flowId, StringComparison.Ordinal)) continue;
            if (!baseline.ByFlowId.Contains(childFlowId)) { reasons.Add($"started flow '{childFlowId}' was absent in baseline"); continue; }

            var headOn = head.IsEnabled(childFlowId);
            if (headOn != baseline.IsEnabled(childFlowId))
                reasons.Add($"started flow '{childFlowId}' was switched {(headOn ? "on" : "off")}");

            var prefix = $"started flow '{childFlowId}' ";
            CheckAllBaselineVersionsIntact(childFlowId, skipKey: null, prefix, head, baseline, reasons);
            CheckAddedVersionsRequireUniformBaseline(childFlowId, prefix, head, baseline, reasons);
        }

        return reasons.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void CheckAddedVersionsRequireUniformBaseline(
        string flowId, string prefix, RepoSnapshot head, RepoSnapshot baseline, List<string> reasons)
    {
        var baseVersions = baseline.ByFlowId[flowId].OrderBy(f => f.Version).ToList();
        if (baseVersions.Count == 0) return;

        var added = head.ByFlowId[flowId].Where(f => !baseline.ByKey.ContainsKey(f.Key)).OrderBy(f => f.Version).ToList();
        if (added.Count == 0) return;

        var addedText = added.Count == 1
            ? $"{prefix}version {added[0].Version} was added"
            : $"{prefix}versions {string.Join(", ", added.Select(f => f.Version))} were added";

        var closed = baseVersions.Where(BrainCellFlowRegistry.IsOnlyForFlows).ToList();
        if (closed.Count > 0)
        {
            var closedText = closed.Count == 1
                ? $"version {closed[0].Version} was closed for direct starts"
                : $"versions {string.Join(", ", closed.Select(f => f.Version))} were closed for direct starts";
            reasons.Add($"{addedText}, and {closedText}, so an older version could start again");
        }

        static string PoolsOf(BrainFlowFile f)
            => string.Join("+", Enum.GetValues<CellPool>().Where(f.RunsIn).Select(p => p.ToWire()).OrderBy(w => w, StringComparer.Ordinal));

        var poolList = baseVersions.Select(f => (f.Version, Pools: PoolsOf(f))).ToList();
        if (poolList.Select(p => p.Pools).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            var detail = string.Join(", ", poolList.Select(p => $"{p.Version}: {p.Pools}"));
            reasons.Add($"{addedText}, and baseline versions did not share the same pools ({detail}), so an older version could start again");
        }
    }

    private static void CheckAllBaselineVersionsIntact(
        string flowId, string? skipKey, string prefix, RepoSnapshot head, RepoSnapshot baseline, List<string> reasons)
    {
        foreach (var baseFile in baseline.ByFlowId[flowId].OrderBy(f => f.Version))
        {
            if (!head.ByKey.ContainsKey(baseFile.Key)) reasons.Add($"{prefix}version {baseFile.Version} was removed");
            else if (!string.Equals(baseFile.Key, skipKey, StringComparison.Ordinal))
                CompareVersionBytesPromptsPins(baseFile.Key, baseFile.Version, prefix, head, baseline, reasons);
        }
    }

    private static void CompareVersionBytesPromptsPins(
        string key, FlowSemVer version, string prefix, RepoSnapshot head, RepoSnapshot baseline, List<string> reasons)
    {
        if (!head.RawFileHashes.TryGetValue(key, out var hh) || !baseline.RawFileHashes.TryGetValue(key, out var bh)
            || !string.Equals(hh, bh, StringComparison.Ordinal))
            reasons.Add($"{prefix}version {version} definition changed");

        var headPrompts = head.ReferencedPromptsByKey.TryGetValue(key, out var hp) ? hp : Array.Empty<string>();
        var basePrompts = baseline.ReferencedPromptsByKey.TryGetValue(key, out var bp) ? bp : Array.Empty<string>();
        foreach (var p in headPrompts.Union(basePrompts, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            if (!head.RawPromptHashes.TryGetValue(p, out var hph) || !baseline.RawPromptHashes.TryGetValue(p, out var bph)
                || !string.Equals(hph, bph, StringComparison.Ordinal))
                reasons.Add($"{prefix}version {version} prompt '{p}' changed");

        var headPins = head.EffectivePinsByKey.TryGetValue(key, out var hPins) ? hPins : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        var basePins = baseline.EffectivePinsByKey.TryGetValue(key, out var bPins) ? bPins : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        foreach (var childId in headPins.Keys.Union(basePins.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var inHead = headPins.TryGetValue(childId, out var hv);
            var inBase = basePins.TryGetValue(childId, out var bv);
            if (inHead && !inBase) reasons.Add($"{prefix}version {version} pin for '{childId}' was added ({hv})");
            else if (!inHead && inBase) reasons.Add($"{prefix}version {version} pin for '{childId}' was removed ({bv})");
            else if (inHead && inBase && hv != bv) reasons.Add($"{prefix}version {version} pin for '{childId}' changed from {bv} to {hv}");
        }
    }

    // ── Deterministic sorting & deduplication ───────────────────────────

    private static readonly IComparer<IReadOnlyList<string>> s_viaComparer = Comparer<IReadOnlyList<string>>.Create((a, b) =>
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
            if (StringComparer.Ordinal.Compare(a[i], b[i]) is var cmp && cmp != 0) return cmp;
        return a.Count.CompareTo(b.Count);
    });

    private static IReadOnlyList<FileChange> SortChanges(List<FileChange> items)
        => items
            .DistinctBy(c => $"{c.Stage}\0{c.Tool}\0{c.Reason}\0{string.Join('\0', c.Via)}", StringComparer.Ordinal)
            .OrderBy(c => c.Stage, StringComparer.Ordinal)
            .ThenBy(c => c.Tool, StringComparer.Ordinal)
            .ThenBy(c => c.Reason, StringComparer.Ordinal)
            .ThenBy(c => c.Via, s_viaComparer)
            .ToList();

    private static IReadOnlyList<UnknownEntry> SortUnknowns(List<UnknownEntry> items)
        => items
            .DistinctBy(u => $"{u.Stage}\0{u.Tool}\0{string.Join('\0', u.Via)}", StringComparer.Ordinal)
            .OrderBy(u => u.Stage, StringComparer.Ordinal)
            .ThenBy(u => u.Tool, StringComparer.Ordinal)
            .ThenBy(u => u.Via, s_viaComparer)
            .ToList();
}
