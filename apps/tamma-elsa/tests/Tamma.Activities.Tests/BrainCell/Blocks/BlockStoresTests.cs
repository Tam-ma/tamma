using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using Arr = System.Collections.Generic.List<object?>;
using Obj = System.Collections.Generic.Dictionary<string, object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>
/// Thousands of stores in which something is lost, changed or in the place of another thing. Beside each
/// stands what the form's example server answers there to every message; the engine has to answer the same and to store the same.
/// </summary>
[TestFixture]
public class BlockStoresTests
{
    /// <summary>A file with more stores than the ones in the repository, for one long comparison by hand.</summary>
    private static readonly string? More = Environment.GetEnvironmentVariable("TAMMA_BLOCK_STORES");

    [Test]
    public async Task On_a_damaged_store_every_message_gets_the_answer_of_the_example_server()
    {
        var wrong = new ConcurrentBag<string>();
        var many = 0;
        foreach (var file in More?.Split(',') ?? [null!])
        {
            var pack = new Pack(file is null ? BlockContract.Lines("stores.jsonl") : File.ReadLines(file));
            await Parallel.ForEachAsync(pack.Stores(), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (store, _) =>
            {
                Interlocked.Increment(ref many);
                // The same cell has seen everything as it was before, and it sees each store more than once.
                var settled = new BlockSettled();
                var healthy = await AskedAsync(store.Healthy, settled);
                var asked = await AskedAsync(store.Contents, settled);
                if (asked != await AskedAsync(store.Contents, new BlockSettled())) wrong.Add($"{store.Name}: something else after a look at the healthy one");
                if (asked != await AskedAsync(store.Contents, settled)) wrong.Add($"{store.Name}: something else the second time");
                foreach (var (way, hash) in store.Answers)
                {
                    var lines = await pack.LinesAsync(store.Contents, store.Ways[way], settled);
                    if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant()[..10] != hash) wrong.Add($"{store.Name}, beginning {way}");
                }
                if (healthy != await AskedAsync(store.Healthy, settled)) wrong.Add($"{store.Name}: something else once it was healthy again");
            });
        }
        many.Should().BeGreaterThan(1000);
        wrong.Order(StringComparer.Ordinal).Take(40).Should().BeEmpty($"{wrong.Count} of {many} stores differ");
    }

    /// <summary>Everybody's list and the count of what isn't over. Whatever is in a list is counted.</summary>
    private static async Task<string> AskedAsync(BlockContents contents, BlockSettled settled)
    {
        var tables = new MemoryBlockTables { Now = contents, Settled = settled };
        var open = await tables.LookAsync(BlockReads.Open, BlockServer.NotOver, default);
        var said = new List<string> { string.Join(' ', open.Order(StringComparer.Ordinal)) };
        foreach (var person in contents.Runs.Select(r => r.Run.Person).Concat(contents.Notes.Values.Select(n => n.Person)).Concat(contents.Ends.Select(e => e.Person)).Distinct().Order(StringComparer.Ordinal))
        {
            var list = await tables.LookAsync(BlockReads.List(person), t => BlockServer.Active(t, person, ""), default);
            if (list?.Runs.FirstOrDefault(r => !open.Contains(r.RunId)) is { } missing) said.Add($"{missing.RunId} isn't counted {Guid.NewGuid()}");
            said.Add($"{person}: {(list is null ? "none" : string.Join(' ', list.Value.Runs.Select(r => $"{r.RunId} {r.Block}")))}");
        }
        return string.Join('\n', said);
    }

    /// <summary>For a store that differs: the answers one by one, to be laid beside those of the example server.</summary>
    [Test, Explicit]
    public async Task The_answers_on_one_store()
    {
        var pack = new Pack(More is null ? BlockContract.Lines("stores.jsonl") : File.ReadLines(More));
        var (name, way) = (Environment.GetEnvironmentVariable("TAMMA_BLOCK_STORE")!, int.Parse(Environment.GetEnvironmentVariable("TAMMA_BLOCK_WAY") ?? "0"));
        var store = pack.Stores().First(s => s.Name == name);
        await File.WriteAllLinesAsync(Path.Combine(Path.GetTempPath(), "answers-here.txt"), await pack.LinesAsync(store.Contents, store.Ways[way]));
    }

    internal sealed record Store(string Name, BlockContents Healthy, BlockContents Contents, IReadOnlyList<Arr> Ways, IReadOnlyList<(int Way, string Hash)> Answers);

    /// <summary>One file of such stores.</summary>
    internal sealed class Pack
    {
        private readonly IEnumerable<string> _lines;
        private readonly List<string> _texts;
        private readonly Obj _flows;
        private readonly Arr _tries;

        public Pack(IEnumerable<string> lines)
        {
            _lines = lines;
            var head = Read(lines.First());
            (_texts, _flows, _tries) = (((Arr)head["texts"]!).Cast<string>().ToList(), (Obj)head["flows"]!, (Arr)head["tries"]!);
        }

        private static Obj Read(string line) => (Obj)BlockJson.Read(Encoding.UTF8.GetBytes(line), int.MaxValue)!;

        public IEnumerable<Store> Stores()
        {
            Obj healthy = [];
            Arr ways = [];
            BlockContents whole = new();
            foreach (var row in _lines.Skip(1).Select(Read))
            {
                if (row.ContainsKey("world")) { (healthy, ways) = ((Obj)row["rows"]!, (Arr)row["ways"]!); whole = Contents(healthy.ToDictionary(t => t.Key, t => (Obj)t.Value!)); continue; }
                var rows = healthy.ToDictionary(t => t.Key, t => new Obj((Obj)t.Value!));
                foreach (Arr? d in (Arr)row["differs"]!)
                    if (d!.Count == 2) rows[(string)d[0]!].Remove((string)d[1]!);
                    else
                    {
                        // As in the example: what stands in the place of another thing keeps its place, what is new comes last.
                        rows[(string)d[0]!][(string)d[1]!] = d[2];
                    }
                yield return new Store((string)row["name"]!, whole, Contents(rows), ways.Cast<Arr>().ToList(), ((Obj)row["answers"]!).Select(a => (int.Parse(a.Key), (string)a.Value!)).ToList());
            }
        }

        private string Text(object? written) => written switch
        {
            string s => s,
            BigInteger n => _texts[(int)n],
            Arr { Count: 4 } a => _texts[Int(a[0])] is var of ? string.Concat(of.AsSpan(0, Int(a[1])), (string)a[3]!, of.AsSpan(of.Length - Int(a[2]))) : "",
            _ => throw new ArgumentException("no text"),
        };

        private static int Int(object? n) => (int)(BigInteger)n!;
        private static BlockKey Key(string key) => new(key.Split(' ')[0], key.Split(' ')[1]);

        private BlockContents Contents(Dictionary<string, Obj> rows) => new()
        {
            Flows = rows["flows"].ToImmutableDictionary(f => Key(f.Key), f => Text(f.Value)),
            Marks = rows["marks"].ToImmutableDictionary(m => Key(m.Key), m => (Arr)m.Value! is var r ? new BlockMarkRow((string)r[0]!, (string)r[1]!, (string)r[2]!, (bool)r[3]!) : null!),
            Withdrawn = rows["withdrawn"].Select(w => Key(w.Key)).ToImmutableHashSet(),
            Runs = rows["runs"].Select(r => (r.Key, Run((Arr)r.Value!))).ToImmutableList(),
            Notes = rows["notes"].ToImmutableDictionary(n => n.Key, n => (Arr)n.Value! is var r ? new BlockNoteRow((string)r[0]!, (string)r[1]!) : null!),
            Ends = rows["ends"].SelectMany(e => ((Arr)e.Value!).Cast<Arr>().Select(r => new BlockEndRow(e.Key, (string)r[0]!, (string)r[1]!, (string)r[2]!))).ToImmutableList(),
        };

        private BlockRunRow Run(Arr r) => new((string)r[0]!, (string)r[1]!, (string)r[2]!, (string)r[3]!, (string)r[4]!, Text(r[5]), Int(r[6]), (string)r[7]!, (string?)r[8], Text(r[9]), Text(r[10]), Text(r[11]));

        /// <summary>The answers of a beginning, what is stored after it, and then every message tried from there.</summary>
        public async Task<List<string>> LinesAsync(BlockContents contents, Arr way, BlockSettled? settled = null)
        {
            var tables = new MemoryBlockTables { Now = contents, Settled = settled ?? new() };
            var lines = new List<string>();
            foreach (var op in way) lines.Add(await AnswerAsync(tables, (Arr)op!));
            lines.Add(Kept(tables.Now));
            var now = tables.Now;
            foreach (var op in _tries)
            {
                tables.Now = now;
                lines.Add(await AnswerAsync(tables, (Arr)op!));
            }
            return lines;
        }

        public async Task<string> AnswerAsync(IBlockTables tables, Arr op)
        {
            var o = op.Select(x => x as string ?? "").ToArray();
            static Func<BlockStore, (string, BlockChange?)> Refused(Func<BlockStore, (string? Refused, BlockChange? Change)> of) => t => of(t) is var (no, change) ? (no is null ? """{"refused":false}""" : """{"refused":true}""", change) : default;
            var before = (tables as MemoryBlockTables)?.Now;
            switch (o[0])
            {
                case "publish": return await tables.WorkAsync(BlockReads.FlowsAlone, Refused(t => BlockServer.Publish(t, o[1], o[2], Text(_flows[$"{o[1]} {o[3]}"]))), default);
                case "withdraw": return await tables.WorkAsync(BlockReads.FlowsAlone, Refused(t => BlockServer.Withdraw(t, o[1], o[2])), default);
                case "catalog":
                    var (flows, withdrawn) = await tables.LookAsync(BlockReads.Flows, t => BlockServer.Catalog(t, _ => null, [], 1), default);
                    return BlockJson.Said(new Arr
                    {
                        new Arr(flows.Select(f => new Arr { f.Flow, f.Version, f.FormVersion, (BigInteger)f.Piece, f.Available })), new Arr(withdrawn.Select(w => new Arr { w.Flow, w.Version })),
                    });
                case "list":
                    if (await tables.LookAsync(BlockReads.List(o[1]), t => BlockServer.Active(t, o[1], Mine), default) is not var (runs, more)) return """{"status":500}""";
                    return BlockJson.Said(new Obj
                    {
                        ["status"] = (BigInteger)200, ["more"] = more,
                        ["runs"] = new Arr(runs.OrderBy(r => r.RunId, StringComparer.Ordinal).Select(r => r.Flow is null ? new Obj { ["run_id"] = r.RunId }
                            : new Obj { ["run_id"] = r.RunId, ["flow"] = r.Flow, ["version"] = r.Version, ["block"] = r.Block, ["on_this_computer"] = r.OnThisComputer })),
                    });
            }
            var (what, run, who) = o[0] == "new" ? ("start", o[2], o[3]) : (o[0], o[1], o[3]);
            var asker = new BlockAsker(who, true);
            var computer = what == "away" ? "00000000-0000-4000-8000-000000000004" : run == "00000000-0000-4000-8000-000000000002" ? Second : Mine;
            var start = new BlockStartRequest { Caller = Nobody, RunId = run, Computer = computer, MayBegin = true, Flow = o[0] == "new" ? o[1] : "one-flow", Inputs = [] };
            var report = new BlockReport(computer, "one-flow", o[2], what == "second" ? "check" : "write", what == "second" ? 2 : 1, what switch { "second" => "good", "clash" => "stopped", _ => "written" }, []);
            BlockReply Of(BlockStore t) => what switch
            {
                "start" => BlockServer.Start(t, asker, start, null, 1), "where" => BlockServer.Where(t, asker, run, 1), "end" => BlockServer.End(t, asker, run), _ => BlockServer.Report(t, asker, run, report, 1),
            };
            var reads = what switch { "start" => BlockReads.Start(start, asker.Person), "where" or "end" => BlockReads.Run(run), _ => BlockReads.Report(run, report) };
            var answer = (await tables.WorkAsync(reads, t => Of(t) is var reply ? (reply, reply.Change) : default, default)).Answer;
            if (answer.Value is null && (tables as MemoryBlockTables)?.Now != before) return "refused and changed something";
            return BlockJson.Said(Said(answer));
        }

        private const string Mine = "00000000-0000-4000-8000-000000000091", Second = "00000000-0000-4000-8000-000000000092";
        private static readonly InternalCaller Nobody = BrainCellCatalogFlowTests.Caller(CellPool.Desktop);

        private static Obj Said(BrainCellResult<BlockRunResponse> answer)
        {
            var said = new Obj { ["status"] = (BigInteger)answer.StatusCode };
            if (answer.Error is { } code) said["code"] = code;
            if (answer.Value is not { } a) return said;
            foreach (var (name, value) in new (string, object?)[] { ("run_id", a.RunId), ("flow", a.Flow), ("version", a.Version), ("block", a.Block), ("ended", a.Ended), ("form_version", a.FormVersion) }) if (value is not null) said[name] = value;
            if (a.Number is { } number) said["number"] = (BigInteger)number;
            if (a.Piece is { } piece) said["piece"] = (BigInteger)piece;
            if (a.State is { } state) said["state"] = state.ToDictionary(s => s.Key, s => s.Value.Value);
            if (a.AtLimit is { } limits) said["at_limit"] = new Arr(limits);
            if (a.Definition is { } definition) said["title"] = definition.GetProperty("title").GetString();
            return said;
        }

        /// <summary>Everything stored, in one writing. What can't be read is a question mark.</summary>
        public static string Kept(BlockContents c)
        {
            static string Exact(string json) => BlockStored.ExactJson(json) ?? "?";
            static IEnumerable<T> InOrder<T>(IEnumerable<T> all, Func<T, BlockKey> key) => all.OrderBy(x => key(x).Flow, StringComparer.Ordinal).ThenBy(x => key(x).Version, StringComparer.Ordinal);
            return BlockJson.Said(new Arr
            {
                new Arr(InOrder(c.Flows, f => f.Key).Select(f => new Arr { f.Key.Flow, f.Key.Version, BlockDefinition.Read(f.Value).Hash ?? "?" })),
                new Arr(InOrder(c.Marks, m => m.Key).Select(m => new Arr { m.Key.Flow, m.Key.Version, m.Value.Flow, m.Value.Version, m.Value.Hash, m.Value.Withdrawn })),
                new Arr(InOrder(c.Withdrawn, w => w).Select(w => new Arr { w.Flow, w.Version })),
                new Arr(c.Runs.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => r.Run is var x ? new Arr { r.Id, x.Person, x.Computer, x.Flow, x.Version, x.Hash, Exact(x.Inputs), (BigInteger)x.Number, x.Block, x.Ended, Exact(x.Loops), Exact(x.Taken), Exact(x.State) } : [])),
                new Arr(c.Notes.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => new Arr { n.Key, n.Value.Person, n.Value.Hash })),
                new Arr(c.Ends.GroupBy(e => e.Key).OrderBy(g => g.Key, StringComparer.Ordinal).SelectMany(g => g).Select(e => new Arr { e.Key, e.Run, e.Person, e.Hash })),
            });
        }
    }
}
