using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>What the cell checks across flows before it runs one that starts others.</summary>
[TestFixture]
public class BrainFlowSubflowsTests
{
    private static string[] Refused(params BrainFlowFile[] files) => BrainFlowSubflows.Check(files).Refused.Select(r => r.File.Key).ToArray();
    private static string Why(params BrainFlowFile[] files) => string.Join("; ", BrainFlowSubflows.Check(files).Refused.SelectMany(r => r.Problems).Select(p => p.Detail));

    private static BrainFlowFile Caller(string child, string id = "sample-caller", string version = "1.0.0", string inputs = "{}", string routes = "")
        => SampleSubFlows.File(id, Flow("", S("first"), Sub("run", child, routes, version, inputs)));

    private static BrainFlowFile Pinned(BrainFlowFile file, string child, string version)
        => file with { Calls = new Dictionary<string, FlowSemVer> { [child] = FlowSemVer.Parse(version) } };

    [Test]
    public void An_exact_version_is_used_as_it_is()
    {
        Refused(Caller("sample-child"), Leaf()).Should().BeEmpty();
        Why(Caller("sample-child", version: "1.1.0"), Leaf()).Should().Contain("sample-child@1.1.0 is not here");
        Why(Pinned(Caller("sample-child"), "sample-child", "1.1.0"), Leaf(), Leaf(version: "1.1.0")).Should().Contain("no pinned version");
    }

    [Test]
    public void A_range_needs_its_pin_and_never_means_newest()
    {
        var caller = Caller("sample-child", version: "^1.0.0");
        Why(caller, Leaf(), Leaf(version: "1.1.0")).Should().Contain("no pinned version");
        Refused(Pinned(caller, "sample-child", "1.0.0"), Leaf(), Leaf(version: "1.1.0")).Should().BeEmpty();
        BrainFlowSubflows.PinOf(Pinned(caller, "sample-child", "1.0.0"), "sample-child").Should().Be(FlowSemVer.Parse("1.0.0"));
        Why(Pinned(caller, "sample-child", "2.0.0"), Leaf(version: "2.0.0")).Should().Contain("no pinned version", "the pin is outside the range");
        Why(Pinned(caller, "sample-child", "1.2.0"), Leaf()).Should().Contain("sample-child@1.2.0 is not here");
    }

    [Test]
    public void No_flow_can_start_with_another_flow()
    {
        const string because = "must not start with another flow";
        const string inputs = """ "inputs": {"mode": ["short", "full"]} """;
        const string some = """ "when": [{"input": "mode", "in": ["full"]}] """;
        string Main(string top, params string[] stages) => Why(SampleSubFlows.File("sample-caller", Flow(top, stages)), Leaf());
        Main("", Sub("run", "sample-child", Plain), S("b")).Should().Contain(because);
        Main(inputs, S("a", some), Sub("run", "sample-child", Plain), S("b")).Should().Contain(because, "the first stage can be skipped");
        Main(inputs, Sub("run", "sample-child", Plain + "," + some), S("b")).Should().Contain(because);
        Main("", S("a"), Sub("run", "sample-child", Plain)).Should().BeEmpty();
        Main("", Gate("a", """ "routes": {"pass": "next"} """), Sub("run", "sample-child", Plain)).Should().BeEmpty("a main flow may start with a question");
        // One file by itself is refused too, before it is ever published.
        BrainFlowSubflows.ProblemsIn(SampleSubFlows.File("sample-caller", Flow("", Sub("run", "sample-child", Plain)))).Should().Contain(p => p.Detail.Contains(because));
    }

    [Test]
    public void Plain_text_with_a_brace_is_refused_from_engine_9_on()
    {
        IEnumerable<string> Problems(string brief, int engine) => BrainFlowValidator.Validate(SampleSubFlows.File("sample-flow",
            Flow("", S("look", $"\"brief\": \"{brief}\"")), contract: null, change: d => d["requires"]!["engine"] = $">={engine}"), BrainFlowLoader.PrivateServices()).Select(p => p.Rule);
        Problems("Look at {this}", 8).Should().BeEmpty("older versions stay as they are");
        Problems("Look at {this}", 9).Should().Equal(BrainFlowValidator.InvalidCatalogSpec);
        Problems("Look at this", 9).Should().BeEmpty();
    }

