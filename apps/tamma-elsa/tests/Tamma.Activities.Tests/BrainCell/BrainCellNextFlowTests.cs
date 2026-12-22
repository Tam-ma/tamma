using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The flow a finished run offers next (<c>next_flow</c> on an end), engine 10.</summary>
[TestFixture]
public class BrainCellNextFlowTests
{
    private const string Outcomes = """ "outcomes": {"found": "complete", "gone": "escalate"} """;
    internal const string Offer = """{"end": "completed", "next_flow": "sample-next"}""";

    private static string R(string id, string routes, string more = "") => S(id, $"\"routes\": {{{routes}}}{(more.Length > 0 ? "," + more : "")}");

    /// <summary>A flow file that lists <c>sample-next</c>.</summary>
    internal static BrainFlowFile Offering(string id, string spec, string? version = "1.0.0", string next = "sample-next", string? contract = SampleSubFlows.NoInputs)
        => SampleSubFlows.File(id, spec, contract, change: d =>
        {
            if (version is not null) ((JsonObject)(d["requires"]!["flows"] ??= new JsonObject()))[next] = version;
        });

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void Only_an_end_that_completes_offers_a_flow()
    {
        Accepted("", R("a", $"\"pass\": {Offer}"));
        Accepted(Outcomes, R("a", """ "pass": {"end": "found", "next_flow": "sample-next"} """));
        Refused("only an outcome that is complete offers a next_flow", Outcomes, R("a", """ "failed": {"end": "gone", "next_flow": "sample-next"} """));
        Refused("only an outcome that is complete offers a next_flow", Outcomes, S("b"), R("a", """
            "failed": {"ask": {"choices": {"stop": {"end": "gone", "next_flow": "sample-next"}, "again": "retry"}}}
            """));
        foreach (var id in new[] { "Some text", "a_b", "", new string('x', 65) })
            Refused("next_flow is not a flow id", "", R("a", $$""" "pass": {"end": "completed", "next_flow": "{{id}}"} """));
    }

    [Test]
    public void It_needs_engine_10_wherever_the_route_is()
    {
        CatalogFlowPolicy.RequiredEngine(Flow("", R("a", """ "pass": "complete" """))).Should().Be(5);
        CatalogFlowPolicy.RequiredEngine(Flow("", R("a", $"\"pass\": {Offer}"))).Should().Be(10);
        CatalogFlowPolicy.RequiredEngine(Flow("", R("a", """ "failed": {"ask": {"choices": {"stop": OFFER}}} """.Replace("OFFER", Offer)))).Should().Be(10);
        CatalogFlowPolicy.RequiredEngine(Flow("", R("a", """ "failed": {"goto": "a", "loop": "l", "else": OFFER} """.Replace("OFFER", Offer)))).Should().Be(10);
    }

    private static IEnumerable<string> ProblemsIn(BrainFlowFile f)
        => BrainFlowValidator.Read(f.Json, f.Path, BrainFlowLoader.PrivateServices()).Problems.Select(p => p.Rule);

