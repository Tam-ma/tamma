using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Deserialized representation of <c>schemas/flow-catalog.v1.json</c> (Epic D15 Wave 1).
/// Single source of truth for the 120 catalog jobs, the 15 canonical roles, pool routing
/// (<c>Desktop</c> / <c>Saas</c> / <c>Both</c>), <c>full_id</c>s, and per-tier AI role maps.
/// </summary>
public sealed class FlowCatalogDocument
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; init; }
    [JsonPropertyName("canonical_roles")] public List<string> CanonicalRoles { get; init; } = new();
    [JsonPropertyName("terminal_ends")] public List<string> TerminalEnds { get; init; } = new();
    [JsonPropertyName("jobs")] public List<FlowCatalogJob> Jobs { get; init; } = new();
}

/// <summary>One job entry in <c>schemas/flow-catalog.v1.json</c>.</summary>
public sealed class FlowCatalogJob
{
    [JsonPropertyName("job_id")] public required string JobId { get; init; }
    [JsonPropertyName("area")] public required string Area { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("local_id")] public string? LocalId { get; init; }
    [JsonPropertyName("lite_id")] public string? LiteId { get; init; }
    [JsonPropertyName("full_id")] public required string FullId { get; init; }
    [JsonPropertyName("planned_tiers")] public List<string> PlannedTiers { get; init; } = new();
    [JsonPropertyName("implemented_tiers")] public List<string> ImplementedTiers { get; init; } = new();
    [JsonPropertyName("reach")] public List<string> Reach { get; init; } = new();

    /// <summary><c>"Desktop"</c> | <c>"Saas"</c> | <c>"Both"</c>.</summary>
    [JsonPropertyName("pool")] public required string Pool { get; init; }

    [JsonPropertyName("ai_roles_by_tier")] public Dictionary<string, List<string>> AiRolesByTier { get; init; } = new();

    [JsonIgnore] public bool IsDesktopOnly => string.Equals(Pool, "Desktop", StringComparison.Ordinal);
    [JsonIgnore] public bool IsSaasOnly => string.Equals(Pool, "Saas", StringComparison.Ordinal);
    [JsonIgnore] public bool RunsInBothPools => string.Equals(Pool, "Both", StringComparison.Ordinal);

    /// <summary>True when a cell in <paramref name="pool"/> is allowed to execute this job's Full flow.</summary>
    public bool AllowsPool(CellPool pool) => Pool switch
    {
        "Desktop" => pool == CellPool.Desktop,
        "Saas" => pool == CellPool.Saas,
        "Both" => true,
        _ => false,
    };

    /// <summary>The canonical AI roles declared for the <c>full</c> tier of this job.</summary>
    public IReadOnlyList<string> FullTierRoles
        => AiRolesByTier.TryGetValue("full", out var roles) ? roles : Array.Empty<string>();
}

/// <summary>
/// Registry of every Brain cell root workflow, backed by the checked-in
/// <c>schemas/flow-catalog.v1.json</c> (all 120 jobs, 15 canonical roles, pool enforcement)
/// while preserving 100% compatibility with the 7 legacy specialized flows.
///
/// <para>As Waves 2–6 catalog flows land in <c>Tam-ma/flows/brain/&lt;full_id&gt;/1.0.0.json</c>
/// and are published to the flow store, any cell serves them in their declared pool with zero
/// further hardcoded whitelists.</para>
/// </summary>
public sealed class BrainCellFlowRegistry
{
    public const string EmbeddedResourceName = "flow-catalog.v1.json";

    private static readonly HashSet<string> s_canonicalRoleWireNames =
        BrainRoles.Canonical.Select(r => r.ToWire()).ToHashSet(StringComparer.Ordinal);

    private static readonly Lazy<BrainCellFlowRegistry> s_default = new(LoadEmbedded);

