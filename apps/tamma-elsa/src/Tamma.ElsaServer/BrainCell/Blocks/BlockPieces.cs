using static Tamma.ElsaServer.BrainCell.Blocks.BlockWords;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// The form is built in three pieces. This says which parts of it a flow uses, and the piece it needs for them. A flow above the piece
/// that is built is refused plainly, never half done.
/// </summary>
internal static class BlockPieces
{
    /// <summary>The highest piece that this engine can check and run.</summary>
    public const int Built = 1;

    private static readonly Dictionary<string, int> PieceOf = new(StringComparer.Ordinal);

    static BlockPieces()
    {
        void Of(int piece, params string[] parts) { foreach (var p in parts) PieceOf[p] = piece; }
        Of(1, "several blocks", "task", "ask by_level", "ask person", "ask orchestrator", "look", "record", "if", "state", "inputs", "inner counters", "outer counters",
            "counter kept in state", "message beside", "takes_words", "check", "without_it", "the app's standard help");
        Of(2, "on_message", "actions", "do", "field filled by the app", "action", "several keys", "change_wanted", "ended_by", "needs", "word settings",
            "list of a message", "a look that waits", "reading a message", "the id of a run");
        Of(3, "parts", "for_each", "lists", "news", "opens", "one block alone", "on_failed", "progress", "main_moved", "reviewer", "lines", "reading public things",
            "tools for each part of the work", "one entry of a result", "a counted ending", "the length of a list");
    }

    /// <summary>A field of a step that is a part of the form by itself.</summary>
    private static readonly (string Field, string Part)[] FieldParts =
    [
        ("for_each", "for_each"), ("opens", "opens"), ("progress", "progress"), ("main_moved", "main_moved"), ("reviewer", "reviewer"), ("needs", "needs"),
        ("takes_words", "takes_words"), ("lines", "lines"), ("check", "check"), ("without_it", "without_it"), ("on_failed", "on_failed"), ("actions", "actions"),
        ("waits_for", "a look that waits"), ("of", "lists"), ("entry_of", "one entry of a result"), ("action_keys", "several keys"),
    ];

    /// <summary>The piece a flow needs. Only for a flow of the right shape.</summary>
    public static int Of(Obj flow, BlockAppList list) => Uses(flow, list).Keys.Max(p => PieceOf[p]);

    /// <summary>What a flow uses above the piece that is there.</summary>
    public static IEnumerable<BlockProblem> Later(Obj flow, BlockAppList list, int have)
        => Uses(flow, list).Where(u => PieceOf[u.Key] > have).Select(u => new BlockProblem("not_built_yet", $"{u.Key} (piece {PieceOf[u.Key]}): {u.Value}"));

