using System.Text.Json.Serialization;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// What a cell release ships: its version, its engine API version, the bridge protocol versions
/// it speaks, and every Brain flow version it carries. Served at <c>GET /internal/brain/v1/manifest</c>
/// checked in as <c>flows/brain/release-manifest.json</c>, so a release can be checked against the runs
/// pinned in a pool before it rolls out or back.
/// </summary>
public sealed record BrainReleaseManifest
{
    public const int CurrentManifestVersion = 1;

    [JsonPropertyName("manifest_version")] public int ManifestVersion { get; init; } = CurrentManifestVersion;
    [JsonPropertyName("cell_version")] public required string CellVersion { get; init; }
    [JsonPropertyName("engine_version")] public required int EngineVersion { get; init; }
    [JsonPropertyName("protocol_versions")] public required IReadOnlyList<string> ProtocolVersions { get; init; }
    [JsonPropertyName("flows")] public required IReadOnlyList<ManifestFlow> Flows { get; init; }

    public sealed record ManifestFlow
    {
        [JsonPropertyName("flow_id")] public required string FlowId { get; init; }
        [JsonPropertyName("version")] public required string Version { get; init; }
        [JsonPropertyName("requires_engine")] public required int RequiresEngine { get; init; }
        [JsonPropertyName("pools")] public required IReadOnlyList<string> Pools { get; init; }
        [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    }

    /// <summary>The manifest of this build (every embedded flow version, whatever the pool).</summary>
    public static BrainReleaseManifest For(string cellVersion, IEnumerable<BrainFlowFile>? flows = null) => new()
    {
        CellVersion = cellVersion,
        EngineVersion = BrainEngine.ApiVersion,
        ProtocolVersions = BrainEngine.ProtocolVersions,
        Flows = (flows ?? BrainFlowCatalog.Embedded).Select(f => new ManifestFlow
        {
            FlowId = f.FlowId,
            Version = f.Version.ToString(),
            RequiresEngine = f.RequiresEngine,
            Pools = f.Pools,
            Sha256 = f.Sha256,
        }).ToList(),
    };

    /// <summary>
    /// The manifest as the checked-in file text (<c>flows/brain/release-manifest.json</c>, written for
    /// <see cref="BrainCellOptions.DefaultPackVersion"/>; a release stamps its own cell version at
    /// <c>GET /internal/brain/v1/manifest</c>).
    /// </summary>
    public string ToFileText()
        => System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    /// <summary>The manifest of the running cell.</summary>
    public static BrainReleaseManifest For(BrainCellOptions options) => For(options.PackVersion);
}
