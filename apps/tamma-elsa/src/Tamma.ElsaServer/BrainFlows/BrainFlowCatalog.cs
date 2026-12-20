using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// Keys Tamma adds to an Elsa definition's <c>customProperties</c>. In a file, <see cref="FlowVersion"/> and
/// <see cref="Pools"/> live there; the engine requirement and sub-flow pins live in the file's top-level
/// <c>requires</c> object (<c>{"engine": "&gt;=1", "flows": {"desktop-subtask": "^1.0.0"}}</c>). The seeder
/// copies all four onto the definition rows it writes, where the bridge reads them.
/// </summary>
public static class BrainFlowKeys
{
    /// <summary>The file's semver: <c>major.minor.patch</c>.</summary>
    public const string FlowVersion = "tamma:flowVersion";
    /// <summary>The lowest cell engine API version that can run it (<see cref="BrainEngine.ApiVersion"/>).</summary>
    public const string RequiresEngine = "tamma:requiresEngine";
    /// <summary>Sub-flows it starts, each pinned to a compatible range: <c>{ "desktop-subtask": "^1.0.0" }</c>.</summary>
    public const string Subflows = "tamma:subflows";
    /// <summary>Pools whose cells load it: <c>["desktop"]</c> or <c>["desktop", "saas"]</c>.</summary>
    public const string Pools = "tamma:pools";
    /// <summary>Stamped on definition rows only: the SHA-256 of the file a row was seeded from.</summary>
    public const string FileSha256 = "tamma:fileSha256";
    /// <summary>
    /// Stamped on definition rows only: the id of the row the seeder wrote. A Studio edit is a copy
    /// under a new id that keeps the stamps, so a copy never passes for the seeded row.
    /// </summary>
    public const string SeededRowId = "tamma:seededRowId";
}

/// <summary>One published Brain flow version: an Elsa 3 definition file with its Tamma metadata.</summary>
public sealed record BrainFlowFile
{
    public required string FlowId { get; init; }
    public required FlowSemVer Version { get; init; }
    public required int RequiresEngine { get; init; }
    public required IReadOnlyDictionary<string, FlowVersionRange> Subflows { get; init; }
    public required IReadOnlyList<string> Pools { get; init; }
    /// <summary>Elsa's integer <c>version</c> field in the file (its place in the flow's history, 1-based).</summary>
    public required int ElsaVersion { get; init; }
    /// <summary>The file text, line endings normalized to <c>\n</c>.</summary>
    public required string Json { get; init; }
    /// <summary>Relative path: <c>&lt;flowId&gt;/&lt;version&gt;.json</c>.</summary>
    public required string Path { get; init; }
    /// <summary>SHA-256 of <see cref="Json"/> (lower-case hex).</summary>
    public required string Sha256 { get; init; }

    /// <summary><c>flowId@major.minor.patch</c>.</summary>
    public string Key => $"{FlowId}@{Version}";

    public bool RunsIn(CellPool pool) => Pools.Contains(pool.ToWire(), StringComparer.Ordinal);
}

/// <summary>
/// The Brain flow definition files (<c>apps/tamma-elsa/flows/brain/definitions/&lt;id&gt;/&lt;semver&gt;.json</c>),
/// embedded in the cell. They are the source of truth for every workflow a Brain cell runs over the
/// bridge: published versions are immutable, the cell seeds every one, and a run stays on the
/// version it started on.
/// </summary>
public static class BrainFlowCatalog
{
    public const string ResourcePrefix = "brainflows/";

    private static readonly Lazy<IReadOnlyList<BrainFlowFile>> s_embedded = new(LoadEmbedded);

    /// <summary>Every embedded flow version, by flow id then version.</summary>
    public static IReadOnlyList<BrainFlowFile> Embedded => s_embedded.Value;

    /// <summary>The embedded versions of one flow, oldest first.</summary>
    public static IReadOnlyList<BrainFlowFile> VersionsOf(string flowId)
        => Embedded.Where(f => f.FlowId == flowId).ToList();

    /// <summary>The highest embedded version of a flow.</summary>
    public static BrainFlowFile Latest(string flowId)
        => VersionsOf(flowId).LastOrDefault()
           ?? throw new InvalidOperationException($"No Brain flow definition file for '{flowId}'");

    /// <summary>Flow ids a cell in <paramref name="pool"/> loads, in a stable order.</summary>
    public static IReadOnlyList<string> FlowIdsFor(CellPool pool)
        => Embedded.Where(f => f.RunsIn(pool)).Select(f => f.FlowId).Distinct().ToList();

    /// <summary>Reads every <c>&lt;id&gt;/&lt;semver&gt;.json</c> under <paramref name="definitionsDir"/>.</summary>
    public static IReadOnlyList<BrainFlowFile> LoadDirectory(string definitionsDir)
        => Sort(Directory.GetFiles(definitionsDir, "*.json", SearchOption.AllDirectories)
            .Select(p => Parse(File.ReadAllText(p), System.IO.Path.GetRelativePath(definitionsDir, p)))
            .ToList());