    [Test]
    public void A_missing_child_takes_down_every_caller_above_it()
        => Refused(Caller("sample-b", "sample-a"), Caller("sample-c", "sample-b"), Leaf()).Should().Equal("sample-a@1.0.0", "sample-b@1.0.0");

    [Test]
    public void A_cycle_is_refused()
    {
        Why(Caller("sample-caller")).Should().Contain("cycle");
        Refused(Caller("sample-b", "sample-a"), Caller("sample-a", "sample-b"), Leaf()).Should().Equal("sample-a@1.0.0", "sample-b@1.0.0");
        // Also through another version of the same flow.
        Why(Caller("sample-b", "sample-a"), SampleSubFlows.File("sample-b", Flow("", S("first"), Sub("run", "sample-a", version: "0.9.0"))), Leaf("sample-a", "0.9.0"))
            .Should().Contain("cycle");
    }

    [Test]
    public void Three_levels_are_allowed_and_four_are_not()
    {
        BrainFlowFile b = Caller("sample-c", "sample-b"), c = Caller("sample-d", "sample-c"), d = Leaf("sample-d");
        Refused(b, c, d).Should().BeEmpty();
        Refused(Caller("sample-b", "sample-a"), b, c, d).Should().Equal("sample-a@1.0.0");
        Why(Caller("sample-b", "sample-a"), b, c, d).Should().Contain("3 levels");
    }

    // ── the engine of a caller and of the flows it names ────────────────

    private static BrainFlowFile At(int engine, BrainFlowFile file) => file with { RequiresEngine = engine };

    private static void TooLow(string caller, int engine, string child, int needed, params BrainFlowFile[] files)
        => BrainFlowSubflows.Check(files).Refused.Single(r => r.File.Key == caller).Problems.Should().Equal(new BrainFlowProblem(
            BrainFlowValidator.SubFlowNeedsHigherEngine, $"{caller} declares engine {engine}, but it names {child}, which needs engine {needed}"));

    [Test]
    public void A_caller_declares_at_least_the_engine_of_each_flow_it_starts()
    {
        TooLow("sample-caller@1.0.0", 22, "sample-child@1.0.0", 23, At(22, Caller("sample-child")), At(23, Leaf()));
        Refused(At(23, Caller("sample-child")), At(23, Leaf())).Should().BeEmpty();
        Refused(At(23, Caller("sample-child")), At(22, Leaf())).Should().BeEmpty();
        // The caller above cannot start it either.
        Refused(At(23, Caller("sample-b", "sample-a")), At(22, Caller("sample-child", "sample-b")), At(23, Leaf())).Should().Equal("sample-a@1.0.0", "sample-b@1.0.0");
    }

    [Test]
    public void Of_a_pinned_range_only_the_pinned_version_counts()
    {
        var caller = At(22, Caller("sample-child", version: "^1.0.0"));
        BrainFlowFile low = At(22, Leaf()), high = At(23, Leaf(version: "1.1.0"));
        Refused(Pinned(caller, "sample-child", "1.0.0"), low, high).Should().BeEmpty();
        TooLow("sample-caller@1.0.0", 22, "sample-child@1.1.0", 23, Pinned(caller, "sample-child", "1.1.0"), low, high);
    }

    /// <summary>The sample loop at engine 22, which starts sample-limits ^1.0.0 without a sub_flow: 1.0.0, 1.0.1 and 1.1.0 are here.</summary>
    private static BrainFlowFile[] LoopWith(string version, int engine, string[]? pools = null)
        => BrainFlowFiles.In("samples").Select(f => f.Key == "sample-loop@1.0.0" ? Pinned(At(22, f), "sample-limits", "1.0.0")
            : f.Key == $"sample-limits@{version}" ? At(engine, f) with { Pools = pools ?? f.Pools } : f).ToArray();

    private static void LeftOut(string child, int needed, string caller, int engine, params BrainFlowFile[] files)
    {
        var refused = BrainFlowSubflows.Check(files).Refused.Should().ContainSingle().Subject;
        refused.File.Key.Should().Be(child);
        refused.Problems.Should().Equal(new BrainFlowProblem(BrainFlowValidator.NeedsEngineAboveCaller,
            $"{child} needs engine {needed}, but {caller}, which takes it by its range, declares engine {engine}"));
    }

    private static BrainFlowFile Names(BrainFlowFile file, string id)
        => file with { Subflows = new Dictionary<string, FlowVersionRange> { [id] = FlowVersionRange.Parse("^1.0.0") } };

