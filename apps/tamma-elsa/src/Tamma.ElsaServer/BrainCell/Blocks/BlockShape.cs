using System.Numerics;
using static Tamma.ElsaServer.BrainCell.Blocks.BlockWords;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>What is wrong with a flow, and where. The code is the form's own; the place can quote names of the file.</summary>
public sealed record BlockProblem(string Code, string Where);

/// <summary>
/// The first pass of the check: the strict shape of a file. It knows for every object which fields are allowed, of which type, and for
/// which kind of step, also for the kinds a later piece brings. Only a file that passes it reaches the second pass.
/// </summary>
internal sealed class BlockShape
{
    private delegate void Look(object? value, string at);
    private sealed record Kind(Dictionary<string, Look> Need, Dictionary<string, Look> May);

    /// <summary>The code for a field that is missing, where the form has one of its own.</summary>
    private static readonly Dictionary<string, string> Missing = new(StringComparer.Ordinal)
    {
        ["on_message"] = "no_way_for_a_message", ["says_done"] = "bad_says_done", ["state"] = "state_missing", ["inside"] = "nothing_inside",
        ["allowed_tools"] = "no_tools_named", ["work"] = "bad_work", ["who"] = "who_missing", ["no"] = "no_way_for_no",
        ["handover"] = "no_way_to_the_person", ["means"] = "choice_without_meaning", ["question"] = "text_missing",
        ["action_key"] = "action_key_missing", ["changed"] = "action_needs_changed", ["form"] = "wrong_form",
        ["form_version"] = "other_form_version", ["empty"] = "nothing_for_an_empty_list", ["check"] = "bad_check",
    };

    private readonly BlockAppList _list;
    private readonly List<BlockProblem> _bad = [];
    private readonly Dictionary<string, Kind> _kinds;
    private readonly Look _innerWay, _outerWay, _twoKeys;

    private BlockShape(BlockAppList list)
    {
        _list = list;
        _innerWay = (v, at) => Way(v, at, outer: false, 0);
        _outerWay = (v, at) => Way(v, at, outer: true, 0);
        _twoKeys = Many(Key, 2);
        _kinds = Kinds();
    }

    public static IReadOnlyList<BlockProblem> Check(object? spec, BlockAppList list)
    {
        if (spec is not Obj flow) return [new("wrong_type", "flow: an object")];
        if (BlockJson.Odd(flow) is { } odd) return [new("wrong_type", $"flow: {odd} that can't be kept")];
        if (flow.GetValueOrDefault("form") is not Form) return [new("wrong_form", "flow")];
        // A file in another version of the form is never read half.
        if (flow.GetValueOrDefault("form_version") is not BlockWords.Version) return [new("other_form_version", $"flow: this check knows {BlockWords.Version}")];
        var shape = new BlockShape(list);
        shape.Flow(flow);
        return shape._bad.Distinct().ToList();
    }

    private void No(string code, string where) => _bad.Add(new(code, where));

    // ── The small types ─────────────────────────────────────────────────

    private static string Cut(string s) => s.Length > 40 ? s[..40] : s;

    private void Name(object? v, string at)
    {
        if (v is not string s) No("wrong_type", $"{at}: a name");
        else if (!IsName(s)) No("bad_name", $"{at}: '{Cut(s)}'");
    }

    private void Text(object? v, string at) { if (!IsText(v)) No("wrong_type", $"{at}: a text"); }
    private void Key(object? v, string at) { if (!IsKey(v)) No("wrong_type", $"{at}: an action key"); }
    private void Counter(object? v, string at) { if (!IsCounter(v)) No("wrong_type", $"{at}: the name of a counter"); }
    /// <summary>What the app itself looks at when a step says that it is done.</summary>
    private void DoneWhen(object? v, string at)
    {
        if (!IsText(v)) No("wrong_type", $"{at}: a word");
        else if (v is not "document") No("bad_done_when", at);
    }

