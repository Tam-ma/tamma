using System.Collections.Immutable;
using System.Numerics;
using System.Text.RegularExpressions;
using static Tamma.ElsaServer.BrainCell.Blocks.BlockWords;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// The check of a flow in the form <c>blocks.v1</c>, version 4.0, with the codes of the form. Each pass starts only if the one before
/// found nothing: the shape (<see cref="BlockShape"/>); the piece it needs (<see cref="BlockPieces"/>); that everything it names exists
/// and fits; the rules about ways, on one map of the whole flow (<see cref="BlockMap"/>); and what the server may see of an answer.
/// After the second pass a flow has only what <see cref="BlockPieces.Built"/> brings, so the later passes know nothing of the rest.
/// </summary>
public sealed partial class BlockFlowCheck
{
    /// <summary>So many combinations of values two ways may need to be told apart.</summary>
    private const int MostTries = 10_000;

    private static readonly string[] Failures = ["failed", "blocked", "cannot"];
    private static readonly string[] Nobody = ["nobody_left", "nobody_free"];
    /// <summary>Results that say nothing about the work itself.</summary>
    private static readonly HashSet<string> NoGoodResult = [.. Failures, NotAllowed, .. Nobody, "unknown"];
    private static readonly string[] Levels = ["always_asks", "only_the_person_changes_it", "level"];

    private readonly BlockAppList _list;
    private readonly CancellationToken _ct;
    private readonly List<BlockProblem> _bad = [];
    private readonly Obj _flow, _settings, _inputs, _texts, _outerLoops;
    private readonly List<BlockInFlow> _blocks;
    private readonly List<string> _ids;
    /// <summary>For each block the blocks that can come right after it.</summary>
    private readonly Dictionary<string, HashSet<string>> _follows;
    private readonly Dictionary<string, HashSet<string>> _after = new(StringComparer.Ordinal);

    /// <summary>What is wrong with a flow; empty if it is good for this engine. It stops with an exception when <paramref name="ct"/> says so.</summary>
    internal static IReadOnlyList<BlockProblem> Check(object? spec, CancellationToken ct = default)
    {
        var list = BlockAppList.Built;
        if (BlockShape.Check(spec, list) is { Count: > 0 } shape) return shape;
        var flow = (Obj)spec!;
        if (BlockPieces.Later(flow, list, BlockPieces.Built).ToList() is { Count: > 0 } later) return later;
        var check = new BlockFlowCheck(flow, list, ct);
        check.Names();
        if (check._bad.Count == 0) check.Rules();
        if (check._bad.Count == 0) { check.TellApart(); check.WhatTheServerSees(); }
        return check._bad.Distinct().ToList();
    }

    private BlockFlowCheck(Obj flow, BlockAppList list, CancellationToken ct)
    {
        (_flow, _list, _ct) = (flow, list, ct);
        _settings = Section(flow, "settings");
        _inputs = Section(flow, "inputs");
        _texts = Section(flow, "texts");
        _outerLoops = Section(flow, "loops");
        _blocks = ((Arr)flow["stages"]!).Select(b => new BlockInFlow((Obj)b!)).ToList();
        _ids = _blocks.Select(b => b.Id).ToList();
        _follows = _blocks.Select((b, i) => (b.Id, To: b.Routes.Values.SelectMany(Leaves)
            .Select(t => t is Obj o ? o.GetValueOrDefault("goto") as string : i + 1 < _ids.Count ? _ids[i + 1] : null).OfType<string>().ToHashSet(StringComparer.Ordinal)))
            .ToDictionary(x => x.Id, x => x.To, StringComparer.Ordinal);
    }

    private void No(string code, string where) => _bad.Add(new(code, where));

    // ── Reading a flow of the right shape ───────────────────────────────

    internal static Obj Section(Obj of, string name) => of.GetValueOrDefault(name) as Obj ?? [];
    internal static string Text(Obj of, string name) => (string)of[name]!;
    private static IEnumerable<string> Texts(Obj of, string name) => (of.GetValueOrDefault(name) as Arr)?.Cast<string>() ?? [];

    /// <summary>Every single way that a written one can lead on, whatever a test or a limit decides.</summary>
    internal static IEnumerable<object?> Leaves(object? way)
        => way is not Obj t ? [way] : (t.ContainsKey("goto") || t.ContainsKey("end") ? new object?[] { t } : []).Concat(Inner(t).SelectMany(Leaves));

