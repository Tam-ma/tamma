namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>A verified index with the flow versions this cell can run.</summary>
/// <param name="Files">Verified and valid versions for this cell's pool, by flow, oldest first.</param>
/// <param name="NeedNewerEngine">Versions left out because they need a newer cell engine.</param>
/// <param name="Complete">False for a kept copy that lacks a file the index names: the next check fetches it.</param>
public sealed record BrainFlowSet(
    BrainFlowIndex Index, IReadOnlyList<BrainFlowFile> Files, IReadOnlyList<BrainFlowIndexEntry> NeedNewerEngine, bool Complete)
{
    /// <summary>The versions of a flow a run may start on, newest first.</summary>
    public IEnumerable<BrainFlowFile> VersionsOf(string flowId)
        => Files.Where(f => f.FlowId == flowId).OrderByDescending(f => f.Version);
}

/// <summary>What the cell runs on when flows come from the store. Starts read it from memory.</summary>
public sealed class BrainFlowStoreState(BrainFlowStoreOptions options)
{
    private volatile BrainFlowSet? _active;
    private volatile Check? _last;
    private volatile bool _embedded;

    public sealed record Check(DateTimeOffset At, string? Failure);

    /// <summary>False when the flows are the embedded files, by choice or because the store is not configured.</summary>
    public bool UseStore => options.UseStore && !_embedded;
    /// <summary>True when <c>store</c> was chosen, whatever the cell runs on.</summary>
    public bool StoreChosen => options.UseStore;
    public string Channel => options.Channel;

    /// <summary>The set new runs start on; null until one is verified.</summary>
    public BrainFlowSet? Active => _active;
    /// <summary>The last check of the store; null before the first.</summary>
    public Check? Last => _last;

    internal void Activate(BrainFlowSet set) => _active = set;
    internal void FallBackToEmbedded() => _embedded = true;
    internal void Record(DateTimeOffset at, string? failure) => _last = new Check(at, failure);

    /// <summary>Why no version of <paramref name="flowId"/> can start here.</summary>
    public string ReasonFor(string flowId) => _active switch
    {
        null => _last is { } check ? check.Failure ?? BrainFlowReasons.NotChecked : BrainFlowReasons.NotChecked,
        { } set when !set.Index.FlowIds.Contains(flowId) => BrainFlowReasons.NotInStore,
        _ => BrainFlowReasons.NoValidVersion,
    };
}
