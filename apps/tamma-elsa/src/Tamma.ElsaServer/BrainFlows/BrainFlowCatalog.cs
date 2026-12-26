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
    /// <summary>
    /// What a flow that others may start says about itself: <c>inputs</c> (name, meaning, required) and
    /// <c>outputs</c> (name, meaning, codes). Without it no <c>sub_flow</c> may name the flow.
    /// </summary>
    public const string Subflow = "tamma:subflow";
    /// <summary>Pools whose cells load it: <c>["desktop"]</c> or <c>["desktop", "saas"]</c>.</summary>
    public const string Pools = "tamma:pools";
    /// <summary>Declarative catalog flow specification (<see cref="CatalogFlowSpec"/> JSON) editable in Studio.</summary>
    public const string CatalogSpec = "tamma:catalogSpec";
    /// <summary>Optional Flowchart execution mode (<c>"TokenBased"</c> or <c>"CounterBased"</c>) declared in a flow file's <c>customProperties</c>.</summary>
    public const string FlowchartExecutionMode = "Flowchart:ExecutionMode";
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
    /// <summary>The exact version of each child that <c>sub_flow</c> starts, as the store's index (or a lock file) pins it.</summary>
    public IReadOnlyDictionary<string, FlowSemVer> Calls { get; init; } = new Dictionary<string, FlowSemVer>();
    public required IReadOnlyList<string> Pools { get; init; }
    /// <summary>It carries <see cref="BrainFlowKeys.Subflow"/>: other flows start it, a client does not.</summary>
    public bool OnlyForFlows { get; init; }
    /// <summary>Elsa's integer <c>version</c> field in the file (its place in the flow's history, 1-based).</summary>
    public required int ElsaVersion { get; init; }
    /// <summary>The file text, line endings normalized to <c>\n</c>.</summary>
    public required string Json { get; init; }
    /// <summary>Relative path: <c>&lt;flowId&gt;/&lt;version&gt;.json</c>.</summary>
    public required string Path { get; init; }
    /// <summary>SHA-256 of <see cref="Json"/> (lower-case hex).</summary>
    public required string Sha256 { get; init; }
    /// <summary>Optional declarative catalog flow specification from <c>customProperties["tamma:catalogSpec"]</c>.</summary>
    public string? CatalogSpecJson { get; init; }
    /// <summary>Optional Flowchart execution mode from <c>customProperties["Flowchart:ExecutionMode"]</c>.</summary>
    public string? FlowchartExecutionMode { get; init; }

    /// <summary><c>flowId@major.minor.patch</c>.</summary>
    public string Key => $"{FlowId}@{Version}";

    public bool RunsIn(CellPool pool) => Pools.Contains(pool.ToWire(), StringComparer.Ordinal);
}

/// <summary>
/// Reads Brain flow definition files. None ship with the cell: it gets them from the signed flow
/// store (<see cref="Store.BrainFlowStoreReader"/>); tools and tests read a folder.
/// </summary>
public static class BrainFlowCatalog
{
    /// <summary>
    /// Reads every <c>&lt;id&gt;/&lt;semver&gt;.json</c> under <paramref name="definitionsDir"/>. The exact
    /// versions of their children come from <c>../subflows/lock.json</c> when there is one, which is where
    /// the flows repository takes the index's pins from.
    /// </summary>
    public static IReadOnlyList<BrainFlowFile> LoadDirectory(string definitionsDir)
    {
        var lockFile = System.IO.Path.Combine(System.IO.Path.GetFullPath(definitionsDir), "..", "subflows", "lock.json");
        var calls = File.Exists(lockFile) ? JsonNode.Parse(File.ReadAllText(lockFile))?["calls"] as JsonObject : null;
        return Sort(Directory.GetFiles(definitionsDir, "*.json", SearchOption.AllDirectories)
            .Select(p => Parse(File.ReadAllText(p), System.IO.Path.GetRelativePath(definitionsDir, p)))
            .Select(f => f with { Calls = ReadCalls(calls?[$"brain/{f.Path}"]) })
            .ToList());
    }