    /// <summary>A written way and all that are written in it.</summary>
    internal static IEnumerable<Obj> Every(object? way) => way is not Obj t ? [] : Inner(t).SelectMany(Every).Prepend(t);

    private static IEnumerable<object?> Inner(Obj t) => new[] { "then", "else", "outside" }.Where(t.ContainsKey).Select(k => t[k]);
    private static IEnumerable<Obj> TestsIn(object? way) => Every(way).Where(t => t.ContainsKey("if")).Select(t => (Obj)t["if"]!);
    private static bool OnlyStops(object? way) => Leaves(way).All(t => t is Obj o && o.GetValueOrDefault("end") is Stopped);

    internal sealed class StepInBlock(Obj s)
    {
        public Obj Json => s;
        public string Id { get; } = Text(s, "stage_id");
        public string Kind { get; } = Text(s, "kind");
        public string? Who { get; } = s.GetValueOrDefault("who") as string;
        public HashSet<string> Options { get; } = Texts(s, "options").ToHashSet(StringComparer.Ordinal);
        public Obj Routes { get; } = Section(s, "routes");
        public object? WithoutIt { get; } = s.GetValueOrDefault("without_it");
        public Obj? Check { get; } = s.GetValueOrDefault("check") as Obj;
        public IEnumerable<object?> Ways => WithoutIt is null ? Routes.Values : Routes.Values.Append(WithoutIt);
    }

    internal sealed class BlockInFlow(Obj b)
    {
        public IReadOnlyList<string> Results { get; } = Texts(b, "options").ToList();
        public string Id { get; } = Text(b, "stage_id");
        public HashSet<string> Options { get; } = Texts(b, "options").ToHashSet(StringComparer.Ordinal);
        public Obj Routes { get; } = Section(b, "routes");
        public Obj State { get; } = Section(b, "state");
        public Obj Loops { get; } = Section(Section(b, "inside"), "loops");
        public object? OnMessage { get; } = Section(b, "inside").GetValueOrDefault("on_message");
        public List<StepInBlock> Steps { get; } = ((Arr)Section(b, "inside")["stages"]!).Select(s => new StepInBlock((Obj)s!)).ToList();
    }

    /// <summary>Every block that can come after this one, over any others.</summary>
    private HashSet<string> After(string block)
    {
        if (_after.TryGetValue(block, out var known)) return known;
        _ct.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var todo = new Stack<string>(_follows[block]);
        while (todo.TryPop(out var x))
            if (_follows.TryGetValue(x, out var next) && seen.Add(x))
                foreach (var y in next) todo.Push(y);
        return _after[block] = seen;
    }

    // ── What is named exists and fits ───────────────────────────────────

    /// <summary>The word is kept for what the app does itself.</summary>
    [GeneratedRegex(@"(?:^|(?<!commit)_)messages?(?:_|\z)", RegexOptions.CultureInvariant)] private static partial Regex AboutAMessage();
    [GeneratedRegex(@"\{([^{}]*)\}", RegexOptions.CultureInvariant)] private static partial Regex Places();

    private readonly Dictionary<string, Obj> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _owner = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _assigned = new(StringComparer.Ordinal), _usedSettings = new(StringComparer.Ordinal), _countFields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _countedBy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (HashSet<string> Options, HashSet<string> Words)> _asked = new(StringComparer.Ordinal);
    /// <summary>How many steps a name stands for, as <c>step</c> or as <c>block/step</c>.</summary>
    private readonly Dictionary<string, int> _stepNames = new(StringComparer.Ordinal);

