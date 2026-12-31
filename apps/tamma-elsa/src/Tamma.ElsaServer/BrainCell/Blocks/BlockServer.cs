using System.Diagnostics;
using System.Collections.Immutable;
using System.Numerics;
using Tamma.FlowStore;
using Arr = System.Collections.Generic.List<object?>;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>Who asks, and whether the subscription runs. It belongs to one message and is handed on, never kept.</summary>
internal sealed record BlockAsker(string Person, bool Pays);

/// <summary>What a message is answered with, and what is written for it.</summary>
/// <param name="Why">For the log, when there is no clear answer: one of this program's own words.</param>
/// <param name="Result">For the log: the result that was reported, only once it is surely one of the block's.</param>
internal sealed record BlockReply(BrainCellResult<BlockRunResponse> Answer, BlockChange? Change = null, string? Why = null, string? Result = null)
{
    public static implicit operator BlockReply(BrainCellResult<BlockRunResponse> answer) => new(answer);
}

/// <summary>What the signed store says a new run of a flow takes.</summary>
/// <param name="Version">The newest version that is published and isn't withdrawn.</param>
/// <param name="Hash">Of what is in it.</param>
/// <param name="Refused">Why there is none. Both null: nobody can tell.</param>
internal sealed record BlockPublished(string? Version, string? Hash, string? Refused);

/// <summary>Everything that is stored about one run id.</summary>
/// <param name="Agree">The record is what the note was written about, so it proves its version and the content of it, also after the end.</param>
/// <param name="Free">Nothing names the id, also no hash with the person who asks for a new run.</param>
/// <param name="Ended">An end that stands apart belongs to this run: two of its three places say so, wherever it lies.</param>
/// <param name="Strange">Another end lies under its key, or one names it of which nobody can tell whose it is. Then the run is damaged.</param>
/// <param name="Person">Whose it is, if everything names the same one.</param>
/// <param name="Named">Everybody who is named there.</param>
/// <param name="Own">The ends that belong to it.</param>
internal sealed record BlockRunSeen(
    BlockRunRow? Record, bool Agree, bool Free, bool Ended, bool Strange, string? Person, IReadOnlySet<string> Named, IReadOnlyList<BlockEndRow> Own);

/// <param name="Over">Its end, if there is one that can be shown.</param>
/// <param name="Whole">Where the run is, if everything in it is right; else null.</param>
/// <param name="Fair">Record and note agree, and nothing in the record is known to be wrong.</param>
internal sealed record BlockJudged(string? Over, BlockRun? Whole, bool Fair);

/// <summary>Everything that is stored about one flow.</summary>
/// <param name="Whole">The versions of which the definition, its mark, the list of withdrawn ones and every run on them say the same.</param>
/// <param name="Lost">The same, only the definition isn't there.</param>
/// <param name="Sound">Every version is whole. Otherwise the name gets no new start and no new version until it is put right.</param>
/// <param name="Calm">All that is missing is definitions; they can be put back.</param>
/// <param name="Some">Anything is there at all.</param>
internal sealed record BlockFlowSeen(
    IReadOnlyDictionary<string, BlockDefinition> Whole, IReadOnlyDictionary<string, BlockMarkRow> Lost, bool Sound, bool Calm, bool Some, IReadOnlyList<BlockKey> Bad);

/// <summary>
/// The server's side of the form <c>blocks.v1</c>: what is stored and a message give an answer and a change. Nothing in here reads or
/// writes a store, waits, or knows the time. Everything stored is judged at one place each: a run in <see cref="AboutRun"/> and
/// <see cref="Judge"/>, a flow in <see cref="AboutFlow"/>.
/// </summary>
internal static class BlockServer
{
    public const int MostOpenRuns = 50;
    /// <summary>
    /// So long no new run of a flow begins after it became startable in this form. Before that a start may have been told that there is none, and
    /// the app began another way; the same start may still be on its way here. It is longer than any start can be under way.
    /// </summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);
    /// <summary>For the log: the flow is in its pause.</summary>
    public const string Opening = "flow_opens";

    // ── What is stored ──────────────────────────────────────────────────