    private Look OneOf(params string[] words) => (v, at) => { if (v is not string s || !words.Contains(s, StringComparer.Ordinal)) No("wrong_type", $"{at}: one of {string.Join(", ", words)}"); };

    private Look Many(Look each, int least = 1) => (v, at) =>
    {
        if (v is not Arr list || list.Count < least) { No("wrong_type", $"{at}: a list with at least {least}"); return; }
        foreach (var x in list) each(x, at);
        if (list.Select(BlockJson.Said).Distinct(StringComparer.Ordinal).Count() != list.Count) No("named_twice", at);
    };

    private Look Named(Look each, int least = 0) => (v, at) =>
    {
        if (v is not Obj o || o.Count < least) { No("wrong_type", $"{at}: names with their values"); return; }
        foreach (var (name, x) in o) { Name(name, at); each(x, $"{at}/{name}"); }
    };

    private static Look Either(Func<object?, bool> isFirst, Look first, Look second) => (v, at) => (isFirst(v) ? first : second)(v, at);
    private static bool IsObject(object? v) => v is Obj;

    private Look Thing(Dictionary<string, Look> need, Dictionary<string, Look>? may = null) => (v, at) =>
    {
        if (v is not Obj o) { No("wrong_type", $"{at}: an object"); return; }
        foreach (var field in o.Keys)
            if (!need.ContainsKey(field) && may?.ContainsKey(field) != true) No("unknown_field", $"{at}: {field}");
        foreach (var field in need.Keys)
            if (!o.ContainsKey(field)) No(Missing.GetValueOrDefault(field, "missing_field"), $"{at}: {field}");
        foreach (var (field, look) in may is null ? need : need.Concat(may))
            if (o.TryGetValue(field, out var x)) look(x, $"{at}.{field}");
    };

    private static Dictionary<string, Look> Fields(params (string Name, Look Look)[] fields) => fields.ToDictionary(f => f.Name, f => f.Look, StringComparer.Ordinal);
    private static bool HasOnly(Obj o, params string[] names) => o.Count == names.Length && names.All(o.ContainsKey);

    // ── A way on ────────────────────────────────────────────────────────

    private void Value(object? v, string at)
    {
        switch (v)
        {
            case bool or BigInteger: return;
            case string: Name(v, at); return;
            case Obj { Count: 1 } o when o.Keys.First() is "input" or "run" or "count": Name(o.Values.First(), at); return;
            default: No("bad_value", at); return;
        }
    }

    private Look Test(bool outer) => (v, at) =>
    {
        if (v is not Obj o) { No("bad_test", at); return; }
        if (!outer && HasOnly(o, "any")) { OneOf("yes")(o["any"], at); return; }
        if (!outer && HasOnly(o, "setting", "is")) { Name(o["setting"], at); Name(o["is"], at); return; }
        if (HasOnly(o, "field", "is") && (o["is"] is bool or BigInteger || IsName(o["is"])) || HasOnly(o, "field", "at_least") && o["at_least"] is BigInteger) { Name(o["field"], at); return; }
        No("bad_test", at);
    };

    private void Way(object? v, string at, bool outer, int deep)
    {
        void Again(object? x, string where) => Way(x, where, outer, deep + 1);
        if (deep > Deepest) { No("bad_way", $"{at}: too deep"); return; }
        if (v is "next") return;
        if (v is not Obj o) { No("bad_way", at); return; }
        if (o.ContainsKey("if")) { Thing(Fields(("if", Test(outer)), ("then", Again), ("else", Again)))(v, at); return; }
        if (o.ContainsKey("goto") == o.ContainsKey("end")) { No("bad_way", at); return; }
        var may = Fields(("loop", Counter), ("else", Again), ("reset", Many(Counter)));
        if (!outer)
        {
            may["set"] = Named(Value, 1);
            may["outside"] = Again;
            if (o.ContainsKey("end")) may["because"] = Name;
        }
        Thing(Fields((o.ContainsKey("goto") ? "goto" : "end", Name)), may)(v, at);
        if (o.ContainsKey("loop") && !o.ContainsKey("else")) No("loop_without_else", at);
        if (o.ContainsKey("else") && !o.ContainsKey("loop")) No("bad_way", $"{at}: `else` without a limit or a test");
        var counts = o.GetValueOrDefault("set") is Obj set && set.Values.Any(x => x is Obj y && y.ContainsKey("count"));
        if (counts != o.ContainsKey("outside")) No("count_without_way", at);
    }

