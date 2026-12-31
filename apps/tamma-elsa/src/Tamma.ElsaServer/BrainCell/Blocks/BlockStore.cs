using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Tamma.ElsaServer.BrainFlows;
using Arr = System.Collections.Generic.List<object?>;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>A flow and one of its versions.</summary>
internal readonly record struct BlockKey(string Flow, string Version);

/// <summary>A run as it is kept. What is JSON stands here as it came from the store; <see cref="BlockStored"/> reads it.</summary>
/// <param name="Hash">Of the definition the run was started on. It never changes.</param>
/// <param name="Taken">The reports that were taken, in their order: a list of <c>[block, result, state]</c>, each a text.</param>
internal sealed record BlockRunRow(
    string Person, string Computer, string Flow, string Version, string Hash, string Inputs, int Number, string Block, string? Ended, string Loops, string Taken, string State)
{
    public BlockKey Key => new(Flow, Version);
}

/// <summary>What is written down about a run whenever its record is saved.</summary>
internal sealed record BlockNoteRow(string Person, string Hash);

/// <summary>The end of a run whose record can't be trusted. It names its run three times: as the key, as <paramref name="Run"/> and in the hash.</summary>
internal sealed record BlockEndRow(string Key, string Run, string Person, string Hash);

/// <summary>What is written down when a version is published, and once more when it is withdrawn.</summary>
internal sealed record BlockMarkRow(string Flow, string Version, string Hash, bool Withdrawn);

/// <summary>Whether a flow can be started in this form, as the newest index said that any cell has read.</summary>
/// <param name="Open">A new run may take a version. Otherwise a start was told that there is none.</param>
/// <param name="For">How long it has been so, by the one clock all cells share.</param>
/// <param name="Seq">The number of that index. An older one never changes it.</param>
internal sealed record BlockOpening(bool Open, TimeSpan For, long Seq);

/// <summary>THE place where something stored is read, written out and hashed. It never raises: what can't be read has no writing, and none is never the same as anything else.</summary>
internal static class BlockStored
{
    /// <summary>The server's own writing of a value; null if it has none.</summary>
    public static string? Exact(object? value)
    {
        try { return BlockJson.Said(value); }
        catch (Exception) { return null; }
    }

    public static string? HashOf(object? value) => Exact(value) is { } said ? Sha256Of(said) : null;

    /// <summary>False if it is no JSON that can be read.</summary>
    public static bool TryRead(string json, out object? value)
    {
        try { value = BlockJson.Read(Encoding.UTF8.GetBytes(json), int.MaxValue); return true; }
        catch (Exception) { value = null; return false; }
    }

    public static Obj? ObjectIn(string json) => TryRead(json, out var value) ? value as Obj : null;

    /// <summary>The same value in the server's writing; null if it can't be read.</summary>
    public static string? ExactJson(string json) => TryRead(json, out var value) ? Exact(value) : null;