    public static BlockRunSeen AboutRun(BlockStore t, string id, string? who = null)
    {
        var (record, note) = (t.Run(id), t.Note(id));
        var own = new List<BlockEndRow>();
        var (strange, free) = (false, record is null && note is null);
        foreach (var e in t.Ends)
        {
            int Says(string run) => (run == e.Key ? 1 : 0) + (run == e.Run ? 1 : 0)
                + (new[] { e.Person, t.Run(run)?.Person, t.Note(run)?.Person }.OfType<string>().Any(p => BlockStored.HashOfEnd(run, p) == e.Hash) ? 1 : 0);
            // The hash may name a run that isn't among those looked for; this one always is.
            var says = Says(id);
            free &= says == 0 && (who is null || e.Hash != BlockStored.HashOfEnd(id, who));
            if (says > 1) own.Add(e);
            strange |= says == 1 && (id == e.Key || Math.Max(Says(e.Key), Says(e.Run)) < 2);
        }
        // An end that contradicts itself names nobody. Under which key it lies says nothing about whose it is.
        var named = new[] { record?.Person, note?.Person }.Concat(own.Where(e => e.Hash == BlockStored.HashOfEnd(e.Run, e.Person)).Select(e => e.Person)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return new(record, record is not null && note is not null && note == BlockStored.NoteOf(id, record), free, own.Count > 0, strange, named.Count == 1 ? named.Single() : null, named, own);
    }

    /// <summary>
    /// The one place that judges a run: its record, its note and its flow together. <c>cancelled</c> is the server's own word and may stand
    /// on any run. Every other end, and number, block, counters and state, have to be what the saved reports lead to.
    /// </summary>
    public static BlockJudged Judge(BlockStore t, BlockRunSeen h)
    {
        var over = h.Ended || h.Agree && h.Record!.Ended == BlockFlow.Cancelled ? BlockFlow.Cancelled : null;
        if (!h.Agree) return new(over, null, false);
        var r = h.Record!;
        // Its definition is the one it was started on.
        var definition = t.Flows.TryGetValue(r.Key, out var stored) && stored.Hash == r.Hash ? stored : null;
        var fits = definition is not null && !h.Strange && !h.Ended;
        try
        {
            if (BlockStored.ObjectIn(r.Inputs) is not { } inputs || BlockStored.ObjectIn(r.Loops) is null || BlockStored.ObjectIn(r.State) is not { } state || Reports(r.Taken) is not { } taken) return new(over, null, false);
            if (definition is null) return new(over, null, true);
            if (definition.Flow is not { } flow) return new(over, null, false);
            BlockRun run;
            if (flow.IsOlder)
            {
                // One of another form can't be played.
                run = new BlockRun
                {
                    Inputs = Values(inputs), Block = r.Block, Number = r.Number, Ended = r.Ended, State = Values(state), Taken = [.. taken],
                    Loops = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal),
                };
            }
            else
            {
                if (flow.Played(inputs, taken) is not { } played || r.Ended != BlockFlow.Cancelled && r.Ended != played.Ended || r.Number != played.Number || r.Block != played.Block
                    || BlockStored.ExactJson(r.Loops) != LoopsOf(played) || BlockStored.ExactJson(r.State) != BlockFlow.Said(played.State)) return new(over, null, false);
                run = played with { Ended = r.Ended };
            }
            return new(fits ? r.Ended : over, fits ? run : null, true);
        }
        catch (Exception)
        {
            return new(over, null, false);
        }
    }

    private static ImmutableSortedDictionary<string, BlockValue> Values(Obj values) => values.ToImmutableSortedDictionary(v => v.Key, v => BlockValue.Of(v.Value), StringComparer.Ordinal);
    private static string LoopsOf(BlockRun run) => BlockJson.Said(run.Loops.ToDictionary(l => l.Key, l => (object?)(BigInteger)l.Value, StringComparer.Ordinal));
    private static string TakenOf(BlockRun run) => BlockJson.Said(new Arr(run.Taken.Select(x => new Arr { x.Block, x.Result, x.State })));

    /// <summary>The saved reports, each a list of three texts with the state in the server's own writing; null if anything else stands there.</summary>
    private static List<TakenReport>? Reports(string json)
    {
        if (!BlockStored.TryRead(json, out var value) || value is not Arr list) return null;
        var reports = new List<TakenReport>();
        foreach (var x in list)
        {
            if (x is not Arr { Count: 3 } three || three[0] is not string block || three[1] is not string result || three[2] is not string state || BlockStored.ExactJson(state) != state) return null;
            reports.Add(new(block, result, state));
        }
        return reports;
    }

