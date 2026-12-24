using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>What changes something runs again only when a person says so, also inside a flow a stage starts; and the one exception (engine 20).</summary>
[TestFixture]
public class BrainCellReviseDeliveryTests
{
    private const string Loops = """ "loops": {"unverified": {"max": 2}, "fixes": {"max": 3}, "open": {}} """;
    private const string OnlyAPerson = "only a person's choice may run a stage again whose call or after changes something";
    private const string Back = """ "routes": {"revise": {"goto": "verify", "loop": "unverified", "else": "ask"}} """;

    private static readonly string Verify = Call("verify", """ "type": "verify_gate", "checks": ["tests"] """, """ "routes": {"revise": {"goto": "fix", "loop": "fixes"}} """);
    private static readonly string Review = S("review", """ "routes": {"revise": {"goto": "fix", "loop": "fixes"}} """, "review_vote");

    private static string Edit(string id) => S(id, """ "allowed_tools": ["read", "edit"] """);

    private static string[] Delivery(string? verify = null, string? review = null, string back = Back, string open = "", params string[] before) =>
        new[] { S("fix"), verify ?? Verify, review ?? Review }.Concat(before)
            .Concat(new[] { Git("commit", "commit"), Git("push", "push", back), Git("open", "open_pull_request", open), Git("merge", "merge_pull_request", back) }).ToArray();

    // ── the exception ───────────────────────────────────────────────────

    [Test]
    public void A_refused_delivery_may_go_back_to_verification_on_its_own()
    {
        Accepted(Loops, Delivery());
        Accepted(Loops, Delivery(verify: S("verify", """ "proof_kind": "tests_passed" """)));
        Accepted(Loops, S("fix"), Verify, Review, Git("merge", "merge", Back));
    }

    [Test]
    public void Not_when_one_of_its_conditions_is_missing()
    {
        Refused(OnlyAPerson, Loops, Delivery(verify: S("verify")));
        Refused(OnlyAPerson, Loops, Delivery(review: S("review")));
        // One that may be skipped is no verification, nor is one whose failure goes on to the delivery.
        const string inputs = Loops + """, "inputs": {"size": ["small", "large"]} """;
        Refused(OnlyAPerson, inputs, Delivery(review: S("review", """ "when": [{"input": "size", "in": ["large"]}] """, "review_vote")));
        Refused(OnlyAPerson, Loops, Delivery(verify: Call("verify", """ "type": "verify_gate", "checks": ["tests"] """, """ "routes": {"revise": "next"} """)));
        // Back to a place after them.
        Refused(OnlyAPerson, Loops, Delivery(before: S("note"), back: Back.Replace("verify", "note")));
        Refused(OnlyAPerson, Loops, Delivery(back: Back.Replace("verify", "review")));
        // Only revise says that nothing was done outside.
        Refused(OnlyAPerson, Loops, Delivery(back: Back.Replace("revise", "failed")));
        Refused(OnlyAPerson, Loops, Delivery(back: Back.Replace("revise", "blocked")));
        // It needs a cap.
        Refused("a loop without max is only for a person's choice", Loops, Delivery(back: """ "routes": {"revise": {"goto": "verify", "loop": "open"}} """));
        // The stage that goes back is a delivery.
        Refused(OnlyAPerson, Loops, S("fix"), Verify, Review, Git("commit", "commit", Back));
        Refused(OnlyAPerson, Loops, S("fix"), Verify, Review, After("push", """{"type": "git_action", "key": "push"}""", Back));
    }

