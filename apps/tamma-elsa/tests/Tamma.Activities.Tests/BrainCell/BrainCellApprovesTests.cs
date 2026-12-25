using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Which options of a wait approve the action it asks about (<c>approves</c>). Left out means that it is not an approval.</summary>
[TestFixture]
public class BrainCellApprovesTests
{
    private const string Action = """ "human_approval_action": "sample.post" """;
    private const string Names = """ "hashes": ["decision"] """;
    private const string Lock = """ "hash": {"lock": "decision"} """;
    private const string Match = """ "hash": {"match": "decision"} """;

    private static string[] Approving(CatalogFlowState s)
        => JsonSerializer.Deserialize<List<DesktopWaitOption>>(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson, DesktopStepMailbox.Json)!
            .Where(o => o.Approves).Select(o => o.Id).ToArray();

    private static CatalogFlowState Locked(params string[] stages)
    {
        Accepted(Names, stages);
        return Send(Begin(null, Names, stages), hashes: Map(("decision", HashA)));
    }

    [Test]
    public void Only_the_choice_that_goes_to_next_approves()
    {
        const string top = """ "loops": {"again": {}}, "outcomes": {"declined": "escalate"} """;
        var stages = new[]
        {
            S("draft"),
            Gate("ask", Action + """
                , "choices": {"post": "Post it", "skip": "Go on without", "change": "Change it", "stop": "Stop", "why": "Ask first"},
                "routes": {"post": "next", "skip": {"goto": "report"}, "change": {"goto": "draft", "loop": "again"}, "stop": {"end": "declined"}, "why": "ask"}
                """),
            S("post"), S("report"),
        };
        Accepted(top, stages);
        var s = Send(Begin(null, top, stages));
        Approving(s).Should().Equal("post");
        CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson.Should().NotContain("false").And.NotContain("null");
        // A wait of one of the answers is about something else.
        Approving(Answer(s, "why")).Should().BeEmpty();
    }

    /// <summary>As <c>requirement-question</c> 1.0.0 <c>ask_person</c>: the answer to a question goes to next and approves nothing.</summary>
    [Test]
    public void A_gate_that_names_no_action_has_nothing_to_approve()
    {
        Approving(Begin(null, "", Gate("ask_person", """ "choices": {"answer": "Send it", "leave": "Leave it"}, "routes": {"answer": "next", "leave": {"goto": "b"}} """), S("a"), S("b")))
            .Should().BeEmpty();
        Approving(Begin(null, "", Gate("plain"), S("a"))).Should().BeEmpty();
    }

    [Test]
    public void Without_choices_approve_approves()
    {
        Approving(Begin(null, "", Gate("ask", Action), S("a"))).Should().Equal("approve");
        // The approval before a step, and the one the client asks for during it.
        Approving(Begin(null, "", S("a", Action))).Should().Equal("approve");
        Approving(Send(Begin(null, "", S("a", """ "routes": {"pass": "next"} """)), action: ActionOutcome.NeedsApproval)).Should().Equal("approve");
    }

    /// <summary>The flow's own words for the question about an action: what runs the step again allows it.</summary>
    [Test]
    public void The_flows_own_choices_for_a_missing_approval_approve_with_retry()
    {
        var stages = new[]
        {
            S("a", """ "routes": {"needs_approval": {"ask": {"choices": {"approve": "retry", "skip": "next", "report": {"goto": "c"}, "stop": "escalate"}}}} """), S("b"), S("c"),
        };
        Accepted("", stages);
        var s = Send(Begin(null, "", stages), action: ActionOutcome.NeedsApproval);
        Approving(s).Should().Equal("approve");
        s = Answer(s, "approve");
        (s.CurrentStageId, s.PendingAsk).Should().Be(("a", null));
    }

    /// <summary>The same words after a failure ask for another try, not for an approval.</summary>
    [Test]
    public void Trying_again_after_a_failure_approves_nothing()
    {
        Approving(Fail(Begin(null, "", S("a", """ "routes": {"failed": {"ask": {"choices": {"approve": "retry", "stop": "escalate"}}}} """), S("b")))).Should().BeEmpty();
        Approving(Fail(Begin(null, "", S("a", """ "routes": {"failed": "ask"} """), S("b")))).Should().BeEmpty();
    }

