using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A commit stage that had nothing to commit (<c>action_outcome: nothing_to_do</c>), engine 24.</summary>
[TestFixture]
public class BrainCellNothingToDoTests
{
    private const string Reason = "git_action.nothing_to_commit";
    private const string Undelivered = "routes.nothing_to_do: nothing was committed";

    private static string Git(string id, string key, string more = "")
        => S(id, $$""" "call": {"type": "git_action", "key": "{{key}}"}{{(more.Length > 0 ? "," + more : "")}} """, "bookkeeping");
    private static string Routes(string routes) => $"\"routes\": {{{routes}}}";
    private static string Nothing(string route) => Routes($"\"nothing_to_do\": {route}");
    private static CatalogFlowState NothingToDo(CatalogFlowState s, ReceiptStatus status = ReceiptStatus.Failed) => Send(s, status, action: ActionOutcome.NothingToDo, role: null);

    // ── the announcement ────────────────────────────────────────────────

    [Test]
    public void Only_a_commit_stage_says_that_it_takes_it()
    {
        CatalogFlowPolicy.StepFor(Begin(null, "", Git("a", "commit"))).AcceptsActionOutcomes.Should().Equal("nothing_to_do");
        foreach (var stage in new[] { S("a"), Git("a", "push"), S("a", """ "after": [{"type": "git_action", "key": "commit"}] """), S("a", """ "action_key": "git.commit" """, "bookkeeping") })
        {
            var step = CatalogFlowPolicy.StepFor(Begin(null, "", stage));
            step.AcceptsActionOutcomes.Should().BeNull();
            BrainCellWire.Serialize(step).Should().NotContain("accepts_action_outcomes");
        }
    }

    /// <summary>The gateway answers 502 for a list it does not take.</summary>
    [Test]
    public void The_list_stays_inside_what_the_gateway_takes()
    {
        var names = CatalogFlowPolicy.StepFor(Begin(null, "", Git("a", "commit"))).AcceptsActionOutcomes!;
        names.Count.Should().BeInRange(1, 16);
        names.Should().OnlyHaveUniqueItems().And.OnlyContain(n => Regex.IsMatch(n, @"\A[A-Za-z0-9_.:-]{1,64}\z"));
        // Every name is one the cell can read, and none that every step takes anyway.
        names.Select(n => BrainCellWire.Deserialize<ActionOutcome>($"\"{n}\"")).Should().NotContain(new[] { ActionOutcome.Done, ActionOutcome.NeedsApproval, ActionOutcome.Denied });
    }

    // ── where the run goes ──────────────────────────────────────────────

    [Test]
    public void It_takes_its_route()
    {
        var stages = new[] { Git("a", "commit", Routes(""" "nothing_to_do": {"goto": "c"}, "failed": {"goto": "undo"} """)), S("b"), S("c"), S("undo", """ "only_on_fail": true """) };
        Accepted("", stages);
        var s = NothingToDo(Begin(null, "", stages));
        (s.CurrentStageId, s.FailedStageId).Should().Be(("c", null));
        s.StagesWithResult.Should().NotContain("a");
        Fail(Begin(null, "", stages)).FailedStageId.Should().Be("a");
        Send(Begin(null, "", stages), action: ActionOutcome.Done, role: null).CurrentStageId.Should().Be("b");
    }

    [Test]
    public void Without_a_route_it_is_a_failure_as_before()
    {
        var routed = new[] { Git("a", "commit", Routes(""" "failed": {"goto": "undo"} """)), S("b"), S("undo", """ "only_on_fail": true """) };
        var s = NothingToDo(Begin(null, "", routed));
        (s.CurrentStageId, s.FailedStageId, s.FailedReasonCode).Should().Be(("undo", "a", Reason));

        Ended(NothingToDo(Begin(null, "", Git("a", "commit"), S("b"))), DesktopDirectiveKinds.Escalate, Reason);

        var asks = NothingToDo(Begin(null, "", Git("a", "commit", Routes(""" "failed": "ask" """)), S("b")));
        (asks.PendingAsk!.Key, asks.PendingAsk.ReasonCode).Should().Be((CatalogRouteKeys.Failed, Reason));
    }

    [TestCase(ReceiptStatus.Succeeded)]
    [TestCase(ReceiptStatus.NeedsRevision)]
    [TestCase(ReceiptStatus.Failed)]
    public void It_never_counts_as_done(ReceiptStatus status)
    {
        Ended(NothingToDo(Begin(null, "", Git("a", "commit"), Git("b", "push")), status), DesktopDirectiveKinds.Escalate, Reason);
        // On a step that does not take it, it is a plain failure.
        Ended(NothingToDo(Begin(null, "", Git("a", "push"), S("b")), status), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(NothingToDo(Begin(null, "", S("a", """ "action_key": "git.commit", "proof_kind": "action_done" """, "bookkeeping"), S("b")), status),
            DesktopDirectiveKinds.Escalate, "stage_failed");
        WaitForDesktopStepActivity.OutcomeForReceipt(BrainCellWire.Serialize(new StepReceipt { Status = status, ActionOutcome = ActionOutcome.NothingToDo }))
            .Should().Be(WaitForDesktopStepActivity.OutcomeFailed);
    }

    [Test]
    public void In_the_coded_commit_flow_it_is_no_commit_either()
        => RepoGitPolicy.ReceiptJsonFor(RepoGitPolicy.Commit, new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "committed", ActionOutcome = ActionOutcome.NothingToDo })
            .Should().Contain("\"failed\"").And.NotContain("\"committed\"");