    public static string Sha256Of(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>The note that belongs to this record. A record that can't be read has none.</summary>
    public static BlockNoteRow? NoteOf(string id, BlockRunRow r) => SaidOf(id, r) is { } said ? new(r.Person, Sha256Of(said)) : null;

    private static string? SaidOf(string id, BlockRunRow r)
    {
        object? Json(string json) => TryRead(json, out var value) ? value : double.NaN;
        var record = new Obj
        {
            ["person"] = r.Person, ["computer"] = r.Computer, ["flow"] = r.Flow, ["version"] = r.Version, ["hash"] = r.Hash, ["inputs"] = Json(r.Inputs),
            ["number"] = new System.Numerics.BigInteger(r.Number), ["block"] = r.Block, ["ended"] = r.Ended, ["loops"] = Json(r.Loops), ["taken"] = Json(r.Taken), ["state"] = Json(r.State),
        };
        return Exact(new Arr { id, record });
    }

    /// <summary>
    /// The hash of the note as it would be if this record were on another version or had another end. All else is written and read once, so
    /// very many can be compared. With it how many bytes each comparison reads, about. Null: the record can't be read, so it has no note.
    /// </summary>
    public static (Func<BlockKey, string, string?, string> HashOf, int Bytes)? NotesLike(string id, BlockRunRow r)
    {
        if (SaidOf(id, r) is not { } own) return null;
        // The writing of a record with a word of its own in each place that is exchanged; what stands between them stays. None of these words
        // is anywhere in the record: one that is would be made anew.
        string Word(string place)
        {
            while (true) if ($"{place}-{Guid.NewGuid():N}" is var word && !own.Contains(word, StringComparison.Ordinal)) return word;
        }
        var places = new[] { "flow", "version", "hash", "ended" }.Select(Word).ToArray();
        var said = SaidOf(id, r with { Flow = places[0], Version = places[1], Hash = places[2], Ended = places[3] })!;
        var parts = new List<(byte[] Before, int Place)>();
        var at = 0;
        foreach (var (start, place) in places.Select((p, n) => (Start: said.IndexOf($"\"{p}\"", StringComparison.Ordinal), Place: n)).OrderBy(p => p.Start))
        {
            parts.Add((Encoding.UTF8.GetBytes(said[at..start]), place));
            at = start + places[place].Length + 2;
        }
        var rest = Encoding.UTF8.GetBytes(said[at..]);
        return (Like, parts.Sum(p => p.Before.Length) + rest.Length);
        string Like(BlockKey key, string hash, string? ended)
        {
            using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (before, place) in parts)
            {
                sum.AppendData(before);
                sum.AppendData(Encoding.UTF8.GetBytes(BlockJson.Said(place switch { 0 => key.Flow, 1 => key.Version, 2 => hash, _ => ended })));
            }
            sum.AppendData(rest);
            return Convert.ToHexString(sum.GetHashAndReset()).ToLowerInvariant();
        }
    }

    public static string HashOfEnd(string run, string person) => HashOf(new Arr { run, person })!;
    public static BlockEndRow EndOf(string run, string person) => new(run, run, person, HashOfEnd(run, person));
}

/// <summary>A stored definition, read once. If it can't be read it is still there: its key counts, and it is no flow.</summary>
internal sealed class BlockDefinition
{
    private static readonly ConcurrentDictionary<string, BlockDefinition> s_read = new(StringComparer.Ordinal);

    private BlockDefinition(string json)
    {
        Json = json;
        if (!BlockStored.TryRead(json, out var value)) return;
        Hash = BlockStored.HashOf(value);
        if (value is not Obj flow) return;
        Name = flow.GetValueOrDefault("workflow_id") as string;
        Flow = BlockFlow.Of(flow);
    }

    public string Json { get; }
    /// <summary>Of what is in it, whatever the order of its fields; null if it can't be read.</summary>
    public string? Hash { get; }
    /// <summary>The flow it says it is.</summary>
    public string? Name { get; }
    public BlockFlow? Flow { get; }

    /// <param name="digest">Of the text as it is stored. The same text is read once in the life of the cell.</param>
    public static BlockDefinition Read(string digest, string json) => s_read.GetOrAdd(digest, static (_, text) => new BlockDefinition(text), json);
    public static BlockDefinition Read(string json) => Read(BlockStored.Sha256Of(json), json);
    public static bool IsKnown(string digest) => s_read.ContainsKey(digest);
    public static BlockDefinition Known(string digest) => s_read[digest];
}

/// <summary>
/// What a message found stored, all from one moment. It never changes: a message prepares a <see cref="BlockChange"/>. It holds what was
/// asked for in <see cref="BlockReads"/>; to look for anything else is a fault of the program and never "it isn't there".
/// </summary>
internal sealed record BlockStore
{
    public required IReadOnlyDictionary<BlockKey, BlockDefinition> Flows { get; init; }
    public required IReadOnlyDictionary<BlockKey, BlockMarkRow> Marks { get; init; }
    public required IReadOnlySet<BlockKey> Withdrawn { get; init; }
    public required IReadOnlyDictionary<string, BlockOpening> Openings { get; init; }
    /// <summary>In the order they began.</summary>
    public required IReadOnlyList<string> RunIds { get; init; }
    public required IReadOnlyDictionary<string, BlockRunRow> Runs { get; init; }
    public required IReadOnlyDictionary<string, BlockNoteRow> Notes { get; init; }
    /// <summary>All there are: it is the few runs that were ended while they were damaged.</summary>
    public required IReadOnlyList<BlockEndRow> Ends { get; init; }