    [Test]
    public void A_version_above_a_caller_that_takes_it_by_range_is_left_out_and_the_caller_stays()
    {
        Refused(LoopWith("1.1.0", 22)).Should().BeEmpty();
        LeftOut("sample-limits@1.1.0", 23, "sample-loop@1.0.0", 22, LoopWith("1.1.0", 23)); // The index pins 1.0.0, which no run looks at.
        Refused(LoopWith("1.0.1", 23)).Should().BeEmpty("a run takes 1.1.0");
        var files = LoopWith("1.1.0", 22);
        Refused(files.Append(At(23, files.Single(f => f.Key == "sample-limits@1.1.0") with { Version = FlowSemVer.Parse("2.0.0") })).ToArray())
            .Should().BeEmpty("2.0.0 is not in ^1.0.0");
    }

    [Test]
    public void The_next_version_in_the_range_is_checked_too()
    {
        var files = LoopWith("1.1.0", 23).Select(f => f.Key == "sample-limits@1.0.1" ? At(24, f) : f).ToArray();
        Refused(files).Should().Equal("sample-limits@1.0.1", "sample-limits@1.1.0");
    }

    [Test]
    public void Every_version_of_a_caller_counts()
    {
        var files = LoopWith("1.1.0", 23);
        LeftOut("sample-limits@1.1.0", 23, "sample-loop@1.0.0", 22,
            files.Append(At(23, files.Single(f => f.FlowId == "sample-loop")) with { Version = FlowSemVer.Parse("1.1.0") }).ToArray());
    }

    [Test]
    public void Only_versions_for_the_pool_of_the_cell_count()
    {
        var files = LoopWith("1.1.0", 23, new[] { "saas" });
        BrainFlowSubflows.Check(files, CellPool.Desktop).Refused.Should().BeEmpty("a run there takes 1.0.1");
        BrainFlowSubflows.Check(files, CellPool.Saas).Refused.Should().ContainSingle().Which.File.Key.Should().Be("sample-limits@1.1.0");
        BrainFlowSubflows.Check(files).Refused.Should().ContainSingle("without a pool, each one is checked");
    }

    [Test]
    public void A_version_that_is_left_out_leaves_out_no_other()
    {
        // The loop leaves out 1.1.0, so nothing here is below the flow that 1.1.0 names.
        var files = LoopWith("1.1.0", 23).Select(f => f.Key == "sample-limits@1.1.0" ? Names(f, "sample-child") : f).Append(At(24, Leaf())).ToArray();
        LeftOut("sample-limits@1.1.0", 23, "sample-loop@1.0.0", 22, files);
    }

    private static BrainFlowFile Version(string id, string version, int engine, string? names = null)
        => At(engine, names is null ? Leaf(id) : Names(Leaf(id), names)) with { Version = FlowSemVer.Parse(version) };

    [Test]
    public void No_version_of_a_caller_that_is_left_out_leaves_out_another()
    {
        // The top leaves out every version of the middle, newest first, so only the high caller takes the last flow.
        BrainFlowFile top = Version("sample-top", "1.0.0", 10, "sample-mid"), high = Version("sample-high", "1.0.0", 35, "sample-end");
        BrainFlowFile[] ends = { Version("sample-end", "1.0.0", 1), Version("sample-end", "1.1.0", 30) };
        Refused(ends.Append(top).Append(high).Append(Version("sample-mid", "1.0.0", 20, "sample-end")).Append(Version("sample-mid", "1.1.0", 20, "sample-end")).ToArray())
            .Should().BeEquivalentTo("sample-mid@1.0.0", "sample-mid@1.1.0");

        // Deeper, with more versions and engines that go down as the versions go up.
        var deep = ends.Append(top).Append(high);
        foreach (var (version, engine) in new[] { ("1.0.0", 24), ("1.1.0", 22), ("1.2.0", 20) })
            deep = deep.Append(Version("sample-mid", version, engine, "sample-low")).Append(Version("sample-low", version, engine + 4, "sample-end"));
        Refused(deep.Append(Version("sample-user", "1.0.0", 28, "sample-low")).ToArray())
            .Should().BeEquivalentTo("sample-mid@1.0.0", "sample-mid@1.1.0", "sample-mid@1.2.0", "sample-end@1.1.0");
    }