    /// <summary>Reads one definition file. <paramref name="path"/> (<c>&lt;id&gt;/&lt;semver&gt;.json</c>) is checked when given.</summary>
    public static BrainFlowFile Parse(string json, string? path = null)
    {
        var text = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        var root = JsonNode.Parse(text) as JsonObject
                   ?? throw new FormatException($"{path}: not a JSON object");
        var flowId = root["definitionId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(flowId))
            throw new FormatException($"{path}: missing definitionId");
        var props = root["customProperties"] as JsonObject
                    ?? throw new FormatException($"{path}: missing customProperties");
        if (!FlowSemVer.TryParse(props[BrainFlowKeys.FlowVersion]?.GetValue<string>(), out var version))
            throw new FormatException($"{path}: customProperties.{BrainFlowKeys.FlowVersion} must be major.minor.patch");
        var requiresNode = root["requires"] as JsonObject
                           ?? throw new FormatException($"{path}: missing requires");
        var engineText = requiresNode["engine"] is JsonValue ev0 && ev0.TryGetValue<string>(out var et) ? et : null;
        var requires = ParseEngineRequirement(engineText);
        if (requires < 1)
            throw new FormatException($"{path}: requires.engine must be \">=N\" with N at least 1");
        var subflows = new Dictionary<string, FlowVersionRange>(StringComparer.Ordinal);
        if (requiresNode["flows"] is JsonObject subs)
        {
            foreach (var (id, value) in subs)
            {
                if (!FlowVersionRange.TryParse(value?.GetValue<string>(), out var range))
                    throw new FormatException($"{path}: requires.flows '{id}' has no valid version range");
                subflows[id] = range;
            }
        }
        else if (requiresNode["flows"] is not null)
            throw new FormatException($"{path}: requires.flows must be an object of flow id → version range");
        var pools = (props[BrainFlowKeys.Pools] as JsonArray)?.Select(p => p?.GetValue<string>() ?? string.Empty).ToList() ?? new List<string>();
        if (pools.Count == 0 || pools.Any(p => !CellPoolNames.TryParse(p, out _)))
            throw new FormatException($"{path}: customProperties.{BrainFlowKeys.Pools} must list desktop and/or saas");
        var elsaVersion = root["version"] is JsonValue v && v.TryGetValue<int>(out var ev) ? ev : 0;
        if (elsaVersion < 1)
            throw new FormatException($"{path}: version must be a whole number of at least 1");

        var expectedPath = $"{flowId}/{version}.json";
        if (path is not null && !string.Equals(path.Replace('\\', '/'), expectedPath, StringComparison.Ordinal))
            throw new FormatException($"{path}: a file for {flowId}@{version} must be named {expectedPath}");

        return new BrainFlowFile
        {
            FlowId = flowId,
            Version = version,
            RequiresEngine = requires,
            Subflows = subflows,
            Pools = pools,
            ElsaVersion = elsaVersion,
            Json = text,
            Path = expectedPath,
            Sha256 = Sha256Of(text),
        };
    }

    /// <summary>
    /// The lowest engine that meets a <c>requires.engine</c> value (<c>"&gt;=N"</c> or <c>"&gt;=N.M"</c>), or 0 when
    /// it is not one. Engines are whole numbers and a missing part counts as 0: 1 meets <c>&gt;=1.0</c>, and
    /// <c>&gt;=1.1</c> needs 2.
    /// </summary>
    public static int ParseEngineRequirement(string? text)
    {
        if (text is null || !text.StartsWith(">=", StringComparison.Ordinal)) return 0;
        var parts = new List<int>();
        foreach (var part in text[2..].Split('.'))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) return 0;
            parts.Add(n);
        }
        return parts.Skip(1).Any(p => p > 0) && parts[0] < int.MaxValue ? parts[0] + 1 : parts[0];
    }

    public static string Sha256Of(string text)
        => Sha256Of(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal)));

    public static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Bytes as text that encodes back to the same bytes; throws <see cref="ArgumentException"/> when they are not UTF-8.</summary>
    public static string DecodeUtf8(byte[] bytes) => new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);

    private static IReadOnlyList<BrainFlowFile> Sort(List<BrainFlowFile> files)
        => files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();

    private static IReadOnlyList<BrainFlowFile> LoadEmbedded()
    {
        var assembly = typeof(BrainFlowCatalog).Assembly;
        var files = new List<BrainFlowFile>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var normalized = name.Replace('\\', '/');
            if (!normalized.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            files.Add(Parse(reader.ReadToEnd(), normalized[ResourcePrefix.Length..]));
        }
        return Sort(files);
    }
}