    /// <summary>The runs that were looked for; null: all of them. What was left out because it is over can't be asked for.</summary>
    public required IReadOnlySet<string>? Asked { get; init; }
    /// <summary>Everything about every flow was looked for. Otherwise <see cref="Flows"/> has only the definitions of these runs.</summary>
    public required bool HasShop { get; init; }

    public BlockRunRow? Run(string id) => Looked(id) && Runs.TryGetValue(id, out var r) ? r : null;
    public BlockNoteRow? Note(string id) => Looked(id) && Notes.TryGetValue(id, out var m) ? m : null;
    private bool Looked(string id) => Asked is null || Asked.Contains(id) ? true : throw new InvalidOperationException("a run that wasn't looked for");
    public BlockStore Shop => HasShop ? this : throw new InvalidOperationException("the flows weren't looked for");
    /// <summary>Everything about this one flow was looked for, and nothing that only belongs to another one.</summary>
    public string? OnlyFlow { get; init; }
    public BlockStore ShopOf(string flow) => OnlyFlow == flow ? this : Shop;

    /// <summary>The person nobody else starts or deletes anything for until this is done.</summary>
    public string? Held { get; init; }
    /// <summary>The account of <see cref="Held"/> was deleted a short while ago.</summary>
    public bool JustErased { get; init; }
}

/// <summary>What a message needs to see.</summary>
/// <param name="Runs">These runs, and whatever names them.</param>
/// <param name="Person">Every run that names this person anywhere.</param>
/// <param name="Shop">Every version of every flow, and every run that contradicts one.</param>
/// <param name="AllRuns">Every run.</param>
/// <param name="OnlyOpen">Of these runs, not those that are surely whole and over: <see cref="BlockSettled"/>.</param>
/// <param name="Alone">What nobody else writes until this is done, because what is read and what is written aren't the same rows.</param>
/// <param name="Flow">Every version of this one flow, and everything that contradicts one.</param>
/// <param name="Holds">
/// The person something may be written for. As many as want do that at once; only a deletion of the account (<paramref name="Erases"/>)
/// has the person alone. It waits for those that are at it, and nobody waits for it: they get a <see cref="PersonBusyException"/>.
/// </param>
internal sealed record BlockReads(IReadOnlyCollection<string> Runs, string? Person = null, bool Shop = false, bool AllRuns = false, BlockAlone Alone = BlockAlone.Nothing, bool OnlyOpen = false,
    string? Flow = null, string? Holds = null, bool Erases = false)
{
    public static BlockReads Run(string id) => new([id]);
    public static BlockReads Start(BlockStartRequest m, string person) => new([m.RunId, .. BlockServer.IdsIn(m.Inputs)], Flow: m.Flow, Holds: person);
    public static BlockReads Report(string id, BlockReport m) => new([id, .. BlockServer.IdsIn(m.State)]);
    public static BlockReads List(string person) => new([], Person: person, OnlyOpen: true);
    /// <summary>Everybody's runs that aren't surely over.</summary>
    public static BlockReads Open { get; } = new([], AllRuns: true, OnlyOpen: true);
    public static BlockReads Flows { get; } = new([], Shop: true);
    /// <summary>The same, to publish or withdraw: what is written depends on all of it.</summary>
    public static BlockReads FlowsAlone { get; } = Flows with { Alone = BlockAlone.Flows };
    /// <summary>Everything there is.</summary>
    public static BlockReads All { get; } = new([], Shop: true, AllRuns: true);
    /// <summary>To delete an account.</summary>
    public static BlockReads Erase(string person) => new([], Person: person, Alone: BlockAlone.Ends, Holds: person, Erases: true);
    /// <summary>To write a note again. Every version is looked for, because the note that is there may have been written about another one.</summary>
    public static BlockReads RepairNote(string id, string? person) => new([id], Shop: true, Alone: BlockAlone.Ends, Holds: person);
}

/// <summary>The account of this person is being deleted right now. Nothing was read or written.</summary>
internal sealed class PersonBusyException() : Exception("the account is being deleted");

internal enum BlockAlone { Nothing, Flows, Ends }

