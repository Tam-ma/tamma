using System.Net;
using System.Text.Json;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellNextFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellSeatsTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Panels, offered flows and end events, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellEngine10BridgeTests
{
    private TestCell _cell = null!;
    private EventApi _api = null!;
    private CellPool _pool = CellPool.Saas;
    private readonly HashSet<string> _savedEnds = new();

    [SetUp]
    public void SetUp()
    {
        (_api, _pool) = (new EventApi(), CellPool.Saas);
        _savedEnds.Clear();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_cell is not null) await _cell.DisposeAsync();
        _api.Dispose();
    }

    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(_pool, flows, eventApi: _api, change: s => WatchedStore.Add(s, _savedEnds));
    private Task PlanAsync(params string[] stages) => CellAsync(SampleSubFlows.File("plan", Flow("", stages)));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(bool declare = true, string? runId = null)
    {
        var r = StartRequest("plan", _pool);
        if (declare) r.Capabilities!.Add("seats");
        return _cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string? runId = null)
    {
        var res = await TryStartAsync(runId: runId);
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(InternalCellDirectiveResponse at, string stage, StepReceipt receipt, List<InternalChildResult>? children = null)
        => _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt, Children = children,
        }, default));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(string id)
        => _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(_pool), ElsaInstanceId = id }, default));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> ExpireAsync(InternalCellDirectiveResponse at)
        => _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            ResumeState = ResumeState.Suspended, Expired = true,
        }, default));

    private static StepReceipt Done(string? report = null, ReceiptStatus status = ReceiptStatus.Succeeded) => new()
    {
        Status = status, ExecutedRole = BrainRole.Developer,
        Report = report is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(report),
    };

    private static StepReceipt Votes(int approved, int rejected, int undecided, string claim) => new()
    {
        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = claim,
        Votes = new StepVotes { Approved = approved, Rejected = rejected, Undecided = undecided },
    };

    private static string Wire(InternalCellDirectiveResponse at) => BrainCellWire.Serialize<InternalCellDecision>(at.Decision);
    private static void Refused(BrainCellResult<InternalCellDirectiveResponse> res, int status, string code) => (res.StatusCode, res.Error).Should().Be((status, code));

    private static InternalCellDirectiveResponse ChildOf(InternalCellDirectiveResponse parent)
    {
        var c = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        return new() { ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step) };
    }

    private async Task<int> RunsAsync()
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Count();
    }

    // ── seats ───────────────────────────────────────────────────────────

    [Test]
    public async Task A_client_that_does_not_know_seats_starts_no_run()
    {
        await PlanAsync(S("a"), Panel());
        Refused(await TryStartAsync(declare: false), 422, "client_update_required");
        (await RunsAsync()).Should().Be(0);
        (await TryStartAsync(runId: "run-1")).Ok.Should().BeTrue();
        Refused(await TryStartAsync(declare: false, "run-1"), 422, "client_update_required");
        (await RunsAsync()).Should().Be(1);
    }

    [Test]
    public async Task Seats_in_a_child_count_too_and_a_review_without_them_asks_nothing_new()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("a"), Panel())));
        Refused(await TryStartAsync(declare: false), 422, "client_update_required");
        await _cell.DisposeAsync();
        await PlanAsync(S("a", "", "review_vote"));
        (await TryStartAsync(declare: false)).Ok.Should().BeTrue();
    }

    [Test]
    public async Task Unasked_or_impossible_votes_leave_the_run_where_it_was()
    {
        await PlanAsync(S("a"), Panel());
        var at = await StartAsync();
        Refused(await SendAsync(at, "a", Votes(1, 0, 0, "approved")), 400, "unexpected_votes");
        at = await _cell.NextAsync(at, "a", Done());
        foreach (var (approved, rejected, undecided) in new[] { (4, 0, 0), (2, 1, 1), (-1, 0, 0), (int.MaxValue, int.MaxValue, 2) })
            Refused(await SendAsync(at, "vote", Votes(approved, rejected, undecided, "approved")), 400, "invalid_votes");
        (await _cell.NextAsync(at, "vote", Votes(2, 1, 0, "approved"))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_claim_that_the_votes_do_not_bear_out_does_not_pass()
    {
        await PlanAsync(Panel());
        Wire(await _cell.NextAsync(await StartAsync(), "vote", Votes(1, 1, 0, "approved"))).Should().Contain("votes_invalid");
    }

    [Test]
    public async Task A_panel_does_not_go_back_to_the_provider_that_did_the_work()
    {
        await PlanAsync(S("a"), Panel());
        var at = await _cell.NextAsync(await StartAsync(), "a", Done());
        ProviderOffer Of(string provider) => new() { Provider = provider, Models = new() { new ModelOffer { ModelId = "m", Tier = ModelTier.Frontier } } };
        var orc = await _cell.Bridge(b => b.OrcDecideAsync(new InternalCellOrcRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            Providers = new() { Of("maker"), Of("other") }, PreviousProvider = "maker",
        }, default));
        (orc.Value!.Selection!.Provider, orc.Value.RationaleCode).Should().Be(("other", "cross_provider_review"));
    }

    // ── next_flow ───────────────────────────────────────────────────────

    private const string Ends = "\"routes\": {\"pass\": {\"end\": \"completed\", \"next_flow\": \"release\"}}";
    private static BrainFlowFile Offers(string id = "plan", string version = "1.0.0") => Offering(id, Flow("", S("a", Ends)), version, "release");
    private static BrainFlowFile Release(string version = "1.0.0") => SampleSubFlows.File("release", Flow("", S("ship")), version: version);

    private async Task<string> EndOfPlanAsync() => Wire(await _cell.NextAsync(await StartAsync(), "a", Done()));

    [Test]
    public async Task A_finished_run_offers_the_pinned_version_and_starts_nothing()
    {
        await CellAsync(Offers(), Release(), Release("1.1.0"));
        (await EndOfPlanAsync()).Should().Be("""
            {"kind":"complete","body":{"stage_id":"a","assumed":false,"next_flow":{"workflow_id":"release","version":"1.0.0"}}}
            """.Trim());
        (await RunsAsync()).Should().Be(1);
    }

    [Test]
    public async Task A_flow_that_cannot_start_here_is_not_offered()
    {
        const string plain = """{"kind":"complete"}""";
        await CellAsync(Offers());
        (await EndOfPlanAsync()).Should().Be(plain, "it is not here");
        await _cell.DisposeAsync();

        await CellAsync(Offers(), Release("1.1.0"));
        (await EndOfPlanAsync()).Should().Be(plain, "only another version is here");
        await _cell.DisposeAsync();

        await CellAsync(Offers(), Release());
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        var set = state.Active!;
        var at = await StartAsync();
        state.Activate(set with { Index = set.Index with { Disabled = new HashSet<string> { "release" } } });
        Wire(await _cell.NextAsync(at, "a", Done())).Should().Be(plain, "it was switched off while the run was going");
        await _cell.DisposeAsync();

        _pool = CellPool.Desktop;
        await CellAsync(Offers(), SampleSubFlows.File("release", Flow("", S("ship")), change: SampleSubFlows.SaasOnly));
        (await EndOfPlanAsync()).Should().Be(plain, "that flow does not run in this pool");
    }

    [Test]
    public async Task A_child_run_offers_nothing()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))), Offers("sample-child"), Release());
        var root = await _cell.NextAsync(await StartAsync(), "first", Done());
        var child = await _cell.NextAsync(ChildOf(root), "a", Done());
        Wire(child).Should().Be("""{"kind":"complete"}""");
        var end = await SendAsync(root, "run", Done(), new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Completed } });
        Wire(end.Value!).Should().Be("""{"kind":"complete"}""");
    }

    [Test]
    public async Task A_failed_run_offers_nothing()
    {
        await CellAsync(Offers(), Release());
        Wire(await _cell.NextAsync(await StartAsync(), "a", Done(status: ReceiptStatus.Failed))).Should().NotContain("release");
    }

    [Test]
    public async Task A_run_cancelled_while_it_tidies_up_offers_nothing()
    {
        await CellAsync(Offering("plan", Flow("", S("a", Ends), S("tidy", "\"finally\": true")), "1.0.0", "release"), Release());
        var at = await _cell.NextAsync(await StartAsync(), "a", Done());
        Wire((await CancelAsync(at.ElsaInstanceId)).Value!).Should().Contain("cancelled").And.NotContain("release");
    }

    [Test]
    public async Task What_the_offered_flow_needs_does_not_hold_up_this_one()
    {
        await CellAsync(Offers(), SampleSubFlows.File("release", Flow("", Panel())));
        (await TryStartAsync(declare: false)).Ok.Should().BeTrue();
    }

    // ── end events ──────────────────────────────────────────────────────

    private const string Report = """ "output": {"report": {"files": {"count": true}, "kind": {"enum": ["big", "small"]}, "ok": {"bool": true}}} """;

    private JsonElement EndOf(InternalCellDirectiveResponse run) => _api.Ends(run.ElsaInstanceId).Should().ContainSingle().Subject;

    [Test]
    public async Task One_event_ends_a_run_with_its_outcome_and_the_last_counts()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow(""" "outcomes": {"tidy": "complete"} """, S("a", Report),
            S("b", """ "routes": {"pass": {"end": "tidy"}} """))));
        var at = await _cell.NextAsync(await StartAsync("run-1"), "a", Done("""{"files": 3, "kind": "big", "ok": true}"""));
        await _cell.NextAsync(at, "b", Done());
        var data = EndOf(at).GetProperty("data");
        (data.GetProperty("flowId").GetString(), data.GetProperty("flowVersion").GetString()).Should().Be(("plan", "1.0.0"));
        (data.GetProperty("outcome").GetString(), data.GetProperty("flowOutcome").GetString()).Should().Be(("completed", "tidy"));
        data.GetProperty("lastReport").GetRawText().Should().Be("""{"stageId":"a","counts":{"files":3}}""", "counts only");

        // The same receipt again, and the same start again.
        Refused(await SendAsync(at, "b", Done()), 409, "instance_finished");
        (await TryStartAsync(runId: "run-1")).Ok.Should().BeTrue();
        EndOf(at).GetProperty("data").GetProperty("flowOutcome").GetString().Should().Be("tidy");
    }

    // ── accepted open findings (engine 23) ──────────────────────────────

    private const string Leaves = """
        "max_retries": 0, "routes": {"failed": {"ask": {"answers": "orchestrator", "timeout": "none", "choices": {
            "leave": {"goto": "b", "accepts_open_findings": true}, "stop": {"end": "completed", "accepts_open_findings": true},
            "give_up": "escalate", "again": "retry"}}}}
        """;

    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(InternalCellDirectiveResponse at, string choice, AnsweredBy by = AnsweredBy.User)
        => _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = ((InternalCellDecision.AwaitHuman)at.Decision).Wait.WaitId, Choice = choice, AnsweredBy = by,
        }, default));

    private async Task<InternalCellDirectiveResponse> AskedAsync()
    {
        await PlanAsync(S("a", Leaves), S("b", """ "routes": {"failed": "escalate"}, "max_retries": 0 """));
        return await _cell.NextAsync(await StartAsync(), "a", Done(status: ReceiptStatus.Failed));
    }

    [Test]
    public async Task The_Orchestrator_cannot_leave_findings_open()
    {
        var at = await AskedAsync();
        ((InternalCellDecision.AwaitHuman)at.Decision).Wait.Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal("again");
        foreach (var choice in new[] { "leave", "stop" }) Refused(await AnswerAsync(at, choice, AnsweredBy.Auto), 400, "approval_requires_user");
        BrainCellWire.Serialize(at).Should().NotContain("accept");
    }

    [TestCase(ReceiptStatus.Succeeded, "complete")]
    [TestCase(ReceiptStatus.Failed, "escalate")]
    public async Task A_run_that_went_on_with_open_findings_says_so_however_it_ends(ReceiptStatus last, string kind)
    {
        var at = (await AnswerAsync(await AskedAsync(), "leave")).Value!;
        BrainCellWire.Serialize(at).Should().NotContain("accepted_open_findings", "the run goes on");
        var end = await _cell.NextAsync(at, "b", Done(status: last));

        end.Decision.Kind.Should().Be(kind);
        end.AcceptedOpenFindings.Should().Equal("a");
        BrainCellWire.Serialize(end).Should().Contain("\"accepted_open_findings\":[\"a\"]");
        EndOf(end).GetProperty("data").GetProperty("acceptedOpenFindings").GetRawText().Should().Be("[\"a\"]");
        // A resume of the finished run says the same.
        var again = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, ResumeState = ResumeState.Suspended,
        }, default));
        again.Value!.AcceptedOpenFindings.Should().Equal("a");
    }

    [Test]
    public async Task The_choice_that_ends_the_run_is_in_its_ending()
    {
        var end = (await AnswerAsync(await AskedAsync(), "stop")).Value!;
        end.Decision.Kind.Should().Be("complete");
        end.AcceptedOpenFindings.Should().Equal("a");
    }

    [Test]
    public async Task A_cancel_keeps_what_was_accepted()
    {
        var at = (await AnswerAsync(await AskedAsync(), "leave")).Value!;
        var end = (await CancelAsync(at.ElsaInstanceId)).Value!;
        end.EndedByCell.Should().BeTrue();
        end.AcceptedOpenFindings.Should().Equal("a");
        EndOf(end).GetProperty("data").GetProperty("acceptedOpenFindings").GetRawText().Should().Be("[\"a\"]");
    }

    [Test]
    public async Task A_run_where_nobody_accepted_any_does_not_have_the_field()
    {
        var end = (await AnswerAsync(await AskedAsync(), "give_up")).Value!;
        end.AcceptedOpenFindings.Should().BeNull();
        BrainCellWire.Serialize(end).Should().NotContain("accepted_open_findings");
        EndOf(end).GetProperty("data").TryGetProperty("acceptedOpenFindings", out _).Should().BeFalse();
    }

    [Test]
    public async Task The_votes_of_a_panel_are_in_the_event()
    {
        await PlanAsync(Panel());
        var at = await StartAsync();
        await _cell.NextAsync(at, "vote", Votes(0, 2, 1, "rejected"));
        var data = EndOf(at).GetProperty("data");
        data.GetProperty("outcome").GetString().Should().Be("escalated");
        data.TryGetProperty("flowOutcome", out _).Should().BeFalse("the run ended on no outcome of its own");
        data.GetProperty("lastReport").GetRawText().Should().Be("""{"stageId":"vote","votes":{"approved":0,"rejected":2,"undecided":1}}""");
    }

    [Test]
    public async Task Receipts_at_the_same_time_make_one_event()
    {
        await PlanAsync(S("a"));
        var at = await StartAsync();
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendAsync(at, "a", Done())));
        all.Count(r => r.Ok).Should().Be(1);
        EndOf(at);
    }

    [Test]
    public async Task A_cancelled_run_and_its_children_each_have_one_event()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first", Report), SampleSubFlows.Sub("run", "sample-child", SampleSubFlows.Plain))), SampleSubFlows.Leaf());
        var root = await _cell.NextAsync(await StartAsync(), "first", Done("""{"files": 3, "kind": "big", "ok": true}"""));
        await CancelAsync(root.ElsaInstanceId);
        await CancelAsync(root.ElsaInstanceId);
        var data = EndOf(root).GetProperty("data");
        (data.GetProperty("outcome").GetString(), data.GetProperty("reasonCode").GetString()).Should().Be(("cancelled", "cancelled"));
        data.GetProperty("lastReport").GetProperty("counts").GetProperty("files").GetInt32().Should().Be(3);
        EndOf(ChildOf(root)).GetProperty("data").GetProperty("flowId").GetString().Should().Be("sample-child");
    }

    private const string AskOrStop = """
        "max_retries": 0, "routes": {"blocked": "halt", "failed": {"ask": {"choices": {"again": "retry", "stop": "halt"}}}}
        """;

    [Test]
    public async Task A_run_a_person_stops_says_cancelled_everywhere_and_again()
    {
        await PlanAsync(S("a", AskOrStop));
        var at = await StartAsync("run-1");
        var asked = await _cell.NextAsync(at, "a", Done(status: ReceiptStatus.Failed));
        var waitId = ((InternalCellDecision.AwaitHuman)asked.Decision).Wait.WaitId;
        var stopped = Wire(await _cell.RespondAsync(asked, waitId, "stop"));
        stopped.Should().Be("""{"kind":"halt","body":{"code":"cancelled","message":"A person stopped the run at stage 'a'."}}""");
        Wire(await _cell.RespondAsync(asked, waitId, "stop")).Should().Be(stopped);
        Wire((await TryStartAsync(runId: "run-1")).Value!).Should().Be(stopped);
        Wire((await CancelAsync(at.ElsaInstanceId)).Value!).Should().Be(stopped);
        var data = EndOf(at).GetProperty("data");
        (data.GetProperty("outcome").GetString(), data.GetProperty("reasonCode").GetString()).Should().Be(("halted", "cancelled"));
    }

    [Test]
    public async Task A_run_the_flow_stops_is_still_a_policy_violation()
    {
        await PlanAsync(S("a", AskOrStop));
        Wire(await _cell.NextAsync(await StartAsync(), "a", Done(status: ReceiptStatus.Blocked))).Should().Contain("\"code\":\"policy_violation\"");
    }

    [Test]
    public async Task A_child_a_person_stops_is_halted_for_its_parent()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"),
                SampleSubFlows.Sub("run", "sample-child", """ "routes": {"completed": "complete", "escalated": "escalate", "halted": "next"} """), S("after"))),
            SampleSubFlows.File("sample-child", Flow("", S("a", AskOrStop))));
        var root = await _cell.NextAsync(await StartAsync(), "first", Done());
        var asked = await _cell.NextAsync(ChildOf(root), "a", Done(status: ReceiptStatus.Failed));
        var child = await _cell.RespondAsync(asked, ((InternalCellDecision.AwaitHuman)asked.Decision).Wait.WaitId, "stop");
        var next = await SendAsync(root, "run", Done(), new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Halted } });
        Wire(next.Value!).Should().Contain("\"stage_id\":\"after\"");
    }

    /// <summary>A run three levels deep whose lowest flow ended; <paramref name="stop"/> says who ended it.</summary>
    private async Task<InternalCellDirectiveResponse> EndedBelowAsync(string stop, string rootRoutes)
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid", rootRoutes), S("after"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("run", "sample-child", SampleSubFlows.Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("a", AskOrStop))));
        var root = await _cell.NextAsync(await StartAsync(), "first", Done());
        var mid = await _cell.NextAsync(ChildOf(root), "look", Done());
        var low = ChildOf(mid);
        if (stop == "cancel") (await CancelAsync(low.ElsaInstanceId)).Ok.Should().BeTrue();
        else
        {
            var at = await _cell.NextAsync(low, "a", Done(status: stop == "flow" ? ReceiptStatus.Blocked : ReceiptStatus.Failed));
            if (stop == "choice") await _cell.RespondAsync(at, ((InternalCellDecision.AwaitHuman)at.Decision).Wait.WaitId, "stop");
        }
        var midEnd = await SendAsync(mid, "run", Done(), Halted(low.ElsaInstanceId));
        midEnd.Ok.Should().BeTrue(midEnd.Error);
        var end = await SendAsync(root, "run", Done(), Halted(mid.ElsaInstanceId));
        end.Ok.Should().BeTrue(end.Error);
        return end.Value!;

        static List<InternalChildResult> Halted(string id) => new() { new InternalChildResult { ElsaInstanceId = id, Outcome = ChildOutcome.Halted } };
    }

    [TestCase("choice", "cancelled")]
    [TestCase("cancel", "cancelled")]
    [TestCase("flow", "policy_violation")]
    public async Task A_flow_that_halts_because_a_person_stopped_one_below_says_cancelled_at_every_level(string stop, string code)
    {
        var end = await EndedBelowAsync(stop, SampleSubFlows.Plain);
        Wire(end).Should().Contain($"\"code\":\"{code}\"");
        EndOf(end).GetProperty("data").GetProperty("reasonCode").GetString().Should().Be(code == "cancelled" ? code : "halted_by_flow");
    }

    [Test]
    public async Task A_parent_that_asks_after_a_stopped_child_asks_as_before()
    {
        var end = await EndedBelowAsync("choice", """ "routes": {"completed": "next", "escalated": "escalate", "halted": "ask"} """);
        ((InternalCellDecision.AwaitHuman)end.Decision).Wait.ReasonCode.Should().Be("child_halted");
    }

    [Test]
    public async Task A_run_whose_client_is_gone_has_one_event_at_every_level()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("g"))));
        async Task<InternalCellDirectiveResponse> RootAsync() => await _cell.NextAsync(await StartAsync(), "first", Done());

        var expired = await RootAsync();
        (await ExpireAsync(expired)).Ok.Should().BeTrue();
        await ExpireAsync(expired);
        var asking = await RootAsync();
        await _cell.NextAsync(ChildOf(asking), "look", Done());
        (await ExpireAsync(asking)).Ok.Should().BeTrue("a question with a deadline does not keep the run open");
        var forgotten = await RootAsync();
        using (var scope = _cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(forgotten.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default)).Should().BeTrue();
        }
        foreach (var run in new[] { expired, ChildOf(expired), asking, ChildOf(asking), forgotten, ChildOf(forgotten) })
        {
            var data = EndOf(run).GetProperty("data");
            (data.GetProperty("outcome").GetString(), data.GetProperty("reasonCode").GetString()).Should().Be(("halted", "run_expired"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task An_event_that_could_not_be_saved_goes_out_when_the_client_asks_again(bool cancel)
    {
        await PlanAsync(S("a"));
        var at = await StartAsync("run-1");
        _api.Down = true;
        if (cancel) (await CancelAsync(at.ElsaInstanceId)).Ok.Should().BeTrue();
        else await _cell.NextAsync(at, "a", Done());
        _api.Ends(at.ElsaInstanceId).Should().BeEmpty();
        _api.Down = false;
        (await TryStartAsync(runId: "run-1")).Ok.Should().BeTrue();
        await CancelAsync(at.ElsaInstanceId);
        EndOf(at).GetProperty("data").GetProperty("outcome").GetString().Should().Be(cancel ? "cancelled" : "completed");
    }

    private async Task<WorkflowState> SavedAsync(string id)
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }))!.WorkflowState;
    }

    private async Task<bool> DeadlineAsync(string id)
    {
        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        return await bridge.ExpireParkedRunAsync(id, DateTimeOffset.UtcNow.AddDays(1), default);
    }

    private Task<BrainCellResult<RunEventsResponse>> ReadAsync(string id)
        => _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(_pool), ElsaInstanceId = id }, default));

    /// <summary>A parent whose child waits for a person, with a deadline.</summary>
    private async Task<InternalCellDirectiveResponse> AskingAsync()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("g"))));
        var root = await _cell.NextAsync(await StartAsync(), "first", Done());
        await _cell.NextAsync(ChildOf(root), "look", Done());
        return root;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task The_end_of_a_child_that_waited_for_a_person_is_saved_and_sent_later(bool askTheParent)
    {
        var root = await AskingAsync();
        var child = ChildOf(root).ElsaInstanceId;
        _api.Down = true;
        (await ExpireAsync(root)).Ok.Should().BeTrue();
        _api.Down = false;
        _api.Ends(child).Should().BeEmpty();

        (await ReadAsync(askTheParent ? root.ElsaInstanceId : child)).Ok.Should().BeTrue();
        var data = _api.Ends(child).Should().ContainSingle().Subject.GetProperty("data");
        (data.GetProperty("outcome").GetString(), data.GetProperty("reasonCode").GetString()).Should().Be(("halted", "run_expired"));
        DesktopStepMailbox.Read((await SavedAsync(child)).Properties[DesktopStepMailbox.DirectiveProperty])!.ReasonCode.Should().Be("run_expired");
    }

    [TestCase("deadline")]
    [TestCase("cancel")]
    [TestCase("child")]
    public async Task An_ending_is_saved_before_it_is_sent(string how)
    {
        string id;
        Func<Task> end;
        if (how == "child")
        {
            var root = await AskingAsync();
            id = ChildOf(root).ElsaInstanceId;
            end = () => ExpireAsync(root);
        }
        else
        {
            await PlanAsync(S("a"));
            id = (await StartAsync()).ElsaInstanceId;
            end = how == "cancel" ? () => CancelAsync(id) : () => DeadlineAsync(id);
        }

        var savedFirst = new List<bool>();
        _api.OnEnd = instance =>
        {
            if (instance == id) savedFirst.Add(_savedEnds.Contains(id));
        };
        await end();
        savedFirst.Should().Equal(true);
    }

    [Test]
    public async Task What_the_stream_says_is_what_was_saved()
    {
        await PlanAsync(S("a"));
        var id = (await StartAsync()).ElsaInstanceId;
        _api.Down = true;
        (await DeadlineAsync(id)).Should().BeTrue();
        _api.Down = false;
        Wire((await CancelAsync(id)).Value!).Should().Contain("run_expired");
        _api.Ends(id).Should().ContainSingle().Which.GetProperty("data").GetProperty("reasonCode").GetString().Should().Be("run_expired");
    }

    [Test]
    public async Task Reading_the_events_of_a_finished_run_sends_its_end_again()
    {
        await PlanAsync(S("a"));
        var at = await StartAsync();
        _api.Down = true;
        await _cell.NextAsync(at, "a", Done());
        (await ReadAsync(at.ElsaInstanceId)).Ok.Should().BeTrue("a read does not depend on the event API");
        _api.Down = false;
        var other = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = OtherSeat(), ElsaInstanceId = at.ElsaInstanceId }, default));
        other.StatusCode.Should().Be(404);
        _api.Ends(at.ElsaInstanceId).Should().BeEmpty("only the owner's read counts");
        (await ReadAsync(at.ElsaInstanceId)).Ok.Should().BeTrue();
        await ReadAsync(at.ElsaInstanceId);
        EndOf(at);
    }

    private InternalCaller OtherSeat()
    {
        var c = Caller(_pool);
        return new InternalCaller { TenantId = c.TenantId, SeatId = "seat-x", SeatTier = c.SeatTier, Pool = c.Pool };
    }

    [Test]
    public async Task A_cell_that_sends_no_events_sends_none_at_the_end()
    {
        _pool = CellPool.Desktop;
        await PlanAsync(S("a"));
        await _cell.NextAsync(await StartAsync(), "a", Done());
        await CancelAsync((await StartAsync()).ElsaInstanceId);
        _api.Requests.Should().Be(0);
    }

    [Test]
    public async Task The_ledger_the_client_reads_is_unchanged()
    {
        await PlanAsync(S("a", Report));
        var at = await StartAsync();
        await _cell.NextAsync(at, "a", Done("""{"files": 3, "kind": "big", "ok": true}"""));
        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId }, default));
        BrainCellWire.Serialize(events.Value!).Should().NotContain("flowOutcome").And.NotContain("lastReport").And.NotContain("flow_outcome");
    }

    /// <summary>
    /// Notes which runs were saved with their ending. The in-memory store hands out the objects it holds, so
    /// reading a run back also shows what was changed and never saved.
    /// </summary>
    public class WatchedStore : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private HashSet<string> _ends = null!;

        public static void Add(IServiceCollection services, HashSet<string> ends)
        {
            var real = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
            services.Remove(real);
            services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
            {
                var proxy = Create<IWorkflowInstanceStore, WatchedStore>();
                var watched = (WatchedStore)(object)proxy;
                watched._inner = (IWorkflowInstanceStore)(real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!));
                watched._ends = ends;
                return proxy;
            }, real.Lifetime));
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            foreach (var saved in args!.OfType<WorkflowInstance>())
                if (DesktopEventLedger.ReadEvents(saved.WorkflowState).Any(e => e.Kind == DesktopRunEventKinds.RunFinished)) _ends.Add(saved.Id);
            return method!.Invoke(_inner, args);
        }
    }

    /// <summary>The event API: like the real one, it keeps the first event with an id and ignores the others.</summary>
    internal sealed class EventApi : HttpMessageHandler
    {
        private readonly Dictionary<Guid, JsonElement> _saved = new();
        public bool Down { get; set; }
        public int Requests { get; private set; }

        /// <summary>Runs before an end event is taken in, with its instance id.</summary>
        public Action<string>? OnEnd { get; set; }

        public List<JsonElement> Ends(string instanceId)
        {
            lock (_saved) return _saved.Values.Where(e => e.GetProperty("eventType").GetString() == "BRAIN.RUN.FINISHED" && e.GetProperty("workflowInstanceId").GetString() == instanceId).ToList();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (OnEnd is { } hook)
                foreach (var e in JsonDocument.Parse(body).RootElement.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("eventType").GetString() == "BRAIN.RUN.FINISHED"))
                    hook(e.GetProperty("workflowInstanceId").GetString()!);
            lock (_saved)
            {
                Requests++;
                if (Down) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                foreach (var e in JsonDocument.Parse(body).RootElement.GetProperty("events").EnumerateArray()) _saved.TryAdd(e.GetProperty("id").GetGuid(), e.Clone());
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
