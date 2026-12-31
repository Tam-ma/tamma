using System.Text.Json.Serialization;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// What a cell runs: its version, its engine API version, the bridge protocol versions it speaks,
/// and every Brain flow version it has. Generated on request at <c>GET /internal/brain/v1/manifest</c>,
/// so a release can be checked against the runs pinned in a pool before it rolls out or back.
/// </summary>
public sealed record BrainReleaseManifest
{
    public const int CurrentManifestVersion = 1;

    [JsonPropertyName("manifest_version")] public int ManifestVersion { get; init; } = CurrentManifestVersion;
    [JsonPropertyName("cell_version")] public required string CellVersion { get; init; }
    [JsonPropertyName("engine_version")] public required int EngineVersion { get; init; }
    [JsonPropertyName("protocol_versions")] public required IReadOnlyList<string> ProtocolVersions { get; init; }
    /// <summary>The flow set the cell runs; null in a manifest of a folder (the runner's).</summary>
    [JsonPropertyName("flow_store"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ManifestStore? FlowStore { get; init; }
    [JsonPropertyName("flows")] public required IReadOnlyList<ManifestFlow> Flows { get; init; }

    public sealed record ManifestStore
    {
        [JsonPropertyName("channel")] public required string Channel { get; init; }
        /// <summary>The number of the index in use; null while the cell has none.</summary>
        [JsonPropertyName("seq")] public required long? Seq { get; init; }
        [JsonPropertyName("commit")] public required string? Commit { get; init; }
        [JsonPropertyName("checked_at")] public required DateTimeOffset? CheckedAt { get; init; }
        /// <summary>Why the last check was refused (<see cref="BrainFlowReasons"/>); null when it passed.</summary>
        [JsonPropertyName("last_failure")] public required string? LastFailure { get; init; }
        /// <summary>The version whose file the store doesn't have as its index says, as <c>flow@version</c>. The set before stays in use.</summary>
        [JsonPropertyName("last_failure_flow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastFailureFlow { get; init; }
        /// <summary>The versions of the index in use that no run gets because of a flow they name, or one that names them.</summary>
        [JsonPropertyName("left_out")] public IReadOnlyList<ManifestLeftOut> LeftOut { get; init; } = Array.Empty<ManifestLeftOut>();
    }

    public sealed record ManifestLeftOut
    {
        [JsonPropertyName("flow_id")] public required string FlowId { get; init; }
        [JsonPropertyName("version")] public required string Version { get; init; }
        /// <summary>A rule of <see cref="BrainFlowValidator"/>.</summary>
        [JsonPropertyName("reason")] public required string Reason { get; init; }
        /// <summary>The versions and engines, when the reason is an engine. Other details quote the definition, so they are left out.</summary>
        [JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Detail { get; init; }
    }

    public sealed record ManifestFlow
    {
        [JsonPropertyName("flow_id")] public required string FlowId { get; init; }
        [JsonPropertyName("version")] public required string Version { get; init; }
        [JsonPropertyName("requires_engine")] public required int RequiresEngine { get; init; }
        [JsonPropertyName("pools")] public required IReadOnlyList<string> Pools { get; init; }
        [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
        /// <summary>The sub-flows it starts, each with its version range.</summary>
        [JsonPropertyName("calls")] public required IReadOnlyDictionary<string, string> Calls { get; init; }
        /// <summary>The flow versions here that start it (<c>id@version</c>).</summary>
        [JsonPropertyName("called_by")] public required IReadOnlyList<string> CalledBy { get; init; }
    }

    /// <summary>The manifest of <paramref name="files"/>.</summary>
    public static BrainReleaseManifest For(string cellVersion, IReadOnlyList<BrainFlowFile> files)
    {
        return new BrainReleaseManifest
        {
            CellVersion = cellVersion,
            EngineVersion = BrainEngine.ApiVersion,
            ProtocolVersions = BrainEngine.ProtocolVersions,
            Flows = files.Select(f => new ManifestFlow
            {
                FlowId = f.FlowId,
                Version = f.Version.ToString(),
                RequiresEngine = f.RequiresEngine,
                Pools = f.Pools,
                Sha256 = f.Sha256,
                Calls = f.Subflows.Where(kv => !BrainFlowSubflows.IsOnlyOffered(f, kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.ToString()),
                CalledBy = files.Where(o => !BrainFlowSubflows.IsOnlyOffered(o, f.FlowId)).Where(o => BrainFlowSubflows.PinOf(o, f.FlowId) is { } pin
                        ? pin == f.Version
                        : o.Subflows.TryGetValue(f.FlowId, out var range) && range.Matches(f.Version))
                    .Select(o => o.Key).ToList(),
            }).ToList(),
        };
    }

    /// <summary>The manifest of the running cell.</summary>
    public static BrainReleaseManifest For(BrainCellOptions options, BrainFlowStoreState store)
        => For(options.PackVersion, store.Active?.Files ?? Array.Empty<BrainFlowFile>()) with { FlowStore = StoreOf(store) };

    /// <summary>Which flow set the cell runs, and how the last check of the store went.</summary>
    public static ManifestStore StoreOf(BrainFlowStoreState store)
    {
        var (active, last) = (store.Active, store.Last);
        return new ManifestStore
        {
            Channel = store.Channel,
            Seq = active?.Index.Seq,
            Commit = active?.Index.Commit,
            CheckedAt = last?.At,
            LastFailure = last?.Failure,
            LastFailureFlow = last?.Flow,
            LeftOut = (active?.LeftOut ?? Array.Empty<BrainFlowSubflows.RefusedFlow>()).SelectMany(r => r.Problems.Select(p => new ManifestLeftOut
            {
                FlowId = r.File.FlowId, Version = r.File.Version.ToString(), Reason = p.Rule, Detail = BrainFlowSubflows.ShownDetailOf(p),
            })).Distinct().ToList(),
        };
    }

    /// <summary>The manifest as indented JSON text.</summary>
    public string ToFileText()
        => System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
}
