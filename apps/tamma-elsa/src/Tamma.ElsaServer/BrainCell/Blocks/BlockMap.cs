using System.Collections.Immutable;
using static Tamma.ElsaServer.BrainCell.Blocks.BlockFlowCheck;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>One map of the whole flow: the steps of all blocks, with the ways that go on over the borders of the blocks.</summary>
internal sealed class BlockMap
{
    /// <summary>One way from a step to the next. <c>Counts</c> and <c>SetsBack</c> name counters: <c>loop</c> of the flow, <c>block/loop</c> of a block.</summary>
    private sealed record Way(int From, bool ByPerson)
    {
        public int To { get; init; }
        public ImmutableHashSet<string> Counts { get; init; } = [];
        public ImmutableHashSet<string> SetsBack { get; init; } = [];
    }

    private sealed record Step(string Name, bool AsksPerson);

    private readonly CancellationToken _ct;
    private readonly List<BlockInFlow> _blocks;
    private readonly List<Step> _steps = [];
    private readonly List<Way> _ways = [];
    private readonly Dictionary<string, int> _blockAt;
    /// <summary>For each block its first step.</summary>
    private readonly List<int> _first = [];
    /// <summary>For each block the counters that begin at zero when it is opened: all that aren't kept in its state.</summary>
    private readonly List<ImmutableHashSet<string>> _fresh = [];
    private readonly HashSet<(string, string)> _given = [];

    /// <summary>Every result that some way of its block gives.</summary>
    public IReadOnlySet<(string Block, string Result)> Given => _given;

    public BlockMap(List<BlockInFlow> blocks, CancellationToken ct)
    {
        (_blocks, _ct) = (blocks, ct);
        _blockAt = blocks.Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        foreach (var b in blocks)
        {
            _first.Add(_steps.Count);
            _fresh.Add(b.Loops.Where(l => !((Obj)l.Value!).ContainsKey("state")).Select(l => $"{b.Id}/{l.Key}").ToImmutableHashSet(StringComparer.Ordinal));
            _steps.AddRange(b.Steps.Select(s => new Step($"{b.Id}/{s.Id}", s.Who == "person")));
        }
        for (var b = 0; b < blocks.Count; b++)
            for (var i = 0; i < blocks[b].Steps.Count; i++)
            {
                var s = blocks[b].Steps[i];
                foreach (var (option, way) in s.Routes) Inside(new Way(_first[b] + i, IsThePersons(s, option)), way, b, i);
                // The person's own button on the app's card for a step that failed.
                if (s.WithoutIt is not null) Inside(new Way(_first[b] + i, ByPerson: true), s.WithoutIt, b, i);
            }
    }

    /// <summary>The one choice that a level can take by itself is not the person's, nor is its no; every other one is.</summary>
    private static bool IsThePersons(StepInBlock s, string option)
        => s.Who == "by_level" && s.Json["no"] is string no && option != no && s.Json.GetValueOrDefault("yes") is string yes && yes != option;

    private void Inside(Way w, object? way, int block, int step)
        => Follow(w, way, $"{_blocks[block].Id}/",
            (x, to) => Add(x with { To = _first[block] + (to is null ? step + 1 : _blocks[block].Steps.FindIndex(s => s.Id == to)) }),
            (x, result) =>
            {
                _given.Add((_blocks[block].Id, result));
                Follow(x, _blocks[block].Routes[result], "", (y, to) =>
                {
                    var next = to is null ? block + 1 : _blockAt[to];
                    Add(y with { To = _first[next], SetsBack = y.SetsBack.Union(_fresh[next]) });
                }, (_, _) => { });
            });

    /// <summary>Follows one written way to every place it can lead to.</summary>
    private static void Follow(Way w, object? way, string counters, Action<Way, string?> goOn, Action<Way, string> end)
    {
        if (way is not Obj t) { goOn(w, null); return; }
        if (t.ContainsKey("if"))
        {
            Follow(w, t["then"], counters, goOn, end);
            Follow(w, t["else"], counters, goOn, end);
            return;
        }
        if (t.GetValueOrDefault("loop") is string loop)
        {
            Follow(w, t["else"], counters, goOn, end);
            w = w with { Counts = w.Counts.Add(counters + loop) };
        }
        if (t.GetValueOrDefault("reset") is List<object?> back) w = w with { SetsBack = w.SetsBack.Union(back.Select(l => counters + l)) };
        if (t.GetValueOrDefault("end") is string result) end(w, result);
        else goOn(w, (string)t["goto"]!);
    }

    private void Add(Way w)
    {
        _ct.ThrowIfCancellationRequested();
        _ways.Add(w);
    }

