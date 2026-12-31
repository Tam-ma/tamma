using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.Endpoints;
using static Tamma.Activities.Tests.BrainCell.Blocks.BlockSends;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>Ended runs are kept for good, so what is asked often may not look into all of them each time.</summary>
[TestFixture]
public class BlockManyRunsTests
{
    /// <summary>The tables in memory with an index, as the database has one, and a count of what is read from them.</summary>
    private sealed class Counted(BlockContents now) : IBlockTables
    {
        private readonly BlockSettled _settled = new();
        private readonly Rows _rows = new(now);
        public Action<int>? OnRead { set => _rows.OnRead = value; }
        public Action<string?>? OnFlow { set => _rows.OnFlow = value; }
        public BlockTablesState State => BlockTablesState.Ready;
        public (int Whole, TimeSpan In) Read { get => (_rows.Whole, _rows.Time.Elapsed); }
        public void Reset() { _rows.Whole = 0; _rows.Time.Reset(); }
        public Task EnsureAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool?> LookOnlyAsync(CancellationToken ct) => Task.FromResult<bool?>(true);
        public Task<T> WorkAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool There, T? Found)> AskAsync<T>(BlockReads what, Func<BlockStore, T> look, CancellationToken ct) => throw new NotSupportedException();
        public async Task<T> WorkAsync<T>(BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct)
            => decide(await BlockLoad.ReadAsync(_rows, what, _settled, ct)).Answer;
    }

    private sealed class Rows(BlockContents c) : IBlockRows
    {
        private readonly IBlockRows _all = c;
        private readonly Dictionary<string, (int At, BlockRunRow Run)> _runs = c.Runs.Select((r, n) => (r, n)).ToDictionary(x => x.r.Id, x => (x.n, x.r.Run));
        private readonly ILookup<string, string> _of = c.Runs.ToLookup(r => r.Run.Person, r => r.Id);
        public readonly Stopwatch Time = new();
        public int Whole;
        public Action<int>? OnRead;
        public Action<string?>? OnFlow;

        private Task<T> Of<T>(string? flow, Func<Task<T>> read) { OnFlow?.Invoke(flow); return In(read); }
        private async Task<T> In<T>(Func<Task<T>> read) { Time.Start(); try { return await read(); } finally { Time.Stop(); } }
        public Task<IReadOnlyCollection<string>> RunIdsAsync(string? person, CancellationToken ct) => In(() => Task.FromResult<IReadOnlyCollection<string>>(person is null ? _runs.Keys : _of[person].ToList()));
        private readonly Dictionary<string, (string? Run, string? Note)> _prints = c.Runs.ToDictionary(r => r.Id, r => (BlockContents.PrintOf(r.Run), BlockContents.PrintOf(c.Notes[r.Id])));
        public Task<IReadOnlyList<(string Id, BlockKey? Flow, string? Run, string? Note)>> PrintsAsync(string? person, CancellationToken ct) => In(async () => (IReadOnlyList<(string, BlockKey?, string?, string?)>)
            (await RunIdsAsync(person, ct)).Select(i => (i, (BlockKey?)_runs[i].Run.Key, _prints[i].Run, _prints[i].Note)).ToList());
        public Task<IReadOnlyList<(string Id, BlockRunRow Run)>> RunsAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => In(() =>
        {
            var there = ids.Where(_runs.ContainsKey).OrderBy(i => _runs[i].At).Select(i => (i, _runs[i].Run)).ToList();
            Whole += there.Count;
            OnRead?.Invoke(Whole);
            return Task.FromResult<IReadOnlyList<(string, BlockRunRow)>>(there);
        });
        public Task<IReadOnlyList<(string Id, BlockNoteRow Note)>> NotesAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => In(() => Task.FromResult<IReadOnlyList<(string, BlockNoteRow)>>(ids.Where(c.Notes.ContainsKey).Select(i => (i, c.Notes[i])).ToList()));
        public Task<IReadOnlyList<BlockEndRow>> EndsAsync(CancellationToken ct) => In(() => _all.EndsAsync(ct));
        public Task<IReadOnlyCollection<string>> RunsAgainstMarksAsync(string? flow, CancellationToken ct) => Of(flow, () => _all.RunsAgainstMarksAsync(flow, ct));
        public Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsOfAsync(string? flow, CancellationToken ct) => Of(flow, () => _all.DefinitionsOfAsync(flow, ct));
        public Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct) => In(() => _all.DefinitionsAsync(keys, ct));
        public Task<IReadOnlyList<(BlockKey Key, string Json)>> TextsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct) => In(() => _all.TextsAsync(keys, ct));
        public Task<IReadOnlyList<(BlockKey Key, BlockMarkRow Mark)>> MarksAsync(string? flow, CancellationToken ct) => Of(flow, () => _all.MarksAsync(flow, ct));
        public Task<IReadOnlyList<BlockKey>> WithdrawnAsync(string? flow, CancellationToken ct) => Of(flow, () => _all.WithdrawnAsync(flow, ct));
        public Task<IReadOnlyList<(string Flow, BlockOpening Opening)>> OpeningsAsync(string? flow, CancellationToken ct) => Of(flow, () => _all.OpeningsAsync(flow, ct));
        public Task<bool> JustErasedAsync(string person, CancellationToken ct) => In(() => _all.JustErasedAsync(person, ct));
    }

    /// <summary>
    /// The name of a flow that no database can keep: with a zero byte or half a character. It is never looked for, and all else is answered
    /// as for any other flow that isn't there: whose the id is comes first.
    /// </summary>
    [TestCase(0), TestCase(0xD800)]
    public async Task A_flow_name_that_cannot_be_stored_is_never_asked_for(int odd)
    {
        var flow = $"no{(char)odd}flow";
        var tables = new MemoryBlockTables();
        (await tables.PublishAsync(Sample)).Should().BeNull();
        var (run, asked) = (NewId(), new List<string?>());
        await tables.RunAsync(run, 1);
        var counted = new Counted(tables.Now) { OnFlow = asked.Add };
        foreach (var (id, who) in new[] { (run, Me), (run, new BlockAsker("somebody-else", true)), (NewId(), Me) })
        {
            var (here, usual) = (await counted.StartAsync(id, who, flow), await tables.StartAsync(id, who, "no-such-flow"));
            here.Value.Should().BeNull();
            (here.StatusCode, here.Error).Should().Be((usual.StatusCode, usual.Error));
        }
        asked.Should().NotContain(flow);
        asked.Clear();
        await counted.StartAsync(NewId(), Me);
        asked.Should().Contain(Flow, "a name that can be stored is asked for");
    }

    private static Task<(List<OpenBlockRun> Runs, bool More)?> ListAsync(IBlockTables tables, string person = "me") => tables.LookAsync(BlockReads.List(person), t => BlockServer.Active(t, person, Computer), default);
    private static async Task<long?> HealthAsync(IBlockTables tables, BlockOpenCount? count = null) => (long?)(await BrainCellEndpoints.BlocksIn(new(), new(new()), tables, count ?? new(), default))!["open_runs"];

    /// <summary>So many ended runs and one open one of <c>me</c>. <paramref name="reports"/>: of each ended run.</summary>
    internal static async Task<(BlockContents Contents, string Open, BlockReport Next)> ManyAsync(int ended, int people, int reports)
    {
        var tables = new MemoryBlockTables();
        (await tables.PublishAsync(Sample)).Should().BeNull();
        var (open, one) = (NewId(), NewId());
        await tables.RunAsync(open, 1);
        BlockRunRow over;
        if (reports == 3) { await tables.RunAsync(one, 3); over = tables.Now.Runs[1].Run; }
        else
        {
            var flow = (Dictionary<string, object?>)BlockJson.Read(BlockContract.Text("valid.jsonl").Split('\n').First(l => l.Contains("\"outer-limit\"")))!;
            var json = BlockJson.Said(BlockContract.Put(flow["flow"], ["settings", "rounds", "default"], (BigInteger)reports));
            (await tables.PublishAsync(json, "1.0.0", "outer-limit")).Should().BeNull();
            Good(await tables.StartAsync(one, flow: "outer-limit", inputs: []));
            for (var n = 1; n <= reports; n++)
                Good(await tables.ReportAsync(one, new(Computer, "outer-limit", "1.0.0", n % 2 == 1 ? "write" : "check", n, n % 2 == 1 ? "written" : "not_good", [])));
            Good(await tables.EndAsync(one));
            over = tables.Now.Runs[1].Run;
        }
        var all = Enumerable.Range(0, ended).Select(n => (Id: NewId(), Run: over with { Person = people == 1 ? "me" : $"person {n % people}" })).ToList();
        var now = tables.Now;
        return (now with
        {
            Runs = [now.Runs[0], .. all], Notes = now.Notes.Remove(one).AddRange(all.Select(r => KeyValuePair.Create(r.Id, BlockStored.NoteOf(r.Id, r.Run)!))),
        }, open, Report(2));
    }

    [Test]
    public async Task An_ended_run_that_was_found_whole_is_not_read_again_until_something_changes()
    {
        var (contents, open, _) = await ManyAsync(1100, 1, 3);
        var tables = new Counted(contents);
        for (var n = 0; n < 3; n++)
        {
            (await ListAsync(tables))!.Value.Runs.Should().ContainSingle(r => r.RunId == open);
            if (n == 0) tables.Reset();
        }
        tables.Read.Whole.Should().BeLessThan(20);
        tables.Reset();
        for (var n = 0; n < 3; n++) (await HealthAsync(tables)).Should().Be(1);
        tables.Read.Whole.Should().BeLessThan(20);
    }

    /// <summary>The health answer waits three seconds. If that isn't enough after a start, the next one goes on and doesn't begin again.</summary>
    [Test]
    public async Task A_count_that_gives_up_goes_on_where_it_was()
    {
        var (contents, _, _) = await ManyAsync(2000, 7, 3);
        var tables = new Counted(contents);
        for (var n = 1; n <= 3; n++)
        {
            using var soon = new CancellationTokenSource();
            tables.OnRead = _ => soon.Cancel();
            await FluentActions.Awaiting(() => tables.CountOpenAsync(soon.Token)).Should().ThrowAsync<OperationCanceledException>();
        }
        tables.OnRead = null;
        (await tables.CountOpenAsync(default)).Should().Be(1);
        tables.Read.Whole.Should().BeLessThan(2100);
    }

    /// <summary>The same as whoever asks the cell sees it: nobody can tell, nobody can tell, and then the number.</summary>
    [Test]
    public async Task Asked_a_few_times_the_health_answer_gets_to_the_number()
    {
        var (contents, _, _) = await ManyAsync(2000, 7, 3);
        var (tables, count) = (new Counted(contents), new BlockOpenCount());
        tables.OnRead = _ => Thread.Sleep(3200);
        for (var n = 1; n <= 2; n++) (await HealthAsync(tables, count)).Should().BeNull();
        await Task.Delay(1000);
        tables.OnRead = null;
        (await HealthAsync(tables, count)).Should().Be(1);
        tables.Read.Whole.Should().BeLessThan(2100);
    }

    private const string Run = "00000000-0000-4000-8000-0000000000a1", Second = "00000000-0000-4000-8000-0000000000a2";

    private static IEnumerable<TestCaseData> Changes()
    {
        static TestCaseData Of(string name, Func<BlockContents, BlockContents> change, string listed = Run) => new TestCaseData(change, listed).SetName("Found whole, and then " + name);
        static TestCaseData Row(string name, Func<BlockRunRow, BlockRunRow> change, string listed = Run) => Of(name, c => c with { Runs = c.Runs.Select(r => r.Id == Run ? (r.Id, change(r.Run)) : r).ToImmutableList() }, listed);
        yield return Row("another computer", r => r with { Computer = NewId() });
        yield return Row("another flow", r => r with { Flow = "other" });
        yield return Row("another version", r => r with { Version = "2.0.1" });
        yield return Row("another hash", r => r with { Hash = new string('0', 64) });
        yield return Row("other inputs", r => r with { Inputs = """{"mode":"other"}""" });
        yield return Row("another number", r => r with { Number = 4 });
        yield return Row("another block", r => r with { Block = "look" });
        yield return Row("another end", r => r with { Ended = "stopped" });
        yield return Row("no end", r => r with { Ended = null });
        yield return Row("other counters", r => r with { Loops = """{"a":1}""" });
        yield return Row("no reports", r => r with { Taken = "[]" });
        yield return Row("another state", r => r with { State = "{}" });
        yield return Row("half a character", r => r with { State = "\"\ud800\"" });
        yield return Row("another person", r => r with { Person = "q" }, "none");
        yield return Of("no record", c => c with { Runs = c.Runs.RemoveAll(r => r.Id == Run) });
        yield return Of("no note", c => c with { Notes = c.Notes.Remove(Run) });
        yield return Of("another note", c => c with { Notes = c.Notes.SetItem(Run, c.Notes[Run] with { Hash = new string('0', 64) }) });
        yield return Of("another person in the note", c => c with { Notes = c.Notes.SetItem(Run, c.Notes[Run] with { Person = "q" }) }, "none");
        yield return Of("another definition", c => c with { Flows = c.Flows.SetItem(new(Flow, First), Sample.Replace("\"Sample\"", "\"Another\"")) });
        yield return Of("no definition", c => c with { Flows = c.Flows.Clear() });
        yield return Of("a strange end", c => c with { Ends = [new BlockEndRow(Run, Second, "7", new string('0', 64))] });
        yield return Of("an end that names it only by its hash", c => c with { Ends = [new BlockEndRow(NewId(), NewId(), "7", BlockStored.HashOfEnd(Run, "me"))] });
    }

    private static async Task<string> ListedAsync(IBlockTables tables) => string.Join(' ', (await ListAsync(tables))?.Runs.Select(r => r.RunId) ?? ["none"]);

    private static async Task<MemoryBlockTables> TwoEndedAsync()
    {
        var tables = new MemoryBlockTables();
        (await tables.PublishAsync(Sample)).Should().BeNull();
        await tables.RunAsync(Run, 3);
        await tables.RunAsync(Second, 3, new BlockAsker("q", true));
        return tables;
    }

    /// <summary>Whatever changes at an ended run after the cell has found it whole is seen at once, and again after it was put back.</summary>
    [TestCaseSource(nameof(Changes))]
    public async Task Whatever_changes_at_a_run_that_was_found_whole_is_seen(object change, string listed)
    {
        var tables = await TwoEndedAsync();
        var whole = tables.Now;
        for (var twice = 0; twice < 2; twice++)
        {
            tables.Now = whole;
            (await ListedAsync(tables), await tables.CountOpenAsync(default)).Should().Be(("", 0));
            tables.Now = ((Func<BlockContents, BlockContents>)change)(whole);
            (await ListedAsync(tables)).Should().Be(listed);
            (await tables.CountOpenAsync(default)).Should().Be(await new MemoryBlockTables { Now = tables.Now }.CountOpenAsync(default)).And.BeGreaterThan(0);
        }
        // The same content in another writing is the same run.
        tables.Now = whole with { Flows = whole.Flows.SetItem(new(Flow, First), Sample + "  ") };
        (await ListedAsync(tables), await tables.CountOpenAsync(default)).Should().Be(("", 0));
    }

    /// <summary>An end names two runs. Whether this one is damaged by it depends on the other one, of which nothing is remembered here.</summary>
    [Test]
    public async Task A_run_that_an_end_also_names_is_looked_into_every_time()
    {
        var tables = await TwoEndedAsync();
        var whole = tables.Now with { Ends = [new BlockEndRow(Second, Run, "7", BlockStored.HashOfEnd(Second, "q"))] };
        tables.Now = whole;
        (await ListedAsync(tables)).Should().Be("");
        tables.Now = whole with { Runs = whole.Runs.RemoveAll(r => r.Id == Second), Notes = whole.Notes.Remove(Second) };
        (await ListedAsync(tables)).Should().Be(Run);
    }

    /// <summary>However many versions are stored: a start reads what belongs to its own flow, and only that is judged.</summary>
    [TestCase(2), TestCase(512)]
    public async Task A_start_reads_only_what_belongs_to_its_flow(int flows)
    {
        var all = BlockSends.Many(BlockServer.MostVersions, flows);
        var tables = new Counted(all);
        var seen = await tables.SeenByStartAsync(t => (Flows: t.Flows.Keys.ToList(), Marks: t.Marks.Keys.ToList(), Withdrawn: t.Withdrawn.ToList()));
        foreach (var (what, there) in new[] { (seen.Flows, all.Flows.Keys), (seen.Marks, all.Marks.Keys), (seen.Withdrawn, all.Withdrawn) })
            what.Should().BeEquivalentTo(there.Where(k => k.Flow == Flow));
        Good(await tables.StartAsync(NewId())).Number.Should().Be(1);
    }

    /// <summary>What contradicts a flow is still found, wherever it lies; what contradicts another one stops nobody else.</summary>
    [Test]
    public async Task A_start_sees_whatever_contradicts_its_flow_and_nothing_else()
    {
        var tables = new MemoryBlockTables();
        (await tables.PublishAsync(Sample)).Should().BeNull();
        (await tables.PublishAsync(BlockContract.Text("other-flow.json"), "1.0.0", "other-flow")).Should().BeNull();
        await tables.RunAsync(Run, 1);
        var whole = tables.Now;
        var (mine, theirs) = (new BlockKey(Flow, First), new BlockKey("other-flow", "1.0.0"));
        var run = whole.Runs[0].Run with { Hash = new string('0', 64) };
        foreach (var (starts, on) in new (bool, BlockContents)[]
        {
            (true, whole), (false, whole with { Marks = whole.Marks.Remove(mine) }), (false, whole with { Withdrawn = [mine] }), (false, whole with { Withdrawn = [new(Flow, "9.0.0")] }),
            (false, whole with { Flows = whole.Flows.Add(new("other-flow", "2.0.0"), Sample) }), (false, whole with { Marks = whole.Marks.Add(new("other-flow", "2.0.0"), whole.Marks[mine]) }),
            (false, whole with { Runs = [(Run, run)], Notes = whole.Notes.SetItem(Run, BlockStored.NoteOf(Run, run)!) }),
            (true, whole with { Marks = whole.Marks.Remove(theirs) }), (true, whole with { Withdrawn = [theirs] }), (true, whole with { Flows = whole.Flows.SetItem(theirs, "{}") }),
        })
        {
            tables.Now = on;
            (await tables.StartAsync(NewId())).StatusCode.Should().Be(starts ? 200 : 500);
        }
    }

    /// <summary>Not a test but a table of times: what one question costs with many ended runs. The time of the database isn't in it.</summary>
    [Test, Explicit]
    public async Task How_long_it_takes_with_many_ended_runs()
    {
        foreach (var reports in new[] { 3, 60 })
            foreach (var ended in new[] { 0, 1000, 10000 })
                foreach (var people in new[] { 1, 500 })
                {
                    var (contents, open, next) = await ManyAsync(ended, people, reports);
                    async Task Say(string what, IBlockTables tables, Func<Task> ask)
                    {
                        var counted = (Counted)tables;
                        foreach (var time in new[] { "first", "again" })
                        {
                            counted.Reset();
                            var watch = Stopwatch.StartNew();
                            await ask();
                            TestContext.Out.WriteLine($"{ended} ended of {people}, {reports} reports each | {what} | {time} | {watch.Elapsed.TotalMilliseconds:F1} ms, of it in the tables {counted.Read.In.TotalMilliseconds:F1} | whole runs read {counted.Read.Whole}");
                        }
                    }
                    var one = new Counted(contents);
                    await Say("active", one, () => ListAsync(one));
                    await Say("report", one, () => one.ReportAsync(open, next));
                    var other = new Counted(contents);
                    await Say("health", other, () => HealthAsync(other));
                }
    }
}
