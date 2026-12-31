using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.Blocks.BlockContract;
using Obj = System.Collections.Generic.Dictionary<string, object?>;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>The check of a flow gives the same codes as the form's own checker for piece 1.</summary>
[TestFixture]
public class BlockFlowCheckTests
{
    private static string? Wrong(string name, object? flow, object? codes)
    {
        List<string> got;
        try { got = Codes(flow); }
        catch (Exception ex) { return $"{name}: {ex.GetType().Name} {ex.StackTrace?.Split('\n')[0].Trim()}"; }
        var wanted = Words(codes).ToList();
        return got.SequenceEqual(wanted) ? null : $"{name}: [{string.Join(", ", got)}] and not [{string.Join(", ", wanted)}]";
    }

    private static void AllRight(IEnumerable<string?> answers, int least)
    {
        var all = answers.ToList();
        all.Count.Should().BeGreaterThanOrEqualTo(least);
        var wrong = all.OfType<string>().ToList();
        wrong.Should().BeEmpty($"{wrong.Count} of {all.Count} differ; the first: {string.Join("\n", wrong.Take(10))}");
    }

    [TestCase("valid", 33), TestCase("invalid", 591), TestCase("cases", 226)]
    public void Every_shared_file_gets_the_codes_of_the_form(string folder, int files)
        => AllRight(Rows(folder + ".jsonl").Select(r => Wrong($"{folder}/{r["name"]}", r["flow"], r["codes"])), files);

    private static object? Turned(object? v) => v switch { Obj o => o.Reverse().ToDictionary(x => x.Key, x => Turned(x.Value), StringComparer.Ordinal), Arr a => new Arr(a.Select(Turned)), _ => v };

    [Test]
    public void The_order_of_the_names_in_a_file_changes_nothing()
    {
        AllRight(new[] { "valid", "invalid", "cases" }.SelectMany(d => Rows(d + ".jsonl").Select(r => Wrong($"{d}/{r["name"]}", Turned(r["flow"]), r["codes"]))), 850);
    }

    [Test]
    public void Every_value_replaced_or_gone_gets_the_codes_of_the_form()
    {
        var flows = Rows("valid.jsonl").ToDictionary(r => (string)r["name"]!, r => r["flow"]);
        AllRight(Rows("damaged.jsonl").AsParallel().WithDegreeOfParallelism(4).SelectMany(r =>
        {
            var (flow, words, answers) = (flows[(string)r["name"]!], (Arr)r["words"]!, (Arr)r["answers"]!);
            var places = Places(flow).ToList();
            if (places.Count != answers.Count) return [$"{r["name"]}: {places.Count} places and {answers.Count} answers"];
            return places.Zip(answers).Where(x => x.Second is not null).SelectMany(x => ((Arr)x.Second!).Select((n, i) =>
                Wrong($"{r["name"]}/{string.Join('/', x.First)} {(i < Values.Length ? "-> " + BlockJson.Said(Values[i]) : "gone")}",
                    Put(flow, x.First, i < Values.Length ? Values[i] : null, gone: i == Values.Length), words[(int)(BigInteger)n!]))).ToList();
        }), 18_624);
    }

    /// <summary>These have the right shape more often, so they reach what is behind it.</summary>
    [TestCase("exchanged.jsonl", 4_971), TestCase("ways.jsonl", 3_280)]
    public void Values_and_ways_exchanged_get_the_codes_of_the_form(string file, int least)
    {
        var flows = new[] { "valid", "invalid", "cases" }.SelectMany(d => Rows(d + ".jsonl").Select(r => (Name: $"{d}/{r["name"]}", Flow: r["flow"]))).ToDictionary(x => x.Name, x => x.Flow);
        AllRight(Exchanged(file, flows), least);
    }

    private static IEnumerable<string?> Exchanged(string file, IReadOnlyDictionary<string, object?> flows)
        => Rows(file).AsParallel().WithDegreeOfParallelism(4).Select((r, i) =>
        {
            var flow = flows[(string)r["name"]!];
            foreach (Obj? change in (Arr)r["changes"]!)
                flow = Put(flow, Place(change!["at"]), change.TryGetValue("value", out var v) ? v : Get(flow, Place(change["from"])));
            return Wrong($"{file} {i} {r["name"]}", flow, r["codes"]);
        });