    [Test]
    public void An_older_version_of_a_caller_that_stays_still_counts()
    {
        // The top takes 1.1.0 of the middle, so 1.0.0 stays: a flow can pin it, and it would take the last flow above its engine.
        BrainFlowFile[] files =
        {
            Version("sample-top", "1.0.0", 10, "sample-mid"), Version("sample-mid", "1.0.0", 20, "sample-end"), Version("sample-mid", "1.1.0", 10),
            Version("sample-end", "1.0.0", 1), Version("sample-end", "1.1.0", 30), Version("sample-high", "1.0.0", 35, "sample-end"),
        };
        LeftOut("sample-end@1.1.0", 30, "sample-mid@1.0.0", 20, files);
    }

    [Test]
    public void A_version_refused_for_another_reason_does_not_count()
    {
        var top = Names(At(22, Leaf("sample-top")), "sample-x");
        BrainFlowFile broken = At(23, Caller("sample-absent", "sample-x")) with { Version = FlowSemVer.Parse("1.1.0") }, older = At(22, Leaf("sample-x"));
        Refused(top, broken, older).Should().Equal("sample-x@1.1.0");
        Why(top, broken, older).Should().Contain("sample-absent@1.0.0 is not here").And.NotContain("engine");
    }

    [Test]
    public void A_caller_pinned_to_a_version_that_is_left_out_goes_with_it()
    {
        var pinned = At(23, Caller("sample-child", "sample-b", "1.0.0"));
        var low = Names(At(22, Leaf("sample-top")), "sample-child");
        BrainFlowSubflows.Check(new[] { pinned, low, At(23, Leaf()) }).Refused.Select(r => (r.File.Key, r.Problems.Single().Rule)).Should().Equal(
            ("sample-b@1.0.0", BrainFlowValidator.NeedsEngineAboveCaller), ("sample-child@1.0.0", BrainFlowValidator.NeedsEngineAboveCaller));
    }

    [Test]
    public void An_offered_flow_counts_too()
    {
        var caller = At(22, BrainCellNextFlowTests.Offering("sample-caller", Flow("", S("a", """ "routes": {"pass": {"end": "completed", "next_flow": "sample-next"}} """))));
        TooLow("sample-caller@1.0.0", 22, "sample-next@1.0.0", 23, caller, At(23, Leaf("sample-next")));
        Refused(caller, At(22, Leaf("sample-next")), At(23, Leaf("sample-next", "1.1.0"))).Should().BeEmpty();
    }

    [TestCase("""{"target": "docs"}""", null)]
    [TestCase("""{"target": "docs", "depth": "all"}""", null)]
    [TestCase("""{"depth": "all"}""", "needs input 'target'")]
    [TestCase("""{"target": "docs", "other": "x"}""", "does not declare")]
    public void Inputs_match_what_the_child_declares(string inputs, string? because)
    {
        var child = SampleSubFlows.File("sample-child", Flow("", S("look")), Contract);
        var why = Why(Caller("sample-child", inputs: inputs), child);
        if (because is null) why.Should().BeEmpty();
        else why.Should().Contain(because);
    }

    [Test]
    public void A_flow_that_is_not_made_to_be_called_is_refused()
    {
        Why(Caller("sample-child"), SampleSubFlows.File("sample-child", Flow("", S("look")), contract: null)).Should().Contain("tamma:subflow");
        Why(Caller("sample-loop"), BrainFlowFiles.In("samples").Single(f => f.Key == "sample-loop@1.0.0")).Should().NotBeEmpty();
        // The spawn message carries the child's first step, so the child must start with one.
        foreach (var first in new[] { Gate("look"), S("look", """ "human_approval_action": "sample.apply" """) })
            Why(Caller("sample-child"), SampleSubFlows.File("sample-child", Flow("", first, S("b")))).Should().Contain("start with a step");
        Why(Caller("sample-b", "sample-a"), SampleSubFlows.File("sample-b", Flow("", Sub("run", "sample-child"))), Leaf()).Should().Contain("start with a step");
    }