    /// <summary>
    /// Four say which version there is and what is in it: the definition, its mark, the list of withdrawn ones and every run on it whose record
    /// and note agree. It also counts what names the flow and stands elsewhere.
    /// </summary>
    public static BlockFlowSeen AboutFlow(BlockStore store, string flow)
    {
        var t = store.ShopOf(flow);
        var pins = t.RunIds.Where(i => t.Run(i)?.Flow == flow && AboutRun(t, i).Agree).Select(i => t.Run(i)!).ToLookup(r => r.Key, r => (string?)r.Hash);
        var keys = t.Flows.Keys.Concat(t.Marks.Keys).Concat(t.Withdrawn)
            .Where(k => k.Flow == flow || t.Flows.TryGetValue(k, out var f) && f.Name == flow || t.Marks.TryGetValue(k, out var m) && m.Flow == flow)
            .Concat(pins.Select(p => p.Key)).ToHashSet();
        var good = keys.Where(k => k.Flow == flow && t.Marks.TryGetValue(k, out var m) && (m.Flow, m.Version, m.Withdrawn) == (flow, k.Version, t.Withdrawn.Contains(k))
            && (!t.Flows.TryGetValue(k, out var f) || f.Name == flow && f.Hash == m.Hash) && pins[k].All(h => h == m.Hash)).ToHashSet();
        var whole = good.Where(t.Flows.ContainsKey).ToDictionary(k => k.Version, k => t.Flows[k], StringComparer.Ordinal);
        return new(whole, good.Where(k => !t.Flows.ContainsKey(k)).ToDictionary(k => k.Version, k => t.Marks[k], StringComparer.Ordinal), whole.Count == keys.Count, good.Count == keys.Count, keys.Count > 0,
            keys.Where(k => !good.Contains(k) || !t.Flows.ContainsKey(k)).OrderBy(k => k.Flow, StringComparer.Ordinal).ThenBy(k => k.Version, StringComparer.Ordinal).ToList());
    }

    // ── Flows ───────────────────────────────────────────────────────────

    /// <summary>So many versions may be stored, all flows together and the withdrawn ones too: whoever reads the list of flows relies on it.</summary>
    public const int MostVersions = 4096;

    /// <summary>Puts a checked version into the tables. The code of the refusal, or null: it is there now.</summary>
    public static (string? Refused, BlockChange? Change) Publish(BlockStore t, string flow, string version, string json)
    {
        var (read, h) = (BlockDefinition.Read(json), AboutFlow(t, flow));
        if (read.Hash is not { } hash || read.Name != flow) return ("wrong_type", null);
        // A version never changes.
        if (h.Calm && h.Whole.TryGetValue(version, out var there)) return (there.Hash == hash ? null : BrainFlowReasons.VersionTaken, null);
        // Only what is lost may be put back, exactly, and only if nothing else contradicts.
        var back = h.Calm && h.Lost.TryGetValue(version, out var mark) && mark.Hash == hash;
        if (!back && !h.Sound) return (BrainFlowReasons.VersionTaken, null);
        // Publications come one after the other (BlockAlone.Flows), so two at once can't both take the last place.
        if (!back && t.Flows.Keys.Union(t.Marks.Keys).Count() >= MostVersions) return (BrainFlowReasons.TooManyVersions, null);
        return (null, new BlockChange { Published = (new(flow, version), json, back ? null : new BlockMarkRow(flow, version, hash, false)) });
    }

    /// <summary>On its mark and in the list, also if one of the two says it already.</summary>
    public static (string? Refused, BlockChange? Change) Withdraw(BlockStore t, string flow, string version)
        => new BlockKey(flow, version) is var key && !t.Shop.Marks.TryGetValue(key, out var mark) ? (BlockRefusals.NoBlockVersion, null)
            : mark.Withdrawn && t.Withdrawn.Contains(key) ? (null, null) : (null, new BlockChange { Withdrawn = key });

    /// <summary>
    /// What the shared tables have to say after this cell has read an index. <paramref name="says"/>: a start takes a version (true), is told
    /// that there is none (false), or neither. An older index changes nothing, and one that opened a flow never closes it again: cells of
    /// two kinds may read the same one.
    /// </summary>
    public static BlockChange? Open(BlockStore t, long seq, IEnumerable<(string Flow, bool? Startable)> says)
    {
        var all = new List<(string, bool, long, bool)>();
        foreach (var (flow, startable) in says)
            if (!t.Shop.Openings.TryGetValue(flow, out var was)) { if (startable is true) all.Add((flow, true, seq, true)); }
            else if (seq >= was.Seq && startable is { } open && open != was.Open && (open || seq > was.Seq)) all.Add((flow, open, seq, true));
            else if (seq > was.Seq) all.Add((flow, was.Open, seq, false));
        return all.Count == 0 ? null : new BlockChange { Openings = all };
    }