/// <summary>What a message writes, all of it or nothing.</summary>
internal sealed record BlockChange
{
    /// <summary>The run and its note, new or in the place of what was read.</summary>
    public (string Id, BlockRunRow Run, BlockNoteRow Note)? Saved { get; init; }
    /// <summary>One more end that stands apart. Nothing is written over.</summary>
    public BlockEndRow? End { get; init; }
    /// <summary>A definition with its mark. The mark of a version whose definition was lost is there already and stays.</summary>
    public (BlockKey Key, string Json, BlockMarkRow? NewMark)? Published { get; init; }
    /// <summary>On its mark and in the list.</summary>
    public BlockKey? Withdrawn { get; init; }
    /// <summary>Whether these flows can be started. <c>Now</c>: it begins to be so with this write; otherwise only a newer index says the same.</summary>
    public IReadOnlyList<(string Flow, bool Open, long Seq, bool Now)> Openings { get; init; } = [];
    /// <summary>Records and notes that go, because their person's account is deleted.</summary>
    public IReadOnlyList<string> RemovedRuns { get; init; } = [];
    public IReadOnlyList<BlockEndRow> RemovedEnds { get; init; } = [];
    /// <summary>The person whose account is deleted with this, whether there was anything or not. What is kept of it is <see cref="BlockErased"/>.</summary>
    public string? Erased { get; init; }
    /// <summary>A mark in the place of whatever stands there. Only whoever runs the server does that.</summary>
    public (BlockKey Key, BlockMarkRow Mark)? Repaired { get; init; }
}

/// <summary>
/// What is kept of a deleted account: a hash of the person and the moment. For so long nothing
/// is begun or written again for this person. After <see cref="For"/> no message from before can be under way any more, and it goes too.
/// </summary>
internal static class BlockErased
{
    public static readonly TimeSpan For = TimeSpan.FromMinutes(60);
    public static string HashOf(string person) => BlockStored.Sha256Of(person);
}

/// <summary>The single questions a store has to answer, all of them from the same moment.</summary>
internal interface IBlockRows
{
    /// <summary>Every run id that has a record or a note naming this person; null: every run id.</summary>
    Task<IReadOnlyCollection<string>> RunIdsAsync(string? person, CancellationToken ct);
    /// <summary>
    /// The same ids, each with the hash of all that stands in its record now, of all that stands in its note, and the version it is on. Null
    /// for what isn't there or has no hash.
    /// </summary>
    Task<IReadOnlyList<(string Id, BlockKey? Flow, string? Run, string? Note)>> PrintsAsync(string? person, CancellationToken ct);
    /// <summary>In the order they began.</summary>
    Task<IReadOnlyList<(string Id, BlockRunRow Run)>> RunsAsync(IReadOnlyCollection<string> ids, CancellationToken ct);
    Task<IReadOnlyList<(string Id, BlockNoteRow Note)>> NotesAsync(IReadOnlyCollection<string> ids, CancellationToken ct);
    Task<IReadOnlyList<BlockEndRow>> EndsAsync(CancellationToken ct);
    // With a flow: only what stands under its name or names it. Null: of all flows.

    /// <summary>The runs on a version that has no mark, or whose mark names another content.</summary>
    Task<IReadOnlyCollection<string>> RunsAgainstMarksAsync(string? flow, CancellationToken ct);
    /// <summary>Each stored definition with the hash of its text.</summary>
    Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsOfAsync(string? flow, CancellationToken ct);
    Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct);
    Task<IReadOnlyList<(BlockKey Key, string Json)>> TextsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct);
    Task<IReadOnlyList<(BlockKey Key, BlockMarkRow Mark)>> MarksAsync(string? flow, CancellationToken ct);
    Task<IReadOnlyList<BlockKey>> WithdrawnAsync(string? flow, CancellationToken ct);
    /// <summary>How long ago a moment was is never more than a day here: that is longer than anybody asks. One that can't be, because it is still to come or has no end, was a day from now, so nothing counts as open for long.</summary>
    Task<IReadOnlyList<(string Flow, BlockOpening Opening)>> OpeningsAsync(string? flow, CancellationToken ct);
    /// <summary>Whether the account of this person was deleted less than <see cref="BlockErased.For"/> ago.</summary>
    Task<bool> JustErasedAsync(string person, CancellationToken ct);
}

