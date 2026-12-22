using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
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
    public void A_refused_delivery_in_a_child_leads_to_no_other_step()
    {
        const string because = "must not lead to another step";
        string To(string route) => $"\"routes\": {{\"completed\": \"next\", \"escalated\": {route}, \"halted\": \"halt\"}}";
        BrainFlowFile Calling(string route, string child = "sample-child") => SampleSubFlows.File("sample-caller", Flow("",
            S("first", """ "on_fail": {"goto": "undo"} """), Sub("run", child, To(route)), S("merge"), S("undo", """ "only_on_fail": true """)));
        BrainFlowFile Child(string key) => SampleSubFlows.File("sample-child", Flow("", S("look"), BrainCellCallTests.Git("send", key)));

        foreach (var route in new[] { "\"next\"", """{"goto": "merge"}""", """{"ask": {"choices": {"yes": "next", "no": "escalate"}}}""" })
        {
            Why(Calling(route), Child("push")).Should().Contain(because, route);
            Why(Calling(route, "sample-mid"), SampleSubFlows.File("sample-mid", Flow("", S("look"), Sub("run", "sample-child", Plain))), Child("push")).Should().Contain(because);
            Why(Calling(route), Child("commit")).Should().NotContain(because);
        }
        foreach (var route in new[] { "\"escalate\"", """{"goto": "undo"}""" }) Why(Calling(route), Child("push")).Should().BeEmpty();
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
        Refused(SampleSubFlows.File("sample-caller", Flow("", Sub("run", "sample-child", ok), S("b"))), child).Should().BeEmpty();
        Why(SampleSubFlows.File("sample-caller", Flow("", Sub("run", "sample-child", With("")), S("b"))), child).Should().Contain("no route for the outcome 'found'");
        Why(SampleSubFlows.File("sample-caller", Flow("", Sub("run", "sample-child", ok), S("b"))), Leaf()).Should().Contain("'found'").And.Contain("has no such outcome");

        var clash = SampleSubFlows.File("sample-child", Flow(""" "outcomes": {"escalated": "complete"} """, S("look")));
        Why(Caller("sample-child"), clash).Should().Contain("'escalated'");
    }

    [Test]
    public void The_file_lists_the_child_with_the_same_version()
    {
        var services = BrainFlowLoader.PrivateServices();
        IEnumerable<string> Rules(Action<JsonObject> change)
        {
            var f = SampleSubFlows.File("sample", Flow("", Sub("run", "sample-child", version: "^1.0.0")), change: change);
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