    private void Limit(object? v, string at) => Thing(Fields((v is Obj o && o.ContainsKey("list") ? "list" : "setting", Name)))(v, at);
    private Look Counters(bool outer) => Named(Thing(Fields(("max", Limit)), outer ? null : Fields(("state", Name))));

    /// <summary>A step, or <c>block/step</c>: each half is a name.</summary>
    private void Place(object? v, string at)
    {
        if (v is string s) foreach (var half in s.Split('/', 2)) Name(half, at);
        else Name(v, at);
    }

    // ── The kinds of steps ──────────────────────────────────────────────

    private Dictionary<string, Kind> Kinds()
    {
        var names = Many(Name);
        var askWords = Named(OneOf("may_stay_empty", "must_be_filled"), 1);
        var meaning = Either(IsObject, Thing(Fields(("action_key", Key))), OneOf("goes_on", "goes_back"));
        Look listFrom = (v, at) => Thing(Fields((v is Obj o && o.ContainsKey("result") ? "result" : "setting", Name)))(v, at);
        var check = Thing(Fields(("good", Name), ("not_good", Name)));
        var tools = Many(Text, 0);
        var needs = Named(Name, 1);
        var lines = Thing(Fields(("list", Name), ("words", Thing(Fields(("yes", Name), ("no", Name), ("later", Name))))), Fields(("action", Name)));
        return new Dictionary<string, Kind>(StringComparer.Ordinal)
        {
            ["task"] = new(Fields(("work", Text), ("allowed_tools", Either(IsObject, Named(tools, 2), tools))),
                Fields(("role", Name), ("recommended_tier", Text), ("acceptance_checks", Many(Text)), ("reads", Many(Place)), ("done_when", DoneWhen), ("uses", Many(Text)),
                    ("partly", Many(Name, 0)), ("reads_state", names), ("actions", names), ("of", Name), ("on_failed", Name), ("without_it", _innerWay),
                    ("reviewer", Thing(Fields(("not_the_author_of", names)), Fields(("not_answered_in", Name), ("role", Name)))), ("check", check))),
            ["do"] = new(Fields(("actions", names)), Fields(("of", Name), ("needs", needs))),
            ["look"] = new(Fields(), Fields(("allowed_tools", tools), ("reads", Many(Place)), ("reads_state", names), ("progress", Name), ("main_moved", Name), ("waits_for", Name),
                ("on_failed", Name), ("without_it", _innerWay), ("check", check))),
            ["record"] = new(Fields(), Fields(("reads", Many(Place)), ("on_failed", Name), ("without_it", _innerWay))),
            ["next"] = new(Fields(("list", Name)), Fields(("from", Name))),
            ["news"] = new(Fields(("for", names)), Fields()),
            ["action"] = new(Fields(("action_key", Key), ("changed", Name)), Fields(("needs", needs))),
            ["person"] = new(Fields(("who", Name), ("question", Name), ("no", Name)),
                Fields(("action_key", Key), ("action_keys", _twoKeys), ("takes_words", askWords), ("reads", Many(Place)), ("opens", Named(names, 1)), ("entry_of", Name), ("lines", lines))),
            ["by_level"] = new(Fields(("who", Name), ("question", Name), ("no", Name), ("action_key", Key)), Fields(("yes", Name), ("takes_words", askWords), ("reads", Many(Place)))),
            ["orchestrator"] = new(Fields(("who", Name), ("question", Name), ("handover", Name), ("means", Named(meaning))), Fields(("reads", Many(Place)))),
            ["part"] = new(Fields(("part", Name)), Fields()),
            ["each"] = new(Fields(("part", Name), ("for_each", listFrom), ("join", names), ("empty", Name)), Fields()),
        };
    }

