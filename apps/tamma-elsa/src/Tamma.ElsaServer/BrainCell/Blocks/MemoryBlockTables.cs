using System.Collections.Immutable;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>Everything in the tables at one moment.</summary>
internal sealed record BlockContents : IBlockRows
{
    public ImmutableDictionary<BlockKey, string> Flows { get; init; } = ImmutableDictionary<BlockKey, string>.Empty;
    public ImmutableDictionary<BlockKey, BlockMarkRow> Marks { get; init; } = ImmutableDictionary<BlockKey, BlockMarkRow>.Empty;
    public ImmutableHashSet<BlockKey> Withdrawn { get; init; } = [];
    /// <summary>In the order they began.</summary>
    public ImmutableList<(string Id, BlockRunRow Run)> Runs { get; init; } = [];
    public ImmutableDictionary<string, BlockNoteRow> Notes { get; init; } = ImmutableDictionary.Create<string, BlockNoteRow>(StringComparer.Ordinal);
    public ImmutableList<BlockEndRow> Ends { get; init; } = [];
    public ImmutableDictionary<string, (bool Open, DateTimeOffset Since, long Seq)> Openings { get; init; } = ImmutableDictionary.Create<string, (bool, DateTimeOffset, long)>(StringComparer.Ordinal);
    /// <summary>The accounts that were deleted, by the hash of the person.</summary>
    public ImmutableDictionary<string, DateTimeOffset> Erased { get; init; } = ImmutableDictionary.Create<string, DateTimeOffset>(StringComparer.Ordinal);
    /// <summary>The moment at which they are read.</summary>
    public DateTimeOffset At { get; init; }

