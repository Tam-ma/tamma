using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.FlowRunner;

/// <summary>
/// Audits a directory of Brain flow definitions for file-changing capabilities (<c>changes_files</c>)
/// and unknown or unsupported tools, calls, or definition structures (<c>unknown</c>) across started
/// child flows per pool. Used by <c>Tamma.FlowRunner delivers-changes</c>.
///
/// <para>Provider tools (<c>allowed_tools</c>) are resolved strictly against the pinned Desktop
/// <c>v0.1.81</c> tool table (<c>brain-allowed-tools.v1.json</c>). Typed calls are resolved strictly
/// against the pinned Desktop <c>v0.1.81</c> executor contract (<c>brain-call-keys.v1.json</c>).
/// Definition wiring is verified by normalizing each definition and matching it against the pinned
/// template list (<c>known-flow-templates.v1.json</c>).</para>
///
/// <para>Any flow version that can change files — directly or through any flow it can start — is
/// refused. Informational <c>delivers_changes</c> is read directly from
/// <see cref="BrainFlowDelivery.InspectOwn"/> and never affects the refusal verdict.</para>
/// </summary>
public static class BrainFlowDeliveryAudit
{
    public const string MissingCapabilityMessage =
        "This flow can change files. Switching it on requires the app to show any files left over when the run ends.";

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
        IReadOnlySet<string> TransitiveStartedFlows)
    {
        public bool CanChangeFiles => ChangesFiles.Count > 0 || Unknown.Count > 0;
    }

    public sealed record FlowResult(
        string FlowId,
        FlowSemVer Version,
        bool DeliversChanges,
        IReadOnlyList<FileChange> ChangesFiles,
        IReadOnlyList<UnknownEntry> Unknown,
        IReadOnlyList<PoolResult> Pools)
    {
        public bool CanChangeFiles => ChangesFiles.Count > 0 || Unknown.Count > 0;
        public IReadOnlyList<string> RefusedPools => Pools.Where(p => p.CanChangeFiles).Select(p => p.Pool.ToWire()).ToArray();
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

    private static byte[] LoadEmbeddedBytes(string resourceName)
    {
        using var stream = typeof(BrainFlowDeliveryAudit).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{resourceName}'.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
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
        var bytes = LoadEmbeddedBytes("brain-allowed-tools.v1.json");
        var doc = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidOperationException("Embedded 'brain-allowed-tools.v1.json' is not a JSON object.");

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

    // ── Pinned Desktop v0.1.81 typed-call contract ──────────────────────

    private sealed class DesktopCallKeysCatalog
    {
        public required string Sha256 { get; init; }
        public required HashSet<string> CallTypes { get; init; }
        public required Dictionary<string, HashSet<string>> CallTypesByFlow { get; init; }
        public required HashSet<string> UnsupportedCallTypes { get; init; }
        public required HashSet<string> GitActionKeys { get; init; }
        public required Dictionary<string, HashSet<string>> GitActionKeysByFlow { get; init; }
        public required HashSet<string> TrackerActionKeys { get; init; }
        public required HashSet<string> VerifyGateChecks { get; init; }
        public required HashSet<(string Server, string Tool)> McpTools { get; init; }

        public bool IsCallTypeSupported(string flowId, string callType)
        {
            if (UnsupportedCallTypes.Contains(callType)) return false;
            return CallTypesByFlow.TryGetValue(flowId, out var allowed)
                ? allowed.Contains(callType)
                : CallTypes.Contains(callType);
        }

        public bool IsGitActionKeySupported(string flowId, string key)
            => GitActionKeysByFlow.TryGetValue(flowId, out var allowed)
                ? allowed.Contains(key)
                : GitActionKeys.Contains(key);
    }

    private static readonly Lazy<DesktopCallKeysCatalog> s_desktopCallKeys = new(LoadDesktopCallKeysCatalog);

    private static DesktopCallKeysCatalog LoadDesktopCallKeysCatalog()
    {
        var bytes = LoadEmbeddedBytes("brain-call-keys.v1.json");
        var doc = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidOperationException("Embedded 'brain-call-keys.v1.json' is not a JSON object.");

        static HashSet<string> ReadStringSet(JsonNode? node)
            => node is JsonArray arr
                ? arr.Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

        static Dictionary<string, HashSet<string>> ReadByFlow(JsonNode? node)
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (node is JsonObject obj)
                foreach (var (k, v) in obj) map[k] = ReadStringSet(v);
            return map;
        }

        var mcpTools = new HashSet<(string Server, string Tool)>();
        if (doc["mcp_tools"] is JsonArray mcpArr)
        {
            foreach (var entry in mcpArr.OfType<JsonObject>())
                mcpTools.Add((entry["server"]!.GetValue<string>(), entry["tool"]!.GetValue<string>()));
        }

        return new DesktopCallKeysCatalog
        {
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            CallTypes = ReadStringSet(doc["call_types"]),
            CallTypesByFlow = ReadByFlow(doc["call_types_by_flow"]),
            UnsupportedCallTypes = ReadStringSet(doc["unsupported_call_types"]),
            GitActionKeys = ReadStringSet(doc["git_action_keys"]),
            GitActionKeysByFlow = ReadByFlow(doc["git_action_keys_by_flow"]),
            TrackerActionKeys = ReadStringSet(doc["tracker_action_keys"]),
            VerifyGateChecks = ReadStringSet(doc["verify_gate_checks"]),
            McpTools = mcpTools,
        };
    }

    /// <summary>SHA-256 of the checked-in Desktop <c>brain-call-keys.v1.json</c> embedded in this assembly.</summary>
    public static string DesktopCallKeysSha256 => s_desktopCallKeys.Value.Sha256;

    // ── Pinned normalized workflow templates ────────────────────────────

    public sealed record KnownTemplate(string Name, string Kind, string Sha256, string? FlowId, bool ReviewedClean);

    private sealed class KnownTemplatesCatalog
    {
        public required string CatalogSha256 { get; init; }
        public required IReadOnlyDictionary<string, KnownTemplate> CodedBySha256 { get; init; }
        public required IReadOnlyList<KnownTemplate> All { get; init; }
        public required IReadOnlyDictionary<string, JsonObject> RawTemplatesByName { get; init; }
    }

    private static readonly Lazy<KnownTemplatesCatalog> s_templates = new(LoadKnownTemplates);

    private static KnownTemplatesCatalog LoadKnownTemplates()
    {
        var bytes = LoadEmbeddedBytes("known-flow-templates.v1.json");
        var doc = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidOperationException("Embedded 'known-flow-templates.v1.json' is not a JSON object.");

        string? catalogSha = null;
        var coded = new Dictionary<string, KnownTemplate>(StringComparer.Ordinal);
        var all = new List<KnownTemplate>();
        var rawByName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        foreach (var entry in doc["templates"]!.AsArray().OfType<JsonObject>())
        {
            var name = entry["name"]!.GetValue<string>();
            var kind = entry["kind"]!.GetValue<string>();
            var expectedSha = entry["sha256"]!.GetValue<string>();
            var flowId = entry["flow_id"]?.GetValue<string>();
            var reviewedClean = entry["reviewed_clean"]!.GetValue<bool>();
            var templateObj = entry["template"]!.AsObject();

            var computedSha = CanonicalJsonSha256(templateObj);
            if (!string.Equals(computedSha, expectedSha, StringComparison.Ordinal))
                throw new InvalidOperationException($"Pinned template '{name}' sha256 mismatch: expected {expectedSha}, computed {computedSha}.");

            var item = new KnownTemplate(name, kind, computedSha, flowId, reviewedClean);
            all.Add(item);
            rawByName[name] = templateObj;
            if (kind == "catalog")
            {
                if (catalogSha is not null) throw new InvalidOperationException("Duplicate catalog template in known-flow-templates.v1.json.");
                catalogSha = computedSha;
            }
            else if (kind == "coded")
            {
                if (string.IsNullOrWhiteSpace(flowId)) throw new InvalidOperationException($"Coded template '{name}' is missing flow_id.");
                coded[computedSha] = item;
            }
            else
            {
                throw new InvalidOperationException($"Unknown template kind '{kind}' for '{name}'.");
            }
        }

        if (catalogSha is null) throw new InvalidOperationException("Missing catalog template in known-flow-templates.v1.json.");
        return new KnownTemplatesCatalog
        {
            CatalogSha256 = catalogSha,
            CodedBySha256 = coded,
            All = all,
            RawTemplatesByName = rawByName,
        };
    }

    public static IReadOnlyList<KnownTemplate> KnownTemplates => s_templates.Value.All;

    internal static JsonObject CloneKnownTemplate(string name)
        => s_templates.Value.RawTemplatesByName[name].DeepClone().AsObject();

    private static readonly string[] s_topLevelMetadataKeys =
    {
        "$schema", "id", "definitionId", "name", "description", "version", "versionId", "requires",
    };

    private static readonly string[] s_knownCustomPropertyKeys =
    {
        BrainFlowKeys.FlowVersion, BrainFlowKeys.Pools, "tamma:needsEngine", BrainFlowKeys.Subflow,
    };

    /// <summary>
    /// Normalizes a flow definition by removing ONLY top-level identity/metadata fields, known
    /// <c>tamma:*</c> customProperties (including <c>tamma:catalogSpec</c> for catalog flows only),
    /// and Elsa <c>designer</c> layout positions. Every activity, input binding, variable default,
    /// connection, option, and unknown customProperty is kept verbatim.
    /// </summary>
    internal static string NormalizeDefinitionHash(string rawJson, bool isCatalog)
    {
        var clone = JsonNode.Parse(rawJson)?.AsObject()
            ?? throw new JsonException("Definition root must be a JSON object.");

        foreach (var k in s_topLevelMetadataKeys) clone.Remove(k);

        if (clone["customProperties"] is JsonObject cp)
        {
            foreach (var k in s_knownCustomPropertyKeys) cp.Remove(k);
            if (isCatalog) cp.Remove(BrainFlowKeys.CatalogSpec);
            if (cp.Count == 0) clone.Remove("customProperties");
        }

        return CanonicalJsonSha256(clone);
    }

    private static string CanonicalJsonSha256(JsonNode node)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteCanonical(writer, node, inMetadata: false);
        }
        return Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node, bool inMetadata)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (k, v) in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (inMetadata && k == "designer") continue;
                    if (k == "metadata" && v is JsonObject metaObj && metaObj.All(kv => kv.Key == "designer")) continue;
                    writer.WritePropertyName(k);
                    WriteCanonical(writer, v, inMetadata: k == "metadata");
                }
                writer.WriteEndObject();
                break;
            case JsonArray arr:
                writer.WriteStartArray();
                foreach (var item in arr) WriteCanonical(writer, item, inMetadata: false);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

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

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        if (string.Equals(candidate, ancestor, PathComparison)) return true;
        var prefix = ancestor.EndsWith(Path.DirectorySeparatorChar) ? ancestor : ancestor + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    /// <summary>Rejects symlinks on input roots, overlapping target/baseline checkouts, and foreign <c>--enabled</c> with <c>--baseline</c>.</summary>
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

        if (enabledPath is not null)
        {
            var expectedEnabled = ResolveRealPath(Path.GetFullPath(Path.Combine(fullFlows, "..", "enabled.json")));
            var actualEnabled = ResolveRealPath(Path.GetFullPath(enabledPath));
            if (!string.Equals(actualEnabled, expectedEnabled, PathComparison))
                return "cannot read --enabled: with --baseline, --enabled must be the candidate repository's own enabled.json";
        }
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

    // ── Single-flow inspection (pinned templates + pinned Desktop contracts) ──

    private sealed record OwnInspection(bool DeliversChangesInfo, IReadOnlyList<FileChange> ChangesFiles, IReadOnlyList<UnknownEntry> Unknown);

    /// <summary>
    /// Classifies one emitted step against the pinned Desktop v0.1.81 contracts.
    /// An empty <see cref="InternalStep.ExactCalls"/> list runs Desktop's default provider turn
    /// (<c>driver.rs:2068-2076</c>, empty <c>allowed_tools</c>), which routes stage <c>sync</c>
    /// to <c>sync_branch</c> (<c>brain_exec.rs:3891-3893</c>) and grants zero tools on other stages.
    /// </summary>
    internal static void InspectStep(string flowId, InternalStep step, List<FileChange> changes, List<UnknownEntry> unknowns)
    {
        var stageId = step.StageId ?? string.Empty;
        if (step.ExactCalls.Count == 0)
        {
            InspectExactCall(flowId, stageId, new ExactCall.ProviderTurn(step.Role, step.RecommendedTier, Array.Empty<string>()), changes, unknowns);
            return;
        }
        foreach (var call in step.ExactCalls)
            InspectExactCall(flowId, stageId, call, changes, unknowns);
    }

    private static void InspectExactCall(string flowId, string stageId, ExactCall call, List<FileChange> changes, List<UnknownEntry> unknowns)
    {
        var contract = s_desktopCallKeys.Value;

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
                if (!contract.IsCallTypeSupported(flowId, "provider_turn")) RecordUnknown("provider_turn");
                if (string.Equals(stageId, DesktopCyclePolicy.Sync, StringComparison.Ordinal))
                    changes.Add(new FileChange(stageId, DesktopCyclePolicy.Sync, FileChangeReasons.Git, Array.Empty<string>()));
                foreach (var tool in turn.AllowedTools) ClassifyProviderTool(tool);
                break;

            case ExactCall.VerifyGate verify:
                changes.Add(new FileChange(stageId, CatalogCalls.VerifyGate, FileChangeReasons.Check, Array.Empty<string>()));
                if (!contract.IsCallTypeSupported(flowId, CatalogCalls.VerifyGate))
                {
                    RecordUnknown(CatalogCalls.VerifyGate);
                }
                else if (verify.RequiredChecks.Count == 0)
                {
                    RecordUnknown($"{CatalogCalls.VerifyGate}:(empty)");
                }
                else
                {
                    foreach (var check in verify.RequiredChecks)
                        if (!contract.VerifyGateChecks.Contains(check))
                            RecordUnknown($"{CatalogCalls.VerifyGate}:{check}");
                }
                break;

            case ExactCall.GitAction git:
                if (string.IsNullOrWhiteSpace(git.ActionKey))
                {
                    RecordUnknown(CatalogCalls.GitAction);
                    break;
                }
                if (contract.GitActionKeys.Contains(git.ActionKey))
                    changes.Add(new FileChange(stageId, git.ActionKey, FileChangeReasons.Git, Array.Empty<string>()));
                if (!contract.IsCallTypeSupported(flowId, CatalogCalls.GitAction) || !contract.IsGitActionKeySupported(flowId, git.ActionKey))
                    RecordUnknown($"{CatalogCalls.GitAction}:{git.ActionKey}");
                break;

            case ExactCall.TrackerAction tracker:
                if (string.IsNullOrWhiteSpace(tracker.Action))
                {
                    RecordUnknown(CatalogCalls.TrackerAction);
                    break;
                }
                if (tracker.Action == CatalogCalls.LocalFlowRun
                    && tracker.Params is not null
                    && tracker.Params.TryGetValue(CatalogCalls.LocalFlow, out var elem)
                    && elem.ValueKind == JsonValueKind.String
                    && elem.GetString() == CatalogCalls.PrepareWorktrees)
                {
                    changes.Add(new FileChange(stageId, CatalogCalls.PrepareWorktrees, FileChangeReasons.LocalFlow, Array.Empty<string>()));
                }
                if (!contract.IsCallTypeSupported(flowId, CatalogCalls.TrackerAction) || !contract.TrackerActionKeys.Contains(tracker.Action))
                    RecordUnknown($"{CatalogCalls.TrackerAction}:{tracker.Action}");
                break;

            case ExactCall.FileIssue:
                if (!contract.IsCallTypeSupported(flowId, CatalogCalls.FileIssue))
                    RecordUnknown(CatalogCalls.FileIssue);
                break;

            case ExactCall.McpTool mcp:
                if (!contract.IsCallTypeSupported(flowId, "mcp_tool") || !contract.McpTools.Contains((mcp.Server, mcp.Tool)))
                    RecordUnknown($"mcp_tool:{mcp.Server}/{mcp.Tool}");
                break;

            case ExactCall.HygieneAction hygiene:
                if (hygiene.Action == HygieneOp.Apply)
                    changes.Add(new FileChange(stageId, "apply", FileChangeReasons.Git, Array.Empty<string>()));
                RecordUnknown($"{CatalogCalls.HygieneAction}:{hygiene.Action}");
                break;

            case ExactCall.ProjectProbe:
                RecordUnknown(CatalogCalls.ProjectProbe);
                break;

            case ExactCall.DoneFacts:
                RecordUnknown("done_facts");
                break;

            case ExactCall.ForgeAction forge:
                RecordUnknown(string.IsNullOrWhiteSpace(forge.Action) ? CatalogCalls.ForgeAction : $"{CatalogCalls.ForgeAction}:{forge.Action}");
                break;

            case ExactCall.VerifyRefusal:
                RecordUnknown("verify_refusal");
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

        string templateSha;
        try { templateSha = NormalizeDefinitionHash(file.Json, isCatalog: spec is not null); }
        catch (JsonException)
        {
            RecordUnknown(string.Empty, "unrecognized_template");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        var templates = s_templates.Value;

        if (spec is not null)
        {
            if (!string.Equals(templateSha, templates.CatalogSha256, StringComparison.Ordinal))
                RecordUnknown(string.Empty, $"unrecognized_template:{templateSha[..12]}");

            var baseState = new CatalogFlowState { WorkflowId = file.FlowId, Spec = spec, ProtocolVersion = BrainCellProtocolVersion.V3 };
            for (var i = 0; i < spec.Stages.Count; i++)
            {
                var stage = spec.Stages[i];
                if (stage.IsGate || stage.SubFlow is not null)
                {
                    if (stage.Call is { } strayCall) InspectExactCall(file.FlowId, stage.StageId, CatalogCalls.ToWire(strayCall, stage.StageId), changes, unknowns);
                    if (stage.After is { } strayAfter)
                        foreach (var ac in strayAfter) if (ac is not null) InspectExactCall(file.FlowId, stage.StageId, CatalogCalls.ToWire(ac, stage.StageId), changes, unknowns);
                    continue;
                }
                try { InspectStep(file.FlowId, CatalogFlowPolicy.StepFor(baseState with { StageIndex = i }), changes, unknowns); }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
                {
                    RecordUnknown(stage.StageId, $"step_emit_failed:{stage.StageId}");
                }
            }
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        // Coded definition: match the entire normalized definition against the pinned template list.
        if (!templates.CodedBySha256.TryGetValue(templateSha, out var matched)
            || !string.Equals(matched.FlowId, file.FlowId, StringComparison.Ordinal))
        {
            RecordUnknown(string.Empty, $"unrecognized_template:{templateSha[..12]}");
            return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
        }

        foreach (var pv in s_allProtocols)
        {
            if (BrainFlowFacts.CodedStepsOf(matched.FlowId!, pv) is not { } steps)
            {
                RecordUnknown(string.Empty, $"unrecognized_template:{templateSha[..12]}");
                break;
            }
            foreach (var step in steps) InspectStep(file.FlowId, step, changes, unknowns);
        }

        if (!matched.ReviewedClean && changes.Count == 0 && unknowns.Count == 0)
            RecordUnknown(string.Empty, $"unreviewed_coded_template:{matched.Name}");

        return new(deliversInfo, SortChanges(changes), SortUnknowns(unknowns));
    }

    // ── Child-flow graph validation & per-pool traversal ────────────────

    /// <summary>Returns the exact pins of catalog <c>sub_flow</c> stages on <paramref name="file"/> (excludes offered-only <c>next_flow</c> and ranged edges).</summary>
    public static IReadOnlyDictionary<string, FlowSemVer> EffectiveStartedPinsOf(BrainFlowFile file)
    {
        var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        var pins = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal);
        if (spec is not null)
            foreach (var stage in spec.Stages)
                if (stage.SubFlow is { } sub && BrainFlowSubflows.PinOf(file, spec, sub.WorkflowId) is { } pin)
                    pins[sub.WorkflowId] = pin;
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
        var catalogSubFlowIds = new HashSet<string>(StringComparer.Ordinal);
        var referencedIds = new HashSet<string>(StringComparer.Ordinal);
        void AddChild(BrainFlowFile child) { if (seenKeys.Add(child.Key)) children.Add(child); }

        // 1. Catalog sub_flow stages: exact pin only (pin & pool existence already validated by BrainFlowSubflows.Check).
        if (parentSpec is not null)
        {
            foreach (var stage in parentSpec.Stages)
            {
                if (stage.SubFlow is not { } sub) continue;
                catalogSubFlowIds.Add(sub.WorkflowId);
                referencedIds.Add(sub.WorkflowId);
                var pin = BrainFlowSubflows.PinOf(parent, parentSpec, sub.WorkflowId)!.Value;
                AddChild(poolByKey[$"{sub.WorkflowId}@{pin}"]);
            }
        }

        // 2. Every other started child (coded children and refusalRoutes): traverse ALL versions in the pool matching the range,
        //    regardless of lock.json. Validate any declared lock entry so inconsistent locks still report a graph error.
        var refusalFlows = BrainFlowValidator.RefusalFlowsOf(parent);
        foreach (var childId in refusalFlows) referencedIds.Add(childId);

        foreach (var (childId, range) in parent.Subflows)
        {
            if (catalogSubFlowIds.Contains(childId)) continue;
            if (BrainFlowSubflows.IsOnlyOffered(parent, parentSpec, childId)) { referencedIds.Add(childId); continue; }
            if (parentSpec is not null && !refusalFlows.Contains(childId))
                throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): requires.flows names '{childId}', which is neither started nor offered.");
            referencedIds.Add(childId);

            if (parent.Calls.TryGetValue(childId, out var pinned))
            {
                if (!range.Matches(pinned))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): lock pin '{childId}@{pinned}' does not match declared range '{range}'.");
                if (!poolByKey.ContainsKey($"{childId}@{pinned}"))
                    throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): pinned child '{childId}@{pinned}' is not available in this pool.");
            }

            var matching = poolById[childId].Where(c => range.Matches(c.Version)).OrderBy(c => c.Version).ToList();
            if (matching.Count == 0 && !refusalFlows.Contains(childId))
                throw new MissingChildFlowException($"{parent.Key} (pool '{pool.ToWire()}'): no version of '{childId}' matching '{range}' in this pool.");
            foreach (var child in matching) AddChild(child);
        }

        // 3. Reject stray lock.json pins for flows neither started nor offered.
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
                poolResults.Add(new PoolResult(pool, sc, su, startedFlows));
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
    /// (b) V is in the baseline, byte-identical, with the same prompts and catalog <c>sub_flow</c> pins;
    /// (c) every baseline version of that flow still exists byte-identical with the same prompts and pins;
    /// (d) for every flow V can start transitively (exact pins for catalog <c>sub_flow</c>, all matching
    ///     versions in pool for ranged children), its enabled state matches the baseline and (c) and (e) hold;
    /// (e) if versions were added to the flow (or a transitively started flow), every baseline version of that flow
    ///     is directly startable (not <c>only_for_flows</c>) and all baseline versions share an identical pool set;
    /// and V is not listed in <paramref name="newlyAdmitted"/>.
    /// </summary>
    public static IReadOnlyList<string> BaselineBlockingReasons(
        FlowResult result,
        RepoSnapshot head,
        RepoSnapshot baseline,
        IReadOnlySet<string>? newlyAdmitted = null)
    {
        var reasons = new List<string>();
        var flowId = result.FlowId;
        var key = $"{flowId}@{result.Version}";

        if (newlyAdmitted?.Contains(key) == true)
            reasons.Add($"version {result.Version} was newly admitted");

        // (a) Flow was enabled in baseline.
        if (!baseline.ByFlowId.Contains(flowId)) reasons.Add($"flow '{flowId}' was absent in baseline");
        else if (!baseline.IsEnabled(flowId)) reasons.Add($"flow '{flowId}' was not enabled in baseline");

        // (b) V is in baseline, byte-identical, with the same prompts and effective sub_flow pins.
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