    [Test]
    public void In_an_undo_it_is_a_failed_undo()
    {
        var s = Fail(Begin(null, "", S("a", Routes(""" "failed": {"goto": "undo"} """)), Git("undo", "commit", """ "only_on_fail": true, """ + Nothing("\"next\""))));
        s = NothingToDo(s);
        Ended(s, DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonUndoFailed);
        s.UndoFailedReasonCode.Should().Be(Reason);
    }

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void It_never_leads_to_what_needs_the_commit()
    {
        foreach (var delivery in new[] { Git("c", "push"), Git("c", "open_pull_request"), Git("c", "merge"), S("c", """ "after": [{"type": "git_action", "key": "push"}] """) })
        {
            Accepted("", Git("a", "commit"), delivery);
            Accepted("", Git("a", "commit", Nothing("{\"goto\": \"d\"}")), delivery, S("d"));
            Refused(Undelivered, "", Git("a", "commit", Nothing("\"next\"")), S("b"), delivery, S("d"));
        }
        // Another commit comes first.
        Accepted("", Git("a", "commit", Nothing("\"next\"")), S("b"), Git("again", "commit"), Git("c", "push"));
        Refused(Undelivered, "", Git("a", "commit", Nothing("\"next\"")), Git("again", "commit", Nothing("\"next\"")), Git("c", "push"));

        // A step that changes something and reads what the commit gave.
        Refused("reads_stages 'a' can be skipped", "", Git("a", "commit", Nothing("\"next\"")), S("b", """ "reads_stages": ["a"], "allowed_tools": ["bash"] """));
        Accepted("", Git("a", "commit", Nothing("\"next\"")), S("b", """ "reads_stages": ["a"] """));
    }

    /// <summary>The route falls back on <c>failed</c> when its loop is used up, whatever other key does so too.</summary>
    [Test]
    public void Neither_does_the_way_it_falls_back_on()
    {
        const string top = """ "hashes": ["text"], "loops": {"l": {"max": 1}} """;
        string Commit(string hashChanged) => Git("a", "commit", """ "hash": {"match": "text"}, """ + Routes(hashChanged + """ "nothing_to_do": {"goto": "x", "loop": "l"}, "failed": {"goto": "c"} """));
        var write = S("write", """ "hash": {"lock": "text"} """);
        Refused(Undelivered, top, write, Commit(""), Git("c", "push"), S("x"));
        Refused(Undelivered, top, write, Commit(""" "hash_changed": {"goto": "x", "loop": "l"}, """), Git("c", "push"), S("x"));
    }

    private const string Pushes = "sample-pushes";
    private static BrainFlowFile Child(string id, params string[] stages) => SampleSubFlows.File(id, Flow("", stages));

    private static string Why(string nothing, params BrainFlowFile[] children)
    {
        var caller = Child("sample-caller", S("first"), Git("a", "commit", Nothing(nothing)), S("b"), SampleSubFlows.Sub("run", children[0].FlowId, SampleSubFlows.Plain), S("d"));
        return string.Join("; ", BrainFlowSubflows.Check(SampleSubFlows.WithEngines(children.Prepend(caller))).Refused.SelectMany(r => r.Problems).Select(p => p.Detail));
    }

    [TestCase("\"next\"")]
    [TestCase("{\"goto\": \"run\"}")]
    public void It_never_leads_to_a_flow_that_needs_the_commit(string nothing)
    {
        // As deliver-pull-request 1.0.0: it delivers what its caller committed.
        var pushes = Child(Pushes, S("look"), Git("push", "push"), Git("open", "open_pull_request"));
        Why(nothing, pushes).Should().Contain("sample-caller@1.0.0, stage 'a': routes.nothing_to_do: nothing was committed");
        // It does something else as well.
        Why(nothing, Child(Pushes, S("look"), Git("push", "push"), S("post", """ "action_key": "issue.comment" """, "bookkeeping"))).Should().Contain("nothing was committed");
        // One level further down.
        Why(nothing, Child("sample-middle", S("look"), SampleSubFlows.Sub("deliver", Pushes, SampleSubFlows.Plain)), pushes).Should().Contain("nothing was committed");
    }