    Task<IReadOnlyCollection<string>> IBlockRows.RunIdsAsync(string? person, CancellationToken ct)
        => Task.FromResult<IReadOnlyCollection<string>>(Runs.Where(r => person is null || r.Run.Person == person).Select(r => r.Id)
            .Union(Notes.Where(n => person is null || n.Value.Person == person).Select(n => n.Key), StringComparer.Ordinal).ToList());
    async Task<IReadOnlyList<(string Id, BlockKey? Flow, string? Run, string? Note)>> IBlockRows.PrintsAsync(string? person, CancellationToken ct)
    {
        var runs = Runs.ToDictionary(r => r.Id, r => r.Run, StringComparer.Ordinal);
        return (await ((IBlockRows)this).RunIdsAsync(person, ct).ConfigureAwait(false)).Select(id => (id, runs.TryGetValue(id, out var r) ? r.Key : (BlockKey?)null, PrintOf(r), Notes.TryGetValue(id, out var n) ? PrintOf(n) : null)).ToList();
    }
    internal static string? PrintOf(BlockRunRow? r)
        => r is null ? null : BlockStored.HashOf(new List<object?> { r.Person, r.Computer, r.Flow, r.Version, r.Hash, r.Inputs, new System.Numerics.BigInteger(r.Number), r.Block, r.Ended, r.Loops, r.Taken, r.State });
    internal static string? PrintOf(BlockNoteRow n) => BlockStored.HashOf(new List<object?> { n.Person, n.Hash });
    Task<IReadOnlyList<(string Id, BlockRunRow Run)>> IBlockRows.RunsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(string, BlockRunRow)>>(Runs.Where(r => ids.Contains(r.Id)).ToList());
    Task<IReadOnlyList<(string Id, BlockNoteRow Note)>> IBlockRows.NotesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(string, BlockNoteRow)>>(Notes.Where(n => ids.Contains(n.Key)).Select(n => (n.Key, n.Value)).ToList());
    Task<IReadOnlyList<BlockEndRow>> IBlockRows.EndsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BlockEndRow>>(Ends);
    Task<IReadOnlyCollection<string>> IBlockRows.RunsAgainstMarksAsync(string? flow, CancellationToken ct)
        => Task.FromResult<IReadOnlyCollection<string>>(Runs.Where(r => (flow is null || r.Run.Flow == flow) && (!Marks.TryGetValue(r.Run.Key, out var m) || m.Hash != r.Run.Hash)).Select(r => r.Id).ToList());
    Task<IReadOnlyList<(BlockKey Key, string Digest)>> IBlockRows.DefinitionsOfAsync(string? flow, CancellationToken ct) => Digests(f => flow is null || f.Key.Flow == flow || BlockDefinition.Read(f.Value).Name == flow);
    Task<IReadOnlyList<(BlockKey Key, string Digest)>> IBlockRows.DefinitionsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct) => Digests(f => keys.Contains(f.Key));
    private Task<IReadOnlyList<(BlockKey Key, string Digest)>> Digests(Func<KeyValuePair<BlockKey, string>, bool> which)
        => Task.FromResult<IReadOnlyList<(BlockKey, string)>>(Flows.Where(which).Select(f => (f.Key, BlockStored.Sha256Of(f.Value))).ToList());
    Task<IReadOnlyList<(BlockKey Key, string Json)>> IBlockRows.TextsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(BlockKey, string)>>(keys.Select(k => (k, Flows[k])).ToList());
    Task<IReadOnlyList<(BlockKey Key, BlockMarkRow Mark)>> IBlockRows.MarksAsync(string? flow, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(BlockKey, BlockMarkRow)>>(Marks.Where(m => flow is null || m.Key.Flow == flow || m.Value.Flow == flow).Select(m => (m.Key, m.Value)).ToList());
    Task<IReadOnlyList<BlockKey>> IBlockRows.WithdrawnAsync(string? flow, CancellationToken ct) => Task.FromResult<IReadOnlyList<BlockKey>>(Withdrawn.Where(w => flow is null || w.Flow == flow).ToList());
    Task<IReadOnlyList<(string Flow, BlockOpening Opening)>> IBlockRows.OpeningsAsync(string? flow, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(string, BlockOpening)>>(Openings.Where(o => flow is null || o.Key == flow).Select(o => (o.Key, new BlockOpening(o.Value.Open, At - o.Value.Since, o.Value.Seq))).ToList());

    Task<bool> IBlockRows.JustErasedAsync(string person, CancellationToken ct) => Task.FromResult(Erased.TryGetValue(BlockErased.HashOf(person), out var at) && at > At - BlockErased.For);

    /// <summary>These contents after a change at this moment.</summary>
    public BlockContents With(BlockChange change, DateTimeOffset at)
    {
        var next = this;
        if (change.Published is var (key, json, mark))
            next = next with { Flows = next.Flows.SetItem(key, json), Marks = mark is null ? next.Marks : next.Marks.Add(key, mark) };
        if (change.Withdrawn is { } off)
            next = next with { Withdrawn = next.Withdrawn.Add(off), Marks = next.Marks.SetItem(off, next.Marks[off] with { Withdrawn = true }) };
        if (change.Repaired is var (marked, right))
            next = next with { Marks = next.Marks.SetItem(marked, right), Withdrawn = right.Withdrawn ? next.Withdrawn.Add(marked) : next.Withdrawn };
        foreach (var (flow, open, seq, now) in change.Openings)
            next = next with { Openings = next.Openings.SetItem(flow, (open, now ? at : next.Openings[flow].Since, seq)) };
        if (change.Saved is var (id, run, note))
        {
            var place = next.Runs.FindIndex(r => r.Id == id);
            next = next with { Runs = place < 0 ? next.Runs.Add((id, run)) : next.Runs.SetItem(place, (id, run)), Notes = next.Notes.SetItem(id, note) };
        }
        if (change.End is { } end) next = next with { Ends = next.Ends.Add(end) };
        // Every start and every deletion takes away what is no longer needed.
        if (change.Saved is not null || change.Erased is not null) next = next with { Erased = next.Erased.RemoveRange(next.Erased.Where(e => e.Value <= at - BlockErased.For).Select(e => e.Key)) };
        if (change.Erased is { } person) next = next with { Erased = next.Erased.SetItem(BlockErased.HashOf(person), at) };
        return next with
        {
            Runs = next.Runs.RemoveAll(r => change.RemovedRuns.Contains(r.Id)), Notes = next.Notes.RemoveRange(change.RemovedRuns), Ends = next.Ends.RemoveAll(change.RemovedEnds.Contains),
        };
    }
}

/// <summary>The tables without a database, for tests and tools: gone with the program.</summary>
internal sealed class MemoryBlockTables : IBlockTables
{
    private BlockContents _now = new();

    public BlockTablesState State { get; set; } = BlockTablesState.Ready;
    /// <summary>One value, so nobody ever sees half of a change.</summary>
    public BlockContents Now { get => Volatile.Read(ref _now); set => Volatile.Write(ref _now, value); }

    /// <summary>What this cell knows of ended runs; every cell has its own.</summary>
    public BlockSettled Settled { get; init; } = new();
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>What happens instead of a change, or before it.</summary>
    internal Func<BlockChange, Task>? BeforeSave { get; set; }
    /// <summary>What happens after a change is kept and before anybody hears of it.</summary>
    internal Func<BlockChange, Task>? AfterSave { get; set; }

    /// <summary>What the next look finds; null: what is known already.</summary>
    public BlockTablesState? Found { get; set; }
    /// <summary>What happens before a look, and before anything is read.</summary>
    internal Func<CancellationToken, Task>? BeforeLook { get; set; }
    internal Action? BeforeRead { get; set; }
    /// <summary>What happens before the question whether the tables are there.</summary>
    internal Func<CancellationToken, Task>? BeforeAsk { get; set; }
    /// <summary>How the locks of an operation are taken here, so whoever else takes them is kept out; null: nobody else does.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<IAsyncDisposable>>? Take { get; set; }
    public bool? MayMake { get; set; } = true;
    public Task EnsureAsync(CancellationToken ct) => State == BlockTablesState.Ready ? Task.CompletedTask : LookOnlyAsync(ct);
    public async Task<bool?> LookOnlyAsync(CancellationToken ct)
    {
        if (BeforeLook is { } first) await first(ct).ConfigureAwait(false);
        State = Found ?? State;
        return State == BlockTablesState.Unclear ? null : MayMake;
    }

    public async Task<T> WorkAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct)
    {
        await using var all = Take is null ? null : await Take(locks, ct).ConfigureAwait(false);
        return await WorkAsync(what, await held(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task<(bool There, T? Found)> AskAsync<T>(BlockReads what, Func<BlockStore, T> look, CancellationToken ct)
    {
        var there = await BlockTablesLook.OnceMoreAsync(async () =>
        {
            if (BeforeAsk is { } first) await first(ct).ConfigureAwait(false);
            return Found ?? State;
        }, ct).ConfigureAwait(false);
        if (there == BlockTablesState.Absent) return (false, default);
        try
        {
            if (there != BlockTablesState.Ready) throw new InvalidOperationException("the tables can't be used");
            BeforeRead?.Invoke();
            return (true, look(await BlockLoad.ReadAsync(Now with { At = Clock() }, what, Settled, ct).ConfigureAwait(false)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw new BlockTablesUnreadableException(ex); }
    }

    public async Task<T> WorkAsync<T>(BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct)
    {
        if (State != BlockTablesState.Ready) throw new InvalidOperationException("the tables can't be used");
        BeforeRead?.Invoke();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var before = Now;
            var (answer, change) = decide(await BlockLoad.ReadAsync(before with { At = Clock() }, what, Settled, ct).ConfigureAwait(false));
            if (change is null) return answer;
            if (BeforeSave is { } first) await first(change).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _now, before.With(change, Clock()), before) != before) continue;
            if (AfterSave is { } then) await then(change).ConfigureAwait(false);
            return answer;
        }
    }
}