    [Test]
    public void A_question_after_a_failure_approves_nothing()
        => Approving(Fail(Begin(null, "", S("a", """ "routes": {"failed": {"ask": {"choices": {"approve": "next", "stop": "escalate"}}}} """), S("b")))).Should().BeEmpty();

    /// <summary>As <c>scope-change</c> 1.1.0: the rejection the person saw is posted.</summary>
    [Test]
    public void A_rejection_is_no_approval_and_its_record_still_matches()
    {
        var s = Locked(S("write", Lock),
            Gate("decide", Action + """
                , "binds": "decision", "choices": {"accept": "Accept", "reject": "Reject", "defer": "Later"},
                "routes": {"accept": "next", "reject": {"goto": "note_rejected"}, "defer": {"goto": "report"}}
                """),
            S("post_accepted", Match + """, "routes": {"pass": {"goto": "report"}} """), S("note_rejected"), S("post_rejected", Match), S("report"));
        Approving(s).Should().Equal("accept");
        Answer(s, "accept").CurrentStageId.Should().Be("post_accepted");

        s = Send(Answer(s, "reject"));
        (s.CurrentStageId, s.IsTerminal).Should().Be(("post_rejected", false));
        CatalogFlowPolicy.StepFor(s).Hash!.Sha256.Should().Be(HashA);
        Send(s, hashes: Map(("decision", HashA))).CurrentStageId.Should().Be("report");
    }

    /// <summary>As <c>adr</c> 1.1.0: a record kept as proposed is checked against what the person saw.</summary>
    [Test]
    public void Keeping_it_proposed_is_no_approval_and_the_check_still_matches()
    {
        var s = Locked(S("record_change", Lock),
            Gate("accept_adr", Action + """
                , "binds": "decision", "choices": {"accept": "Accept", "propose": "Keep as proposed"}, "routes": {"accept": "next", "propose": {"goto": "check_proposed"}}
                """),
            S("mark_accepted", Match + """, "routes": {"pass": {"goto": "commit"}} """), S("check_proposed", Match), S("commit"));
        Approving(s).Should().Equal("accept");
        s = Answer(s, "propose");
        s.CurrentStageId.Should().Be("check_proposed");
        CatalogFlowPolicy.StepFor(s).Hash!.Sha256.Should().Be(HashA);
        Send(s, hashes: Map(("decision", HashA))).CurrentStageId.Should().Be("commit");
    }

    // ── the coded flows ─────────────────────────────────────────────────

    [TestCase("action_approval", "approve skip deny", "approve")]
    [TestCase("plan_decision", "approve revise abort", "approve")]
    [TestCase("escalation", "approve retry abort", "")]
    [TestCase("escalation", "approve_red_edit restore_red_tests abort", "")]
    [TestCase("question", "answer proceed escalate", "")]
    public void A_coded_flow_approves_with_approve_where_it_asks_for_an_approval(string kind, string options, string approving)
        => WaitApprovals.Mark(new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "s", WaitKind = kind,
            Options = options.Split(' ').Select(o => new DesktopWaitOption(o, o, Orchestrator: o == "retry")).ToList(),
        }).Should().Equal(options.Split(' ').Select(o => new DesktopWaitOption(o, o, o == "retry", o == approving)));

    // ── on the wire ─────────────────────────────────────────────────────

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task The_client_gets_the_mark_and_never_a_false_one()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", Gate("ask", Action + """
            , "choices": {"post": "Post it", "skip": "Go on without"}, "routes": {"post": "next", "skip": {"goto": "b"}}
            """), S("a"), S("b"))) });
        var at = (await cell.Bridge(b => b.StartAsync(StartRequest("plan", CellPool.Saas), default))).Value!;
        const string marked = "\"options\":[{\"id\":\"post\",\"label\":\"Post it\",\"approves\":true,\"action_key\":\"sample.post\"},{\"id\":\"skip\",\"label\":\"Go on without\"}]";
        BrainCellWire.Serialize(at).Should().Contain(marked);
        BrainCellWire.Serialize((await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(CellPool.Saas) }, default))).Value!)
            .Should().Contain(marked).And.Contain("\"purpose\":\"approval\"");
    }
}