    /// <summary>
    /// The version a new run takes: the newest one that isn't withdrawn. If anything of this flow is damaged or lost, or the tables and the
    /// signed store don't say the same, there is none: an older one never takes its place silently.
    /// </summary>
    /// <param name="said">What the signed store says; null only where there is no such store.</param>
    public static (string? Version, BlockFlow? Flow, BlockReply? No) Newest(BlockStore t, string flow, BlockPublished? said, int have)
    {
        static (string?, BlockFlow?, BlockReply?) No(BlockReply no) => (null, null, no);
        var h = AboutFlow(t, flow);
        if (h is { Some: true, Sound: false }) return No(Unclear("flow_damaged"));
        var opening = t.Openings.GetValueOrDefault(flow);
        // Another cell may start it already. Then nobody is told any more that there is none.
        if (said is { Refused: BlockRefusals.NoBlockVersion } && opening is { Open: true }) return No(new BlockReply(Refused(BlockRefusals.Unavailable), Why: "flow_differs"));
        if (said is { Refused: { } code }) return No(Refused(code));
        if (said is { Version: null }) return No(Unclear("flow_unclear"));
        if (!h.Some) return No(said is null ? Refused(BlockRefusals.NoBlockVersion) : new BlockReply(Refused(BlockRefusals.Unavailable), Why: "flow_not_in_tables"));
        var newest = h.Whole.Keys.Where(v => !t.Withdrawn.Contains(new(flow, v))).MaxBy(FlowSemVer.Parse);
        // Both are right again as soon as the tables were brought up to the store, or this cell to the store another one has read.
        if (said is not null && (newest != said.Version || h.Whole[newest!].Hash != said.Hash)) return No(new BlockReply(Refused(BlockRefusals.Unavailable), Why: "flow_differs"));
        if (newest is null) return No(Refused(BlockRefusals.Withdrawn));
        if (h.Whole[newest].Flow is not { } found) return No(Unclear("flow_damaged"));
        if (found.Unfit(have) is { } unfit) return No(Refused(unfit));
        if (said is not null && opening is not { Open: true }) return No(new BlockReply(Refused(BlockRefusals.Unavailable), Why: "flow_differs"));
        return said is not null && opening!.For < Pause ? No(new BlockReply(Refused(BlockRefusals.Unavailable), Why: Opening)) : (newest, found, null);
    }

    /// <summary>Every whole version that isn't withdrawn or written in another form; and every stored version that anything says is withdrawn.</summary>
    /// <param name="said">What the signed store says of a flow.</param>
    /// <param name="off">What the signed store says is withdrawn. A version that isn't stored here has no run, so it isn't named.</param>
    public static (List<BlockFlowEntry> Flows, List<WithdrawnFlowVersion> Withdrawn) Catalog(BlockStore t, Func<string, BlockPublished?> said, IEnumerable<BlockKey> off, int have)
    {
        var withdrawn = off.Where(k => t.Shop.Flows.ContainsKey(k) || t.Marks.ContainsKey(k)).Concat(t.Shop.Withdrawn).Concat(t.Marks.Where(m => m.Value.Withdrawn && m.Key == new BlockKey(m.Value.Flow, m.Value.Version)).Select(m => m.Key)).ToHashSet();
        var flows = new List<BlockFlowEntry>();
        foreach (var name in t.Flows.Keys.Select(k => k.Flow).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var (takes, _, _) = Newest(t, name, said(name), have);
            foreach (var (version, stored) in AboutFlow(t, name).Whole.OrderBy(w => FlowSemVer.Parse(w.Key)))
                if (stored.Flow is { IsOlder: false } f && !withdrawn.Contains(new(name, version)))
                    flows.Add(new BlockFlowEntry
                    {
                        Flow = name, Version = version, FormVersion = f.FormVersion!, Piece = f.Piece, Title = f.Title ?? name, DeliversChanges = f.DeliversChanges, Roles = f.Roles,
                        Available = version == takes && f.Blocks > 1,
                    });
        }
        return (flows, withdrawn.OrderBy(k => k.Flow, StringComparer.Ordinal).ThenBy(k => FlowSemVer.TryParse(k.Version, out var v) ? v : default).Select(k => new WithdrawnFlowVersion(k.Flow, k.Version)).ToList());
    }

    // ── The messages ────────────────────────────────────────────────────