/// <summary>Whether the tables can be used.</summary>
internal enum BlockTablesState
{
    /// <summary>Nobody could look yet, or the look failed: nothing can be said about any run.</summary>
    Unclear,
    /// <summary>They are surely not there and couldn't be made, so there is no run in the form either.</summary>
    Absent,
    Ready,
}

/// <summary>Where runs in the form <c>blocks.v1</c> and the versions they are on are kept.</summary>
internal interface IBlockTables
{
    BlockTablesState State { get; }
    /// <summary>
    /// Looks for the tables unless they are known to be there, and makes them if the form is switched on. It never changes tables that are,
    /// and never raises: <see cref="State"/> says how it went.
    /// </summary>
    Task EnsureAsync(CancellationToken ct);
    /// <summary>Looks anew, whatever is known, and makes nothing. It never raises: <see cref="State"/> says what is there.</summary>
    /// <returns>Whether this cell's role may make them; null if that can't be told.</returns>
    Task<bool?> LookOnlyAsync(CancellationToken ct);
    /// <summary>
    /// One operation: it reads everything from one moment, decides, and writes all of the change or nothing. If what was read has changed
    /// meanwhile, it reads and decides again. <paramref name="decide"/> only works out; it may run more than once.
    /// </summary>
    Task<T> WorkAsync<T>(BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct);
    /// <summary>
    /// The same under these locks, taken in this order before anything is read. Whoever writes holds them itself: if they are lost, nothing
    /// is written either. <paramref name="held"/> is asked once they are held, before the moment that is read.
    /// </summary>
    Task<T> WorkAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct);
    /// <summary>
    /// Whether the tables are there right now, and if so what is in them. It relies on nothing this cell knows, and
    /// gives up after a short while if somebody holds a table.
    /// </summary>
    /// <exception cref="BlockTablesUnreadableException">They are there and can't be read now. Any other exception: not even that could be asked.</exception>
    Task<(bool There, T? Found)> AskAsync<T>(BlockReads what, Func<BlockStore, T> look, CancellationToken ct);
}

/// <summary>The tables are there, and what is in them can't be read now.</summary>
internal sealed class BlockTablesUnreadableException(Exception why) : Exception(why.GetType().Name, why);

internal static class BlockTablesLook
{
    /// <summary>Asks, and once more if that fails for a reason that can pass, for example because a kept connection has ended.</summary>
    public static async Task<T> OnceMoreAsync<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        try { return await ask().ConfigureAwait(false); }
        catch (Npgsql.NpgsqlException ex) when (ex.IsTransient && !ct.IsCancellationRequested) { return await ask().ConfigureAwait(false); }
    }

    /// <summary>One operation that writes nothing.</summary>
    public static Task<T> LookAsync<T>(this IBlockTables tables, BlockReads what, Func<BlockStore, T> look, CancellationToken ct)
        => tables.WorkAsync<T>(what, t => (look(t), null), ct);

    /// <summary>How many runs aren't surely over, by the same judgement as the list a person gets.</summary>
    public static async Task<long> CountOpenAsync(this IBlockTables tables, CancellationToken ct)
        => (await tables.LookAsync(BlockReads.Open, BlockServer.NotOver, ct).ConfigureAwait(false)).Count;
}

/// <param name="Tables">As this question found them.</param>
/// <param name="MayMake">Whether the cell's role may make the tables; null if nobody looked or it can't be told.</param>
/// <param name="Open">How many runs are open. Null if that can't be told, or not soon.</param>
internal sealed record BlockCounted(BlockTablesState Tables, bool? MayMake, long? Open);

/// <summary>
/// Counts the open runs for whoever asks a cell, one count at a time: a question that comes while one is running gets the result of that one.
/// </summary>
internal sealed class BlockOpenCount
{
    private static readonly TimeSpan s_within = TimeSpan.FromSeconds(3);
    private readonly object _door = new();
    private Task<BlockCounted> _last = Task.FromResult(new BlockCounted(BlockTablesState.Unclear, null, null));