    private static string At(string at, object? v) => v is Obj o && o.GetValueOrDefault("stage_id") is string id ? $"{at}/{id}" : at;

    private void Step(object? value, string at)
    {
        if (value is not Obj v) { No("wrong_type", $"{at}: a step"); return; }
        at = At(at, v);
        if (v.ContainsKey("part") == v.ContainsKey("kind")) { No("kind_or_part", at); return; }
        string kind;
        if (!v.TryGetValue("kind", out var said)) kind = v.ContainsKey("for_each") || v.ContainsKey("join") || v.ContainsKey("empty") ? "each" : "part";
        else if (said is "task" or "do" or "ask" or "look" or "record" or "next" or "news" or "action") kind = (string)said;
        else { No("unknown_kind", at); return; }
        if (kind == "ask")
        {
            if (v.GetValueOrDefault("who") is not ("person" or "by_level" or "orchestrator")) { No("who_missing", at); return; }
            kind = (string)v["who"]!;
        }
        var (need, may) = _kinds[kind];
        need = new Dictionary<string, Look>(need, StringComparer.Ordinal);
        if (v.ContainsKey("action_keys") && kind is "action" or "by_level") { need.Remove("action_key"); need["action_keys"] = _twoKeys; }
        if (v.ContainsKey("action_key") && v.ContainsKey("action_keys") && kind is "action" or "by_level" or "person") { No("bad_action_keys", at); return; }
        foreach (var (field, look) in Said(_innerWay)) need[field] = look;
        may = new Dictionary<string, Look>(may, StringComparer.Ordinal) { ["title"] = Text, ["brief"] = Text };
        if (v.ContainsKey("kind")) may["kind"] = Name;
        Thing(need, may)(v, at);
        Ways(v, at, helped: kind == "task");
    }

    private Dictionary<string, Look> Said(Look way) => Fields(("stage_id", Name), ("options", Many(Name)), ("routes", Named(way)));

    /// <summary>Each result has a way, and each way a result. For a failed piece of work the app has its own help.</summary>
    private void Ways(Obj v, string at, bool helped)
    {
        if (v.GetValueOrDefault("options") is not Arr options || v.GetValueOrDefault("routes") is not Obj routes || !options.All(o => o is string)) return;
        if (options.Cast<string>().Any(o => !routes.ContainsKey(o) && !(helped && o == "failed")) || routes.Keys.Any(r => !options.Contains(r))) No("options_routes_differ", at);
    }