    [Test]
    public void It_may_lead_to_a_flow_that_does_not()
    {
        Why("{\"goto\": \"d\"}", Child(Pushes, S("look"), Git("push", "push"))).Should().BeEmpty();
        Why("\"next\"", Child("sample-reports", S("look"), S("post", """ "action_key": "issue.comment" """, "bookkeeping"))).Should().BeEmpty();
        // It commits before it delivers.
        Why("\"next\"", Child(Pushes, S("look"), Git("commit", "commit"), Git("push", "push"))).Should().BeEmpty();
        Why("\"next\"", Child("sample-middle", S("look"), Git("commit", "commit"), SampleSubFlows.Sub("deliver", Pushes, SampleSubFlows.Plain)),
            Child(Pushes, S("look"), Git("push", "push"))).Should().BeEmpty();
    }

    [Test]
    public void The_route_is_only_for_a_commit_and_does_not_complete_the_run()
    {
        Refused("routes has a key that is not a reserved key", "", Git("a", "push", Nothing("\"next\"")), S("b"));
        Refused("routes has a key that is not a reserved key", "", S("a", Nothing("\"next\"")), S("b"));
        Refused("may complete the run", "", Git("a", "commit", Nothing("\"complete\"")), S("b"));
        Refused("may complete the run", "", Git("a", "commit", Nothing("\"next\"")));
    }

    /// <summary>Flows already use the name for an outcome and for a result.</summary>
    [Test]
    public void As_a_name_of_the_flow_itself_it_stays_what_it_was()
    {
        const string top = """ "outcomes": {"nothing_to_do": "complete"} """;
        var stages = new[] { S("a", """ "result": ["work", "nothing_to_do"], "routes": {"work": "next", "nothing_to_do": {"end": "nothing_to_do"}} """), S("b") };
        Accepted(top, stages);
        Send(Begin(null, top, stages), result: "nothing_to_do").EndOutcome.Should().Be("nothing_to_do");
        CatalogFlowPolicy.RequiredEngine(Flow(top, stages)).Should().BeLessThan(24);
    }

    [Test]
    public void The_route_needs_engine_24()
    {
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(24);
        CatalogFlowPolicy.RequiredEngine(Flow("", Git("a", "commit", Nothing("\"next\"")), S("b"))).Should().Be(24);
        CatalogFlowPolicy.RequiredEngine(Flow("", Git("a", "commit"), S("b"))).Should().Be(9);
    }

    // ── through the bridge ──────────────────────────────────────────────

    private static async Task<InternalCellDirectiveResponse> StartAsync(TestCell cell)
    {
        var r = StartRequest("plan", CellPool.Saas);
        r.Capabilities!.Add("calls_and_fill");
        var started = await cell.Bridge(b => b.StartAsync(r, default));
        started.Ok.Should().BeTrue($"start failed: {started.StatusCode} {started.Error}");
        return started.Value!;
    }

    private static async Task<List<RunEventDto>> EventsAsync(TestCell cell, InternalCellDirectiveResponse at)
        => (await cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId }, default))).Value!.Events;

    private static StepReceipt Empty() => new() { Status = ReceiptStatus.Failed, ActionOutcome = ActionOutcome.NothingToDo, ActionKey = "commit", Notes = Reason };

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task The_reason_is_in_the_event_and_the_result()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", Git("a", "commit"), S("b"))) });
        var at = await StartAsync(cell);
        BrainCellWire.Serialize(at).Should().Contain("\"accepts_action_outcomes\":[\"nothing_to_do\"]");
        var end = await cell.NextAsync(at, "a", Empty());
        BrainCellWire.Serialize(end).Should().Contain(Reason);
        end.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        (await EventsAsync(cell, end)).Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Which.Should().BeEquivalentTo(new { StageId = "a", ActionKey = "commit", ActionOutcome = "nothing_to_do", ReasonCode = Reason });
    }

    /// <summary>A step that did not say it takes it had no commit to make, so the event gives no reason about one.</summary>
    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task The_reason_is_only_in_the_event_of_a_step_that_takes_it()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", Git("a", "push"), S("b"))) });
        var end = await cell.NextAsync(await StartAsync(cell), "a", Empty());
        (await EventsAsync(cell, end)).Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Which.Should().BeEquivalentTo(new { StageId = "a", ActionOutcome = "nothing_to_do", ReasonCode = (string?)null });
    }

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task An_outcome_the_cell_does_not_know_is_refused_and_the_step_stays_open()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", Git("a", "commit"), S("b"))) });
        var at = await StartAsync(cell);
        var before = BrainCellWire.Serialize(await EventsAsync(cell, at));
        var body = BrainCellWire.Serialize(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = "a", Receipt = Empty(),
        });
        body.Should().Contain("\"nothing_to_do\"");
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(body.Replace("\"nothing_to_do\"", "\"something_later\""));
        http.Items[BrainCellAuthFilter.TenantItem] = Caller(CellPool.Saas).TenantId;
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            await (await BrainCellEndpoints.NextStep(http, bridge, new BrainCellOptions { Pool = CellPool.Saas }, default)).ExecuteAsync(http);
        }
        http.Response.StatusCode.Should().Be(400);
        Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()).Should().Contain("invalid_body");
        BrainCellWire.Serialize(await EventsAsync(cell, at)).Should().Be(before);

        // The same token takes the receipt without it.
        (await cell.NextAsync(at, "a", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done }))
            .Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("b");
    }
}
