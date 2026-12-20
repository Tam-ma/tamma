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
    /// <summary>The flow store this cell was told to read; null when it was not.</summary>
    [JsonPropertyName("flow_store"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ManifestStore? FlowStore { get; init; }
    [JsonPropertyName("flows")] public required IReadOnlyList<ManifestFlow> Flows { get; init; }

    public sealed record ManifestStore
    {
        [JsonPropertyName("channel")] public required string Channel { get; init; }
        /// <summary>The index in use; null while the cell has none, or runs on the embedded files.</summary>
        [JsonPropertyName("seq")] public required long? Seq { get; init; }
        [JsonPropertyName("commit")] public required string? Commit { get; init; }
        [JsonPropertyName("checked_at")] public required DateTimeOffset? CheckedAt { get; init; }
        /// <summary>Why the last check was refused (<see cref="BrainFlowReasons"/>); null when it passed.</summary>
        [JsonPropertyName("last_failure")] public required string? LastFailure { get; init; }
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

    /// <summary>The manifest of <paramref name="flows"/>, or of every flow version embedded in this build.</summary>
    public static BrainReleaseManifest For(string cellVersion, IEnumerable<BrainFlowFile>? flows = null)
    {
        var files = (flows ?? BrainFlowCatalog.Embedded).ToList();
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
                Calls = f.Subflows.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()),
                CalledBy = files.Where(o => o.Subflows.TryGetValue(f.FlowId, out var range) && range.Matches(f.Version))
                    .Select(o => o.Key).ToList(),
            }).ToList(),
        };
    }

    /// <summary>The manifest of the running cell.</summary>
    public static BrainReleaseManifest For(BrainCellOptions options, BrainFlowStoreState? store = null)
        => store is not { StoreChosen: true }
            ? For(options.PackVersion)
            : For(options.PackVersion, store.UseStore ? store.Active?.Files ?? Array.Empty<BrainFlowFile>() : null) with
            {
                FlowStore = new ManifestStore
                {
                    Channel = store.Channel,
                    Seq = store.Active?.Index.Seq,
                    Commit = store.Active?.Index.Commit,
                    CheckedAt = store.Last?.At,
                    LastFailure = store.Last?.Failure,
                },
            };

    /// <summary>The manifest as indented JSON text.</summary>
    public string ToFileText()
        => System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
}
