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

    public sealed record FileChange(
        string Stage,
        string Tool,
        string Reason,
        IReadOnlyList<string> Via)
    {
        public string Effect => FileChangeReasons.EffectOf(Reason);
    }

    public sealed record UnknownEntry(
        string Stage,
        string Tool,
        IReadOnlyList<string> Via)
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
        IReadOnlyList<string> RefusedPools,
        IReadOnlyList<PoolResult> Pools,
        IReadOnlySet<string> TransitiveStartedFlows)
    {
        public bool CanChangeFiles => ChangesFiles.Count > 0 || Unknown.Count > 0;
        public bool Refused => IsRefused(ChangesFiles, Unknown);
    }

    public sealed record DirectoryReadResult(
        IReadOnlyList<BrainFlowFile> Files,
        IReadOnlyList<string> Errors,
        IReadOnlyDictionary<string, string>? RawFileHashes = null,
        IReadOnlyDictionary<string, string>? RawPromptHashes = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? ReferencedPromptsByKey = null);

    /// <summary>
    /// Thrown when child-flow graph validation fails (cycle, excess depth, uncallable child,
    /// pool mismatch, unused dependency, missing child, or unlocked/inconsistent child pin).
    /// </summary>
    public sealed class MissingChildFlowException(string message) : Exception(message);

    /// <summary>
    /// Decides whether a flow version is refused from its file-changing and unknown findings.
    /// Every version that can change files or contains an unknown is refused.
    /// </summary>
    internal static bool IsRefused(
        IReadOnlyList<FileChange> changesFiles,
        IReadOnlyList<UnknownEntry> unknown)
        => changesFiles.Count > 0 || unknown.Count > 0;

    /// <summary>Formats one file-changing finding in plain words.</summary>
    public static string DescribeFileChange(FileChange change)
    {
        var prefix = change.Via.Count > 0
            ? $"via started flow {string.Join(" -> ", change.Via)}: "
            : string.Empty;
        if (string.IsNullOrEmpty(change.Stage))
            return $"{prefix}definition '{change.Tool}' {change.Effect}";
        return $"{prefix}stage {change.Stage} uses '{change.Tool}', which {change.Effect}";
    }

    /// <summary>Formats one unknown finding in plain words.</summary>
    public static string DescribeUnknown(UnknownEntry entry)
    {
        var prefix = entry.Via.Count > 0
            ? $"via started flow {string.Join(" -> ", entry.Via)}: "
            : string.Empty;
        if (string.IsNullOrEmpty(entry.Stage))
            return $"{prefix}definition '{entry.Tool}' {entry.Effect}";
        return $"{prefix}stage {entry.Stage} uses '{entry.Tool}', which {entry.Effect}";
    }

    // ── Pinned Desktop v0.1.81 provider tool catalog ────────────────────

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
    /// only entries that are found, supported, and grant neither shell nor file-edit tools are clean.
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

    // ── Typed ExactCall classification (non-provider calls) ─────────────

    private static readonly HashSet<string> s_knownGitActionKeys = new(StringComparer.Ordinal)
    {
        "commit",
        "commit_work_in_progress",
        "push",
        "open_pull_request",
        "merge",
        CatalogCalls.PrMerge,
        "sync",
        RepoGitPolicy.Stage,
        RepoGitPolicy.HygieneCheck,
        RepoGitPolicy.Propose,
        RepoGitPolicy.Apply,
        $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Commit}",
        $"{RepoGitPolicy.GitCommitPushId}.{RepoGitPolicy.Push}",
        CatalogCalls.BranchDeleteLocal,
        "diff_stat",
        "status",
    };

    /// <summary>Registered <c>tracker_action</c> keys that only touch external tracker/forge state and never local files.</summary>
    private static readonly HashSet<string> s_cleanTrackerActionKeys = new(StringComparer.Ordinal)
    {
        DesktopTriagePolicy.Mark,
        DesktopTriagePolicy.WriteLabels,
        DesktopTriagePolicy.CreateChildren,
        DesktopTriagePolicy.Unmark,
        CatalogCalls.FileIssue,
        "close_issue",
        "tracker.issue.create",
        "tracker.issue.comment",
        "tracker.issue.label",
        "tracker.doc.publish",
        CatalogCalls.PrComment,
        CatalogCalls.PrReviewComment,
        CatalogCalls.PrChecksWait,
        CatalogCalls.PreviewTeardown,
    };

    /// <summary>Registered <c>tracker_action</c> keys that mutate local git/worktree state.</summary>
    private static readonly HashSet<string> s_gitTrackerActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.BranchDeleteLocal,
        CatalogCalls.ReleasePublish,
        "worktree.create",
        "worktree.remove.clean",
    };

    private static readonly HashSet<string> s_cleanForgeActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.PrComment,
        CatalogCalls.PrReviewComment,
    };

    private static readonly HashSet<string> s_gitForgeActionKeys = new(StringComparer.Ordinal)
    {
        CatalogCalls.ReleasePublish,
    };

    // ── Activity whitelists for catalog and coded definitions ───────────

    private static readonly HashSet<string> s_structuralActivities = new(StringComparer.Ordinal)
    {
        "Elsa.Flowchart",
        "Elsa.Finish",
        "Tamma.BrainCell.WaitForDesktopStepActivity",
        "Tamma.BrainCell.WaitForHumanResponseActivity",
    };

    private static readonly HashSet<string> s_catalogActivities = new(StringComparer.Ordinal)
    {
        CatalogFlowActivities.InitTypeName,
        CatalogFlowActivities.PrepareTypeName,
        CatalogFlowActivities.AdvanceTypeName,
        CatalogFlowActivities.FinishTypeName,
    };

    private static readonly HashSet<string> s_codingActivities = new(StringComparer.Ordinal)
    {
        BrainEngine.CodingInitTypeName,
        "Tamma.BrainCell.DesktopCodingPrepareStepActivity",
        "Tamma.BrainCell.DesktopCodingAdvanceActivity",
        "Tamma.BrainCell.DesktopCodingApplyHumanResponseActivity",
        "Tamma.BrainCell.DesktopCodingFinishActivity",
    };

    private static readonly HashSet<string> s_debugActivities = new(StringComparer.Ordinal)
    {
        "Tamma.BrainCell.DesktopDebugInitActivity",
        "Tamma.BrainCell.DesktopDebugPrepareStepActivity",
        "Tamma.BrainCell.DesktopDebugAdvanceActivity",
        "Tamma.BrainCell.DesktopDebugApplyHumanResponseActivity",
        "Tamma.BrainCell.DesktopDebugFinishActivity",
    };

    private static readonly HashSet<string> s_cycleActivities = new(StringComparer.Ordinal)
    {
        "Tamma.BrainCell.DesktopCycleInitActivity",
        "Tamma.BrainCell.DesktopCyclePrepareStepActivity",
        "Tamma.BrainCell.DesktopCycleAdvanceActivity",
        "Tamma.BrainCell.DesktopCycleApplyHumanResponseActivity",
        "Tamma.BrainCell.DesktopCycleFinishActivity",
    };

    private static readonly HashSet<string> s_requirementsActivities = new(StringComparer.Ordinal)
    {
        BrainEngine.RequirementsInitTypeName,
        "Tamma.BrainCell.DesktopRequirementsPrepareStepActivity",
        "Tamma.BrainCell.DesktopRequirementsAdvanceActivity",
        "Tamma.BrainCell.DesktopRequirementsApplyHumanResponseActivity",
        "Tamma.BrainCell.DesktopRequirementsFinishActivity",
    };

    private static readonly HashSet<string> s_triageActivities = new(StringComparer.Ordinal)
    {
        "Tamma.BrainCell.DesktopTriageInitActivity",
        "Tamma.BrainCell.DesktopTriagePrepareStepActivity",
        "Tamma.BrainCell.DesktopTriageAdvanceActivity",
        "Tamma.BrainCell.DesktopTriageApplyHumanResponseActivity",
        "Tamma.BrainCell.DesktopTriageFinishActivity",
    };

    private static readonly HashSet<string> s_repoGitActivities = new(StringComparer.Ordinal)
    {
        "Tamma.BrainCell.RepoGitInitActivity",
        "Tamma.BrainCell.RepoGitPrepareStepActivity",
        "Tamma.BrainCell.RepoGitAdvanceActivity",
        "Tamma.BrainCell.RepoGitReportActivity",
    };

    private static readonly HashSet<string> s_elsaActivityEnvelopeProps = new(StringComparer.Ordinal)
    {
        "id", "nodeId", "name", "type", "version", "customProperties", "metadata", "canStartWorkflow", "runAsynchronously",
    };

    private static readonly HashSet<string> s_codingInitInputs = new(StringComparer.Ordinal)
    {
        "maxGreenAttempts", "maxReviewRounds", "debugWorkflowAvailable", "waitTimeoutSeconds",
        "maxSteps", "maxDebugRounds", "refusalRoutes", "codingStateJson",
    };

    private static readonly HashSet<string> s_debugInitInputs = new(StringComparer.Ordinal)
    {
        "maxReproAttempts", "maxRounds", "maxFixRounds", "maxReviewRounds",
        "maxInstrumentRounds", "waitTimeoutSeconds", "maxIntakeRounds", "maxRetries", "debugStateJson",
    };

    private static readonly HashSet<string> s_cycleInitInputs = new(StringComparer.Ordinal)
    {
        "isChild", "defaultHumanWaitTimeoutSeconds", "maxReviewRounds", "maxSteps",
        "fanOutDefaultWidth", "fanOutLabelsJson", "stageRetriesJson", "cycleStateJson",
    };

    private static readonly HashSet<string> s_requirementsInitInputs = new(StringComparer.Ordinal)
    {
        "maxRounds", "waitTimeoutSeconds", "maxRetries", "untilAnswered", "maxChangeRounds", "requirementsStateJson",
    };

    private static readonly HashSet<string> s_triageInitInputs = new(StringComparer.Ordinal)
    {
        "maxSteps", "maxReviewRounds", "maxRetries", "triageStateJson",
    };

    private static readonly HashSet<string> s_repoGitInitInputs = new(StringComparer.Ordinal)
    {
        "workflowId", "repoGitStateJson",
    };

    private static readonly string[] s_allProtocols =
    {
        BrainCellProtocolVersion.V1,
        BrainCellProtocolVersion.V2,
        BrainCellProtocolVersion.V3,
    };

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
                CollectFilesWithoutFollowingSymlinks(entry, rootDir, jsonPaths, errors);
            else if (entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                jsonPaths.Add(entry);
        }
    }

    /// <summary>
    /// Reads and validates every definition file in <paramref name="definitionsDir"/> strictly as
    /// UTF-8 using <see cref="BrainFlowCatalog.DecodeUtf8"/> and <see cref="BrainFlowValidator.Read"/>,
    /// requires and strictly validates <c>../subflows/lock.json</c> and every referenced prompt under
    /// <c>../prompts/&lt;name&gt;.md</c> using <see cref="BrainPrompts.BodyOf"/> and
    /// <see cref="BrainPrompts"/> size limits, and rejects symlinks, empty folders, duplicate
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

        // Validate every referenced prompt file with the server's own parser and size limits (BrainPrompts).
        var rawPromptHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var promptBodySizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var referencedPromptsByKey = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var specByKey = new Dictionary<string, CatalogFlowSpec?>(StringComparer.Ordinal);
        var allReferencedPrompts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
            specByKey[file.Key] = spec;
            var names = BrainPrompts.NamesIn(spec).OrderBy(n => n, StringComparer.Ordinal).ToList();
            referencedPromptsByKey[file.Key] = names;
            foreach (var n in names) allReferencedPrompts.Add(n);
        }

        if (allReferencedPrompts.Count > 0)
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
                foreach (var name in allReferencedPrompts.OrderBy(n => n, StringComparer.Ordinal))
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

                // Enforce BrainPrompts.ResolveAsync combined per-stage size limit (brief + system + action <= MaxStepBytes).
                foreach (var file in files)
                {
                    var spec = specByKey[file.Key];
                    if (spec is null) continue;
                    foreach (var stage in spec.Stages)
                    {
                        if (stage.Prompt is not { } prompt) continue;
                        var sysName = BrainPrompts.SystemOf(prompt);
                        var actName = BrainPrompts.ActionOf(prompt);
                        if (!promptBodySizes.TryGetValue(sysName, out var sysBytes)
                            || !promptBodySizes.TryGetValue(actName, out var actBytes))
                            continue;
                        var briefBytes = Encoding.UTF8.GetByteCount(CatalogFlowPolicy.LongestBriefOf(spec, stage));
                        if (briefBytes > BrainPrompts.MaxTextBytes)
                            errors.Add($"{file.Key}, stage '{stage.StageId}': brief exceeds {BrainPrompts.MaxTextBytes} bytes");
                        else if (briefBytes + sysBytes + actBytes > BrainPrompts.MaxStepBytes)
                            errors.Add($"{file.Key}, stage '{stage.StageId}': combined prompt exceeds {BrainPrompts.MaxStepBytes} bytes");
                    }
                }
            }
        }

        if (errors.Count > 0)
            return new DirectoryReadResult(Array.Empty<BrainFlowFile>(), errors);

        var sorted = files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();
        return new DirectoryReadResult(sorted, Array.Empty<string>(), rawFileHashes, rawPromptHashes, referencedPromptsByKey);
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
                if (verNode is not JsonValue vv || !vv.TryGetValue<string>(out var verText)
                    || !FlowSemVer.TryParse(verText, out var parsedVer))
                {
                    throw new FormatException($"lock.json calls['{fileKey}']['{childId}'] must be an exact semver string");
                }
                pins[childId] = parsedVer;
            }
            result[fileKey] = pins;
        }
        return result;
    }

    private static bool ReadStrictPrompt(string promptsDir, string name, out string? hash, out int bodyBytes, out string? error)
    {
        hash = null;
        bodyBytes = 0;
        error = null;
        var relative = name.Replace('/', Path.DirectorySeparatorChar) + ".md";
        var full = Path.GetFullPath(Path.Combine(promptsDir, relative));
        var rootFull = Path.GetFullPath(promptsDir);
        if (!IsSameOrDescendant(full, rootFull))
        {
            error = "prompt path escapes prompts directory";
            return false;
        }

        var parent = Path.GetDirectoryName(full);
        while (parent is not null && IsSameOrDescendant(parent, rootFull))
        {
            if (IsSymlink(parent))
            {
                error = "symlink is not allowed on prompt directory";
                return false;
            }
            if (string.Equals(parent, rootFull, StringComparison.Ordinal)) break;
            parent = Path.GetDirectoryName(parent);
        }

        if (IsSymlink(full))
        {
            error = "symlink is not allowed on prompt file";
            return false;
        }
        if (!File.Exists(full))
        {
            error = "prompt file does not exist";
            return false;
        }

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
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (BrainPrompts.BodyOf(text) is not { } body)
        {
            error = "prompt has missing front matter or empty body";
            return false;
        }

        bodyBytes = Encoding.UTF8.GetByteCount(body);
        hash = BrainFlowCatalog.Sha256Of(rawBytes);
        return true;
    }

    private static List<string> PreClassificationProblems(BrainFlowFile file)
    {
        var problems = new List<string>();
        var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        if (spec is null) return problems;

        if (spec.Stages is null || spec.Stages.Count == 0)
        {
            problems.Add("catalog spec has no stages");
            return problems;
        }

        for (var i = 0; i < spec.Stages.Count; i++)
        {
            var stage = spec.Stages[i];
            if (stage is null)
            {
                problems.Add($"stage[{i}] is null");
                continue;
            }
            if (stage.AllowedTools is { Count: > 0 } tools)
            {
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool))
                        problems.Add($"stage '{stage.StageId}' has a null or blank allowed_tools entry");
                }
            }
            if (stage.After is { Count: > 0 } after)
            {
                for (var j = 0; j < after.Count; j++)
                    if (after[j] is null)
                        problems.Add($"stage '{stage.StageId}' has a null after[{j}] entry");
            }
        }
        return problems;
    }

    // ── Single-flow inspection (using engine StepFor & strict activity checks) ──

    private sealed record OwnInspection(
        bool DeliversChangesInfo,
        IReadOnlyList<FileChange> ChangesFiles,
        IReadOnlyList<UnknownEntry> Unknown);

    private static List<(string Type, JsonObject Node)> CollectActivities(JsonNode? node)
    {
        var list = new List<(string Type, JsonObject Node)>();
        void Walk(JsonNode? cur)
        {
            switch (cur)
            {
                case JsonObject o:
                    if (o["type"] is JsonValue tv && tv.TryGetValue<string>(out var type) && o.ContainsKey("id"))
                        list.Add((type, o));
                    foreach (var (_, child) in o)
                        Walk(child);
                    break;
                case JsonArray a:
                    foreach (var child in a)
                        Walk(child);
                    break;
            }
        }
        Walk(node);
        return list;
    }

    private static bool TryReadLiteralBool(JsonObject activity, string propName, out bool? value)
    {
        value = null;
        if (!activity.TryGetPropertyValue(propName, out var node) || node is null) return true;
        if (node is not JsonObject obj || obj["expression"] is not JsonObject expr) return false;
        if (expr["type"]?.GetValue<string>() != "Literal") return false;
        if (!expr.TryGetPropertyValue("value", out var val) || val is null) return true;
        if (val is JsonValue jv && jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }
        return false;
    }

    private static bool TryReadLiteralString(JsonObject activity, string propName, out string? value)
    {
        value = null;
        if (!activity.TryGetPropertyValue(propName, out var node) || node is null) return true;
        if (node is not JsonObject obj || obj["expression"] is not JsonObject expr) return false;
        if (expr["type"]?.GetValue<string>() != "Literal") return false;
        if (!expr.TryGetPropertyValue("value", out var val) || val is null) return true;
        if (val is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        return false;
    }

    private static string? FindUnknownInitInput(JsonObject initNode, HashSet<string> allowedInputs)
    {
        foreach (var (prop, _) in initNode)
        {
            if (s_elsaActivityEnvelopeProps.Contains(prop)) continue;
            if (!allowedInputs.Contains(prop)) return prop;
        }
        return null;
    }

    private static void InspectExactCall(string stageId, ExactCall call, List<FileChange> changes, List<UnknownEntry> unknowns)
    {
        void RecordUnknown(string stage, string tool)
        {
            unknowns.Add(new UnknownEntry(stage, tool, Array.Empty<string>()));
            changes.Add(new FileChange(stage, tool, FileChangeReasons.Unknown, Array.Empty<string>()));
        }

        switch (call)
        {
            case ExactCall.ProviderTurn turn:
                if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                    changes.Add(new FileChange(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git, Array.Empty<string>()));
                foreach (var tool in turn.AllowedTools)
                {
                    if (string.IsNullOrWhiteSpace(tool))
                    {
                        RecordUnknown(stageId, "(blank)");
                        continue;
                    }
                    var reason = ReasonForProviderTool(tool);
                    if (reason == FileChangeReasons.Unknown)
                        RecordUnknown(stageId, tool);
                    else if (reason is not null)
                        changes.Add(new FileChange(stageId, tool, reason, Array.Empty<string>()));
                }
                break;

            case ExactCall.VerifyGate:
                changes.Add(new FileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, Array.Empty<string>()));
                break;

            case ExactCall.GitAction git:
                if (string.IsNullOrWhiteSpace(git.ActionKey))
                {
                    RecordUnknown(stageId, CatalogCalls.GitAction);
                    break;
                }
                if (s_knownGitActionKeys.Contains(git.ActionKey))
                    changes.Add(new FileChange(stageId, git.ActionKey, FileChangeReasons.Git, Array.Empty<string>()));
                else
                    RecordUnknown(stageId, $"{CatalogCalls.GitAction}:{git.ActionKey}");
                break;

            case ExactCall.HygieneAction hygiene:
                if (hygiene.Action == HygieneOp.Apply)
                    changes.Add(new FileChange(stageId, "apply", FileChangeReasons.Git, Array.Empty<string>()));
                else if (hygiene.Action is not (HygieneOp.Scan or HygieneOp.Propose))
                    RecordUnknown(stageId, $"{CatalogCalls.HygieneAction}:{hygiene.Action}");
                break;

            case ExactCall.TrackerAction tracker:
                if (string.IsNullOrWhiteSpace(tracker.Action))
                {
                    RecordUnknown(stageId, CatalogCalls.TrackerAction);
                    break;
                }
                if (tracker.Action == CatalogCalls.LocalFlowRun)
                {
                    string? localFlowId = tracker.Params is not null
                        && tracker.Params.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                        && elem.ValueKind == JsonValueKind.String
                            ? elem.GetString()
                            : null;
                    if (localFlowId == CatalogCalls.PrepareWorktrees)
                        changes.Add(new FileChange(stageId, localFlowId, FileChangeReasons.LocalFlow, Array.Empty<string>()));
                    else
                        RecordUnknown(stageId, string.IsNullOrWhiteSpace(localFlowId) ? $"{CatalogCalls.LocalFlowRun}:(missing)" : localFlowId);
                    break;
                }
                if (s_cleanTrackerActionKeys.Contains(tracker.Action))
                    break;
                if (s_gitTrackerActionKeys.Contains(tracker.Action))
                {
                    changes.Add(new FileChange(stageId, tracker.Action, FileChangeReasons.Git, Array.Empty<string>()));
                    break;
                }
                RecordUnknown(stageId, $"{CatalogCalls.TrackerAction}:{tracker.Action}");
                break;

            case ExactCall.ForgeAction forge:
                if (string.IsNullOrWhiteSpace(forge.Action))
                {
                    RecordUnknown(stageId, CatalogCalls.ForgeAction);
                    break;
                }
                if (s_cleanForgeActionKeys.Contains(forge.Action))
                    break;
                if (s_gitForgeActionKeys.Contains(forge.Action))
                {
                    changes.Add(new FileChange(stageId, forge.Action, FileChangeReasons.Git, Array.Empty<string>()));
                    break;
                }
                RecordUnknown(stageId, $"{CatalogCalls.ForgeAction}:{forge.Action}");
                break;

            case ExactCall.ProjectProbe probe:
                foreach (var p in probe.Probes)
                {
                    if (!Enum.IsDefined(p))
                        RecordUnknown(stageId, $"{CatalogCalls.ProjectProbe}:{p}");
                }
                break;

            case ExactCall.FileIssue:
            case ExactCall.DoneFacts:
            case ExactCall.VerifyRefusal:
                break;

            case ExactCall.McpTool mcp:
                var mcpReason = ReasonForProviderTool(mcp.Tool);
                if (mcpReason == FileChangeReasons.Unknown)
                    RecordUnknown(stageId, mcp.Tool);
                else if (mcpReason is not null)
                    changes.Add(new FileChange(stageId, mcp.Tool, mcpReason, Array.Empty<string>()));
                break;

            default:
                RecordUnknown(stageId, call.GetType().Name);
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
            var stageId = step.StageId ?? string.Empty;
            foreach (var call in step.ExactCalls)
                InspectExactCall(stageId, call, changes, unknowns);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(file.Json)?["root"];
        }
        catch (JsonException)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
        }

        var activities = CollectActivities(root);
        if (activities.Count == 0)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
        }

        if (spec is not null)
        {
            // Every activity in a catalog definition must be a known structural or catalog activity.
            var unknownActivities = activities
                .Where(a => !s_structuralActivities.Contains(a.Type) && !s_catalogActivities.Contains(a.Type))
                .Select(a => a.Type)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();
            foreach (var ua in unknownActivities)
                RecordUnknown(string.Empty, $"activity:{ua}");

            if (spec.Stages is null || spec.Stages.Count == 0 || spec.Stages.Any(s => s is null))
            {
                RecordUnknown(string.Empty, "unclassified");
                return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
            }

            var baseState = new CatalogFlowState
            {
                WorkflowId = file.FlowId,
                Spec = spec,
                ProtocolVersion = BrainCellProtocolVersion.V3,
            };

            for (var i = 0; i < spec.Stages.Count; i++)
            {
                var stage = spec.Stages[i];
                if (stage.IsGate || stage.SubFlow is not null)
                {
                    if (stage.Call is { } strayCall)
                        InspectExactCall(stage.StageId, CatalogCalls.ToWire(strayCall, stage.StageId), changes, unknowns);
                    if (stage.After is { } strayAfter)
                    {
                        foreach (var ac in strayAfter)
                            if (ac is not null) InspectExactCall(stage.StageId, CatalogCalls.ToWire(ac, stage.StageId), changes, unknowns);
                    }
                    continue;
                }

                try
                {
                    var step = CatalogFlowPolicy.StepFor(baseState with { StageIndex = i });
                    InspectStep(step);
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
                {
                    RecordUnknown(stage.StageId, $"step_emit_failed:{stage.StageId}");
                }
            }

            return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
        }

        // Coded definition: never trust the workflow id alone; verify EVERY activity and mode-selecting literal.
        var nonStructural = activities.Where(a => !s_structuralActivities.Contains(a.Type)).ToList();
        if (nonStructural.Count == 0)
        {
            RecordUnknown(string.Empty, "unclassified");
            return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
        }

        bool MatchesFamily(HashSet<string> family, string initType, out JsonObject? initNode)
        {
            initNode = null;
            if (!nonStructural.All(a => family.Contains(a.Type))) return false;
            var inits = nonStructural.Where(a => a.Type == initType).ToList();
            if (inits.Count != 1) return false;
            initNode = inits[0].Node;
            return true;
        }

        void InspectCodedPolicySteps(string policyFlowId)
        {
            foreach (var pv in s_allProtocols)
            {
                var steps = BrainFlowFacts.CodedStepsOf(policyFlowId, pv);
                if (steps is null)
                {
                    RecordUnknown(string.Empty, "unclassified");
                    return;
                }
                foreach (var step in steps)
                    InspectStep(step);
            }
        }

        if (MatchesFamily(s_requirementsActivities, BrainEngine.RequirementsInitTypeName, out var reqInit))
        {
            if (FindUnknownInitInput(reqInit!, s_requirementsInitInputs) is { } extra)
                RecordUnknown(string.Empty, $"init_input:{extra}");
            else if (!TryReadLiteralBool(reqInit!, "untilAnswered", out _))
                RecordUnknown(string.Empty, "init_literal:untilAnswered");
            else
                InspectCodedPolicySteps(DesktopRequirementsPolicy.WorkflowId);
        }
        else if (MatchesFamily(s_triageActivities, "Tamma.BrainCell.DesktopTriageInitActivity", out var triageInit))
        {
            if (FindUnknownInitInput(triageInit!, s_triageInitInputs) is { } extra)
                RecordUnknown(string.Empty, $"init_input:{extra}");
            else
                InspectCodedPolicySteps(DesktopTriagePolicy.WorkflowId);
        }
        else if (MatchesFamily(s_codingActivities, BrainEngine.CodingInitTypeName, out var codingInit))
        {
            if (FindUnknownInitInput(codingInit!, s_codingInitInputs) is { } extra)
                RecordUnknown(string.Empty, $"init_input:{extra}");
            else if (!TryReadLiteralString(codingInit!, "refusalRoutes", out _))
                RecordUnknown(string.Empty, "init_literal:refusalRoutes");
            else
                InspectCodedPolicySteps(DesktopCodingPolicy.WorkflowId);
        }
        else if (MatchesFamily(s_debugActivities, "Tamma.BrainCell.DesktopDebugInitActivity", out var debugInit))
        {
            if (FindUnknownInitInput(debugInit!, s_debugInitInputs) is { } extra)
                RecordUnknown(string.Empty, $"init_input:{extra}");
            else
                InspectCodedPolicySteps(DesktopDebugPolicy.WorkflowId);
        }
        else if (MatchesFamily(s_cycleActivities, "Tamma.BrainCell.DesktopCycleInitActivity", out var cycleInit))
        {
            if (FindUnknownInitInput(cycleInit!, s_cycleInitInputs) is { } extra)
            {
                RecordUnknown(string.Empty, $"init_input:{extra}");
            }
            else if (!TryReadLiteralBool(cycleInit!, "isChild", out var isChild))
            {
                RecordUnknown(string.Empty, "init_literal:isChild");
            }
            else
            {
                var childMode = isChild ?? false;
                var expectedFlowId = childMode ? DesktopCyclePolicy.ChildWorkflowId : DesktopCyclePolicy.RootWorkflowId;
                if (!string.Equals(file.FlowId, expectedFlowId, StringComparison.Ordinal))
                    RecordUnknown(string.Empty, $"mode_mismatch:isChild={childMode.ToString().ToLowerInvariant()}");
                else
                    InspectCodedPolicySteps(expectedFlowId);
            }
        }
        else if (MatchesFamily(s_repoGitActivities, "Tamma.BrainCell.RepoGitInitActivity", out var repoInit))
        {
            if (FindUnknownInitInput(repoInit!, s_repoGitInitInputs) is { } extra)
            {
                RecordUnknown(string.Empty, $"init_input:{extra}");
            }
            else if (!TryReadLiteralString(repoInit!, "workflowId", out var wfLiteral))
            {
                RecordUnknown(string.Empty, "init_literal:workflowId");
            }
            else
            {
                var target = string.IsNullOrWhiteSpace(wfLiteral) ? RepoGitPolicy.GitCommitPushId : wfLiteral!;
                if (target is not (RepoGitPolicy.GitCommitPushId or RepoGitPolicy.RepoHygieneId)
                    || !string.Equals(file.FlowId, target, StringComparison.Ordinal))
                    RecordUnknown(string.Empty, $"mode_mismatch:workflowId={target}");
                else
                    InspectCodedPolicySteps(target);
            }
        }
        else
        {
            var unknownTypes = nonStructural
                .Select(a => a.Type)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();
            RecordUnknown(string.Empty, $"unclassified:{string.Join(",", unknownTypes)}");
        }

        return new OwnInspection(deliversInfo, SortAndDeduplicateChanges(changes), SortAndDeduplicateUnknowns(unknowns));
    }

    /// <summary>Inspects an explicit list of <see cref="InternalStep"/>s (used by unit tests).</summary>
    public static FlowResult InspectSteps(string flowId, IReadOnlyList<InternalStep> steps)
    {
        var changes = new List<FileChange>();
        var unknowns = new List<UnknownEntry>();
        var deliversInfo = BrainFlowDelivery.InspectSteps(flowId, steps).DeliversChanges;

        foreach (var step in steps)
        {
            var stageId = step.StageId ?? string.Empty;
            foreach (var call in step.ExactCalls)
                InspectExactCall(stageId, call, changes, unknowns);
        }

        var sortedChanges = SortAndDeduplicateChanges(changes);
        var sortedUnknowns = SortAndDeduplicateUnknowns(unknowns);
        var refused = IsRefused(sortedChanges, sortedUnknowns);
        var pool = new PoolResult(CellPool.Desktop, sortedChanges, sortedUnknowns, refused, new HashSet<string>(StringComparer.Ordinal));
        return new FlowResult(
            flowId,
            FlowSemVer.Parse("1.0.0"),
            deliversInfo,
            sortedChanges,
            sortedUnknowns,
            refused ? new[] { CellPool.Desktop.ToWire() } : Array.Empty<string>(),
            new[] { pool },
            new HashSet<string>(StringComparer.Ordinal));
    }

    // ── Shared child-flow graph resolution (per pool, all started flows) ─

    /// <summary>
    /// Returns the effective started-child pins of <paramref name="file"/>, excluding offered-only
    /// <c>next_flow</c> pins.
    /// </summary>
    public static IReadOnlyDictionary<string, FlowSemVer> EffectiveStartedPinsOf(BrainFlowFile file)
    {
        var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        var pins = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        if (spec is not null)
        {
            foreach (var stage in spec.Stages)
            {
                if (stage.SubFlow is not { } sub) continue;
                if (BrainFlowSubflows.PinOf(file, spec, sub.WorkflowId) is { } pin)
                    pins[sub.WorkflowId] = pin;
            }
        }
        foreach (var (childId, pin) in file.Calls)
        {
            if (BrainFlowSubflows.IsOnlyOffered(file, spec, childId)) continue;
            pins.TryAdd(childId, pin);
        }
        return pins;
    }

    private static List<BrainFlowFile> ResolveStartedChildrenInPool(
        BrainFlowFile parent,
        CatalogFlowSpec? parentSpec,
        CellPool pool,
        IReadOnlyDictionary<string, BrainFlowFile> poolByKey,
        ILookup<string, BrainFlowFile> poolById,
        bool validateMissing)
    {
        var children = new List<BrainFlowFile>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        void AddChild(BrainFlowFile child)
        {
            if (seenKeys.Add(child.Key)) children.Add(child);
        }

        var referencedIds = new HashSet<string>(StringComparer.Ordinal);

        // 1. Catalog sub_flow stages (all routes/stages, no path filtering).
        if (parentSpec is not null)
        {
            foreach (var stage in parentSpec.Stages)
            {
                if (stage.SubFlow is not { } sub) continue;
                referencedIds.Add(sub.WorkflowId);
                var pin = BrainFlowSubflows.PinOf(parent, parentSpec, sub.WorkflowId);
                if (pin is null)
                {
                    if (validateMissing)
                        throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): stage '{stage.StageId}' has no pinned version for '{sub.WorkflowId}' ({sub.Version}).");
                    continue;
                }
                var key = $"{sub.WorkflowId}@{pin.Value}";
                if (!poolByKey.TryGetValue(key, out var child))
                {
                    if (validateMissing)
                        throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): pinned child '{key}' is not available in this pool.");
                    continue;
                }
                AddChild(child);
            }
        }

        // 2. Coded children and refusalRoutes (resolved in this pool by pin or declared range).
        var refusalFlows = BrainFlowValidator.RefusalFlowsOf(parent);
        foreach (var childId in refusalFlows)
            referencedIds.Add(childId);

        foreach (var (childId, range) in parent.Subflows)
        {
            if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, childId))
            {
                referencedIds.Add(childId);
                continue;
            }
            if (parentSpec is not null && !refusalFlows.Contains(childId)
                && !parentSpec.Stages.Any(s => s.SubFlow?.WorkflowId == childId))
            {
                if (validateMissing)
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): requires.flows names '{childId}', which is neither started nor offered.");
                continue;
            }
            referencedIds.Add(childId);

            if (parent.Calls.TryGetValue(childId, out var pinned))
            {
                if (!range.Matches(pinned))
                {
                    if (validateMissing)
                        throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): lock pin '{childId}@{pinned}' does not match declared range '{range}'.");
                    continue;
                }
                var key = $"{childId}@{pinned}";
                if (!poolByKey.TryGetValue(key, out var child))
                {
                    if (validateMissing)
                        throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): pinned child '{key}' is not available in this pool.");
                    continue;
                }
                AddChild(child);
            }
            else if (parentSpec is null || refusalFlows.Contains(childId))
            {
                var matching = poolById[childId]
                    .Where(c => range.Matches(c.Version))
                    .OrderByDescending(c => c.Version)
                    .FirstOrDefault();
                if (matching is not null)
                    AddChild(matching);
                else if (validateMissing && !refusalFlows.Contains(childId))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): no version of '{childId}' matching '{range}' in this pool.");
            }
        }

        // 3. Refusal flows not listed in requires.flows (e.g. desktop-coding -> desktop-debug in desktop pool).
        foreach (var childId in refusalFlows.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (parent.Subflows.ContainsKey(childId)) continue;
            var newest = poolById[childId].OrderByDescending(c => c.Version).FirstOrDefault();
            if (newest is not null) AddChild(newest);
        }

        // 4. Reject stray lock.json pins for flows neither started nor offered.
        if (validateMissing)
        {
            foreach (var pinnedId in parent.Calls.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!referencedIds.Contains(pinnedId) && !parent.Subflows.ContainsKey(pinnedId))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): lock pin names '{pinnedId}', which is not declared by this flow.");
            }
        }

        return children;
    }

    /// <summary>
    /// Validates the child-flow graph per pool (using <see cref="BrainFlowSubflows.Check"/>) and
    /// inspects every flow version and all flows it can start transitively.
    /// </summary>
    public static IReadOnlyList<FlowResult> InspectAll(IReadOnlyList<BrainFlowFile> files)
    {
        var specs = files.ToDictionary(f => f.Key, CatalogFlowPolicy.EffectiveSpecOf, StringComparer.Ordinal);
        var own = files.ToDictionary(f => f.Key, f => InspectOwn(f, specs[f.Key]), StringComparer.Ordinal);

        // Validate child graphs per pool using the server's own BrainFlowSubflows.Check.
        var poolContext = new Dictionary<CellPool, (Dictionary<string, BrainFlowFile> ByKey, ILookup<string, BrainFlowFile> ById)>();
        foreach (var pool in Enum.GetValues<CellPool>())
        {
            var poolFiles = files.Where(f => f.RunsIn(pool)).ToList();
            var (_, refusedSubflows) = BrainFlowSubflows.Check(poolFiles, pool);
            if (refusedSubflows.Count > 0)
            {
                var first = refusedSubflows[0];
                var detail = string.Join("; ", first.Problems.Select(p => $"{p.Rule}: {p.Detail}"));
                throw new MissingChildFlowException($"{first.File.Key} (pool '{pool.ToWire()}'): {detail}");
            }
            poolContext[pool] = (
                poolFiles.ToDictionary(f => f.Key, StringComparer.Ordinal),
                poolFiles.ToLookup(f => f.FlowId, StringComparer.Ordinal));
        }

        var results = new List<FlowResult>(files.Count);
        foreach (var file in files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version))
        {
            var poolResults = new List<PoolResult>();
            var allChanges = new List<FileChange>();
            var allUnknowns = new List<UnknownEntry>();
            var refusedPools = new List<string>();
            var allStartedFlows = new HashSet<string>(StringComparer.Ordinal);

            foreach (var pool in Enum.GetValues<CellPool>().Where(file.RunsIn).OrderBy(p => p.ToWire(), StringComparer.Ordinal))
            {
                var (byKey, byId) = poolContext[pool];
                var changes = new List<FileChange>(own[file.Key].ChangesFiles);
                var unknowns = new List<UnknownEntry>(own[file.Key].Unknown);
                var startedFlows = new HashSet<string>(StringComparer.Ordinal);
                var visiting = new HashSet<string>(StringComparer.Ordinal) { file.Key };

                void WalkChildren(BrainFlowFile cur, IReadOnlyList<string> via)
                {
                    var children = ResolveStartedChildrenInPool(cur, specs[cur.Key], pool, byKey, byId, validateMissing: true);
                    foreach (var child in children)
                    {
                        startedFlows.Add(child.FlowId);
                        var nextVia = via.Append(child.Key).ToArray();
                        foreach (var c in own[child.Key].ChangesFiles)
                            changes.Add(c with { Via = nextVia });
                        foreach (var u in own[child.Key].Unknown)
                            unknowns.Add(u with { Via = nextVia });
                        if (visiting.Add(child.Key))
                        {
                            WalkChildren(child, nextVia);
                            visiting.Remove(child.Key);
                        }
                    }
                }

                WalkChildren(file, Array.Empty<string>());

                var sortedChanges = SortAndDeduplicateChanges(changes);
                var sortedUnknowns = SortAndDeduplicateUnknowns(unknowns);
                var refusedInPool = IsRefused(sortedChanges, sortedUnknowns);
                poolResults.Add(new PoolResult(pool, sortedChanges, sortedUnknowns, refusedInPool, startedFlows));

                allChanges.AddRange(sortedChanges);
                allUnknowns.AddRange(sortedUnknowns);
                if (refusedInPool) refusedPools.Add(pool.ToWire());
                foreach (var sf in startedFlows) allStartedFlows.Add(sf);
            }

            results.Add(new FlowResult(
                file.FlowId,
                file.Version,
                own[file.Key].DeliversChangesInfo,
                SortAndDeduplicateChanges(allChanges),
                SortAndDeduplicateUnknowns(allUnknowns),
                refusedPools,
                poolResults,
                allStartedFlows));
        }

        return results;
    }

    // ── Conservative baseline comparison (rules a, b, c, d — no server selection) ──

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
        public bool IsEnabled(string flowId)
            => !EnabledBrain.TryGetValue(flowId, out var on) || on;

        public static RepoSnapshot From(DirectoryReadResult read, IReadOnlyDictionary<string, bool> enabledBrain)
        {
            var byKey = read.Files.ToDictionary(f => f.Key, StringComparer.Ordinal);
            var byFlow = read.Files.ToLookup(f => f.FlowId, StringComparer.Ordinal);
            var pins = read.Files.ToDictionary(f => f.Key, EffectiveStartedPinsOf, StringComparer.Ordinal);
            return new RepoSnapshot(
                read.Files,
                byKey,
                byFlow,
                read.RawFileHashes ?? new Dictionary<string, string>(StringComparer.Ordinal),
                read.RawPromptHashes ?? new Dictionary<string, string>(StringComparer.Ordinal),
                read.ReferencedPromptsByKey ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
                pins,
                enabledBrain);
        }
    }

    /// <summary>
    /// Evaluates whether a refused or unknown version <paramref name="result"/> of an enabled flow
    /// blocks against <paramref name="baseline"/>. Returns an empty list only when ALL hold:
    /// (a) the flow was enabled in the baseline;
    /// (b) V is in the baseline, byte-identical, with the same prompts and effective started-child pins;
    /// (c) every baseline version of that flow still exists byte-identical with the same prompts and effective pins;
    /// (d) for every flow V can start transitively, its enabled state matches the baseline and (c) holds for it too.
    /// Otherwise returns the plain-word reasons describing every change compared with baseline.
    /// </summary>
    public static IReadOnlyList<string> BaselineBlockingReasons(
        FlowResult result,
        RepoSnapshot head,
        RepoSnapshot baseline)
    {
        var reasons = new List<string>();
        var flowId = result.FlowId;
        var ver = result.Version;
        var key = $"{flowId}@{ver}";

        // (a) Flow was enabled in baseline.
        if (!baseline.ByFlowId.Contains(flowId))
            reasons.Add($"flow '{flowId}' was absent in baseline");
        else if (!baseline.IsEnabled(flowId))
            reasons.Add($"flow '{flowId}' was not enabled in baseline");

        // (b) V is in baseline, byte-identical, with the same prompts and effective pins.
        if (!baseline.ByKey.ContainsKey(key))
        {
            reasons.Add($"version {ver} was added");
        }
        else
        {
            CompareVersionBytesPromptsPins(key, ver, string.Empty, head, baseline, reasons);
        }

        // (c) Every baseline version of flowId still exists byte-identical with the same prompts and effective pins.
        CheckAllBaselineVersionsIntact(flowId, skipKey: key, prefix: string.Empty, head, baseline, reasons);

        // (d) For every flow V can start transitively: same enabled state and (c) holds for it.
        foreach (var childFlowId in result.TransitiveStartedFlows.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (string.Equals(childFlowId, flowId, StringComparison.Ordinal)) continue;
            if (!baseline.ByFlowId.Contains(childFlowId))
            {
                reasons.Add($"started flow '{childFlowId}' was absent in baseline");
                continue;
            }
            var headOn = head.IsEnabled(childFlowId);
            var baseOn = baseline.IsEnabled(childFlowId);
            if (headOn != baseOn)
                reasons.Add($"started flow '{childFlowId}' was switched {(headOn ? "on" : "off")}");

            CheckAllBaselineVersionsIntact(childFlowId, skipKey: null, prefix: $"started flow '{childFlowId}' ", head, baseline, reasons);
        }

        return reasons.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void CheckAllBaselineVersionsIntact(
        string flowId,
        string? skipKey,
        string prefix,
        RepoSnapshot head,
        RepoSnapshot baseline,
        List<string> reasons)
    {
        foreach (var baseFile in baseline.ByFlowId[flowId].OrderBy(f => f.Version))
        {
            if (!head.ByKey.ContainsKey(baseFile.Key))
            {
                reasons.Add($"{prefix}version {baseFile.Version} was removed");
                continue;
            }
            if (string.Equals(baseFile.Key, skipKey, StringComparison.Ordinal))
                continue;
            CompareVersionBytesPromptsPins(baseFile.Key, baseFile.Version, prefix, head, baseline, reasons);
        }
    }

    private static void CompareVersionBytesPromptsPins(
        string key,
        FlowSemVer version,
        string prefix,
        RepoSnapshot head,
        RepoSnapshot baseline,
        List<string> reasons)
    {
        if (!head.RawFileHashes.TryGetValue(key, out var headHash)
            || !baseline.RawFileHashes.TryGetValue(key, out var baseHash)
            || !string.Equals(headHash, baseHash, StringComparison.Ordinal))
        {
            reasons.Add($"{prefix}version {version} definition changed");
        }

        var headPrompts = head.ReferencedPromptsByKey.TryGetValue(key, out var hpList) ? hpList : Array.Empty<string>();
        var basePrompts = baseline.ReferencedPromptsByKey.TryGetValue(key, out var bpList) ? bpList : Array.Empty<string>();
        foreach (var p in headPrompts.Union(basePrompts, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var hasHead = head.RawPromptHashes.TryGetValue(p, out var hh);
            var hasBase = baseline.RawPromptHashes.TryGetValue(p, out var bh);
            if (!hasHead || !hasBase || !string.Equals(hh, bh, StringComparison.Ordinal))
                reasons.Add($"{prefix}version {version} prompt '{p}' changed");
        }

        var headPins = head.EffectivePinsByKey.TryGetValue(key, out var hPins)
            ? hPins : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        var basePins = baseline.EffectivePinsByKey.TryGetValue(key, out var bPins)
            ? bPins : new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        foreach (var childId in headPins.Keys.Union(basePins.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var inHead = headPins.TryGetValue(childId, out var hv);
            var inBase = basePins.TryGetValue(childId, out var bv);
            if (inHead && !inBase)
                reasons.Add($"{prefix}version {version} pin for '{childId}' was added ({hv})");
            else if (!inHead && inBase)
                reasons.Add($"{prefix}version {version} pin for '{childId}' was removed ({bv})");
            else if (inHead && inBase && hv != bv)
                reasons.Add($"{prefix}version {version} pin for '{childId}' changed from {bv} to {hv}");
        }
    }

    // ── Deterministic sorting & deduplication ───────────────────────────

    internal static IReadOnlyList<FileChange> SortAndDeduplicateChanges(List<FileChange> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<FileChange>(items.Count);
        foreach (var c in items)
        {
            var key = $"{c.Stage}\0{c.Tool}\0{c.Reason}\0{string.Join('\0', c.Via)}";
            if (seen.Add(key)) unique.Add(c);
        }
        unique.Sort((a, b) =>
        {
            var cmp = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.Reason, b.Reason);
            if (cmp != 0) return cmp;
            return CompareVia(a.Via, b.Via);
        });
        return unique;
    }

    internal static IReadOnlyList<UnknownEntry> SortAndDeduplicateUnknowns(List<UnknownEntry> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<UnknownEntry>(items.Count);
        foreach (var u in items)
        {
            var key = $"{u.Stage}\0{u.Tool}\0{string.Join('\0', u.Via)}";
            if (seen.Add(key)) unique.Add(u);
        }
        unique.Sort((a, b) =>
        {
            var cmp = StringComparer.Ordinal.Compare(a.Stage, b.Stage);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.Tool, b.Tool);
            if (cmp != 0) return cmp;
            return CompareVia(a.Via, b.Via);
        });
        return unique;
    }

    private static int CompareVia(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var len = Math.Min(a.Count, b.Count);
        for (var i = 0; i < len; i++)
        {
            var cmp = StringComparer.Ordinal.Compare(a[i], b[i]);
            if (cmp != 0) return cmp;
        }
        return a.Count.CompareTo(b.Count);
    }
}