    [Test]
    public void The_file_lists_the_flow_and_pins_one_version()
    {
        var spec = Flow("", R("a", $"\"pass\": {Offer}"));
        ProblemsIn(Offering("sample", spec)).Should().BeEmpty();
        ProblemsIn(Offering("sample", spec, version: null)).Should().Equal(BrainFlowValidator.InvalidSubFlow);

        IReadOnlyList<string> Why(BrainFlowFile f) => BrainFlowSubflows.Check(new[] { f }).Refused.SelectMany(r => r.Problems).Select(p => p.Detail).ToList();
        Why(Offering("sample", spec)).Should().BeEmpty("a flow that is not here is not offered, and that is all");
        Why(Offering("sample", spec, "^1.0.0")).Should().ContainSingle(d => d.Contains("no pinned version of sample-next"));
        var pinned = Offering("sample", spec, "^1.0.0") with { Calls = new Dictionary<string, FlowSemVer> { ["sample-next"] = FlowSemVer.Parse("1.2.0") } };
        Why(pinned).Should().BeEmpty();
        BrainFlowSubflows.NextFlowsOf(pinned).Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, FlowSemVer>("sample-next", FlowSemVer.Parse("1.2.0")));
        Why(pinned with { Calls = new Dictionary<string, FlowSemVer> { ["sample-next"] = FlowSemVer.Parse("2.0.0") } }).Should().ContainSingle();
    }

    [Test]
    public void A_bad_offer_in_a_child_refuses_its_callers_too()
    {
        var child = Offering("sample-child", Flow("", R("a", $"\"pass\": {Offer}")), "^1.0.0");
        var mid = SampleSubFlows.File("sample-mid", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child")));
        var top = SampleSubFlows.File("sample-top", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid")));
        var (usable, refused) = BrainFlowSubflows.Check(new[] { child, mid, top });
        usable.Should().BeEmpty();
        refused.Should().HaveCount(3).And.OnlyContain(r => r.Problems.Any(p => p.Detail.Contains("no pinned version of sample-next")));
    }

    [Test]
    public void An_offered_flow_is_no_child()
    {
        // It may go round in a circle, be as deep as it likes and need no contract.
        var a = Offering("sample-a", Flow("", R("a", """ "pass": {"end": "completed", "next_flow": "sample-next"} """)));
        var b = Offering("sample-next", Flow("", R("a", """ "pass": {"end": "completed", "next_flow": "sample-a"} """)), next: "sample-a", contract: null);
        BrainFlowSubflows.Check(new[] { a, b }).Refused.Should().BeEmpty();
        BrainFlowSubflows.PinOf(a, "sample-next").Should().BeNull("nothing starts it");
    }

    // ── a run ───────────────────────────────────────────────────────────

    private static string? OfferOf(CatalogFlowState s) => CatalogFlowPolicy.TerminalDirective(s).NextFlowId;

    [Test]
    public void The_end_carries_the_offer_past_the_finally_stages()
    {
        var s = Send(Begin(null, "", R("a", $"\"pass\": {Offer}"), S("tidy", """ "finally": true """)));
        s.CurrentStageId.Should().Be("tidy");
        s = Send(s);
        Ended(s, DesktopDirectiveKinds.Complete, null);
        OfferOf(s).Should().Be("sample-next");
        OfferOf(Send(Begin(null, Outcomes, R("a", """ "pass": {"end": "found", "next_flow": "sample-next"} """)))).Should().Be("sample-next");
    }

    [Test]
    public void A_client_that_is_gone_while_the_run_tidies_up_is_offered_nothing()
    {
        var s = Send(Begin(null, Outcomes, R("a", """ "pass": {"end": "found", "next_flow": "sample-next"} """), S("tidy", """ "finally": true """)));
        s.CurrentStageId.Should().Be("tidy");
        s = Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeExpired, null));
        s.TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
        s.EndOutcome.Should().Be("found", "the run had already ended that way");
        OfferOf(s).Should().BeNull();
    }

    [Test]
    public void Any_other_ending_offers_nothing()
    {
        OfferOf(Fail(Begin(null, "", R("a", $"\"pass\": {Offer}")))).Should().BeNull();
        OfferOf(Send(Begin(null, "", R("a", """ "pass": "complete" """)))).Should().BeNull();
        CatalogFlowPolicy.Serialize(Send(Begin(null, "", R("a", """ "pass": "complete" """)))).Should().NotContain("extFlow");
    }

    [Test]
    public void A_refused_delivery_offers_nothing_even_when_a_route_says_complete()
    {
        var s = Send(Begin(null, "", R("a", $"\"pass\": {Offer}"))) with { TerminalKind = null, TerminalStageId = null, EndNextFlow = null, DeliveryRefused = true };
        s = Send(s);
        Ended(s, DesktopDirectiveKinds.NotDelivered, "approval_declined");
        s.EndNextFlow.Should().BeNull();
    }
}