    /// <inheritdoc cref="BrainFlowIndexEntry.ReadCalls"/>
    internal static IReadOnlyDictionary<string, FlowSemVer> ReadCalls(JsonNode? node) => BrainFlowIndexEntry.ReadCalls(node);

    /// <summary>Reads one definition file. <paramref name="path"/> (<c>&lt;id&gt;/&lt;semver&gt;.json</c>) is checked when given.</summary>
    public static BrainFlowFile Parse(string json, string? path = null)
    {
        var text = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        try { BrainCell.JsonNames.RequireUnique(text); }
        catch (System.Text.Json.JsonException e) { throw new FormatException($"{path}: {e.Message}"); }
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

        string? catalogSpecJson = null;
        if (props.TryGetPropertyValue(BrainFlowKeys.CatalogSpec, out var specNode) && specNode is not null)
        {
            catalogSpecJson = specNode switch
            {
                JsonObject specObj => specObj.ToJsonString(),
                JsonValue specVal when specVal.TryGetValue<string>(out var specStr) => specStr,
                _ => throw new FormatException($"{path}: customProperties.{BrainFlowKeys.CatalogSpec} must be an object or JSON string"),
            };
        }

        string? flowchartExecutionMode = null;
        if (props.TryGetPropertyValue(BrainFlowKeys.FlowchartExecutionMode, out var modeNode) && modeNode is not null)
        {
            if (modeNode is not JsonValue modeVal || !modeVal.TryGetValue<string>(out var modeStr)
                || (!string.Equals(modeStr, "TokenBased", StringComparison.Ordinal)
                    && !string.Equals(modeStr, "CounterBased", StringComparison.Ordinal)))
                throw new FormatException($"{path}: customProperties.{BrainFlowKeys.FlowchartExecutionMode} must be \"TokenBased\" or \"CounterBased\"");
            flowchartExecutionMode = modeStr;
        }

        return new BrainFlowFile
        {
            FlowId = flowId,
            Version = version,
            RequiresEngine = requires,
            Subflows = subflows,
            Pools = pools,
            OnlyForFlows = props[BrainFlowKeys.Subflow] is not null,
            ElsaVersion = elsaVersion,
            Json = text,
            Path = expectedPath,
            Sha256 = Sha256Of(text),
            CatalogSpecJson = catalogSpecJson,
            FlowchartExecutionMode = flowchartExecutionMode,
        };
    }

    /// <inheritdoc cref="BrainFlowIndexEntry.ParseEngineRequirement"/>
    public static int ParseEngineRequirement(string? text) => BrainFlowIndexEntry.ParseEngineRequirement(text);

    public static string Sha256Of(string text)
        => Sha256Of(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal)));

    public static string Sha256Of(byte[] bytes) => StoreText.Sha256Of(bytes);

    /// <inheritdoc cref="StoreText.DecodeUtf8"/>
    public static string DecodeUtf8(byte[] bytes) => StoreText.DecodeUtf8(bytes);

    private static IReadOnlyList<BrainFlowFile> Sort(List<BrainFlowFile> files)
        => files.OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList();

    /// <summary>The custom properties a definition row of <paramref name="file"/> carries.</summary>
    public static IReadOnlyDictionary<string, object> StampsFor(BrainFlowFile file)
    {
        var stamps = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [BrainFlowKeys.FlowVersion] = file.Version.ToString(),
            [BrainFlowKeys.FileSha256] = file.Sha256,
            [BrainFlowKeys.RequiresEngine] = file.RequiresEngine.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (file.Subflows.Count > 0)
            stamps[BrainFlowKeys.Subflows] = JsonSerializer.Serialize(
                file.Subflows.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()));
        if (!string.IsNullOrWhiteSpace(file.CatalogSpecJson))
            stamps[BrainFlowKeys.CatalogSpec] = file.CatalogSpecJson;
        if (!string.IsNullOrWhiteSpace(file.FlowchartExecutionMode))
            stamps[BrainFlowKeys.FlowchartExecutionMode] = file.FlowchartExecutionMode;
        return stamps;
    }
}