    /// <summary>The same comparisons with a folder of more flows than the ones in the repository: <c>flows</c>, <c>exchanged</c> and <c>ways</c>, one row a line.</summary>
    [Test]
    public void More_flows_get_the_codes_of_the_form()
    {
        if (Environment.GetEnvironmentVariable("TAMMA_BLOCK_FLOWS") is not { Length: > 0 } folder) { Assert.Ignore("TAMMA_BLOCK_FLOWS names no folder with more flows, so only the ones in the repository are compared."); return; }
        string Of(string file) => Path.Combine(Path.GetFullPath(folder), file + ".jsonl");
        var rows = Rows(Of("flows")).ToList();
        var flows = rows.ToDictionary(r => (string)r["name"]!, r => r["flow"]);
        var answers = rows.SelectMany(r => new[] { r["flow"], Turned(r["flow"]) }.Select(f => Wrong((string)r["name"]!, f, r["codes"])))
            .Concat(Exchanged(Of("exchanged"), flows)).Concat(Exchanged(Of("ways"), flows)).ToList();
        AllRight(answers, 1);
        Assert.Pass($"{flows.Count} more flows, {answers.Count} comparisons.");
    }

    // ── What is no flow file ────────────────────────────────────────────

    private static IEnumerable<TestCaseData> NoFiles()
    {
        static TestCaseData Of(string name, byte[] file) => new TestCaseData(file).SetName("No flow file: " + name);
        yield return Of("nothing", []);
        yield return Of("a name twice", "{\"a\": 1, \"a\": 2}"u8.ToArray());
        yield return Of("the same name twice, written in two ways", "{\"a\": 1, \"\\u0061\": 2}"u8.ToArray());
        yield return Of("not a number", "{\"a\": NaN}"u8.ToArray());
        yield return Of("200,000 brackets", Encoding.ASCII.GetBytes(new string('[', 200_000) + new string(']', 200_000)));
        yield return Of("too big", Encoding.ASCII.GetBytes(new string(' ', BlockJson.MostBytes + 1)));
        yield return Of("too big in bytes, not in characters", Encoding.UTF8.GetBytes('"' + new string('é', BlockJson.MostBytes / 2) + '"'));
        yield return Of("no text", [(byte)'"', 0xff, (byte)'"']);
        yield return Of("two values", "{} {}"u8.ToArray());
    }

    [TestCaseSource(nameof(NoFiles))]
    public void What_is_no_flow_file_is_refused_and_not_quoted(byte[] file)
        => FluentActions.Invoking(() => BlockJson.Read(file)).Should().Throw<JsonException>().Which.Message.Should().NotContainAny("ud800", "\"a\"", "999");

    private static IEnumerable<TestCaseData> WholeFiles() => Files("files").Select(f => new TestCaseData(f).SetName("A file with " + Path.GetFileNameWithoutExtension(f)));

    /// <summary>A number over 32 bit, a zero byte and half a character aren't kept alike by every program, so no flow has one.</summary>
    [TestCaseSource(nameof(WholeFiles))]
    public void A_file_with_what_not_every_program_keeps_is_refused(string file)
    {
        var codes = Codes(BlockJson.Read(File.ReadAllBytes(file)));
        if (Path.GetFileName(file).StartsWith("kept")) codes.Should().BeEmpty(); else codes.Should().Equal("wrong_type");
    }

    [Test]
    public void One_and_one_point_nought_and_true_are_three_values()
        => new[] { "1", "1.0", "true", "\"1\"" }.Select(x => BlockJson.Said(BlockJson.Read(x))).Should().OnlyHaveUniqueItems();

    // ── Time ────────────────────────────────────────────────────────────

    private static object? Sample => BlockJson.Read(Text("sample-flow.json"));