    /// <summary>Each part of the form that is used, and where it is used first.</summary>
    private static Dictionary<string, string> Uses(Obj flow, BlockAppList list)
    {
        var uses = new Dictionary<string, string>(StringComparer.Ordinal);
        void Use(string what, string where) => uses.TryAdd(what, where);
        var parts = flow.GetValueOrDefault("parts") as Obj ?? [];
        var talk = (string)flow["on_message"]!;
        var reads = parts.ContainsKey(talk);
        var blocks = ((Arr)flow["stages"]!).Cast<Obj>().ToList();
        var repair = flow.GetValueOrDefault("on_failed") as string;

        Use(blocks.Count > 1 ? "several blocks" : "one block alone", "flow");
        Use(reads ? "on_message" : "message beside", "flow");
        // `none` is the app's own help, as without the field.
        if (repair is not (null or "none")) Use("on_failed", "flow");
        if (flow.GetValueOrDefault("inputs") is Obj { Count: > 0 }) Use("inputs", "flow");
        if (flow.GetValueOrDefault("loops") is Obj { Count: > 0 }) Use("outer counters", "flow");
        foreach (var (name, x) in flow.GetValueOrDefault("settings") as Obj ?? [])
            if (((Obj)x!).GetValueOrDefault("type") is "word") Use("word settings", $"setting {name}");
        foreach (var name in parts.Keys.Where(n => !(reads && n == talk)).Order(StringComparer.Ordinal)) Use(name == repair ? "on_failed" : "parts", $"part {name}");

        void Way(object? way, string at)
        {
            if (way is not Obj t) return;
            if (t.TryGetValue("if", out var test))
            {
                Use("if", at);
                if (((Obj)test!).ContainsKey("any")) Use("lines", at);
                else if (((Obj)test).ContainsKey("setting")) Use("word settings", at);
            }
            if (t.ContainsKey("end") && t.ContainsKey("loop")) Use("a counted ending", at);
            foreach (var v in (t.GetValueOrDefault("set") as Obj)?.Values.OfType<Obj>() ?? [])
                if (v.ContainsKey("run")) Use("the id of a run", at);
                else if (v.ContainsKey("count")) Use("the length of a list", at);
            foreach (var next in new[] { "then", "else", "outside" })
                if (t.TryGetValue(next, out var x)) Way(x, at);
        }

        foreach (var b in blocks)
        {
            var name = (string)b["stage_id"]!;
            if (((Obj)b["inside"]!).GetValueOrDefault("on_message") is Obj) Use("on_message", name);
            foreach (Obj? field in ((Obj)b["state"]!).Values) Use(field!.ContainsKey("action") ? "field filled by the app" : "state", name);
            foreach (var way in ((Obj)b["routes"]!).Values) Way(way, name);
        }
        foreach (var (at, map) in blocks.Select(b => ((string)b["stage_id"]!, (Obj)b["inside"]!)).Concat(parts.Select(p => ($"part {p.Key}", (Obj)p.Value!))))
        {
            foreach (Obj? c in (map.GetValueOrDefault("loops") as Obj)?.Values ?? Enumerable.Empty<object?>())
            {
                Use("inner counters", at);
                if (c!.ContainsKey("state")) Use("counter kept in state", at);
                if (((Obj)c["max"]!).TryGetValue("list", out var of)) Use(of is "message_parts" ? "list of a message" : "lists", at);
            }
            foreach (Obj? step in (Arr)map["stages"]!) Step(step!, $"{at}/{step!["stage_id"]}");
        }
        return uses;

        void Step(Obj s, string at)
        {
            var options = (Arr)s["options"]!;
            var routes = (Obj)s["routes"]!;
            var actions = s.GetValueOrDefault("actions") as Arr ?? [];
            switch (s.GetValueOrDefault("kind") as string)
            {
                case null: Use("parts", at); break;
                case "ask": Use($"ask {s["who"]}", at); break;
                case "next": Use(s["list"] is "message_parts" ? "list of a message" : "lists", at); break;
                case { } kind: Use(kind, at); break;
            }
            if (options.Contains("failed") && !routes.ContainsKey("failed")) Use("the app's standard help", at);
            foreach (var (field, part) in FieldParts)
                if (s.TryGetValue(field, out var x) && !(field == "on_failed" && x is "none")) Use(part, at);
            if (s.GetValueOrDefault("work") is "read_message") Use("reading a message", at);
            if (ToolsOf(s).Any(t => list.Marks("tools", t, "public"))) Use("reading public things", at);
            if (s.GetValueOrDefault("allowed_tools") is Obj) Use("tools for each part of the work", at);
            if (actions.Any(a => list.Names("actions", a, "action_keys").Count > 1)) Use("several keys", at);
            if (actions.Any(a => list.Has("actions", a) && ((Obj)list.Of("actions")[(string)a!]!).ContainsKey("ended_by"))) Use("ended_by", at);
            if (options.Contains("change_wanted")) Use("change_wanted", at);
            foreach (var way in routes.Values.Append(s.GetValueOrDefault("without_it"))) Way(way, at);
        }
    }

    /// <summary>The tools of a step, whether they are one list or one list for each part of its work.</summary>
    public static IEnumerable<object?> ToolsOf(Obj step) => step.GetValueOrDefault("allowed_tools") switch
    {
        Arr one => one,
        Obj several => several.Values.SelectMany(v => (Arr)v!).Distinct(),
        _ => [],
    };
}
