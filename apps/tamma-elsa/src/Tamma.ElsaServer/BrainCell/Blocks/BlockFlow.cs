using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using static Tamma.ElsaServer.BrainCell.Blocks.BlockFlowCheck;
using static Tamma.ElsaServer.BrainCell.Blocks.BlockWords;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>What a message was refused with. The words are the form's.</summary>
public static class BlockRefusals
{
    public const string UnknownField = "unknown_field";
    public const string InvalidState = "invalid_state";
    public const string UnknownRun = "unknown_run";
    public const string OtherComputer = "other_computer";
    public const string NotPaid = "ENTITLEMENT.TAMMA_AI_REQUIRED";
    public const string RunIdTaken = "run_id_taken";
    public const string NoBlockVersion = "no_block_version";
    public const string Withdrawn = "withdrawn";
    public const string OtherFormVersion = "other_form_version";
    public const string NotBuiltYet = "not_built_yet";
    public const string OtherWay = "other_way";
    public const string NotThisStep = "not_this_step";
    public const string AlreadyAnswered = "already_answered";
    public const string InvalidResult = "invalid_result";
    /// <summary>Not an answer: nobody can say now, and the app sends the same message again.</summary>
    public const string Unavailable = "instance_unavailable";

    public static int StatusOf(string code) => code switch
    {
        UnknownField or InvalidState or InvalidResult => 400,
        NotPaid => 403,
        UnknownRun or NoBlockVersion => 404,
        Unavailable => 503,
        _ => 409,
    };
}

/// <summary>What the app gets with a block: the block as it stands in the file, and what it uses of the file.</summary>
public sealed record BlockHanded(
    JsonElement Definition, IReadOnlyDictionary<string, string> AppParts, IReadOnlyList<string> EndsAsDone,
    JsonElement Parts, JsonElement Settings, JsonElement Texts);

/// <summary>
/// A flow in the form <c>blocks.v1</c>: the server's side of it. The server knows the outer map only: a block, its results, its declared
/// state and where each result leads. What is <c>inside</c> a block is handed to the app and never read to route a run. Nothing in here
/// changes: a message gives a new run, and the old one stays as it is.
/// </summary>
public sealed class BlockFlow
{
    public const string Form = BlockWords.Form;
    public const string Cancelled = "cancelled";

    /// <summary>Fields whose keys are words the flow chose, never fields of the form.</summary>
    private static readonly HashSet<string> OwnWords = new(StringComparer.Ordinal) { "routes", "loops", "set", "means", "opens", "takes_words", "needs", "options", "words", "lines" };

    private sealed record Block(Obj Json, Obj Routes, Obj State, BlockHanded Handed);

    private readonly Obj _flow;
    private readonly Obj _inputs;
    private readonly List<string> _order = [];
    private readonly Dictionary<string, Block> _blocks = new(StringComparer.Ordinal);

    private BlockFlow(Obj flow, string? formVersion)
    {
        _flow = flow;
        FormVersion = formVersion;
        _inputs = Section(flow, "inputs");
        if (formVersion != BlockWords.Version) return;
        Piece = BlockPieces.Of(flow, BlockAppList.Built);
        foreach (Obj? json in (Arr)flow["stages"]!)
        {
            var id = Text(json!, "stage_id");
            _order.Add(id);
            _blocks[id] = new Block(json!, Section(json!, "routes"), Section(json!, "state"), Hand(json!));
        }
    }

    /// <summary>The version of the form it is written in; null if it names none.</summary>
    public string? FormVersion { get; }
    /// <summary>The piece of the form it needs; 0 if it is written in another version of the form.</summary>
    public int Piece { get; }
    public string? Id => _flow.GetValueOrDefault("workflow_id") as string;
    public string? Title => _flow.GetValueOrDefault("title") as string;
    public int Blocks => _order.Count;
    /// <summary>The words a run of it can end with.</summary>
    public IEnumerable<string> Outcomes => (_flow.GetValueOrDefault("outcomes") as Arr ?? []).OfType<string>();