    [Test]
    public void Routes_match_the_childs_outcomes_at_that_version()
    {
        var child = SampleSubFlows.File("sample-child", Flow(""" "outcomes": {"found": "complete"} """, S("look", """ "routes": {"pass": {"end": "found"}} """)));
        string With(string more) => $$""" "routes": {{{more}}"completed": "next", "escalated": "escalate", "halted": "halt"} """;
        var ok = With("\"found\": \"next\",");
        Refused(SampleSubFlows.File("sample-caller", Flow("", S("first"), Sub("run", "sample-child", ok), S("b"))), child).Should().BeEmpty();
        Why(SampleSubFlows.File("sample-caller", Flow("", S("first"), Sub("run", "sample-child", With("")), S("b"))), child).Should().Contain("no route for the outcome 'found'");
        Why(SampleSubFlows.File("sample-caller", Flow("", S("first"), Sub("run", "sample-child", ok), S("b"))), Leaf()).Should().Contain("'found'").And.Contain("has no such outcome");

        var clash = SampleSubFlows.File("sample-child", Flow(""" "outcomes": {"escalated": "complete"} """, S("look")));
        Why(Caller("sample-child"), clash).Should().Contain("'escalated'");
    }

    [Test]
    public void The_file_lists_the_child_with_the_same_version()
    {
        var services = BrainFlowLoader.PrivateServices();
        IEnumerable<string> Rules(Action<JsonObject> change)
        {
            var f = SampleSubFlows.File("sample", Flow("", S("first"), Sub("run", "sample-child", version: "^1.0.0")), change: change);
            return BrainFlowValidator.Read(f.Json, f.Path, services).Problems.Select(p => p.Rule);
        }
        Rules(_ => { }).Should().BeEmpty();
        Rules(d => d["requires"]!["flows"]!["sample-child"] = "^1.1.0").Should().Equal(BrainFlowValidator.InvalidSubFlow);
        Rules(d => d["requires"]!.AsObject().Remove("flows")).Should().Equal(BrainFlowValidator.InvalidSubFlow);
    }

    [TestCase("""{ "inputs": [] }""")]
    [TestCase("""{ "inputs": [], "outputs": [], "more": 1 }""")]
    [TestCase("""{ "inputs": [ { "name": "a", "meaning": "x" } ], "outputs": [ { "name": "s", "meaning": "x", "codes": ["ok"] } ] }""")]
    [TestCase("""{ "inputs": [ { "name": "A b", "meaning": "x", "required": true } ], "outputs": [ { "name": "s", "meaning": "x", "codes": ["ok"] } ] }""")]
    [TestCase("""{ "inputs": [ { "name": "a", "meaning": "x", "required": true }, { "name": "a", "meaning": "x", "required": true } ], "outputs": [ { "name": "s", "meaning": "x", "codes": ["ok"] } ] }""")]
    [TestCase("""{ "inputs": [], "outputs": [ { "name": "s", "meaning": "x" } ] }""")]
    [TestCase("""{ "inputs": [], "outputs": [ { "name": "s", "meaning": "x", "codes": ["Not an id"] } ] }""")]
    [TestCase("""{ "inputs": [], "outputs": [ { "name": "s", "meaning": "x", "codes": ["ok", "ok"] } ] }""")]
    public void A_malformed_contract_is_refused(string contract)
    {
        var f = SampleSubFlows.File("sample", Flow("", S("a")), contract);
        BrainFlowValidator.Read(f.Json, f.Path, BrainFlowLoader.PrivateServices()).Problems.Select(p => p.Rule).Distinct()
            .Should().ContainSingle().Which.Should().BeOneOf(BrainFlowValidator.InvalidSubFlow, "schema");
    }

    [Test]
    public void A_folder_takes_its_pins_from_the_lock_file_next_to_it()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "sub-flow-lock", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var f in new[] { Caller("sample-child", version: "^1.0.0"), Leaf(), Leaf(version: "1.1.0") })
            {
                Directory.CreateDirectory(Path.Combine(root, "brain", f.FlowId));
                System.IO.File.WriteAllText(Path.Combine(root, "brain", f.Path), f.Json);
            }
            Directory.CreateDirectory(Path.Combine(root, "subflows"));
            System.IO.File.WriteAllText(Path.Combine(root, "subflows", "lock.json"),
                """{"schema": "sample", "calls": {"brain/sample-caller/1.0.0.json": {"sample-child": "1.0.0"}}}""");

            var files = BrainFlowCatalog.LoadDirectory(Path.Combine(root, "brain"));
            BrainFlowSubflows.Check(files).Refused.Should().BeEmpty();
            var flows = BrainReleaseManifest.For("cell", files).Flows;
            flows.Single(f => f is { FlowId: "sample-child", Version: "1.0.0" }).CalledBy.Should().Equal("sample-caller@1.0.0");
            flows.Single(f => f is { FlowId: "sample-child", Version: "1.1.0" }).CalledBy.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