    private void Names()
    {
        var outcomes = Texts(_flow, "outcomes").ToHashSet(StringComparer.Ordinal);
        var saysDone = Texts(_flow, "says_done").ToHashSet(StringComparer.Ordinal);
        if (!outcomes.Contains(Stopped) || _blocks.Any(b => b.Routes.GetValueOrDefault(Stopped) is not Obj { Count: 1 } way || way.GetValueOrDefault("end") is not Stopped))
            No("no_stopped", "flow: `stopped` is an outcome and a result of every block, and only ends the run");
        if (outcomes.Contains(BlockFlow.Cancelled) || _blocks.Any(b => b.Options.Contains(BlockFlow.Cancelled))) No("bad_name", $"{BlockFlow.Cancelled}: the server's own word for a run that was ended");
        if (!saysDone.IsSubsetOf(outcomes) || saysDone.Contains(Stopped)) No("bad_says_done", "flow");
        foreach (var b in _blocks)
            foreach (var (o, way) in b.Routes)
                if (o != Stopped && OnlyStops(way)) No("one_word_for_an_end", $"{b.Id}.{o}");
        foreach (var x in _settings.Keys.Concat(_inputs.Keys).Where(x => Levels.Contains(x) || _list.Has("keys", x))) No("level_is_the_persons", x);
        if (_blocks.Sum(b => b.Steps.Count) is var places && places > MostPlaces) { No("too_big", $"flow: {places} places"); return; }
        var talk = Text(_flow, "on_message");
        if (talk != "beside") No("no_such_part", "on_message");

        foreach (var (name, d) in _inputs) _known[name] = (Obj)d!;
        foreach (var b in _blocks)
        {
            _reads[b.Id] = new(StringComparer.Ordinal);
            foreach (var (name, d) in b.State)
            {
                if (_known.ContainsKey(name)) No("declared_twice", $"{b.Id}.{name}");
                _known[name] = (Obj)d!;
                _owner[name] = b.Id;
            }
            foreach (var c in b.Loops.Values) if (((Obj)c!).TryGetValue("state", out var field)) _countFields.Add((string)field!);
            foreach (var s in b.Steps)
            {
                _stepNames[s.Id] = _stepNames.GetValueOrDefault(s.Id) + 1;
                _stepNames[$"{b.Id}/{s.Id}"] = 1;
            }
        }

        Limits(_outerLoops, "flow", null);
        for (var i = 0; i < _blocks.Count; i++)
        {
            var b = _blocks[i];
            if (AboutAMessage().IsMatch(b.Id) || b.Options.Any(o => AboutAMessage().IsMatch(o))) No("message_is_an_interruption", b.Id);
            foreach (var (o, way) in b.Routes) Way(way, $"flow/{b.Id}.{o}", new WayOf(_ids, _outerLoops, i, outcomes, b.Id, null));
            Inside(b);
            if (talk != "beside" && b.OnMessage is null) No("message_leads_nowhere", b.Id);
        }

        foreach (var (question, (options, words)) in _asked)
        {
            var t = Section(_texts, question);
            Obj said = Section(t, "options"), typed = Section(t, "words"), lines = Section(t, "lines");
            if (!options.SetEquals(said.Keys) || !words.SetEquals(typed.Keys) || lines.Count > 0) No("text_missing", question);
            var texts = said.Values.Concat(typed.Values).Concat(lines.Values).Append(t.GetValueOrDefault("text")).Append(t.GetValueOrDefault("more")).OfType<string>().Concat(Texts(t, "sections"));
            foreach (var place in texts.SelectMany(x => Places().Matches(x)).Select(m => m.Groups[1].Value).Distinct().Where(x => !_list.Has("card_places", x))) No("unknown_place", $"text {question}: {place}");
        }
        foreach (var name in _texts.Keys.Where(n => !_asked.ContainsKey(n))) No("text_not_used", name);
        foreach (var name in _settings.Keys.Where(n => !_usedSettings.Contains(n))) No("setting_not_used", name);
        foreach (var (name, d) in _known)
        {
            _ct.ThrowIfCancellationRequested();
            var really = _reads.Where(r => r.Value.Contains(name)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
            if (!really.SetEquals(Texts(d, "used_by"))) No("use_differs", name);
            if (!_owner.TryGetValue(name, out var owner)) continue;
            if (!_assigned.Contains(name)) No("never_set", name);
            if (really.Any(b => b != owner && !After(owner).Contains(b))) No("user_never_comes_later", name);
        }
    }

    private void Limits(Obj loops, string where, string? block)
    {
        foreach (var (name, value) in loops)
        {
            var c = (Obj)value!;
            var at = $"{where}/{name}";
            // In the outer map the length of a list may stand here too, and there is no list.
            if (Section(c, "max").GetValueOrDefault("setting") is not string setting) { No("limit_not_a_setting", at); continue; }
            _usedSettings.Add(setting);
            if (_settings.GetValueOrDefault(setting) is not Obj s || s.GetValueOrDefault("default") is not BigInteger) { No("limit_not_a_setting", at); continue; }
            if (c.GetValueOrDefault("state") is not string field) continue;
            _assigned.Add(field);
            // One field for one counter, and it has to begin at 0.
            if (block is null || _owner.GetValueOrDefault(field) != block || _known[field] is not { } d || d["type"] is not "number" || !IsZero(d["min"]) || !IsZero(d["default"])
                || _countedBy.GetValueOrDefault(field, at) != at) No("count_not_declared", $"{at}: {field}");
            // What is reported is at most the field's highest value. With a higher limit the counter would never reach it after a new start.
            else if (s.GetValueOrDefault("max") is not BigInteger most || most > (BigInteger)d["max"]!) No("limit_above_count", $"{at}: {field}");
            else { _reads[block].Add(field); _countedBy[field] = at; }
        }
    }

    private static bool IsZero(object? v) => v is BigInteger { IsZero: true };

    /// <summary>Where a written way stands. <paramref name="Step"/> is null in the outer map.</summary>
    private sealed record WayOf(IReadOnlyList<string> Ids, Obj Loops, int Index, IReadOnlySet<string> Ends, string Block, StepInBlock? Step);

    private void Way(object? way, string where, WayOf on)
    {
        foreach (var test in TestsIn(way))
        {
            var field = Text(test, "field");
            if (!_known.TryGetValue(field, out var d)) { No("no_such_field", $"{where}: {field}"); continue; }
            var fits = test.TryGetValue("is", out var same) ? Fits(d, same) : d["type"] is "number" && Fits(d, test["at_least"]);
            if (!fits) No("bad_test", where);
            _reads[on.Block].Add(field);
        }
        if (on.Index + 1 >= on.Ids.Count && Leaves(way).Any(t => t is not Obj)) No("nothing_next", where);
        var asks = on.Step?.Kind == "ask";
        foreach (var t in Every(way))
        {
            if (t.GetValueOrDefault("goto") is string to && !on.Ids.Contains(to)) No("no_such_step", $"{where}: {to}");
            if (t.GetValueOrDefault("end") is string end)
            {
                if (!on.Ends.Contains(end)) No("no_such_ending", $"{where}: {end}");
                if (on.Step is not null && t.GetValueOrDefault("because") is string because && AboutAMessage().IsMatch(because)) No("message_is_an_interruption", where);
                if (on.Step is not null && end == Stopped && t.ContainsKey("set")) No("stopped_carries_state", where);
            }
            foreach (var loop in Texts(t, "reset").Concat(t.GetValueOrDefault("loop") is string l ? [l] : []))
            {
                // `step.counter` is a counter of a part, and there are none yet.
                if (on.Loops.GetValueOrDefault(loop) is not Obj counter) No("no_such_loop", $"{where}: {loop}");
                else if (asks && counter.ContainsKey("state")) No("state_from_a_question", $"{where}: {loop}");
            }
            foreach (var (field, v) in Section(t, "set"))
            {
                var at = $"{where}: {field}";
                if (_owner.GetValueOrDefault(field) != on.Block) { No("not_its_field", at); continue; }
                _assigned.Add(field);
                var d = _known[field];
                if (_countFields.Contains(field)) No("count_set_by_hand", at);
                if (asks) No("state_from_a_question", at);
                if (v is Obj from)
                {
                    var input = Text(from, "input");
                    _reads[on.Block].Add(input);
                    if (!(_inputs.GetValueOrDefault(input) is Obj i && FitsInto(i, d))) No("bad_value", at);
                }
                else if (d["type"] is "id" || !Fits(d, v)) No("bad_value", at);
            }
        }
    }

    /// <summary>Whether every value of an input is one that the field allows.</summary>
    private static bool FitsInto(Obj input, Obj field) => Equals(input["type"], field["type"]) && field["type"] switch
    {
        "bool" => true,
        "number" => (BigInteger)field["min"]! <= (BigInteger)input["min"]! && (BigInteger)input["max"]! <= (BigInteger)field["max"]!,
        "word" => Texts(input, "values").All(Texts(field, "values").ToHashSet(StringComparer.Ordinal).Contains),
        _ => false,
    };

    private void Inside(BlockInFlow b)
    {
        Limits(b.Loops, b.Id, b.Id);
        var ids = b.Steps.Select(s => s.Id).ToList();
        for (var i = 0; i < b.Steps.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var s = b.Steps[i];
            var at = $"{b.Id}/{s.Id}";
            var on = new WayOf(ids, b.Loops, i, b.Options, b.Id, s);
            foreach (var (o, way) in s.Routes) Way(way, $"{at}.{o}", on);
            if (s.WithoutIt is not null) Way(s.WithoutIt, $"{at}.without_it", on);
            Step(s, at, b, ids);
        }
        // Several ways to one result: each says which it was.
        foreach (var ways in b.Steps.SelectMany(s => s.Ways.SelectMany(Leaves).OfType<Obj>().Where(t => t.ContainsKey("end")).Select(t => (Way: t, s.Id))).GroupBy(x => Text(x.Way, "end")))
            if (ways.Count() > 1)
                foreach (var (_, id) in ways.Where(x => !x.Way.ContainsKey("because"))) No("reason_missing", $"{b.Id}/{id}");
    }

    private bool Makes(StepInBlock s) => s.Kind == "task" && s.Check is null && WorkWrites(s);
    private bool WorkWrites(StepInBlock s) => _list.Names("kinds_of_work", s.Json["work"], "tools").Any(t => _list.Marks("tools", t, "writes"));

    private void Step(StepInBlock s, string at, BlockInFlow b, List<string> ids)
    {
        var o = s.Options;
        if (o.Any(x => AboutAMessage().IsMatch(x))) No("message_is_an_interruption", at);
        var tools = BlockPieces.ToolsOf(s.Json).ToList();
        foreach (var t in tools)
            if (!_list.Has("tools", t)) No("no_such_tool", $"{at}: {t}");
            else if (s.Kind == "look" && !_list.Marks("tools", t, "reads")) No("look_changes_something", $"{at}: {t}");
        foreach (var x in Texts(s.Json, "reads").Where(x => !ids.Contains(x)))
            if (_stepNames.GetValueOrDefault(x) is var found && found != 1) No(found > 1 ? "unclear_step" : "no_such_step", $"{at}: {x}");
        foreach (var f in Texts(s.Json, "reads_state"))
            if (_known.ContainsKey(f)) _reads[b.Id].Add(f); else No("no_such_field", $"{at}: {f}");
        // "End the run" and "Try again" are on the app's own card already.
        if (s.WithoutIt is not null && (s.Routes.ContainsKey("failed") || Leaves(s.WithoutIt).OfType<Obj>().Any(t => t.GetValueOrDefault("end") is Stopped || t.GetValueOrDefault("goto") is string to && to == s.Id)))
            No("bad_without_it", at);
        if (s.Kind == "task") Task(s, at, tools);
        if (s.Check is { } check && (Text(check, "good") is var good && Text(check, "not_good") is var not && (!o.Contains(good) || !o.Contains(not) || good == not || NoGoodResult.Contains(good) || NoGoodResult.Contains(not)))) No("bad_check", at);
        if (s.Kind == "ask") Question(s, at);
    }

    private void Task(StepInBlock s, string at, List<object?> tools)
    {
        if (!s.Options.Contains(NotAllowed) || s.Options.Contains("denied")) No("no_way_when_not_allowed", at);
        if (s.Options.Overlaps(Nobody)) No("bad_reviewer", at);
        var work = s.Json["work"];
        if (!_list.Has("kinds_of_work", work)) { No("bad_work", at); return; }
        foreach (var t in tools.Where(t => _list.Has("tools", t) && !_list.Names("kinds_of_work", work, "tools").Contains(t))) No("too_much_for_the_work", $"{at}: {t}");
        if (work is "review" && s.Check is null) No("bad_check", at);
        var partly = Texts(s.Json, "partly").ToList();
        if (s.Json.ContainsKey("partly") ? s.Check is not null || partly.Any(p => !s.Options.Contains(p) || NoGoodResult.Contains(p)) : Makes(s)) No("whole_or_part", at);
    }

    private void Question(StepInBlock s, string at)
    {
        var o = s.Options;
        var question = Text(s.Json, "question");
        if (!_asked.TryGetValue(question, out var asked)) _asked[question] = asked = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        asked.Options.UnionWith(o);
        var words = Section(s.Json, "takes_words").Keys;
        asked.Words.UnionWith(words);
        var no = s.Json.GetValueOrDefault("no") as string;
        if (no is not null && (!o.Contains(no) || o.Count < 2)) No("no_way_for_no", at);
        if (words.Any(w => !o.Contains(w))) No("bad_words", at);
        if (s.Who == "by_level" && (s.Json.GetValueOrDefault("yes") is string yes ? !o.Contains(yes) || yes == no : !o.Contains(no!) || o.Count > 2)) No("bad_yes", at);
        if (s.Who != "orchestrator") return;
        var handover = Text(s.Json, "handover");
        if (!o.Contains(handover)) No("no_way_to_the_person", at);
        if (!o.Where(x => x != handover).ToHashSet(StringComparer.Ordinal).SetEquals(Section(s.Json, "means").Keys)) No("choice_without_meaning", at);
    }

    // ── The rules about ways ────────────────────────────────────────────

    /// <summary>These help the one who draws a flow. What happens in a run the app decides in that moment, by its own rules.</summary>
    private void Rules()
    {
        var map = new BlockMap(_blocks, _ct);
        foreach (var place in map.NeverReached()) No("never_reached", place);
        foreach (var b in _blocks)
            foreach (var o in b.Options.Where(o => o != Stopped && !map.Given.Contains((b.Id, o)))) No("option_never_given", $"{b.Id}: {o}");
        if (map.CircleWithoutCount() is { } circle) No("circle_without_count", circle);
        foreach (var b in _blocks) Direct(b);
    }

    /// <summary>A place in the same block, or the end of the block.</summary>
    private readonly record struct Next(bool Ends, string Name);

    /// <summary>Mistakes that stand in one step: they can be seen without following a way.</summary>
    private void Direct(BlockInFlow b)
    {
        var by = b.Steps.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var full = UsedUp(b.Loops);
        for (var i = 0; i < b.Steps.Count; i++)
        {
            var s = b.Steps[i];
            var index = i;
            HashSet<Next> To(string option) => Leaves(s.Routes[option])
                .Select(t => t is not Obj way ? new Next(false, b.Steps[index + 1].Id) : way.TryGetValue("goto", out var to) ? new Next(false, (string)to!) : new Next(true, Text(way, "end"))).ToHashSet();
            bool Asks(Next n, params string[] who) => !n.Ends && who.Contains(by[n.Name].Who);
            var at = $"{b.Id}/{s.Id}";
            // Sections of which text?
            if (s.Kind == "ask" && Section(_texts, Text(s.Json, "question")).ContainsKey("sections") && !s.Json.ContainsKey("reads")) No("bad_sections", at);
            if (s.Kind == "ask" && s.Json.GetValueOrDefault("no") is string no && To(no) is var refused && s.Options.Any(o => o != no && To(o).Overlaps(refused))) No("no_way_for_no", at);
            if (s.Kind == "ask" && Section(s.Json, "takes_words").Keys.Any(o => To(o).Any(n => n.Ends))) No("bad_words", at);
            if (s.Who == "orchestrator")
            {
                foreach (var (o, means) in Section(s.Json, "means"))
                    if (means is string && Surely(b.Steps, i, o, full) is { } really && !really.Equals(means)) No("bad_meaning", $"{at}.{o}: it says {means}");
                if (To(Text(s.Json, "handover")).Any(n => n.Ends || !(Asks(n, "person", "by_level") || by[n.Name].Kind is "look" or "record"))) No("no_way_to_the_person", at);
            }
            if (s.Kind == "task" && s.Routes.ContainsKey(NotAllowed) && To(NotAllowed).Any(n => !n.Ends && n.Name == s.Id || Asks(n, "orchestrator"))) No("not_allowed_leads_on", at);
        }
    }

    /// <summary>
    /// Does this choice go back or go on, as long as its counter has tries left? Null: it is for the app to say. Sure are
    /// only an end, the question itself, which is neither, and a step it reads that makes work. The order in the file says nothing.
    /// </summary>
    /// <param name="zero">The counters whose limit in the file is 0: the person can give them more.</param>
    private static string? Surely(List<StepInBlock> steps, int asking, string option, ImmutableDictionary<string, bool> zero)
    {
        var way = steps[asking].Routes[option];
        var been = new HashSet<int>();
        var at = asking;
        while (true)
        {
            var t = way as Obj;
            if (t is not null && (t.ContainsKey("if") || t.GetValueOrDefault("loop") is string l && (been.Count > 0 || zero.ContainsKey(l)))) return null;
            if (t?.ContainsKey("end") == true) return "goes_on";
            at = t is null ? at + 1 : steps.FindIndex(s => s.Id == Text(t, "goto"));
            var next = steps[at];
            if (at == asking) return "neither";
            if (next.Kind == "task" && next.Check is null && next.Json.GetValueOrDefault("work") is not "review" && Texts(steps[asking].Json, "reads").Contains(next.Id)) return "goes_back";
            if (next.Kind is not ("look" or "record") || next.Routes.Count != 1 || !been.Add(at)) return null;
            way = next.Routes.Values.First();
        }
    }

    // ── Two results are two ─────────────────────────────────────────────

    /// <summary>
    /// Two results of a block are two only if something else can follow. It follows both ways together through every value and counter
    /// that makes a difference, until one moment is found where they lead to different places.
    /// </summary>
    private void TellApart()
    {
        var full = UsedUp(_outerLoops);
        for (var i = 0; i < _blocks.Count; i++)
        {
            var b = _blocks[i];
            var index = i;
            Next Place(object? way) => way is not Obj t ? new(false, _ids[index + 1]) : t.TryGetValue("goto", out var to) ? new(false, (string)to!) : new(true, Text(t, "end"));
            var plain = new List<(Next To, List<string> Options)>();
            var tested = new List<string>();
            // In the order of the results, so that the order of the names in the file changes nothing.
            foreach (var o in b.Results)
            {
                var way = b.Routes[o];
                if (way is Obj t && (t.ContainsKey("if") || t.ContainsKey("loop"))) { tested.Add(o); continue; }
                var to = Place(way);
                if (plain.FirstOrDefault(p => p.To == to).Options is { } same) same.Add(o);
                else plain.Add((to, [o]));
            }
            foreach (var (_, same) in plain.Where(x => x.Options.Count > 1)) No("same_way_twice", $"{b.Id}: {string.Join(", ", same)}");
            var tries = 0;
            foreach (var (one, other) in tested.SelectMany((o, n) => tested.Take(n).Concat(plain.Select(x => x.Options[0])).Select(p => (o, p))))
            {
                var differ = false;
                foreach (var (x, y) in Together(b.Routes[one], b.Routes[other], full))
                {
                    _ct.ThrowIfCancellationRequested();
                    differ = Place(x) != Place(y);
                    if (++tries > MostTries || differ) break;
                }
                if (tries > MostTries) { No("too_many_ways", $"{b.Id}: its results can go in more than {MostTries} ways together"); break; }
                if (!differ) No("same_way_twice", $"{b.Id}: {one}, {other}");
            }
        }
    }

    /// <summary>The counters whose limit in the file is 0. An outer one is used up from the beginning.</summary>
    private ImmutableDictionary<string, bool> UsedUp(Obj loops)
        => loops.Where(l => IsZero(Section(_settings, Text(Section((Obj)l.Value!, "max"), "setting")).GetValueOrDefault("default"))).ToImmutableDictionary(l => l.Key, _ => true, StringComparer.Ordinal);

    /// <summary>
    /// Every way these two results can go at the same moment: with one value for each field and one state for each counter, so never a
    /// pair that can't happen.
    /// </summary>
    private IEnumerable<(object? One, object? Other)> Together(object? first, object? second, ImmutableDictionary<string, bool> full)
    {
        var todo = new Stack<(object? One, object? Other, ImmutableDictionary<string, object> Values, ImmutableDictionary<string, bool> UsedUp)>();
        todo.Push((first, second, ImmutableDictionary.Create<string, object>(StringComparer.Ordinal), full));
        while (todo.TryPop(out var now))
        {
            var (one, other, values, usedUp) = now;
            bool Decides(object? way) => way is Obj t && (t.ContainsKey("if") || t.GetValueOrDefault("loop") is string l && usedUp.GetValueOrDefault(l, true));
            if (!Decides(one) && !Decides(other)) { yield return (one, other); continue; }
            var isFirst = Decides(one);
            var way = (Obj)(isFirst ? one : other)!;
            (object?, object?) With(object? next) => isFirst ? (next, other) : (one, next);
            if (way.GetValueOrDefault("if") is Obj test)
            {
                var field = Text(test, "field");
                var (holds, not) = Split(_known[field], values.GetValueOrDefault(field), test);
                foreach (var (left, to) in new[] { (holds, "then"), (not, "else") })
                    if (left is not null && With(way[to]) is var (a, b)) todo.Push((a, b, values.SetItem(field, left), usedUp));
                continue;
            }
            var loop = Text(way, "loop");
            if (!usedUp.ContainsKey(loop)) todo.Push((one, other, values, usedUp.SetItem(loop, false)));
            if (With(way["else"]) is var (c, d)) todo.Push((c, d, values, usedUp.SetItem(loop, true)));
        }
    }

    /// <summary>The numbers that are left for a field: from, to, and those in between that it surely isn't.</summary>
    private sealed record Range(BigInteger From, BigInteger To, ImmutableHashSet<BigInteger> Out)
    {
        public Range? Tight()
        {
            var (from, to) = (From, To);
            while (Out.Contains(from)) from++;
            while (Out.Contains(to)) to--;
            return from <= to ? this with { From = from, To = to } : null;
        }
    }

    /// <summary>What is known about a field, parted by one test: where it holds and where it doesn't. Null where no value is left.</summary>
    private static (object? Holds, object? Not) Split(Obj field, object? known, Obj test)
    {
        if (field["type"] is "number")
        {
            var r = known as Range ?? new Range((BigInteger)field["min"]!, (BigInteger)field["max"]!, []);
            if (test.TryGetValue("at_least", out var least))
                return ((r with { From = BigInteger.Max(r.From, (BigInteger)least!) }).Tight(), (r with { To = BigInteger.Min(r.To, (BigInteger)least! - 1) }).Tight());
            var x = (BigInteger)test["is"]!;
            return (r.From <= x && x <= r.To && !r.Out.Contains(x) ? new Range(x, x, []) : null, (r with { Out = r.Out.Add(x) }).Tight());
        }
        var all = known as ImmutableHashSet<object> ?? (field["type"] is "bool" ? [true, false] : [.. Texts(field, "values")]);
        var same = test["is"]!;
        return (all.Contains(same) ? ImmutableHashSet.Create(same) : null, all.Remove(same) is { Count: > 0 } rest ? rest : null);
    }

    /// <summary>Whether a field has the value a test asks for.</summary>
    internal static bool Holds(Obj test, Func<string, object?> value)
        => value(Text(test, "field")) is var v && test.TryGetValue("is", out var same) ? Equals(v, same) : (BigInteger)v! >= (BigInteger)test["at_least"]!;

    // ── What the server may see ─────────────────────────────────────────

    /// <summary>
    /// A block in which an answer or words can change the result has one result besides <c>stopped</c>, no field and no count, and the run
    /// never comes back to it. Every block after it has one result and no field either. So nothing that reaches the server tells an answer.
    /// </summary>
    private void WhatTheServerSees()
    {
        var plain = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var asking = new List<string>();
        foreach (var b in _blocks)
        {
            var results = b.Options.Count(o => o != Stopped);
            List<string> shows = results != 1 ? [$"{results} results"] : [];
            if (b.State.Count > 0) shows.Add("a field");
            plain[b.Id] = [.. shows];
            if (b.Routes.Values.SelectMany(Every).Any(t => t.ContainsKey("loop"))) shows.Add("a count");
            if (After(b.Id).Contains(b.Id)) shows.Add("the run comes back to it");
            var why = b.Steps.Where(CanTell).Select(s => s.Id).ToList();
            if (why.Count > 0) asking.Add(b.Id);
            if (why.Count > 0 && shows.Count > 0) No("box_that_asks", $"{b.Id}: {string.Join(", ", shows)}, and an answer can change the result at {string.Join(", ", why)}");
            // A check judges the work, so it never changes it.
            foreach (var s in b.Steps.Where(s => s.Kind == "task" && s.Check is not null && (WorkWrites(s) || BlockPieces.ToolsOf(s.Json).Any(t => _list.Marks("tools", t, "writes")))))
                No("check_that_writes", $"{b.Id}/{s.Id}");
        }
        foreach (var n in asking)
            foreach (var x in After(n).Where(x => plain[x].Count > 0)) No("box_that_asks", $"{x}: {string.Join(", ", plain[x])}, and it can come after the question in {n}");
    }

    /// <summary>What a person says at this step, or lets go through, can change the result of its block.</summary>
    private static bool CanTell(StepInBlock s)
        => s.Kind == "ask" || s.WithoutIt is not null || Texts(s.Json, "partly").Any()
           || s.Kind == "task" && (s.Check is not null || !OnlyStops(s.Routes[NotAllowed]));
}