    /// <summary>What was looked into stays known, so a later question gets further.</summary>
    public async Task<BlockCounted> AskAsync(IBlockTables tables, CancellationToken ct)
    {
        Task<BlockCounted> running;
        // It belongs to nobody who asks: if one of them goes away, it goes on for the others.
        lock (_door) running = _last.IsCompleted ? _last = Task.Run(() => CountAsync(tables), CancellationToken.None) : _last;
        try { return await running.WaitAsync(s_within, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return Nothing(tables); }
    }

    /// <summary>That the tables aren't there is never said from memory: another cell may have made them since.</summary>
    private static BlockCounted Nothing(IBlockTables tables, bool? mayMake = null) => new(tables.State == BlockTablesState.Ready ? BlockTablesState.Ready : BlockTablesState.Unclear, mayMake, null);

    private static async Task<BlockCounted> CountAsync(IBlockTables tables)
    {
        using var soon = new CancellationTokenSource(s_within);
        bool? mayMake = null;
        try
        {
            if (tables.State != BlockTablesState.Ready) mayMake = await tables.LookOnlyAsync(soon.Token).ConfigureAwait(false);
            var said = tables.State switch
            {
                BlockTablesState.Ready => new BlockCounted(BlockTablesState.Ready, mayMake, await tables.CountOpenAsync(soon.Token).ConfigureAwait(false)),
                BlockTablesState.Absent => new BlockCounted(BlockTablesState.Absent, mayMake, 0),
                _ => Nothing(tables, mayMake),
            };
            // Whoever joined late is not told a number from long ago.
            return soon.IsCancellationRequested ? Nothing(tables) : said;
        }
        catch (Exception) { return Nothing(tables, mayMake); }
    }
}

/// <summary>
/// The runs this cell has looked into and found whole and over. Ended runs are kept for good, and to play each of them again for every list
/// would take longer with every run. What is remembered of one is a hash over exactly what was judged: its record, its note, the definition
/// it was started on and all the ends that stand apart. All of them are hashed anew each time from what is stored, so whatever changes, also
/// behind the engine's back, the run is judged again. That a run says it has ended is never enough.
/// </summary>
internal sealed class BlockSettled
{
    private readonly ConcurrentDictionary<string, (UInt128, UInt128)> _runs = new(StringComparer.Ordinal);

    public static (UInt128, UInt128) Of(string run, string note, string definition, string ends)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{run} {note} {definition} {ends}"));
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(hash), System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(hash.AsSpan(16)));
    }

    public bool Has(string id, (UInt128, UInt128) print) => _runs.TryGetValue(id, out var known) && known == print;
    public void Add(string id, (UInt128, UInt128) print) => _runs[id] = print;
}

/// <summary>The one way of putting together what a message sees, for every kind of store.</summary>
internal static class BlockLoad
{
    /// <summary>So many runs are looked into in one go. What one go has found stays known, also if the message gives up after it.</summary>
    private const int AtOnce = 500;

    public static async Task<BlockStore> ReadAsync(IBlockRows rows, BlockReads what, BlockSettled settled, CancellationToken ct)
    {
        var ends = await rows.EndsAsync(ct).ConfigureAwait(false);
        var ids = new HashSet<string>(what.Runs, StringComparer.Ordinal);
        if (what.OnlyOpen) ids.UnionWith(await OpenAsync(rows, what.AllRuns ? null : what.Person!, ends, settled, ct).ConfigureAwait(false));
        else if (what.AllRuns) ids.UnionWith(await rows.RunIdsAsync(null, ct).ConfigureAwait(false));
        else if (what.Person is { } person) ids.UnionWith(await rows.RunIdsAsync(person, ct).ConfigureAwait(false));
        if (what.Shop || CanBeThere(what.Flow)) ids.UnionWith(await rows.RunsAgainstMarksAsync(what.Shop ? null : what.Flow, ct).ConfigureAwait(false));
        return await WithAsync(rows, what, ends, ids, ct).ConfigureAwait(false);
    }

    private static bool CanBeThere(string? flow) => flow is not null && BlockJson.CanBeStored(flow);