    public IEnumerable<string> NeverReached()
    {
        var next = _ways.ToLookup(w => w.From, w => w.To);
        var seen = new HashSet<int> { 0 };
        var todo = new Stack<int>(seen);
        while (todo.TryPop(out var at))
            foreach (var to in next[at]) if (seen.Add(to)) todo.Push(to);
        return Enumerable.Range(0, _steps.Count).Where(i => !seen.Contains(i)).Select(i => _steps[i].Name);
    }

    /// <summary>
    /// A circle is all right if a person is asked in it, or if it has a counter that nothing in the same circle sets back.
    /// Without a count a circle of looks would go round for ever. Null if all are.
    /// </summary>
    public string? CircleWithoutCount()
    {
        var todo = new Stack<List<Way>>();
        todo.Push(_ways.Where(w => !w.ByPerson && !_steps[w.From].AsksPerson && !_steps[w.To].AsksPerson).ToList());
        while (todo.TryPop(out var ways))
        {
            _ct.ThrowIfCancellationRequested();
            var ringOf = Rings(ways);
            foreach (var ring in ways.Where(w => ringOf[w.From] == ringOf[w.To]).GroupBy(w => ringOf[w.From]).Select(g => g.ToList()))
            {
                var left = WithoutCounted(ring);
                if (left.Count == ring.Count) return Shown(ring);
                if (left.Count > 0) todo.Push(left);
            }
        }
        return null;
    }

    /// <summary>
    /// Nothing in the ring sets a good counter back, so its ways end every circle they are in; what only they set back counts from then
    /// on. So one list of what changed is enough, however the counters set each other back.
    /// </summary>
    private static List<Way> WithoutCounted(List<Way> ring)
    {
        var back = new Dictionary<string, int>(StringComparer.Ordinal);
        var by = new Dictionary<string, List<Way>>(StringComparer.Ordinal);
        foreach (var w in ring)
        {
            foreach (var c in w.Counts)
            {
                if (!by.TryGetValue(c, out var counting)) by[c] = counting = [];
                counting.Add(w);
            }
            foreach (var c in w.SetsBack) back[c] = back.GetValueOrDefault(c) + 1;
        }
        var good = new Queue<string>(by.Keys.Where(c => back.GetValueOrDefault(c) == 0));
        var gone = new HashSet<Way>(ReferenceEqualityComparer.Instance);
        while (good.TryDequeue(out var c))
            foreach (var w in by.GetValueOrDefault(c) ?? [])
                if (gone.Add(w))
                    foreach (var x in w.SetsBack) if (--back[x] == 0) good.Enqueue(x);
        return ring.Where(w => !gone.Contains(w)).ToList();
    }

    /// <summary>For each step the number of the ring it is in: two steps with one number can reach each other. Without calling itself, for a long flow.</summary>
    private static Dictionary<int, int> Rings(List<Way> ways)
    {
        var next = ways.ToLookup(w => w.From, w => w.To);
        Dictionary<int, int> number = [], low = [], ring = [];
        var stack = new Stack<int>();
        foreach (var start in ways.SelectMany(w => new[] { w.From, w.To }).Distinct())
        {
            if (number.ContainsKey(start)) continue;
            var work = new Stack<(int Step, IEnumerator<int> Next)>();
            void Enter(int v) { number[v] = low[v] = number.Count; stack.Push(v); work.Push((v, next[v].GetEnumerator())); }
            Enter(start);
            while (work.TryPeek(out var top))
            {
                var (v, ahead) = top;
                if (ahead.MoveNext())
                {
                    var x = ahead.Current;
                    if (!number.ContainsKey(x)) Enter(x);
                    else if (!ring.ContainsKey(x)) low[v] = Math.Min(low[v], number[x]);
                    continue;
                }
                work.Pop();
                if (work.TryPeek(out var before)) low[before.Step] = Math.Min(low[before.Step], low[v]);
                if (low[v] != number[v]) continue;
                int member;
                do ring[member = stack.Pop()] = v; while (member != v);
            }
        }
        return ring;
    }

    /// <summary>One circle of the ring, in the names of its steps.</summary>
    private string Shown(List<Way> ring)
    {
        var next = ring.ToLookup(w => w.From, w => w.To);
        var (begin, first) = (ring[0].From, ring[0].To);
        var came = new Dictionary<int, int> { [first] = -1 };
        var line = new Queue<int>([first]);
        while (!came.ContainsKey(begin) && line.TryDequeue(out var at))
            foreach (var to in next[at]) if (came.TryAdd(to, at)) line.Enqueue(to);
        var way = new List<string>();
        for (var at = begin; at != -1; at = came[at]) way.Add(_steps[at].Name);
        way.Add(_steps[begin].Name);
        way.Reverse();
        return string.Join(" > ", way);
    }
}