    /// <summary>
    /// A flow file as it stands; null if it can't be read. It is not checked again by the rules of today: that was done when it was
    /// published, and its hash shows that it is still the same. An older form keeps only what a refusal needs.
    /// </summary>
    internal static BlockFlow? Of(Obj flow)
    {
        try
        {
            if (!flow.TryGetValue("form_version", out var version)) return new BlockFlow(flow, null);
            return version is string said ? new BlockFlow(flow, said) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static BlockFlow? Read(string json) => BlockStored.ObjectIn(json) is { } flow ? Of(flow) : null;

    private IEnumerable<Obj> Steps => _order.Select(b => Section(_blocks[b].Json, "inside")).Concat(Section(_flow, "parts").Values.Cast<Obj>()).SelectMany(m => (Arr)m["stages"]!).Cast<Obj>();

    /// <summary>The roles its steps name, each once, in the order of the file.</summary>
    public IReadOnlyList<string> Roles => Steps.Select(s => s.GetValueOrDefault("role")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>A step of it does something that leaves the person's working copy.</summary>
    public bool DeliversChanges => Steps.Any(s => s.ContainsKey("actions") || s.GetValueOrDefault("kind") is "action");

    /// <summary>Why a run of it can't go on here; null if it can. An older or later thing is never handed out.</summary>
    /// <param name="have">The piece of the form that is switched on.</param>
    public string? Unfit(int have) => FormVersion != BlockWords.Version ? BlockRefusals.OtherFormVersion : Piece > have ? BlockRefusals.NotBuiltYet : null;

    public BlockHanded HandedWith(string block) => _blocks[block].Handed;

    // ── A run ───────────────────────────────────────────────────────────

    internal Obj Inputs => _inputs;
    internal Obj StateOf(string block) => _blocks[block].State;
    internal IReadOnlyList<string> BlockIds => _order;
    internal IEnumerable<string> ResultsOf(string block) => _blocks[block].Routes.Keys;
    internal bool Has(string block, string result) => _blocks[block].Routes.ContainsKey(result);

    /// <summary>It is written in another version of the form.</summary>
    internal bool IsOlder => FormVersion != BlockWords.Version;

    /// <summary>Where every run begins.</summary>
    internal BlockRun First(ImmutableSortedDictionary<string, BlockValue> inputs) => new()
    {
        Inputs = inputs, Block = _order[0], Number = 1, Ended = null, Loops = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal), Taken = [],
        State = _blocks.Values.SelectMany(b => b.State).ToImmutableSortedDictionary(f => f.Key, f => BlockValue.Of(((Obj)f.Value!)["default"]), StringComparer.Ordinal),
    };

    /// <summary>The run after this report, as a new one; the old one isn't touched.</summary>
    internal BlockRun After(BlockRun run, string result, ImmutableSortedDictionary<string, BlockValue> state)
        => Follow(run with { State = run.State.SetItems(state), Taken = run.Taken.Add(new(run.Block, result, Said(state))) }, _blocks[run.Block].Routes[result]);

    /// <summary>Where the saved reports lead, played one after the other from the start. Null if they can't be the reports of one run.</summary>
    internal BlockRun? Played(Obj inputs, IReadOnlyList<TakenReport> taken)
    {
        if (WhyRefused(_inputs, inputs, out var values) is not null) return null;
        var run = First(values);
        foreach (var report in taken)
        {
            if (run.Ended is not null || report.Block != run.Block || !Has(run.Block, report.Result)) return null;
            if (BlockStored.ObjectIn(report.State) is not { } state || WhyRefused(report.Result == Stopped ? [] : StateOf(run.Block), state, out var said) is not null) return null;
            run = After(run, report.Result, said);
        }
        return run;
    }

    /// <summary>
    /// The outer counters of the run's block that are used up: the next time their way is wanted, <c>else</c> is taken. The app has to
    /// know it before it reports.
    /// </summary>
    public IReadOnlyList<string> AtLimit(BlockRun run) => CountersOf(run.Block).Where(l => IsUsedUp(run, l)).ToList();

    /// <summary>The outer counters that the ways of this block use.</summary>
    internal IReadOnlyList<string> CountersOf(string block)
        => _blocks[block].Routes.Values.SelectMany(Every).Select(t => t.GetValueOrDefault("loop")).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private bool IsUsedUp(BlockRun run, string loop)
        => run.Loops.GetValueOrDefault(loop) >= (BigInteger)Section(Section(_flow, "settings"), Text(Section(Section(Section(_flow, "loops"), loop), "max"), "setting"))["default"]!;

    private BlockRun Follow(BlockRun run, object? way)
    {
        while (way is Obj t)
        {
            if (t.TryGetValue("if", out var test))
            {
                way = t[Holds((Obj)test!, f => (run.State.TryGetValue(f, out var v) ? v : run.Inputs[f]).Value) ? "then" : "else"];
                continue;
            }
            // A limit of 3: three times the way is taken, the fourth time `else`.
            if (t.GetValueOrDefault("loop") is string loop)
            {
                if (IsUsedUp(run, loop)) { way = t["else"]; continue; }
                run = run with { Loops = run.Loops.SetItem(loop, run.Loops.GetValueOrDefault(loop) + 1) };
            }
            if (t.GetValueOrDefault("reset") is Arr back) run = run with { Loops = run.Loops.SetItems(back.Cast<string>().Select(l => KeyValuePair.Create(l, 0))) };
            return t.GetValueOrDefault("goto") is string to ? At(run, to) : run with { Ended = Text(t, "end") };
        }
        return At(run, _order[_order.IndexOf(run.Block) + 1]);
    }

    private static BlockRun At(BlockRun run, string block) => run with { Block = block, Number = run.Number + 1 };

    // ── What arrives ────────────────────────────────────────────────────

    /// <summary>
    /// The one check of a <c>state</c> or of <c>inputs</c> as they arrive; null when every declared field is there with an allowed value, and
    /// nothing else.
    /// </summary>
    internal static string? WhyRefused(Obj fields, Obj sent, out ImmutableSortedDictionary<string, BlockValue> values)
    {
        values = ImmutableSortedDictionary.Create<string, BlockValue>(StringComparer.Ordinal);
        if (sent.Keys.Any(k => !fields.ContainsKey(k))) return BlockRefusals.UnknownField;
        if (sent.Count != fields.Count || sent.Any(s => !Fits((Obj)fields[s.Key]!, s.Value))) return BlockRefusals.InvalidState;
        values = sent.ToImmutableSortedDictionary(s => s.Key, s => BlockValue.Of(s.Value), StringComparer.Ordinal);
        return null;
    }

    internal static string Said(ImmutableSortedDictionary<string, BlockValue> values) => BlockJson.Said(values.ToDictionary(v => v.Key, v => v.Value.Value));

    // ── What goes out ───────────────────────────────────────────────────

    private BlockHanded Hand(Obj block)
    {
        var parts = Section(_flow, "parts");
        var own = new[] { "on_message", "on_failed" }.Where(k => _flow.GetValueOrDefault(k) is string p && parts.ContainsKey(p)).ToDictionary(k => k, k => Text(_flow, k), StringComparer.Ordinal);
        var inside = block["inside"];
        var need = new HashSet<string>(StringComparer.Ordinal);
        var todo = new Stack<object?>([inside, .. own.Values.Select(p => new Obj { ["part"] = p })]);
        while (todo.TryPop(out var x))
            foreach (var p in NamedIn(x, false, "part", "on_failed")) if (parts.ContainsKey(p) && need.Add(p)) todo.Push(parts[p]);
        var used = Only(parts, need);
        var all = new Arr { inside, used };
        return new BlockHanded(Json(block), own,
            ((Arr)block["options"]!).Cast<string>().Where(o => Leaves(Section(block, "routes")[o]).Any(t => t is Obj way && way.TryGetValue("end", out var end) && end is not Stopped)).ToList(),
            Json(used), Json(Only(Section(_flow, "settings"), NamedIn(all, false, "setting"))), Json(Only(Section(_flow, "texts"), NamedIn(all, false, "question"))));
    }

    private static Obj Only(Obj all, IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        return all.Where(x => wanted.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    }

    /// <summary>Everything that these fields name, at any depth.</summary>
    /// <param name="words">The keys of this object are words the flow chose, so none of them is a field.</param>
    private static IEnumerable<string> NamedIn(object? value, bool words, params string[] fields) => value switch
    {
        Arr list => list.SelectMany(x => NamedIn(x, false, fields)),
        Obj o => o.SelectMany(x => x.Value is string name ? (!words && fields.Contains(x.Key) ? [name] : []) : NamedIn(x.Value, !words && OwnWords.Contains(x.Key), fields)),
        _ => [],
    };

    private static JsonElement Json(object? value)
    {
        using var doc = JsonDocument.Parse(BlockJson.Said(value), new JsonDocumentOptions { MaxDepth = 1000 });
        return doc.RootElement.Clone();
    }
}