    private Look All(Look each) => (v, at) =>
    {
        if (v is not Arr { Count: > 0 } list) { No("nothing_inside", at); return; }
        foreach (var x in list) each(x, at);
        var ids = list.OfType<Obj>().Select(x => x.GetValueOrDefault("stage_id")).OfType<string>().ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) No("name_twice", at);
    };

    // ── Fields and settings ─────────────────────────────────────────────

    private Look Declared(bool state) => (value, at) =>
    {
        if (value is not Obj d) { No("wrong_type", $"{at}: an object"); return; }
        var type = d.GetValueOrDefault("type") as string;
        string[] own;
        switch (type)
        {
            case "bool": own = []; break;
            case "number": own = ["min", "max"]; break;
            case "word": own = ["values"]; break;
            case "id" when state: own = ["of"]; break;
            default: No("type_not_allowed", at); return;
        }
        foreach (var k in d.Keys)
            if (k is not ("type" or "used_by" or "why") && !own.Contains(k) && !(state && k is "default" or "action")) No("unknown_field", $"{at}: {k}");
        if (type == "number" && !(d.GetValueOrDefault("min") is BigInteger min && d.GetValueOrDefault("max") is BigInteger max && min >= 0 && min <= max)) { No("number_without_limits", at); return; }
        if (type == "word" && !(d.GetValueOrDefault("values") is Arr { Count: > 0 } words && AreNames(words))) { No("word_list_not_closed", at); return; }
        if (type == "id" && d.GetValueOrDefault("of") is not "run") { No("id_not_ours", at); return; }
        // An id begins empty: no run has begun yet.
        if (state && (!d.TryGetValue("default", out var first) || !Fits(d, first) || type == "id" && first is not null)) No("bad_default", at);
        if (d.TryGetValue("action", out var action)) Name(action, at);
        if (d.GetValueOrDefault("used_by") is not Arr { Count: > 0 } users || !AreNames(users) || !IsText(d.GetValueOrDefault("why"))) No("nothing_uses_it", at);
    };

    private static bool AreNames(Arr list) => list.All(IsName) && Once(list);
    private static bool Once(Arr texts) => texts.Distinct().Count() == texts.Count;

    private void Setting(object? value, string at)
    {
        if (value is not Obj d) { No("bad_setting", at); return; }
        var v = d.GetValueOrDefault("default");
        HashSet<string> known = new(StringComparer.Ordinal) { "default", "about" };
        bool right;
        if (d.GetValueOrDefault("type") is "word" || d.ContainsKey("values") || d.ContainsKey("from_project"))
        {
            known.UnionWith(["type", "values", "from_project"]);
            right = d.GetValueOrDefault("type") is "word" && d.GetValueOrDefault("values") is Arr { Count: > 1 } words && AreNames(words) && v is string && words.Contains(v)
                && (!d.TryGetValue("from_project", out var fact) || _list.Has("project_facts", fact) && _list.Names("project_facts", fact, "values").ToHashSet().SetEquals(words));
        }
        else if (v is Arr list) right = list.All(IsText) && Once(list);
        else
        {
            known.Add("max");
            right = v is BigInteger n && n >= 0 && (!d.TryGetValue("max", out var most) || most is BigInteger m && m >= n);
        }
        if (!right || d.Keys.Any(k => !known.Contains(k)) || d.TryGetValue("about", out var about) && about is not string) No("bad_setting", at);
    }

    // ── Blocks and the flow ─────────────────────────────────────────────

    private void Flow(Obj flow)
    {
        var steps = All(Step);
        var talk = Either(IsObject, Thing(Fields(("it_changes_the_work", Either(IsObject, _innerWay, Name)))), OneOf("beside"));
        var inside = Thing(Fields(("stages", steps)), Fields(("loops", Counters(false)), ("on_message", talk), ("about", Text)));
        var part = Thing(Fields(("stages", steps)), Fields(("loops", Counters(false)), ("about", Text), ("title", Text)));
        var blockNeeds = Said(_outerWay);
        blockNeeds["state"] = Named(Declared(state: true));
        blockNeeds["inside"] = inside;
        var block = Thing(blockNeeds, Fields(("title", Text)));
        void Block(object? v, string at)
        {
            if (v is not Obj b) { No("wrong_type", $"{at}: a block"); return; }
            at = At(at, b);
            block(b, at);
            Ways(b, at, helped: false);
        }
        var words = Named(Text, 1);
        var text = Thing(Fields(("text", Text), ("options", words)), Fields(("words", words), ("lines", words), ("more", Text), ("sections", Many(Text))));
        Thing(
            Fields(("form", Text), ("form_version", Text), ("outcomes", Many(Name)), ("says_done", Many(Name, 0)), ("on_message", Name), ("stages", All(Block))),
            Fields(("about", Text), ("title", Text), ("workflow_id", (v, at) => { if (!IsFlow(v)) No("wrong_type", at); }), ("settings", Named(Setting)),
                ("inputs", Named(Declared(state: false))), ("loops", Counters(true)), ("parts", Named(part)), ("texts", Named(text)), ("on_failed", Name)))(flow, "flow");
    }
}