    [Test]
    public void An_approval_the_first_delivery_needed_is_asked_for_again()
    {
        static string[] Between(string first, string[] rest) => new[] { S("fix"), first }.Concat(rest.Skip(1)).ToArray();
        var gate = Gate("ok");
        Refused(OnlyAPerson, Loops, Between(gate, Delivery()));
        Refused(OnlyAPerson, Loops, Between(gate, Delivery(before: Gate("sure"))));
        Refused(OnlyAPerson, Loops, Between(S("note", """ "human_approval_action": "ship" """), Delivery()));
        const string inputs = Loops + """, "inputs": {"size": ["small", "large"]} """;
        Refused(OnlyAPerson, inputs, Between(Gate("ok", """ "when": [{"input": "size", "in": ["large"]}] """), Delivery()));

        Accepted(Loops, Delivery(before: gate));
        Accepted(Loops, Between(gate, Delivery(back: Back.Replace("\"verify\"", "\"ok\""))));
        Accepted(Loops, Delivery(back: Back + """, "human_approval_action": "ship" """));
        // A plan was approved, not the change. Without an edit after it, it is an approval of the change.
        string[] Planned(string fix) => new[] { S("plan"), gate, fix }.Concat(Delivery().Skip(1)).ToArray();
        Accepted(Loops, Planned(Edit("fix")));
        Accepted(Loops, Planned(S("fix", """ "allowed_tools": ["read", "edit"], "human_approval_action": "ship" """)));
        Refused(OnlyAPerson, Loops, Planned(S("fix")));
        Refused(OnlyAPerson, Loops, new[] { S("plan"), gate, Edit("fix"), Gate("sure") }.Concat(Delivery().Skip(1)).ToArray());
        Refused(OnlyAPerson, inputs, Planned(S("fix", """ "allowed_tools": ["read", "edit"], "when": [{"input": "size", "in": ["large"]}] """)));
        // Questions are no approval.
        var asking = Between(Gate("ask", """ "questions_from": {"stage": "fix", "field": "questions"}, "reads_stages": ["fix"] """), Delivery());
        asking[0] = S("fix", """ "output": {"local": {"questions": {"max_items": 5}}} """);
        Accepted(Loops, asking);
        // Only the merge needed this one, and it needs it again.
        Accepted(Loops, S("fix"), Verify, Review, Git("push", "push"), gate, Git("merge", "merge_pull_request", Back));
    }

    [Test]
    public void Nothing_else_that_changes_something_may_be_on_the_way()
    {
        var tell = Call("tell", """ "type": "tracker_action", "key": "tracker.issue.comment", "params": {"items": {"from": "fix.items"}} """, """ "reads_stages": ["fix"] """);
        var fix = S("fix", """ "output": {"local": {"items": {"max_items": 5}}} """);
        var stages = Delivery(before: tell);
        stages[0] = fix;
        Problems(Loops, stages).Should().OnlyContain(e => e.Contains("'tell'") && e.Contains(OnlyAPerson)).And.HaveCount(1);
    }

