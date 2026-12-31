using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using static Tamma.Activities.Tests.BrainCell.Blocks.BlockContract;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>What a message and what is stored lead to, without a cell: the same answers as the form's example server, for every way through every shared flow.</summary>
[TestFixture]
public class BlockFlowTests
{
    private const string Computer = "7d1e4c90-52ab-4f6e-8a37-0c9b1f2d3e44";
    private const string RunId = "3f0c8a52-1b7e-4a53-9f0e-2f6f5d0a7c11";
    private const string Another = "9b2d7f10-6c3e-4f58-8a41-1e5a7c0d2b33";
    private static readonly BlockAsker Me = new("me", true);

    private static BlockRunRow RowOf(BlockContents c, string run = RunId) => c.Runs.Single(r => r.Id == run).Run;
    private static BlockStartRequest Start(string flow, Obj inputs, string run = RunId) => new() { Caller = new InternalCaller { TenantId = "t", SeatId = "s", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop }, RunId = run, Computer = Computer, MayBegin = true, Flow = flow, Inputs = inputs };
    private static BlockReport Report(string flow, string version, string block, int number, string result, Obj state) => new(Computer, flow, version, block, number, result, state);
    private static Obj Object(string json) => BlockStored.ObjectIn(json)!;

    private static async Task<BlockContents> PublishedAsync(string id, string version, string json, BlockContents? before = null)
    {
        var tables = new MemoryBlockTables { Now = before ?? new() };
        (await tables.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Publish(t, id, version, json), default)).Should().BeNull();
        return tables.Now;
    }

    /// <summary>One message on these contents: the answer, and what is stored then. They go through their JSON, as after a restart.</summary>
    private static async Task<(BrainCellResult<BlockRunResponse> Answer, BlockContents After)> SendAsync(BlockContents on, BlockReads reads, Func<BlockStore, BlockReply> message)
    {
        var tables = new MemoryBlockTables { Now = on };
        var reply = await tables.WorkAsync(reads, t => message(t) is var r ? (r, r.Change) : default, default);
        return (reply.Answer, tables.Now);
    }

    private static Task<(BrainCellResult<BlockRunResponse> Answer, BlockContents After)> StartAsync(BlockContents on, BlockStartRequest m, int have = 1) => SendAsync(on, BlockReads.Start(m, Me.Person), t => BlockServer.Start(t, Me, m, null, have));
    private static Task<(BrainCellResult<BlockRunResponse> Answer, BlockContents After)> ReportAsync(BlockContents on, BlockReport m, int have = 1, string run = RunId) => SendAsync(on, BlockReads.Report(run, m), t => BlockServer.Report(t, Me, run, m, have));
    private static Task<(BrainCellResult<BlockRunResponse> Answer, BlockContents After)> WhereAsync(BlockContents on, string run = RunId) => SendAsync(on, BlockReads.Run(run), t => BlockServer.Where(t, Me, run, 1));
    private static Task<(BrainCellResult<BlockRunResponse> Answer, BlockContents After)> EndAsync(BlockContents on, string run = RunId) => SendAsync(on, BlockReads.Run(run), t => BlockServer.End(t, Me, run));

    private static IEnumerable<TestCaseData> Walks() => Rows("walks.jsonl").Select(w => new TestCaseData(w).SetName($"Every way through {w["name"]}"));

    private static string Said(BlockRunResponse a)
    {
        var said = new Obj { ["number"] = (BigInteger)a.Number!.Value, ["state"] = a.State!.ToDictionary(s => s.Key, s => s.Value.Value) };
        if (a.Ended is not null) said["ended"] = a.Ended;
        else (said["block"], said["at_limit"]) = (a.Block, new Arr(a.AtLimit!));
        return BlockJson.Said(said);
    }

    private static string FlowOf(IDictionary<string, object?> walk) => BlockJson.Said(Put(Rows("valid.jsonl").Single(r => r["name"]!.Equals(walk["name"]))["flow"], ["workflow_id"], "a-flow"));

    [TestCaseSource(nameof(Walks))]
    public async Task Every_way_leads_where_the_example_leads(IDictionary<string, object?> walk)
    {
        walk["whole"].Should().Be(true);
        var published = await PublishedAsync("a-flow", "1.0.0", FlowOf(walk));
        var after = new List<BlockContents>();
        foreach (Obj? step in (Arr)walk["steps"]!)
        {
            BrainCellResult<BlockRunResponse> answer;
            BlockContents now;
            if (step!.TryGetValue("from", out var from))
            {
                var before = after[(int)(BigInteger)from!];
                (answer, now) = await ReportAsync(before, Report("a-flow", "1.0.0", RowOf(before).Block, RowOf(before).Number, (string)step["result"]!, (Obj)step["state"]!), 3);
            }
            else (answer, now) = await StartAsync(published, Start("a-flow", (Obj)step["inputs"]!), 3);
            answer.StatusCode.Should().Be(200, answer.Error);
            after.Add(now);
            Said(answer.Value!).Should().Be(BlockJson.Said(step["to"]), $"step {after.Count - 1}");
        }
    }

    [TestCaseSource(nameof(Walks))]
    public void The_app_gets_the_block_with_all_that_it_uses_and_no_more(IDictionary<string, object?> walk)
    {
        var file = (Obj)Rows("valid.jsonl").Single(r => r["name"]!.Equals(walk["name"]))["flow"]!;
        var flow = BlockFlow.Read(FlowOf(walk))!;
        foreach (var (block, wanted) in (Obj)walk["gets"]!)
        {
            var got = flow.HandedWith(block);
            Arr Names(JsonElement part) => new(part.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            BlockJson.Said(new Obj
            {
                ["piece"] = (BigInteger)flow.Piece, ["app_parts"] = got.AppParts.ToDictionary(p => p.Key, p => (object?)p.Value), ["ends_as_done"] = new Arr(got.EndsAsDone.Order(StringComparer.Ordinal)),
                ["parts"] = Names(got.Parts), ["settings"] = Names(got.Settings), ["texts"] = Names(got.Texts),
            }).Should().Be(BlockJson.Said(wanted), block);
            BlockJson.Said(BlockJson.Read(got.Definition.GetRawText())).Should().Be(BlockJson.Said(((Arr)file["stages"]!).Single(b => ((Obj)b!)["stage_id"]!.Equals(block))));
        }
    }

    private static IEnumerable<TestCaseData> Values()
        => ((Arr)((Obj)BlockJson.Read(Text("messages/state-values.json"))!)["cases"]!).Cast<Obj>().Select(c => new TestCaseData((string)c["state"]!, (string?)c["refused"]).SetName($"A state: {c["name"]}"));

    [TestCaseSource(nameof(Values))]
    public void What_a_state_may_hold_when_it_arrives(string state, string? refused)
    {
        var fields = (Obj)((Obj)BlockJson.Read(Text("messages/state-values.json"))!)["fields"]!;
        if (BlockStored.ObjectIn(state) is not { } sent) { refused.Should().Be("invalid_state"); return; }
        BlockFlow.WhyRefused(fields, sent, out var values).Should().Be(refused);
        values.Count.Should().Be(refused is null ? fields.Count : 0);
    }

    // ── A record with other values, and a note that agrees ──────────────

    private static readonly Lazy<Task<BlockContents>> Once = new(() => PublishedAsync("sample-flow", "2.0.0", Text("sample-flow.json")));
    private static Task<BlockContents> Published => Once.Value;
    private static readonly (string Block, string Result, string State)[] Taken = [("look", "ready", """{"tracker":"there"}"""), ("file_issue", "filed", """{"filed":true,"file_tries":1}"""), ("link", "done", "{}")];

    /// <summary>A run of the sample after so many reports.</summary>
    private static async Task<BlockContents> AfterAsync(int reports, string run = RunId, BlockContents? on = null)
    {
        var (_, now) = await StartAsync(on ?? await Published, Start("sample-flow", Object("""{"mode":"file_and_link"}"""), run));
        foreach (var ((block, result, state), number) in Taken.Take(reports).Select((t, i) => (t, i + 1)))
        {
            var (answer, next) = await ReportAsync(now, Report("sample-flow", "2.0.0", block, number, result, Object(state)), run: run);
            answer.StatusCode.Should().Be(200, answer.Error);
            now = next;
        }
        return now;
    }

    /// <summary>The record changed, and its note written for it as if the server had saved it so.</summary>
    private static BlockContents Altered(BlockContents c, Func<BlockRunRow, BlockRunRow> change, string run = RunId)
        => change(RowOf(c, run)) is var row ? c.With(new BlockChange { Saved = (run, row, BlockStored.NoteOf(run, row)!) }, c.At) : null!;

    private static string TakenAs(params (string Block, string Result, string State)[] taken) => BlockJson.Said(new Arr(taken.Select(t => new Arr { t.Block, t.Result, t.State })));

    private static IEnumerable<TestCaseData> Contradictions()
    {
        static TestCaseData Of(string name, int reports, Func<BlockRunRow, BlockRunRow> change) => new TestCaseData(reports, change).SetName("Its own reports say something else: " + name);
        yield return Of("completed, and the last report said stopped", 3, r => r with { Taken = TakenAs(Taken[0], Taken[1], ("link", "stopped", "{}")) });
        yield return Of("stopped, and the last report said done", 3, r => r with { Ended = "stopped" });
        yield return Of("completed without a report", 3, r => r with { Taken = "[]", Number = 1, Block = "look" });
        yield return Of("completed, and the last report is missing", 3, r => r with { Taken = TakenAs(Taken[..2]) });
        yield return Of("open, and the last report ended it", 3, r => r with { Ended = null });
        yield return Of("open, and its number was answered", 2, r => r with { Number = 2, Block = "file_issue" });
        yield return Of("an end that is none", 3, r => r with { Ended = "no_such_end" });
        yield return Of("a report in between is missing", 2, r => r with { Taken = TakenAs(Taken[1]) });
        yield return Of("a number too far", 2, r => r with { Number = 4 });
        yield return Of("two reports in each other's place", 3, r => r with { Taken = TakenAs(Taken[1], Taken[0], Taken[2]) });
        yield return Of("stopped, and a report after it", 3, r => r with { Taken = TakenAs(Taken[0], ("file_issue", "stopped", "{}"), Taken[2]) });
        foreach (var name in new[] { "", " ", "Look", "no name" })
        {
            yield return Of($"a report of the block '{name}'", 3, r => r with { Taken = TakenAs((name, "ready", Taken[0].State), Taken[1], Taken[2]) });
            yield return Of($"a report with the result '{name}'", 3, r => r with { Taken = TakenAs(("look", name, Taken[0].State), Taken[1], Taken[2]) });
            yield return Of($"open at the block '{name}'", 2, r => r with { Block = name });
        }
        yield return Of("at another block", 2, r => r with { Block = "file_issue" });
        yield return Of("another state", 2, r => r with { State = r.State.Replace("\"filed\":true", "\"filed\":false") });
        yield return Of("a counter that nothing counted", 2, r => r with { Loops = """{"nobody":0}""" });
        yield return Of("a number where yes or no belongs", 2, r => r with { State = r.State.Replace("\"filed\":true", "\"filed\":1") });
        yield return Of("an input off its list", 2, r => r with { Inputs = """{"mode":"other"}""" });
        // The writing of a saved state is the server's own, down to the blanks: it is what a second report is compared with.
        foreach (var other in new[] { """{"filed":true,"file_tries":1}""", """{"file_tries": 1,"filed":true}""", """{"file_tries":1,"file_tries":1,"filed":true}""", """{"\u0066ile_tries":1,"filed":true}""", "[]", "{", "" })
            yield return Of($"a report with the state {other}", 3, r => r with { Taken = TakenAs(Taken[0], ("file_issue", "filed", other), Taken[2]) });
        foreach (var other in new[] { "[[\"look\",\"ready\"]]", "[7]", "{}", "null", "[[\"look\",\"ready\",{}]]" })
            yield return Of($"reports that are {other}", 2, r => r with { Taken = other });
    }

    [TestCaseSource(nameof(Contradictions))]
    public async Task A_record_that_contradicts_its_own_reports_is_damaged(int reports, object change)
    {
        var changed = Altered(await AfterAsync(reports), (Func<BlockRunRow, BlockRunRow>)change);
        (await WhereAsync(changed)).Answer.StatusCode.Should().Be(500);
        // A person may end any of them. Its record stays as it is, and the end stands apart.
        var (answer, ended) = await EndAsync(changed);
        answer.Value!.Ended.Should().Be(BlockFlow.Cancelled);
        (RowOf(ended), ended.Ends.Count).Should().Be((RowOf(changed), 1));
        (await WhereAsync(ended)).Answer.StatusCode.Should().Be(500, "what was damaged stays damaged");
        var again = await EndAsync(ended);
        (again.Answer.Value!.Ended, again.After).Should().Be((BlockFlow.Cancelled, ended));
    }

    private static readonly string[] Unreadable =
    [
        "", "{", "nothing", "NaN", "{} {}", "{\"mode\":\"file_and_link\",\"mode\":\"file_and_link\"}", "\"\\ud800\"", "{\"\\ud800\":1}", "{\"mode\":\"a\\u0000\"}", "{\"mode\":\"\\ud800\"}", "1e999", "{\"mode\":1e999}", "{\"mode\":-1e999}", new string('[', 3000) + new string(']', 3000),
        new string('9', 5000), "{\"mode\":" + new string('9', 5000) + "}", "{\"mode\":-" + new string('9', 5000) + "}",
    ];

    /// <summary>The database keeps any JSON. Whatever it is, no message fails on it, and the run it belongs to is damaged and not somebody else's.</summary>
    [Test]
    public async Task What_no_program_can_read_is_damage_of_this_one_run_and_never_an_error()
    {
        var both = await AfterAsync(1, Another, await AfterAsync(2));
        foreach (var json in Unreadable)
            foreach (var change in new Func<BlockRunRow, BlockRunRow>[] { r => r with { Inputs = json }, r => r with { Loops = json }, r => r with { Taken = json }, r => r with { State = json } })
            {
                var place = both.Runs.FindIndex(r => r.Id == RunId);
                var damaged = both with { Runs = both.Runs.SetItem(place, (RunId, change(both.Runs[place].Run))) };
                (await WhereAsync(damaged)).Answer.StatusCode.Should().Be(500);
                (await WhereAsync(damaged, Another)).Answer.Value!.Number.Should().Be(2);
                (await EndAsync(damaged)).Answer.Value!.Ended.Should().Be(BlockFlow.Cancelled);
                (await StartAsync(damaged, Start("sample-flow", Object("""{"mode":"file_and_link"}"""), Guid.NewGuid().ToString()))).Answer.StatusCode.Should().Be(200);
            }
    }

    [Test]
    public async Task A_definition_that_no_program_can_read_stops_new_runs_of_this_flow_and_of_no_other()
    {
        var both = await PublishedAsync("other-flow", "2.0.0", Text("other-flow.json"), await AfterAsync(2));
        foreach (var json in Unreadable.Concat(["7", "[]", "null", "{}", "\"sample-flow\""]))
        {
            var damaged = both with { Flows = both.Flows.SetItem(new("sample-flow", "2.0.0"), json) };
            (await StartAsync(damaged, Start("sample-flow", Object("""{"mode":"file_and_link"}"""), Another))).Answer.StatusCode.Should().Be(500);
            (await StartAsync(damaged, Start("other-flow", [], Another))).Answer.StatusCode.Should().Be(200);
            (await WhereAsync(damaged)).Answer.StatusCode.Should().Be(500);
            (await EndAsync(damaged)).Answer.Value!.Ended.Should().Be(BlockFlow.Cancelled);
        }
    }

    /// <summary>The JSON of a record may lie there in any order and with any blanks: it is the values that count.</summary>
    [Test]
    public async Task Another_writing_of_the_same_record_is_the_same_record()
    {
        var run = await AfterAsync(2);
        var row = RowOf(run);
        string Loose(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions { WriteIndented = true });
        var loose = run with { Runs = [(RunId, row with { Inputs = Loose(row.Inputs), Loops = Loose(row.Loops), Taken = Loose(row.Taken), State = Loose(row.State) })] };
        loose.Should().NotBe(run);
        (await WhereAsync(loose)).Answer.Value!.Number.Should().Be(3);
        (await ReportAsync(loose, Report("sample-flow", "2.0.0", "file_issue", 2, "filed", Object("""{ "filed": true, "file_tries": 1 }""")))).Answer.Value!.Number.Should().Be(3, "it was taken already");
    }

    /// <summary>A run whose flow is written in an older form can't be played: it isn't handed out, it stays in the list, and it can be ended.</summary>
    [Test]
    public async Task An_older_form_is_refused_with_its_word_and_keeps_its_ends()
    {
        foreach (var version in new[] { null, "3.9.2" })
            foreach (var lost in new[] { "title", "stages", "outcomes" })
            {
                var flow = Object(Text("sample-flow.json"));
                flow.Remove(lost);
                if (version is null) flow.Remove("form_version"); else flow["form_version"] = version;
                var json = BlockJson.Said(flow);
                var older = await AfterAsync(2);
                older = Altered(older with { Flows = older.Flows.SetItem(new("sample-flow", "2.0.0"), json) }, r => r with { Hash = BlockDefinition.Read(json).Hash! });
                foreach (var (code, change) in new (string?, Func<BlockRunRow, BlockRunRow>)[] { ("other_form_version", r => r), (null, r => r with { Ended = "completed" }), (null, r => r with { Ended = "cancelled" }) })
                {
                    var (answer, _) = await WhereAsync(Altered(older, change));
                    (answer.StatusCode, answer.Error).Should().Be((code is null ? 200 : 409, code));
                }
                (await EndAsync(older)).Answer.Value!.Ended.Should().Be(BlockFlow.Cancelled);
                var list = await new MemoryBlockTables { Now = older }.LookAsync(BlockReads.List("me"), t => BlockServer.Active(t, "me", Computer), default);
                list!.Value.Runs.Should().Equal(new OpenBlockRun { RunId = RunId, Flow = "sample-flow", Version = "2.0.0", Block = "link", OnThisComputer = true });
            }
    }

    /// <summary>The rules may get stricter after a flow was published: it is still the one its runs are on.</summary>
    /// <summary>A step alone is a thing of a later piece. The answer to a start of one is there already.</summary>
    [Test]
    public async Task A_step_alone_is_never_started()
    {
        var alone = BlockJson.Said(Put(Rows("valid.jsonl").Single(r => r["name"]!.Equals("issue-block"))["flow"], ["workflow_id"], "step-alone"));
        var on = await PublishedAsync("step-alone", "1.0.0", alone);
        foreach (var (have, code) in new[] { (1, "not_built_yet"), (3, "other_way") })
        {
            var (answer, after) = await StartAsync(on, Start("step-alone", []), have);
            (answer.StatusCode, answer.Error).Should().Be((409, code));
            after.Should().BeSameAs(on);
        }
    }

    [Test]
    public async Task A_stored_flow_is_known_by_its_hash_and_not_by_the_rules_of_today()
    {
        var refused = Text("sample-flow.json").Replace("\"title\": \"Sample\"", "\"title\": \"\"");
        BlockFlowCheck.Check(BlockJson.Read(refused), default).Should().NotBeEmpty("today it would not be published");
        var there = await PublishedAsync("sample-flow", "2.0.0", refused);
        var (answer, now) = await StartAsync(there, Start("sample-flow", Object("""{"mode":"file_and_link"}""")));
        answer.StatusCode.Should().Be(200);
        (await WhereAsync(now)).Answer.Value!.Block.Should().Be("look");
    }

    /// <summary>The definition is stored as text and hashed by its values, so the order of its fields says nothing.</summary>
    [Test]
    public async Task The_same_version_again_is_no_other_one_whatever_the_order_of_its_fields()
    {
        var turned = BlockJson.Said(Object(Text("sample-flow.json")));
        turned.Should().NotBe(Text("sample-flow.json"));
        var there = await Published;
        (string?, BlockChange?) Again(string json) => new MemoryBlockTables { Now = there }.LookAsync(BlockReads.FlowsAlone, t => BlockServer.Publish(t, "sample-flow", "2.0.0", json), default).Result;
        Again(turned).Should().Be((null, null));
        Again(turned.Replace("\"Sample\"", "\"Simple\"")).Should().Be(("version_taken", null));
    }

    [Test]
    public void A_value_of_a_run_can_hold_nothing_else()
    {
        FluentActions.Invoking(() => BlockValue.Of(1.5)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => BlockValue.Of(new Obj())).Should().Throw<InvalidOperationException>();
    }

    // ── How many versions there may be ──────────────────────────────────

    private const string TooMany = "too_many_versions";

    /// <summary>All flows together, the withdrawn ones too. What is there already is no new version, and a withdrawal is never refused.</summary>
    [Test]
    public async Task At_most_4096_versions_are_stored_and_one_more_is_refused()
    {
        var tables = new MemoryBlockTables { Now = BlockSends.Many(4_095) };
        (await tables.PublishAsync(BlockSends.Sample, "2.0.0")).Should().BeNull("it is the last one there is room for");
        var full = tables.Now;
        full.Flows.Should().HaveCount(4_096);
        (await tables.PublishAsync(BlockSends.Sample, "2.0.1")).Should().Be(TooMany);
        (await tables.PublishAsync(Text("other-flow.json"), "2.0.0", "other-flow")).Should().Be(TooMany);
        (await tables.PublishAsync(BlockSends.Sample.Replace("\"sample-flow\"", "\"new-flow\""), "1.0.0", "new-flow")).Should().Be(TooMany);
        tables.Now.Should().BeSameAs(full, "nothing is written");

        (await tables.PublishAsync(BlockSends.Sample, "2.0.0")).Should().BeNull("it is there");
        (await tables.PublishAsync(BlockSends.Sample.Replace("\"Sample\"", "\"Simple\""), "2.0.0")).Should().Be("version_taken");

        // A withdrawn version stays stored, so it makes no room.
        (await tables.WithdrawAsync("2.0.0")).Should().BeNull();
        tables.Now.Withdrawn.Should().Contain(new BlockKey("sample-flow", "2.0.0"));
        (await tables.PublishAsync(BlockSends.Sample, "2.0.1")).Should().Be(TooMany);

        // One whose definition is lost still counts, and is put back.
        tables.Now = tables.Now with { Flows = tables.Now.Flows.Remove(new("sample-flow", "2.0.0")) };
        (await tables.PublishAsync(Text("other-flow.json"), "2.0.0", "other-flow")).Should().Be(TooMany);
        (await tables.PublishAsync(BlockSends.Sample, "2.0.0")).Should().BeNull();
        tables.Now.Flows.Should().HaveCount(4_096);
    }

    [Test]
    public async Task Where_more_versions_are_stored_already_everything_goes_on_but_a_new_version()
    {
        var tables = new MemoryBlockTables { Now = BlockSends.Many(4_100) };
        await tables.RunAsync(RunId, 0);
        var on = (await tables.WhereAsync(RunId)).Value!.Version!;
        for (var n = 1; n <= 3; n++) BlockSends.Good(await tables.ReportAsync(RunId, BlockSends.Report(n, on)));
        BlockSends.Good(await tables.WhereAsync(RunId)).Ended.Should().Be("completed");
        (await tables.WithdrawAsync(on)).Should().BeNull();
        BlockSends.Good(await tables.StartAsync(Another)).Version.Should().NotBe(on);
        (await tables.PublishAsync(BlockSends.Sample, "2.0.0")).Should().Be(TooMany);
        (await tables.LookAsync(BlockReads.Flows, t => BlockServer.Damaged(t).Versions, default)).Should().BeEmpty();
    }

    [Test]
    public async Task Of_two_publications_at_once_only_one_gets_the_last_place()
    {
        for (var round = 0; round < 5; round++)
        {
            // Both have looked before one of them writes.
            var (both, here) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), 0);
            var tables = new MemoryBlockTables { Now = BlockSends.Many(4_095), BeforeSave = _ => { if (Interlocked.Increment(ref here) == 2) both.SetResult(); return both.Task; } };
            var said = await Task.WhenAll(Task.Run(() => tables.PublishAsync(BlockSends.Sample, "2.0.0")), Task.Run(() => tables.PublishAsync(Text("other-flow.json"), "2.0.0", "other-flow"))).WaitAsync(TimeSpan.FromSeconds(60));
            said.Should().BeEquivalentTo([null, TooMany]);
            tables.Now.Flows.Should().HaveCount(4_096);
        }
    }

    // ── How big a message can get ───────────────────────────────────────

    private static JsonNode? LongestOf(JsonNode field) => (string)field["type"]! switch
    {
        "bool" => false,
        "number" => (long)field["max"]!,
        "word" => field["values"]!.AsArray().Select(w => (string)w!).MaxBy(w => w.Length),
        _ => BlockSends.Computer,
    };

    private static JsonObject AllLongest(IEnumerable<KeyValuePair<string, JsonNode?>> fields) => new(fields.Select(f => KeyValuePair.Create(f.Key, LongestOf(f.Value!))));
    private static int Bytes(JsonNode json) => System.Text.Encoding.UTF8.GetByteCount(json.ToJsonString());

    /// <summary>The same messages, written out whole: every good flow of the form, and one with a block that can only stop.</summary>
    [Test]
    public void The_size_that_is_worked_out_is_that_of_the_longest_message()
    {
        const string version = "999999999.999999999.999999999";
        var stops = JsonNode.Parse(BlockContract.Text("sample-flow.json"))!;
        stops["stages"]!.AsArray().Add(JsonNode.Parse("""{"stage_id":"only","options":["stopped"],"routes":{"stopped":{"end":"stopped"}},"state":{"never":{"type":"id","of":"run","default":null}},"inside":{"stages":[]}}"""));
        var (blocks, counters) = (0, 0);
        foreach (var json in BlockContract.Rows("valid.jsonl").Select(r => JsonNode.Parse(BlockJson.Said(r["flow"]))!).Append(stops))
        {
            var flow = BlockFlow.Read(json.ToJsonString())!;
            var stages = json["stages"]!.AsArray();
            JsonObject Message(params (string, JsonNode?)[] more) => new([new("run_id", BlockSends.Computer), new("computer", BlockSends.Computer), new("flow", flow.Id ?? ""), .. more.Select(m => KeyValuePair.Create(m.Item1, m.Item2))]);
            BlockSizes.StartOf(flow).Should().Be(Bytes(Message(("inputs", AllLongest(json["inputs"]?.AsObject() ?? [])))));
            foreach (var block in stages)
            {
                blocks++;
                var id = (string)block!["stage_id"]!;
                BlockSizes.ReportOf(flow, id).Should().Be(block["options"]!.AsArray().Max(o => Bytes(Message(("version", version), ("block", id), ("number", int.MaxValue), ("result", (string)o!),
                    ("state", (string)o! == "stopped" ? new JsonObject() : AllLongest(block["state"]!.AsObject()))))));

                // The answer as the server gives it for a run in which every counter is used up.
                var state = AllLongest(stages.SelectMany(b => b!["state"]!.AsObject()));
                var run = flow.First(ImmutableSortedDictionary<string, BlockValue>.Empty) with { Block = id, Loops = (json["loops"]?.AsObject() ?? []).ToImmutableSortedDictionary(l => l.Key, _ => int.MaxValue) };
                counters += flow.AtLimit(run).Count;
                var answer = BlockServer.With(new BlockRunResponse { RunId = BlockSends.Computer, Flow = flow.Id ?? "", Version = version, Number = int.MaxValue,
                    State = BlockStored.ObjectIn(state.ToJsonString())!.ToImmutableSortedDictionary(v => v.Key, v => BlockValue.Of(v.Value)) }, flow, id, flow.AtLimit(run));
                BlockSizes.AnswerOf(flow, id).Should().Be(System.Text.Encoding.UTF8.GetByteCount(BrainCellWire.Serialize(answer)));
            }
        }
        blocks.Should().BeGreaterThan(50);
        counters.Should().BeGreaterThan(0);
    }

    /// <summary>Not a test but a table: how big the messages of the flow files named in TAMMA_BLOCK_FLOWS can get, and what the publication says to them.</summary>
    [Test, Explicit]
    public void How_big_the_messages_of_these_flows_can_get()
    {
        foreach (var path in (Environment.GetEnvironmentVariable("TAMMA_BLOCK_FLOWS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var (bytes, flow) = (File.ReadAllBytes(path), BlockFlow.Read(File.ReadAllText(path)));
            if (flow is not { FormVersion: BlockWords.Version }) { TestContext.Out.WriteLine($"{path} | not read"); continue; }
            var (report, answer) = (BlockSizes.Biggest(flow, BlockSizes.ReportOf), BlockSizes.Biggest(flow, BlockSizes.AnswerOf));
            TestContext.Out.WriteLine($"{path} | file {bytes.Length} | piece {flow.Piece} | blocks {flow.Blocks} | start {BlockSizes.StartOf(flow)} | report {report.Bytes} {report.Block} | answer {answer.Bytes} {answer.Block} | {(flow.Id is { } id ? string.Join("; ", BlockRunBridgeTests.Validated(BlockRunBridgeTests.Written(File.ReadAllText(path), id)).Select(p => $"{p.Rule} {p.Detail}").DefaultIfEmpty("publishable")) : "no id")}");
        }
    }
}