    private static BrainCellResult<BlockRunResponse> Refused(string code) => BrainCellResult<BlockRunResponse>.Fail(BlockRefusals.StatusOf(code), code);
    private static BlockReply Unclear(string why) => new(BrainCellResult<BlockRunResponse>.Unreadable(), Why: why);

    /// <summary>
    /// The one door for a new run: no run and no refusal if the id is free. It is taken as long as anything names it, also if nobody can
    /// tell whose it is.
    /// </summary>
    private static (BlockRun? Run, BlockRunRow? Row, BlockReply? No) Known(BlockStore t, string id, BlockAsker who)
    {
        var h = AboutRun(t, id, who.Person);
        return h.Free ? default : h.Named.Count == 0 ? (null, null, Unclear("nobody_named")) : Mine(t, h, who);
    }

    /// <summary>The caller's run, and it is whole. Somebody else's run, or one that names two people, looks like none.</summary>
    private static (BlockRun? Run, BlockRunRow? Row, BlockReply? No) Mine(BlockStore t, BlockRunSeen h, BlockAsker who)
        => h.Person != who.Person ? (null, null, Refused(BlockRefusals.UnknownRun)) : Judge(t, h).Whole is { } run ? (run, h.Record, null) : (null, null, Unclear("run_damaged"));

    private static BlockReply At(BlockStore t, string id, BlockRunRow row, BlockRun run, int have, BlockChange? change = null)
    {
        var answer = new BlockRunResponse { RunId = id, Flow = row.Flow, Version = row.Version, Number = run.Number, State = run.State, Ended = run.Ended };
        if (run.Ended is not null) return new(BrainCellResult<BlockRunResponse>.Success(answer), change);
        // An older thing is never handed out; the run can still be ended.
        var flow = t.Flows[row.Key].Flow!;
        if (flow.Unfit(have) is { } unfit) return Refused(unfit);
        return new(BrainCellResult<BlockRunResponse>.Success(With(answer, flow, run.Block, flow.AtLimit(run))), change);
    }

    /// <summary>The answer with a block of an open run.</summary>
    internal static BlockRunResponse With(BlockRunResponse answer, BlockFlow flow, string block, IReadOnlyList<string> atLimit)
    {
        var handed = flow.HandedWith(block);
        return answer with
        {
            Block = block, FormVersion = flow.FormVersion, Piece = flow.Piece, Definition = handed.Definition, AppParts = handed.AppParts,
            EndsAsDone = handed.EndsAsDone, Parts = handed.Parts, Settings = handed.Settings, Texts = handed.Texts, AtLimit = atLimit,
        };
    }

    /// <summary>The whole answer is there before anything is written, and record and note are one write.</summary>
    private static BlockReply Save(BlockStore t, string id, BlockRunRow before, BlockRun run, int have)
    {
        var row = before with { Number = run.Number, Block = run.Block, Ended = run.Ended, Loops = LoopsOf(run), Taken = TakenOf(run), State = BlockFlow.Said(run.State) };
        return At(t, id, row, run, have, new BlockChange { Saved = (id, row, BlockStored.NoteOf(id, row)!) });
    }

    /// <summary>Why the values are no good. One of the type <c>id</c> has to name a whole run of the same person.</summary>
    private static string? Fields(BlockStore t, BlockAsker who, Obj declared, Obj sent, out ImmutableSortedDictionary<string, BlockValue> values)
        => BlockFlow.WhyRefused(declared, sent, out values) is { } bad ? bad
            : declared.Any(d => ((Obj)d.Value!)["type"] is "id" && sent[d.Key] is string id && !(AboutRun(t, id) is var h && h.Person == who.Person && Judge(t, h).Whole is not null)) ? BlockRefusals.InvalidState : null;

    /// <summary>The runs that these values may name, so that they are looked for.</summary>
    public static IEnumerable<string> IdsIn(Obj values) => values.Values.OfType<string>().Where(v => BlockWords.IsId(v));