    [Test]
    public void A_version_that_counts_on_it_needs_engine_20()
    {
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, Delivery())).Should().Be(20);
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, Delivery(back: """ "routes": {"revise": "ask"} """))).Should().Be(18);
        CatalogFlowPolicy.RequiredEngine(Flow(Loops, S("fix"), Verify, Review, Git("merge", "merge"))).Should().Be(9);
        IReadOnlyList<BrainFlowProblem> ProblemsAt(int engine)
        {
            var file = SampleSubFlows.File("sample", Flow(Loops, Delivery()), change: d => d["requires"]!["engine"] = $">={engine}");
            return BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems;
        }
        ProblemsAt(20).Should().BeEmpty();
        ProblemsAt(19).Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    [Test]
    public void The_run_goes_back_verifies_and_delivers_until_the_cap()
    {
        static CatalogFlowState Pass(CatalogFlowState s, params string[] stages)
        {
            foreach (var stage in stages)
            {
                s.CurrentStageId.Should().Be(stage);
                var turn = stage is "fix" or "review";
                var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, ExecutedRole = turn ? BrainRole.Developer : null, TestsPassed = true, ReviewApproved = true,
                    ActionOutcome = turn ? null : ActionOutcome.Done,
                });
                s = Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
            }
            return s;
        }

        var s = Pass(Begin(null, Loops, Delivery()), "fix", "verify", "review", "commit", "push", "open");
        for (var round = 0; round < 2; round++)
            s = Pass(Send(s, ReceiptStatus.NeedsRevision, role: null), "verify", "review", "commit", "push", "open");
        s = Send(s, ReceiptStatus.NeedsRevision, role: null);
        CatalogFlowPolicy.PendingApprovalOf(s)!.StageId.Should().Be("merge", "the loop has run out");
        Pass(Answer(s, "retry"), "merge").TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
    }

    // ── a flow that a stage starts ──────────────────────────────────────

    private const string Again = "only a person's choice may run sample-";

    private static BrainFlowFile Caller(string child, string back = """{"goto": "run", "loop": "fixes"}""")
        => SampleSubFlows.File("plan", Flow(Loops, S("first"), Sub("run", child, Plain), S("check", $"\"routes\": {{\"failed\": {back}}}")));

    private static List<string> Why(params BrainFlowFile[] files) => BrainFlowSubflows.Check(SampleSubFlows.WithEngines(files)).Refused.SelectMany(r => r.Problems).Select(p => p.Detail).ToList();

    private static BrainFlowFile Pushes(string id = "sample-child") => SampleSubFlows.File(id, Flow("", S("look"), Git("send", "push")));
    private static BrainFlowFile Tells() => SampleSubFlows.File("sample-child", Flow("", S("look"), Call("tell", """ "type": "tracker_action", "key": "tracker.issue.comment", "params": {"items": {"from": "look.items"}} """, """ "reads_stages": ["look"] """))
        .Replace("\"stage_id\":\"look\"", "\"stage_id\":\"look\",\"output\":{\"local\":{\"items\":{\"max_items\":5}}}"));
    private static BrainFlowFile Mid() => SampleSubFlows.File("sample-mid", Flow("", S("look"), Sub("run", "sample-child", Plain)));

    [Test]
    public void A_stage_whose_flow_changes_something_does_not_run_again_by_itself()
    {
        Why(Caller("sample-child"), Leaf()).Should().BeEmpty();
        Why(Caller("sample-mid"), Mid(), Leaf()).Should().BeEmpty();
        Why(Caller("sample-child"), Pushes()).Should().ContainSingle(p => p.Contains(Again + "child"));
        Why(Caller("sample-mid"), Mid(), Pushes()).Should().ContainSingle(p => p.Contains(Again + "mid"));
        Why(Caller("sample-child")).Should().Contain(p => p.Contains(Again + "child")).And.Contain(p => p.Contains("is not here"));
        Why(Caller("sample-mid"), Mid()).Should().Contain(p => p.Contains(Again + "mid"));

        const string asks = """{"ask": {"choices": {"again": {"goto": "run", "loop": "open"}}}}""";
        Why(Caller("sample-mid", asks), Mid(), Pushes()).Should().BeEmpty("a person chooses");
    }

    [Test]
    public void It_may_not_be_on_the_way_of_a_refused_delivery_either()
    {
        BrainFlowFile Flows(string child) => SampleSubFlows.File("plan", Flow(Loops, Delivery(before: Sub("run", child, Plain))));
        Why(Flows("sample-child"), Leaf()).Should().BeEmpty();
        Why(Flows("sample-child"), Tells()).Should().ContainSingle(p => p.Contains(Again + "child"));
    }

    [Test]
    public void An_approval_before_a_flow_that_edits_is_not_one_of_the_change()
    {
        BrainFlowFile Planned(string child) => SampleSubFlows.File("plan", Flow(Loops, S("first"), Gate("ok"), Sub("run", child, Plain), S("fix"), Verify, Review, Git("push", "push", Back)));
        var edits = SampleSubFlows.File("sample-child", Flow("", S("look"), Edit("work")));
        Why(Planned("sample-child"), edits).Should().BeEmpty();
        Why(Planned("sample-mid"), Mid(), edits).Should().BeEmpty();
        Why(Planned("sample-child"), Leaf()).Should().ContainSingle(p => p.Contains("'push'") && p.Contains("run this stage again"));
        Why(Planned("sample-mid"), Mid(), Leaf()).Should().ContainSingle(p => p.Contains("'push'") && p.Contains("run this stage again"));
    }

    [Test]
    public void The_load_check_has_the_same_exception()
    {
        BrainFlowFile Caller(params string[] stages) => SampleSubFlows.File("plan", Flow(Loops, stages));
        var send = Sub("send", "sample-child", Plain);
        Why(Caller(S("fix"), Verify, Review, send, Git("merge", "merge", Back)), Pushes()).Should().BeEmpty();
        Why(Caller(S("fix"), Verify, Review, Sub("send", "sample-mid", Plain), Git("merge", "merge", Back)), Mid(), Pushes()).Should().BeEmpty();
        Why(Caller(S("fix"), Verify, send, Review, Git("merge", "merge", Back)), Pushes()).Should().ContainSingle(p => p.Contains(Again + "child"), "it pushes before the review");
        Why(Caller(S("fix"), Verify, Review, Sub("send", "sample-mid", Plain), Git("merge", "merge", Back)), Mid(), Tells()).Should().ContainSingle(p => p.Contains(Again + "mid"));
    }

    // ── asks the Orchestrator may answer ────────────────────────────────

    private static readonly string[] OrchestratorRepeats =
    {
        """ "routes": {"failed": {"ask": {"answers": "orchestrator"}}} """,
        """ "routes": {"failed": {"ask": {"answers": "orchestrator", "choices": {"again": "retry"}}}} """,
        """ "routes": {"failed": {"ask": {"answers": "orchestrator", "choices": {"again": {"goto": "fix", "loop": "open"}}}}} """,
    };

    [TestCaseSource(nameof(OrchestratorRepeats))]
    public void An_ask_the_Orchestrator_may_answer_is_not_a_persons_choice(string routes)
    {
        var spec = Flow(Loops, S("fix"), Git("commit", "commit", routes), S("last"));
        CatalogFlowPolicy.ValidateSpec(spec).Should().BeEmpty();
        CatalogFlowPolicy.OrchestratorRepeatProblems(spec, 19).Should().BeEmpty("a published version stays as it is");
        CatalogFlowPolicy.OrchestratorRepeatProblems(spec, 20).Should().ContainSingle(p => p.Contains("'commit'"));
        var person = Flow(Loops, S("fix"), Git("commit", "commit", routes.Replace("\"answers\": \"orchestrator\"", "\"reason\": \"step_failed\"")), S("last"));
        CatalogFlowPolicy.ValidateSpec(person).Should().BeEmpty();
        CatalogFlowPolicy.OrchestratorRepeatProblems(person, 20).Should().BeEmpty();
        IEnumerable<string> At(int engine, string text)
        {
            var file = SampleSubFlows.File("sample", text, change: d => d["requires"]!["engine"] = $">={engine}");
            return BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Select(p => p.Detail);
        }
        At(19, spec).Should().BeEmpty();
        At(20, spec).Should().NotBeEmpty().And.OnlyContain(p => p.Contains("the Orchestrator may answer"));
    }

    [Test]
    public void It_is_not_one_in_front_of_a_flow_that_changes_something_either()
    {
        BrainFlowFile Asking(int engine, string ask) => SampleSubFlows.File("plan", Flow(Loops, S("first"),
            Sub("run", "sample-child", $"\"routes\": {{\"completed\": \"next\", \"escalated\": {ask}, \"halted\": \"halt\"}}")), change: d => d["requires"]!["engine"] = $">={engine}");
        const string orchestrator = """{"ask": {"answers": "orchestrator", "choices": {"again": "retry"}}}""";
        const string thenPerson = """{"ask": {"answers": "orchestrator", "choices": {"person": {"ask": {"choices": {"again": "retry"}}}}}}""";
        Why(Asking(19, orchestrator), Pushes()).Should().BeEmpty();
        Why(Asking(20, orchestrator), Pushes()).Should().ContainSingle(p => p.Contains(Again + "child"));
        Why(Asking(20, orchestrator), Leaf()).Should().BeEmpty();
        Why(Asking(20, thenPerson), Pushes()).Should().BeEmpty("the person chooses in the end");
    }

    // ── what the Orchestrator may pick ──────────────────────────────────

    private static string[] Marked(CatalogFlowState s)
        => JsonSerializer.Deserialize<List<DesktopWaitOption>>(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson, DesktopStepMailbox.Json)!.Where(o => o.Orchestrator).Select(o => o.Id).ToArray();

    private static string Asks(string choices) => """ "routes": {"failed": {"ask": {"answers": "orchestrator", "choices": {""" + choices + "}}}}";

    [Test]
    public void The_Orchestrator_does_not_pick_what_changes_something_again()
    {
        const string choices = """ "retry": "retry", "back": {"goto": "fix", "loop": "fixes", "else": "ask"}, "on": "next" """;
        var commit = Git("commit", "commit");
        Marked(Fail(Send(Begin(null, Loops, S("fix"), S("check", Asks(choices)), S("last"))))).Should().Equal("retry", "back", "on");
        Marked(Fail(Send(Begin(null, Loops, S("fix"), S("check", Asks(choices)), commit)))).Should().Equal(new[] { "retry", "back", "on" }, "the commit has not run yet");
        Marked(Fail(Send(Send(Begin(null, Loops, S("fix"), commit, S("check", Asks(choices)), S("last"))), action: ActionOutcome.Done, role: null))).Should().Equal("retry", "on");
        Marked(Send(Send(Begin(null, Loops, S("fix"), Git("commit", "commit", Asks(choices)), S("last"))), ReceiptStatus.Failed, role: null)).Should().Equal("on");
    }

    [Test]
    public void A_flow_counts_as_changing_something_unless_the_run_knows_it_does_not()
    {
        var stages = new[] { S("fix"), Sub("run", "sample-child", Plain), S("check", Asks(""" "back": {"goto": "run", "loop": "fixes", "else": "ask"} """)), S("last") };
        CatalogFlowState At(List<string>? repeatable) => Begin(null, Loops, stages) with { StageIndex = 2, RepeatableFlows = repeatable };
        Marked(Fail(At(null))).Should().BeEmpty();
        Marked(Fail(At(new() { "sample-child" }))).Should().Equal("back");
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_run_knows_it_of_the_flows_below_it()
    {
        var caller = SampleSubFlows.File("plan", Flow(Loops, S("first"), Sub("a", "sample-mid", Plain), Sub("b", "sample-other", Plain), Sub("c", "sample-leaf", Plain)));
        var other = SampleSubFlows.File("sample-other", Flow("", S("look"), Sub("run", "sample-leaf", Plain)));
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { caller, Mid(), Pushes(), other, Leaf("sample-leaf") });
        var request = StartRequest("plan", CellPool.Desktop);
        request.Capabilities!.Add(BrainCellCapabilities.CallsAndFill);
        var start = await cell.Bridge(b => b.StartAsync(request, default));
        start.Ok.Should().BeTrue(start.Error);
        var state = await cell.ExportStateAsync(start.Value!.ElsaInstanceId);
        var pins = DesktopStepMailbox.ExtractString(state.Properties[ElsaBrainCellBridgeService.PropSubflows])!;
        ElsaBrainCellBridgeService.RepeatableFlowsOf(state.Properties).Should().BeEquivalentTo("sample-other", "sample-leaf");
        ElsaBrainCellBridgeService.RepeatableFlowsOf(new Dictionary<string, object> { [ElsaBrainCellBridgeService.PropSubflows] = pins.Replace("\"repeatable\":true", "\"catalog\":true") })
            .Should().BeNull("a run started before engine 20 does not say");
    }
}
