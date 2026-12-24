using System.Collections.Concurrent;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>A verified index with the flow versions this cell can run.</summary>
/// <param name="Files">Verified and valid versions for this cell's pool, by flow, oldest first.</param>
/// <param name="NeedNewerEngine">Versions left out because they need a newer cell engine.</param>
/// <param name="Complete">False for a kept copy that lacks a file the index names: the next check fetches it.</param>
public sealed record BrainFlowSet(
    BrainFlowIndex Index, IReadOnlyList<BrainFlowFile> Files, IReadOnlyList<BrainFlowIndexEntry> NeedNewerEngine, bool Complete)
{
    /// <summary>The hash of every prompt that <see cref="Files"/> name.</summary>
    public IReadOnlyDictionary<string, string> Prompts { get; init; } = new Dictionary<string, string>();

    /// <summary>Verified and valid versions that are not for this cell's pool. They never run here.</summary>
    public IReadOnlyList<BrainFlowFile> OtherPool { get; init; } = Array.Empty<BrainFlowFile>();

    /// <summary>Valid versions that are not in <see cref="Files"/> because of a flow they name, or one that names them.</summary>
    public IReadOnlyList<BrainFlowSubflows.RefusedFlow> LeftOut { get; init; } = Array.Empty<BrainFlowSubflows.RefusedFlow>();

    /// <summary>The flow's newest version leaves out this cell's pool: no new run starts it, also not on an older version.</summary>
    public bool IsClosedHere(string flowId)
        => OtherPool.Any(o => o.FlowId == flowId && VersionsOf(flowId).All(f => f.Version.CompareTo(o.Version) < 0));

    /// <summary>
    /// The newest version that an engine rule left out is only for other flows, and newer than what runs here: the
    /// version before it stays for the flows that start it, and no client gets it.
    /// </summary>
    public bool IsClosedByLeftOut(string flowId)
        => LeftOut.Where(l => l.File.FlowId == flowId && l.Problems.Any(p => BrainFlowSubflows.ShownDetailOf(p) is not null))
               .Select(l => l.File).MaxBy(f => f.Version) is { OnlyForFlows: true } left
           && VersionsOf(flowId).All(f => f.Version.CompareTo(left.Version) < 0);

    /// <summary>The versions of a flow a run may start on, newest first.</summary>
    public IEnumerable<BrainFlowFile> VersionsOf(string flowId)
        => Files.Where(f => f.FlowId == flowId).OrderByDescending(f => f.Version);

    /// <summary>A set of files that did not come from the store (the runner, tests): index 0, nothing signed.</summary>
    internal static BrainFlowSet Local(IReadOnlyList<BrainFlowFile> files)
    {
        var entries = files.Select(f => new BrainFlowIndexEntry(f.FlowId, f.Version, f.Path, f.Sha256, f.Json.Length,
            new Dictionary<string, string?> { ["engine"] = $">={f.RequiresEngine}" })).ToList();
        return new BrainFlowSet(
            new BrainFlowIndex
            {
                Seq = 0,
                Commit = "local",
                PayloadSha256 = string.Empty,
                Envelope = string.Empty,
                Versions = entries,
                FlowIds = files.Select(f => f.FlowId).ToHashSet(StringComparer.Ordinal),
            },
            files.Where(f => f.RequiresEngine <= BrainEngine.ApiVersion).OrderBy(f => f.FlowId, StringComparer.Ordinal).ThenBy(f => f.Version).ToList(),
            entries.Where(e => e.RequiresEngine > BrainEngine.ApiVersion).ToList(), Complete: true);
    }
}

/// <summary>The flows the cell runs on. Starts read it from memory.</summary>
public sealed class BrainFlowStoreState(BrainFlowStoreOptions options)
{
    private volatile BrainFlowSet? _active;
    private volatile Check? _last;
    private readonly ConcurrentDictionary<string, BrainFlowFacts> _facts = new(StringComparer.Ordinal);

    public sealed record Check(DateTimeOffset At, string? Failure);

    public string Channel => options.Channel;

    /// <summary>The set new runs start on; null until one is verified.</summary>
    public BrainFlowSet? Active => _active;
    /// <summary>The last check of the store; null before the first.</summary>
    public Check? Last => _last;

    /// <summary>What the file says about the flow, read once per verified file hash.</summary>
    internal BrainFlowFacts FactsOf(BrainFlowFile file) => _facts.GetOrAdd(file.Sha256, static (_, f) => new BrainFlowFacts(f), file);

    internal void Activate(BrainFlowSet set) => _active = set;
    internal void Record(DateTimeOffset at, string? failure) => _last = new Check(at, failure);

    /// <summary>Why the cell can run no flow at all; null when it has a version to run.</summary>
    public string? Unavailable => _active switch
    {
        null => _last?.Failure ?? BrainFlowReasons.NotChecked,
        { Files.Count: 0 } => _last?.Failure ?? BrainFlowReasons.NoValidVersion,
        _ => null,
    };

    /// <summary>Why no version of <paramref name="flowId"/> can start here.</summary>
    public string ReasonFor(string flowId) => _active switch
    {
        null => Unavailable ?? BrainFlowReasons.NotChecked,
        { } set when !set.Index.FlowIds.Contains(flowId) => BrainFlowReasons.NotInStore,
        _ => BrainFlowReasons.NoValidVersion,
    };
}