    /// <param name="other">Why the id can't begin here though no table names it: a run in the other form has it.</param>
    public static BlockReply Start(BlockStore t, BlockAsker who, BlockStartRequest m, BlockPublished? said, int have, string? other = null)
    {
        if (t.Held != who.Person) throw new InvalidOperationException("the account isn't held while something is begun for it");
        // For a while after an account was deleted nothing is begun for its person.
        if (t.JustErased) return new BlockReply(Refused(BlockRefusals.Unavailable), Why: "account_deleted");
        var (run, row, no) = Known(t, m.RunId, who);
        if (no is not null) return no;
        if (run is null && other is not null) return Refused(other);
        if (row is not null && row.Computer != m.Computer) return Refused(BlockRefusals.OtherComputer);
        if (!who.Pays) return Refused(BlockRefusals.NotPaid);
        // The same start again only asks where the run is, also when it has ended. It never begins anything.
        if (run is not null) return row!.Flow != m.Flow || BlockStored.ExactJson(row.Inputs) != BlockStored.Exact(m.Inputs) ? Refused(BlockRefusals.RunIdTaken) : At(t, m.RunId, row, run, have);
        if (!m.MayBegin) return Refused(BlockRefusals.UnknownRun);
        var (version, flow, none) = Newest(t, m.Flow, said, have);
        if (none is not null) return none;
        // A step alone is never started here, it only reports.
        if (flow!.Blocks == 1) return Refused(BlockRefusals.OtherWay);
        if (Fields(t, who, flow.Inputs, m.Inputs, out var inputs) is { } bad) return Refused(bad);
        return Save(t, m.RunId, new BlockRunRow(who.Person, m.Computer, m.Flow, version!, t.Flows[new(m.Flow, version!)].Hash!, BlockFlow.Said(inputs), 0, "", null, "", "", ""), flow.First(inputs), have);
    }

    public static BlockReply Report(BlockStore t, BlockAsker who, string id, BlockReport m, int have)
    {
        var (run, row, no) = Known(t, id, who);
        if (no is not null) return no;
        if (run is null || row is null) return Refused(BlockRefusals.UnknownRun);
        if (row.Computer != m.Computer) return Refused(BlockRefusals.OtherComputer);
        if (!who.Pays) return Refused(BlockRefusals.NotPaid);
        if (row.Flow != m.Flow || row.Version != m.Version) return Refused(BlockRefusals.NotThisStep);
        if (m.Number > 0 && m.Number <= run.Taken.Count)
        {
            var before = run.Taken[m.Number - 1];
            return before.Block != m.Block ? Refused(BlockRefusals.NotThisStep)
                : before.Result != m.Result || before.State != BlockStored.Exact(m.State) ? Refused(BlockRefusals.AlreadyAnswered) : At(t, id, row, run, have) with { Result = m.Result };
        }
        // Only the number that was handed out last.
        if (m.Number != run.Number || m.Block != run.Block) return Refused(BlockRefusals.NotThisStep);
        if (run.Ended is not null) return At(t, id, row, run, have);
        var flow = t.Flows[row.Key].Flow!;
        if (flow.Unfit(have) is { } unfit) return Refused(unfit);
        if (!flow.Has(m.Block, m.Result)) return Refused(BlockRefusals.InvalidResult);
        // An end without a result carries no state.
        if (Fields(t, who, m.Result == BlockWords.Stopped ? [] : flow.StateOf(m.Block), m.State, out var state) is { } bad) return Refused(bad);
        return Save(t, id, row, flow.After(run, m.Result, state), have) with { Result = m.Result };
    }

    public static BlockReply Where(BlockStore t, BlockAsker who, string id, int have)
    {
        var (run, row, no) = Mine(t, AboutRun(t, id), who);
        return no ?? At(t, id, row!, run!, have);
    }

    /// <summary>
    /// Needs only the person, so a damaged run can be ended too. If record and note agree, its end goes into them. If not, it is written
    /// down apart: what was damaged before stays damaged after it. After this message the run is surely over.
    /// </summary>
    public static BlockReply End(BlockStore t, BlockAsker who, string id)
    {
        var h = AboutRun(t, id);
        if (h.Person != who.Person) return Refused(BlockRefusals.UnknownRun);
        var seen = Judge(t, h);
        BlockReply Over(string ended, BlockChange? change = null) => new(BrainCellResult<BlockRunResponse>.Success(new BlockRunResponse { RunId = id, Ended = ended }), change);
        if (seen.Over is { } over) return Over(over);
        if (!seen.Fair) return Over(BlockFlow.Cancelled, new BlockChange { End = BlockStored.EndOf(id, who.Person) }) with { Why = "run_damaged" };
        var row = h.Record! with { Ended = BlockFlow.Cancelled };
        return Over(BlockFlow.Cancelled, new BlockChange { Saved = (id, row, BlockStored.NoteOf(id, row)!) });
    }