    /// <summary>The ids of all these runs but those that were found whole and over with exactly what is stored now.</summary>
    private static async Task<List<string>> OpenAsync(IBlockRows rows, string? person, IReadOnlyList<BlockEndRow> ends, BlockSettled settled, CancellationToken ct)
    {
        var prints = await rows.PrintsAsync(person, ct).ConfigureAwait(false);
        var definitions = (await rows.DefinitionsAsync(prints.Select(p => p.Flow).OfType<BlockKey>().Distinct().ToList(), ct).ConfigureAwait(false)).ToDictionary(d => d.Key, d => d.Digest);
        var apart = BlockStored.HashOf(new Arr(ends.Select(e => new Arr { e.Key, e.Run, e.Person, e.Hash })));
        var open = new List<string>();
        var unknown = new List<(string Id, (UInt128, UInt128) Print)>();
        foreach (var (id, flow, run, note) in prints)
            if (apart is null || run is null || note is null || flow is not { } key || !definitions.TryGetValue(key, out var definition)) open.Add(id);
            else if (BlockSettled.Of(run, note, definition, apart) is var print && !settled.Has(id, print)) unknown.Add((id, print));
        foreach (var some in unknown.Chunk(AtOnce))
        {
            ct.ThrowIfCancellationRequested();
            var t = await WithAsync(rows, new BlockReads([]), ends, some.Select(s => s.Id).ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
            foreach (var (id, print) in some)
                if (BlockServer.IsSettled(t, id)) settled.Add(id, print);
                else open.Add(id);
        }
        return open;
    }

    private static async Task<BlockStore> WithAsync(IBlockRows rows, BlockReads what, IReadOnlyList<BlockEndRow> ends, HashSet<string> ids, CancellationToken ct)
    {
        // Whose an end is can only be told together with the runs it names.
        ids.UnionWith(ends.SelectMany(e => new[] { e.Key, e.Run }));
        var runs = await rows.RunsAsync(ids, ct).ConfigureAwait(false);
        var notes = await rows.NotesAsync(ids, ct).ConfigureAwait(false);
        // All flows, or one, or none. Of one whose name can't be stored there is nothing, and it isn't asked for.
        var (some, flow) = (what.Shop || CanBeThere(what.Flow), what.Shop ? null : what.Flow);
        var found = some ? (await rows.DefinitionsOfAsync(flow, ct).ConfigureAwait(false)).ToList() : [];
        // A run brings the definition it is on, whatever flow that belongs to.
        if (!what.Shop && runs.Select(r => r.Run.Key).Distinct().Except(found.Select(f => f.Key)).ToList() is { Count: > 0 } more) found.AddRange(await rows.DefinitionsAsync(more, ct).ConfigureAwait(false));
        var unread = found.Where(f => !BlockDefinition.IsKnown(f.Digest)).ToDictionary(f => f.Key, f => f.Digest);
        if (unread.Count > 0)
            foreach (var (key, json) in await rows.TextsAsync(unread.Keys, ct).ConfigureAwait(false)) BlockDefinition.Read(unread[key], json);
        var order = runs.Select(r => r.Id).ToList();
        return new BlockStore
        {
            Flows = found.ToDictionary(f => f.Key, f => BlockDefinition.Known(f.Digest)),
            Marks = some ? (await rows.MarksAsync(flow, ct).ConfigureAwait(false)).ToDictionary(m => m.Key, m => m.Mark) : new Dictionary<BlockKey, BlockMarkRow>(),
            Withdrawn = some ? (await rows.WithdrawnAsync(flow, ct).ConfigureAwait(false)).ToHashSet() : [],
            Openings = some ? (await rows.OpeningsAsync(flow, ct).ConfigureAwait(false)).ToDictionary(o => o.Flow, o => o.Opening, StringComparer.Ordinal) : new Dictionary<string, BlockOpening>(),
            RunIds = [.. order, .. notes.Select(n => n.Id).Concat(ends.Select(e => e.Key)).Distinct(StringComparer.Ordinal).Except(order, StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Runs = runs.ToDictionary(r => r.Id, r => r.Run, StringComparer.Ordinal), Notes = notes.ToDictionary(n => n.Id, n => n.Note, StringComparer.Ordinal),
            Ends = ends, Asked = what.AllRuns && !what.OnlyOpen ? null : ids, HasShop = what.Shop, OnlyFlow = flow,
            Held = what.Holds, JustErased = what.Holds is { } person && await rows.JustErasedAsync(person, ct).ConfigureAwait(false),
        };
    }
}
