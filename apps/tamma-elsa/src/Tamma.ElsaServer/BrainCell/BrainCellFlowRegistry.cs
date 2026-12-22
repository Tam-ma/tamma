using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Which flows a client may start, and in which pool. A coded flow follows the lists in code. Every other flow
/// follows its own signed file (<see cref="BrainFlowKeys.Pools"/>): nothing here has to know its id.
/// </summary>
public static class BrainCellFlowRegistry
{
    private static readonly HashSet<string> s_canonicalRoleWireNames =
        BrainRoles.Canonical.Select(r => r.ToWire()).ToHashSet(StringComparer.Ordinal);

    /// <summary>A root whose rules are in code, whatever a store file under its id says.</summary>
    public static bool IsCodedRoot(string id) => ElsaBrainCellBridgeService.RootWorkflows.ContainsKey(id);

    /// <summary>Only the fan-out of a coded flow starts it.</summary>
    public static bool IsCodedChildOnly(string id) => ElsaBrainCellBridgeService.ChildWorkflows.ContainsKey(id) && !IsCodedRoot(id);

    /// <summary>A flow that is not coded: <see cref="CatalogFlowPolicy"/> runs it, and its file has its rules.</summary>
    public static bool IsCatalogFlow(string id) => CatalogFlowPolicy.IsFlowId(id) && !IsCodedRoot(id) && !IsCodedChildOnly(id);

    public static bool CodedRootRunsIn(string id, CellPool pool)
        => IsCodedRoot(id) && (pool == CellPool.Desktop || !ElsaBrainCellBridgeService.DesktopOnlyRoots.Contains(id));

    /// <summary>
    /// False when no client may start <paramref name="id"/> in this pool. For a catalog flow the newest version
    /// decides, so a version that leaves a pool closes the flow there. True also when the cell cannot tell yet (no
    /// flows, or no version it can read): then there is no version to start, and the start says why.
    /// </summary>
    public static bool MayStart(BrainFlowSet? flows, string id, CellPool pool)
    {
        if (!IsCatalogFlow(id)) return CodedRootRunsIn(id, pool);
        if (flows is null or { Files.Count: 0 }) return true;
        return flows.Index.FlowIds.Contains(id) && !flows.ClosedHere.Contains(id)
               && flows.VersionsOf(id).FirstOrDefault()?.RunsIn(pool) != false;
    }

    /// <summary>
    /// A flow of the Desktop pool only: it needs a Desktop thread's run context and protocol v2 or later.
    /// </summary>
    /// <param name="file">The version, for a catalog flow.</param>
    public static bool IsDesktopOnly(string id, BrainFlowFile? file)
        => IsCatalogFlow(id) ? file is not null && !file.RunsIn(CellPool.Saas) : ElsaBrainCellBridgeService.DesktopOnlyRoots.Contains(id);

    /// <summary>
    /// The definitions a run of this cell can be on, whatever the pools of their newest version. A flow never
    /// leaves the index, so this covers the runs on its older versions too.
    /// </summary>
    public static List<string> RunDefinitionIds(BrainFlowSet? flows)
        => ElsaBrainCellBridgeService.RootWorkflows.Values.Concat(ElsaBrainCellBridgeService.ChildWorkflows.Values)
            .Concat(flows?.Index.FlowIds ?? new HashSet<string>())
            .Distinct(StringComparer.Ordinal).ToList();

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
}