    [Test]
    public void A_flow_that_is_big_in_every_way_gets_its_answer_soon()
    {
        // One block with very many steps, each with a way back that has a counter of its own and sets back the next one's: circles in circles.
        const int steps = 2_500;
        Obj Big(bool allCount)
        {
            var loops = Enumerable.Range(0, steps).ToDictionary(i => $"c{i}", _ => (object?)new Obj { ["max"] = new Obj { ["setting"] = "rounds" } });
            var inside = new Obj { ["stages"] = new Arr(), ["loops"] = loops };
            for (var i = 0; i < steps; i++)
            {
                var back = new Obj { ["goto"] = $"s{i / 2}" };
                if (allCount || i < steps - 1) (back["loop"], back["else"]) = ($"c{i}", new Obj { ["end"] = "stopped", ["because"] = "no_tries_left" });
                if (i < steps - 1) back["reset"] = new Arr { $"c{i + 1}" };
                ((Arr)inside["stages"]!).Add(new Obj
                {
                    ["stage_id"] = $"s{i}", ["kind"] = "look", ["allowed_tools"] = new Arr { "read" }, ["options"] = new Arr { "on", "back" },
                    ["routes"] = new Obj { ["on"] = i == steps - 1 ? new Obj { ["end"] = "done" } : "next", ["back"] = back },
                });
            }
            Obj Block(string id, object way, Obj steps) => new()
            {
                ["stage_id"] = id, ["options"] = new Arr { "done", "stopped" }, ["routes"] = new Obj { ["done"] = way, ["stopped"] = new Obj { ["end"] = "stopped" } }, ["state"] = new Obj(), ["inside"] = steps,
            };
            var last = new Obj { ["stages"] = new Arr { new Obj { ["stage_id"] = "note", ["kind"] = "record", ["options"] = new Arr { "done" }, ["routes"] = new Obj { ["done"] = new Obj { ["end"] = "done" } } } } };
            return new Obj
            {
                ["form"] = "blocks.v1", ["form_version"] = "4.0", ["workflow_id"] = "big-flow", ["about"] = "Made up.", ["on_message"] = "beside", ["outcomes"] = new Arr { "completed", "stopped" }, ["says_done"] = new Arr { "completed" },
                ["settings"] = new Obj { ["rounds"] = new Obj { ["default"] = (BigInteger)3, ["max"] = (BigInteger)9 } },
                ["stages"] = new Arr { Block("big", "next", inside), Block("last", new Obj { ["end"] = "completed" }, last) },
            };
        }
        // The codes are the same as those of the form's own checker. That one of them is about the circles shows that the check gets there.
        var time = Stopwatch.StartNew();
        Codes(Big(allCount: true)).Should().BeEmpty();
        Codes(Big(allCount: false)).Should().Equal("circle_without_count");
        time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Test]
    public void A_check_that_takes_too_long_is_an_answer_too_and_not_a_yes()
        => BrainFlowValidator.CheckBlocks(Text("sample-flow.json"), TimeSpan.Zero).Should().ContainSingle().Which.Code.Should().Be("no answer");

    /// <summary>The limit of a counter in the outer map may be written as the length of a list, and there is no list there.</summary>
    [Test]
    public void The_limit_of_an_outer_counter_that_is_a_list_is_refused_plainly()
    {
        var flow = Rows("valid.jsonl").First(r => (string)r["name"]! == "outer-limit")["flow"];
        var outer = (Obj)((Obj)flow!)["loops"]!;
        BlockFlowCheck.Check(Put(flow, ["loops", outer.Keys.First(), "max"], new Obj { ["list"] = "x" }), default).Select(p => p.Code).Should().Equal("limit_not_a_setting", "setting_not_used");
    }

    /// <summary>Where one of several shapes may stand, every other one is tried, in every place of every good flow. Whatever is wrong with it has a code; nothing breaks off.</summary>
    [Test]
    public void Every_shape_in_every_place_gets_an_answer()
    {
        var shapes = new[]
        {
            """{"list": "x"}""", """{"setting": "x"}""", """{"input": "x"}""", """{"field": "x", "is": 1}""", """{"field": "x", "at_least": 1}""", """{"any": []}""", "\"next\"", """{"goto": "x"}""", """{"end": "stopped"}""",
            """{"if": {"field": "x", "is": true}, "then": "next", "else": "next"}""", """{"goto": "x", "loop": "x", "else": "next"}""", """{"max": {"list": "x"}}""", """{"max": {"setting": "x"}, "state": "x"}""",
        }.Select(x => BlockJson.Read(x)).ToArray();
        var broken = Rows("valid.jsonl").AsParallel().WithDegreeOfParallelism(4).SelectMany(r => Places(r["flow"]).SelectMany(at => shapes.Select((shape, n) =>
        {
            try { Codes(Put(r["flow"], at, shape)); return null; }
            catch (Exception ex) { return $"{r["name"]} {string.Join('/', at)} shape {n}: {ex.GetType().Name}"; }
        }))).OfType<string>().Order(StringComparer.Ordinal).ToList();
        broken.Take(20).Should().BeEmpty($"{broken.Count} broke off");
    }

    [Test]
    public void What_needs_a_later_piece_is_refused_plainly()
    {
        Codes(Sample).Should().BeEmpty();
        Codes(BlockJson.Read(Text("sample-flow-of-piece-2.json"))).Should().Equal("not_built_yet");
        Codes(Put(Sample, ["form_version"], "3.9.2")).Should().Contain("other_form_version");
        BlockPieces.Built.Should().Be(1);
    }

    [Test]
    public void The_list_of_the_app_that_is_built_in_is_whole()
        => new[] { "tools", "kinds_of_work", "card_places" }.Should().OnlyContain(part => ((Obj)BlockJson.Read(File.ReadAllText(Path.Combine(Repository, "apps", "tamma-elsa", "src", "Tamma.ElsaServer", "BrainCell", "Blocks", "app-list.json")))!).ContainsKey(part));
}