    /// <summary>
    /// The person's open runs, on whatever computer they were started. No run is left out silently: a damaged one of which nobody can tell
    /// whether it is over has only its id. Null if something may be a run of this person and that can't be told: no list is better than one
    /// without it.
    /// </summary>
    public static (List<OpenBlockRun> Runs, bool More)? Active(BlockStore t, string person, string computer, int most = MostOpenRuns)
    {
        var runs = t.RunIds.Select(i => (Id: i, Seen: AboutRun(t, i))).ToList();
        if (runs.Any(r => r.Seen.Person is null && r.Seen.Named.Contains(person))) return null;
        var open = runs.Where(r => r.Seen.Person == person).Select(r => (r.Id, r.Seen.Record, Seen: Judge(t, r.Seen))).Where(r => r.Seen.Over is null)
            .Select(r => r.Seen.Whole is null ? new OpenBlockRun { RunId = r.Id }
                : new OpenBlockRun { RunId = r.Id, Flow = r.Record!.Flow, Version = r.Record.Version, Block = r.Record.Block, OnThisComputer = r.Record.Computer == computer }).ToList();
        return (open.Take(most).ToList(), open.Count > most);
    }

    /// <summary>
    /// Whole and over. That can only change with its record, its note, its definition or the ends that stand apart; the runs that an end names
    /// by its key or in itself are loaded and judged every time anyway.
    /// </summary>
    public static bool IsSettled(BlockStore t, string id) => Judge(t, AboutRun(t, id)).Whole is { Ended: not null };

    /// <summary>
    /// Everybody's runs that aren't surely over, judged as in <see cref="Active"/>: a damaged one that says it has ended still counts, because
    /// its person still has it in the list.
    /// </summary>
    public static IReadOnlyList<string> NotOver(BlockStore t) => t.RunIds.Where(i => Judge(t, AboutRun(t, i)).Over is null).ToList();

    // ── What a person's account and whoever runs the server need ─────────