    private readonly Dictionary<string, FlowCatalogJob> _jobsByFullId;
    private readonly HashSet<string> _legacyRoots;
    private readonly IReadOnlyList<string> _allRootDefinitionIds;

    /// <summary>Process-wide singleton loaded from the embedded <c>schemas/flow-catalog.v1.json</c>.</summary>
    public static BrainCellFlowRegistry Default => s_default.Value;

    public FlowCatalogDocument Catalog { get; }
    public IReadOnlyList<string> CanonicalRoles => Catalog.CanonicalRoles;
    public IReadOnlyDictionary<string, FlowCatalogJob> JobsByFullId => _jobsByFullId;
    public IReadOnlyList<string> AllRootDefinitionIds => _allRootDefinitionIds;

    public BrainCellFlowRegistry(FlowCatalogDocument catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ValidateCatalog(catalog);

        Catalog = catalog;
        _jobsByFullId = catalog.Jobs.ToDictionary(j => j.FullId, StringComparer.Ordinal);
        _legacyRoots = ElsaBrainCellBridgeService.RootWorkflows.Keys.ToHashSet(StringComparer.Ordinal);
        _allRootDefinitionIds = ElsaBrainCellBridgeService.RootWorkflows.Values
            .Concat(catalog.Jobs.Select(j => j.FullId))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public static BrainCellFlowRegistry LoadFromJson(string json)
    {
        var doc = JsonSerializer.Deserialize<FlowCatalogDocument>(json)
                  ?? throw new InvalidDataException("flow-catalog.v1.json deserialized to null.");
        return new BrainCellFlowRegistry(doc);
    }

    private static BrainCellFlowRegistry LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName)
                           ?? throw new InvalidOperationException(
                               $"Embedded resource '{EmbeddedResourceName}' is missing from {Assembly.GetExecutingAssembly().GetName().Name}.");
        using var reader = new StreamReader(stream);
        return LoadFromJson(reader.ReadToEnd());
    }

    /// <summary>
    /// True when <paramref name="workflowId"/> is a known root workflow: either one of the 7
    /// legacy specialized roots or one of the 120 catalog <c>full_id</c>s. Child-only workflows
    /// (such as <c>desktop-subtask</c>) and unknown ids return false.
    /// </summary>
    public bool IsRegisteredRoot(string workflowId)
        => !string.IsNullOrWhiteSpace(workflowId)
           && (_legacyRoots.Contains(workflowId) || _jobsByFullId.ContainsKey(workflowId));

    /// <summary>
    /// True when <paramref name="workflowId"/> is a registered root AND either a legacy root or
    /// currently present in <paramref name="flowStore"/>.
    /// </summary>
    public bool IsAvailableInStore(string workflowId, BrainFlowStoreState? flowStore)
        => IsRegisteredRoot(workflowId)
           && (_legacyRoots.Contains(workflowId)
               || flowStore?.Active?.Index.FlowIds.Contains(workflowId) == true);

    /// <summary>
    /// Enforces pool residency from <c>schemas/flow-catalog.v1.json</c> (fail closed):
    /// <c>Desktop</c> flows are refused in <see cref="CellPool.Saas"/>, <c>Saas</c> flows are
    /// refused in <see cref="CellPool.Desktop"/>, and <c>Both</c> flows run in either pool.
    /// </summary>
    public bool IsAllowedInPool(string workflowId, CellPool pool)
    {
        if (!IsRegisteredRoot(workflowId)) return false;
        if (_jobsByFullId.TryGetValue(workflowId, out var job))
            return job.AllowsPool(pool);
        return !ElsaBrainCellBridgeService.DesktopOnlyRoots.Contains(workflowId) || pool == CellPool.Desktop;
    }

    /// <summary>
    /// True when <paramref name="workflowId"/> is restricted to the <see cref="CellPool.Desktop"/>
    /// pool (and therefore requires a Desktop thread <c>run_context</c> and protocol v2+).
    /// </summary>
    public bool IsDesktopOnly(string workflowId)
        => ElsaBrainCellBridgeService.DesktopOnlyRoots.Contains(workflowId)
           || (_jobsByFullId.TryGetValue(workflowId, out var job) && job.IsDesktopOnly);

    /// <summary>
    /// True when <paramref name="workflowId"/> keeps the user's request and free-text wait answers
    /// on the device (never persisted on the cell).
    /// </summary>
    public bool IsRequestOnDevice(string workflowId)
        => ElsaBrainCellBridgeService.RequestOnDeviceRoots.Contains(workflowId);

    /// <summary>Looks up the catalog job entry for a <c>full_id</c>, or null if none exists.</summary>
    public FlowCatalogJob? GetCatalogEntry(string workflowId)
        => !string.IsNullOrWhiteSpace(workflowId) && _jobsByFullId.TryGetValue(workflowId, out var job)
            ? job
            : null;

    /// <summary>True for the 7 legacy specialized flows handled by dedicated C# policies.</summary>
    public bool IsLegacySpecializedFlow(string workflowId)
        => !string.IsNullOrWhiteSpace(workflowId) && _legacyRoots.Contains(workflowId);

    /// <summary>
    /// True for any registered catalog flow outside the 7 legacy specialized flows (executed by
    /// <see cref="CatalogFlowPolicy"/>).
    /// </summary>
    public bool IsCatalogDeclarativeFlow(string workflowId)
        => !string.IsNullOrWhiteSpace(workflowId)
           && _jobsByFullId.ContainsKey(workflowId)
           && !_legacyRoots.Contains(workflowId);

    /// <summary>True when <paramref name="roleWire"/> is one of the 15 canonical roles (never legacy).</summary>
    public static bool IsCanonicalRole(string? roleWire)
        => !string.IsNullOrWhiteSpace(roleWire) && s_canonicalRoleWireNames.Contains(roleWire.Trim());

    /// <summary>Parses a canonical role wire name; rejects legacy roles (<c>planner</c>, <c>implementer</c>, <c>repairer</c>, <c>triager</c>).</summary>
    public static bool TryParseCanonicalRole(string? roleWire, out BrainRole role)
    {
        if (IsCanonicalRole(roleWire) && BrainRoles.TryParseWire(roleWire, out role))
            return true;
        role = default;
        return false;
    }

    private static void ValidateCatalog(FlowCatalogDocument catalog)
    {
        if (catalog.SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported flow-catalog schema_version: {catalog.SchemaVersion}");
        if (catalog.CanonicalRoles.Count != BrainRoles.Canonical.Count
            || !catalog.CanonicalRoles.All(IsCanonicalRole)
            || catalog.CanonicalRoles.Distinct(StringComparer.Ordinal).Count() != BrainRoles.Canonical.Count)
            throw new InvalidDataException("flow-catalog.v1.json canonical_roles must match the 15 canonical BrainRoles.");
        if (catalog.Jobs.Count == 0)
            throw new InvalidDataException("flow-catalog.v1.json must contain at least one job.");

        var seenFullIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in catalog.Jobs)
        {
            if (string.IsNullOrWhiteSpace(job.FullId))
                throw new InvalidDataException($"Catalog job '{job.JobId}' is missing full_id.");
            if (!seenFullIds.Add(job.FullId))
                throw new InvalidDataException($"Duplicate catalog full_id '{job.FullId}'.");
            if (job.Pool is not ("Desktop" or "Saas" or "Both"))
                throw new InvalidDataException($"Catalog job '{job.FullId}' has invalid pool '{job.Pool}'.");
            foreach (var (tier, roles) in job.AiRolesByTier)
            {
                foreach (var r in roles)
                {
                    if (!IsCanonicalRole(r))
                        throw new InvalidDataException(
                            $"Catalog job '{job.FullId}' tier '{tier}' references non-canonical role '{r}'.");
                }
            }
        }
    }
}