    /// <summary>
    /// What goes with a person's account, and the ids of what may be the person's and can't be told apart: that stays as it is, and the
    /// answer is not "complete". That it was deleted is written down in every case, also if nothing was there.
    /// </summary>
    public static (BlockChange Change, IReadOnlyList<string> Left) Erase(BlockStore t, string person)
    {
        var runs = new List<string>();
        var ends = new HashSet<BlockEndRow>();
        var left = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var id in t.RunIds)
        {
            var h = AboutRun(t, id, person);
            if (h.Person != person) { if (h.Named.Count == 0 || h.Named.Contains(person)) left.Add(id); continue; }
            runs.Add(id);
            ends.UnionWith(h.Own.Where(e => e.Person == person));
        }
        left.UnionWith(t.Ends.Where(e => !ends.Contains(e) && (e.Person == person || BlockStored.HashOfEnd(e.Key, person) == e.Hash || BlockStored.HashOfEnd(e.Run, person) == e.Hash)).Select(e => e.Key));
        return (new BlockChange { RemovedRuns = runs.Where(i => t.Run(i) is not null || t.Note(i) is not null).ToList(), RemovedEnds = ends.ToList(), Erased = person }, left.ToList());
    }

    /// <summary>The runs in which something is wrong, and the versions of flows that nobody can start because of it.</summary>
    public static (IReadOnlyList<string> Runs, IReadOnlyList<BlockKey> Versions) Damaged(BlockStore t)
        => (t.RunIds.Where(i => Judge(t, AboutRun(t, i)).Whole is null).ToList(),
            t.Shop.Flows.Keys.Concat(t.Marks.Keys).Concat(t.Withdrawn).Select(k => k.Flow).Distinct(StringComparer.Ordinal).SelectMany(f => AboutFlow(t, f).Bad).Distinct().ToList());

    /// <summary>
    /// The mark of a version is written again from the definition that lies there. Only if the flow file that whoever runs the server hands
    /// over has the same content, and no whole run on this version says otherwise. Withdrawn is what either place says is withdrawn: a repair
    /// never lifts that.
    /// </summary>
    public static (string? Refused, BlockChange? Change) RepairMark(BlockStore t, string flow, string version, string json)
    {
        var (read, key) = (BlockDefinition.Read(json), new BlockKey(flow, version));
        if (read.Hash is not { } hash || read.Name != flow) return ("wrong_flow_file", null);
        if (!t.Shop.Flows.TryGetValue(key, out var there)) return ("definition_lost", null);
        if (there.Hash != hash) return ("other_content", null);
        if (t.RunIds.Any(i => t.Run(i)?.Key == key && t.Run(i)!.Hash != hash && AboutRun(t, i).Agree)) return ("a_run_says_otherwise", null);
        return (null, new BlockChange { Repaired = (key, new BlockMarkRow(flow, version, hash, t.Withdrawn.Contains(key) || t.Marks.TryGetValue(key, out var was) && was.Withdrawn)) });
    }

    /// <summary>
    /// The note is written again from the record as whoever runs the server has put it right. If the run was ended while it was damaged,
    /// that end goes into the record in the same write. Refused unless the run is whole after it, and if the note that is there still proves
    /// something else than the record says.
    /// </summary>
    public static (string? Refused, BlockChange? Change) RepairNote(BlockStore t, string id)
    {
        if (t.Run(id) is not { } row) return ("record_lost", null);
        // The person was looked up before anything was held.
        if (t.Held != row.Person) return ("record_changed", null);
        if (t.JustErased) return ("account_deleted", null);
        if (Disproved(t, id, row) is { } why) return (why, null);
        var h = AboutRun(t, id);
        if (h.Ended) row = row with { Ended = BlockFlow.Cancelled };
        if (BlockStored.NoteOf(id, row) is not { } note || h.Strange || h.Own.Any(e => e.Person != row.Person)) return ("record_damaged", null);
        var after = t with { Runs = new Dictionary<string, BlockRunRow>(t.Runs) { [id] = row }, Notes = new Dictionary<string, BlockNoteRow>(t.Notes) { [id] = note }, Ends = t.Ends.Except(h.Own).ToList() };
        return Judge(after, AboutRun(after, id)).Whole is null ? ("record_damaged", null) : (null, new BlockChange { Saved = (id, row, note), RemovedEnds = h.Own });
    }

    /// <summary>So long it is looked at most what a note proves.</summary>
    private static readonly TimeSpan ComparesFor = TimeSpan.FromSeconds(2);

    /// <summary>
    /// What the note that is there says against the record: it names another person, or it was written about this very record with another end
    /// or on another version, or both. Every version of which anything is left is tried with every end that is known of its flow or of the
    /// record's: a version's own definition may be the one that was exchanged. What fits is a proof, so to try more never refuses what is
    /// right. A hash that fits none of these proves nothing, and nobody can tell what was changed.
    /// A deletion of an account waits while this runs, so it ends after <see cref="ComparesFor"/>: then nobody can tell either, and the note
    /// stays as it is.
    /// </summary>
    private static string? Disproved(BlockStore t, string id, BlockRunRow row)
    {
        if (t.Note(id) is not { } note) return null;
        if (note.Person != row.Person) return "note_names_another_person";
        if (BlockStored.NotesLike(id, row) is not { } hashOf) return null;
        var since = Stopwatch.GetTimestamp();
        bool Over() => Stopwatch.GetElapsedTime(since) >= ComparesFor;
        // Every end is gone through one by one, and before each the time is looked at, so nothing here takes longer because there is more of it.
        bool Fits(BlockKey key, string hash, IEnumerable<string?> ends) => ends.TakeWhile(_ => !Over()).Any(e => hashOf(key, hash, e) == note.Hash);
        if (hashOf(row.Key, row.Hash, row.Ended) == note.Hash) return null;
        var declared = t.Shop.Flows.GroupBy(f => f.Key.Flow).ToDictionary(g => g.Key, g => g.SelectMany(f => f.Value.Flow?.Outcomes ?? []).ToHashSet<string?>(StringComparer.Ordinal), StringComparer.Ordinal);
        IEnumerable<string?> EndsOf(string flow) => new[] { row.Ended, null, BlockFlow.Cancelled }.Concat(declared.GetValueOrDefault(row.Flow) ?? []).Concat(flow == row.Flow ? [] : declared.GetValueOrDefault(flow) ?? []);
        if (Fits(row.Key, row.Hash, EndsOf(row.Flow))) return "note_proves_another_end";
        foreach (var key in t.Marks.Keys.Union(t.Flows.Keys).Union(t.Withdrawn).Append(row.Key))
        {
            // Of one that is only in the list the content is lost; it may have been the same.
            var hashes = new[] { t.Marks.TryGetValue(key, out var mark) ? mark.Hash : null, t.Flows.TryGetValue(key, out var there) ? there.Hash : null, row.Hash }.OfType<string>().Distinct();
            if (hashes.Any(h => Fits(key, h, EndsOf(key.Flow)))) return "note_proves_another_version";
            if (Over()) return "too_much_to_compare";
        }
        return null;
    }
}
