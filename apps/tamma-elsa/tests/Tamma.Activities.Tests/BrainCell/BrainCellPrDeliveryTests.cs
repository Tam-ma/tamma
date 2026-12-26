using System.Text.Json.Nodes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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

/// <summary>Merging the run's pull request on the code host, waiting for its checks, and taking a preview down, engine 18.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellPrDeliveryTests
{
    private const string Two = """ "result": ["passed", "checks_failed"], "routes": {"passed": "next", "checks_failed": {"goto": "fix"}} """;
    private const string Three = """ "result": ["passed", "checks_failed", "still_running"], "routes": {"passed": "next", "checks_failed": {"goto": "fix"}, "still_running": "escalate"} """;
    private const string Deadline = """{"deadline_minutes": 30}""";
    private static readonly string Fix = S("fix");
    private static readonly string Merge = Git("merge", "merge_pull_request");

    private static string Entry(string? parameters) => $"\"type\": \"tracker_action\", \"key\": \"forge.pr.checks.wait\"{(parameters is null ? "" : $", \"params\": {parameters}")}";
    private static string Wait(string? parameters = null, string fields = Two) => Call("wait", Entry(parameters), fields);

    // ── the merge ───────────────────────────────────────────────────────

    [Test]
    public void The_merge_has_no_params_and_is_never_made_twice()
    {
        Accepted("", Git("merge", "merge_pull_request", """ "max_retries": 3 """));
        var step = CatalogFlowPolicy.StepFor(Begin(null, "", Git("merge", "merge_pull_request", """ "max_retries": 3 """)));
        BrainCellWire.Serialize(step.ExactCalls.Single()).Should().Be("""{"type":"git_action","action_key":"merge_pull_request"}""");
        step.MaxRetries.Should().Be(0);
        foreach (var name in new[] { "pr", "commit", "method", "base_ref" })
            Refused("has no param", "", Call("merge", $"\"type\": \"git_action\", \"key\": \"merge_pull_request\", \"params\": {{\"{name}\": \"x\"}}"));
    }

    // ── taking a preview down ───────────────────────────────────────────

    private const string Env = """{"environment_id": {"fill": "{deploy.env}"}}""";
    private static readonly string Deploy = S("deploy", """ "output": {"local": {"env": {"max_chars": 100}}} """);
    private static string Teardown(string? parameters = Env, string fields = """ "reads_stages": ["deploy"] """)
        => Call("down", $"\"type\": \"tracker_action\", \"key\": \"preview.teardown\"{(parameters is null ? "" : $", \"params\": {parameters}")}", fields);

    [Test]
    public void A_teardown_sends_where_the_id_is_and_is_never_made_twice()
    {
        const string retries = """ "reads_stages": ["deploy"], "max_retries": 3 """;
        Accepted("", Deploy, Teardown(fields: retries));
        var step = CatalogFlowPolicy.StepFor(Send(Begin(null, "", Deploy, Teardown(fields: retries))));
        BrainCellWire.Serialize(step.ExactCalls.Single()).Should().Be(
            """{"type":"tracker_action","action":"preview.teardown","params":{"environment_id":{"fill":"{deploy.env}"}}}""");
        step.MaxRetries.Should().Be(0);
        Accepted("", Deploy, Teardown(fields: """ "reads_stages": ["deploy"], "finally": true """));
    }

    [TestCase("\"env-1\"")]
    [TestCase("12")]
    [TestCase("null")]
    [TestCase("""{"fill": "env-1"}""")]
    [TestCase("""{"fill": "{input.env}"}""")]
    [TestCase("""{"fill": "env-{deploy.env}"}""")]
    [TestCase("""{"fill": "{deploy.env}{deploy.env}"}""")]
    [TestCase("""{"fill": " {deploy.env}"}""")]
    [TestCase("""{"from": "deploy.env"}""")]
    public void Its_id_is_only_ever_what_an_earlier_stage_handed_back(string id)
        => Refused("param 'environment_id' of preview.teardown is", """ "inputs": {"env": ["env-1", "env-2"]} """, Deploy, Teardown($"{{\"environment_id\": {id}}}"));

    [Test]
    public void Its_id_is_needed_and_must_be_one_the_stage_reads()
    {
        Refused("needs param 'environment_id'", "", Deploy, Teardown(null));
        Refused("not in reads_stages", "", Deploy, Teardown(fields: ""));
        Refused("does not declare in its output", "", S("deploy"), Teardown());
        foreach (var type in new[] { """{"enum": ["a", "b"]}""", """{"count": true}""", """{"sha256": true}""" })
            Refused("takes a field of output.local", "", S("deploy", $"\"output\": {{\"report\": {{\"env\": {type}}}}}"), Teardown());
    }

    [Test]
    public void A_refused_teardown_is_no_refused_delivery()
    {
        var at = Send(Begin(null, "", Deploy, Teardown()));
        Send(at, action: ActionOutcome.Done, role: null).TerminalKind.Should().Be(DesktopDirectiveKinds.Complete);
        Ended(Send(at, ReceiptStatus.Failed, action: ActionOutcome.Denied, role: null), DesktopDirectiveKinds.Escalate, "blocked");
        Ended(Send(at, ReceiptStatus.Failed, role: null), DesktopDirectiveKinds.Escalate, "stage_failed");
    }

    // ── what the wait sends ─────────────────────────────────────────────

    [TestCase(null, Two, """{"type":"tracker_action","action":"forge.pr.checks.wait"}""")]
    [TestCase("""{"pr": 12}""", Two, """{"type":"tracker_action","action":"forge.pr.checks.wait","params":{"pr":12}}""")]
    [TestCase("""{"pr": "!12"}""", Two, """{"type":"tracker_action","action":"forge.pr.checks.wait","params":{"pr":"!12"}}""")]
    [TestCase(Deadline, Three, """{"type":"tracker_action","action":"forge.pr.checks.wait","params":{"deadline_minutes":30}}""")]
    public void The_client_gets_the_wait_as_it_is_written(string? parameters, string fields, string wire)
    {
        Accepted("", Wait(parameters, fields), Fix);
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(Begin(null, "", Wait(parameters, fields), Fix)).ExactCalls.Single()).Should().Be(wire);
    }

    [Test]
    public void The_pull_request_can_come_from_an_earlier_stage()
    {
        const string fill = """{"pr": {"fill": "{open.pr}"}}""";
        const string reads = Two + """, "reads_stages": ["open"] """;
        foreach (var output in new[] { """{"report": {"pr": {"count": true}}}""", """{"local": {"pr": {"max_chars": 50}}}""" })
        {
            var open = S("open", $"\"output\": {output}");
            Accepted("", open, Wait(fill, reads), Fix);
            Refused("not in reads_stages", "", open, Wait(fill), Fix);
        }
        Refused("does not declare in its output", "", S("open"), Wait(fill, reads), Fix);
        CatalogFlowPolicy.NeedsCallsAndFill(System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>(Flow("", Wait(), Fix))!).Should().BeTrue();
    }

    [TestCase("""{"pr": 0}""", "param 'pr'")]
    [TestCase("""{"pr": 1.5}""", "param 'pr'")]
    [TestCase("""{"pr": ""}""", "param 'pr'")]
    [TestCase("""{"pr": true}""", "param 'pr'")]
    [TestCase("""{"pr": {"from": "open.pr"}}""", "param 'pr'")]
    [TestCase("""{"commit": "x"}""", "has no param")]
    [TestCase("""{"items": {"from": "open.list"}}""", "has no param")]
    public void Any_other_param_is_refused(string parameters, string because) => Refused(because, "", Wait(parameters), Fix);

    [Test]
    public void A_pull_request_is_at_most_100_characters_long()
    {
        Accepted("", Wait($"{{\"pr\": \"{new string('a', 100)}\"}}"), Fix);
        Refused("a text of 1 to 100 characters", "", Wait($"{{\"pr\": \"{new string('a', 101)}\"}}"), Fix);
    }

    [TestCase("0")]
    [TestCase("-5")]
    [TestCase("1.5")]
    [TestCase("\"30\"")]
    [TestCase("null")]
    public void A_deadline_is_a_whole_number_of_at_least_one(string minutes)
        => Refused("param 'deadline_minutes'", "", Wait($"{{\"deadline_minutes\": {minutes}}}", Three), Fix);

    [Test]
    public void A_deadline_takes_no_fill() => Refused("takes no fill", """ "inputs": {"m": ["1", "2"]} """, Wait("""{"deadline_minutes": {"fill": "{input.m}"}}""", Three), Fix);

    // ── the three results ───────────────────────────────────────────────

    [Test]
    public void The_stage_declares_exactly_what_can_happen()
    {
        const string because = "a stage with forge.pr.checks.wait declares the result";
        Refused(because, "", Wait(fields: ""), Fix);
        Refused(because, "", Wait(fields: Three), Fix);
        Refused(because, "", Wait(Deadline), Fix);
        Refused(because, "", Wait(fields: """ "result": ["passed"], "routes": {"passed": "next"} """), Fix);
        Refused(because, "", Wait(fields: """ "result": ["passed", "red"], "routes": {"passed": "next", "red": {"goto": "fix"}} """), Fix);
    }

    [Test]
    public void It_is_the_call_of_a_stage_and_nothing_else()
    {
        Refused("reports a result, so it cannot be in after", "", After("a", $"{{{Entry(null)}}}"));
        Refused("cannot be used with for_each", "", S("list"), Wait(fields: Two + """, "reads_stages": ["list"], "for_each": {"from_stage": "list"} """), Fix);
    }

    private static CatalogFlowState Report(CatalogFlowState s, string? result, ActionOutcome? action = ActionOutcome.Done, ReceiptStatus status = ReceiptStatus.Succeeded)
        => Send(s, status, result, action: action, role: null);

    [Test]
    public void Each_result_takes_its_route_and_costs_one_step()
    {
        var at = Begin(null, """ "max_steps": 3 """, Wait(Deadline, Three), Merge, Fix);
        Report(at, "passed").Should().Match<CatalogFlowState>(s => s.CurrentStageId == "merge" && s.Steps == 1);
        Report(at, "checks_failed").CurrentStageId.Should().Be("fix", "failing checks are a result, not a failed call");
        Ended(Report(at, "still_running"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonEscalated);
    }

    [Test]
    public void A_wait_that_could_not_be_done_is_a_failure_and_may_be_tried_again()
    {
        var at = Begin(null, "", Wait(fields: Two + """, "max_retries": 1 """), Fix);
        CatalogFlowPolicy.StepFor(at).MaxRetries.Should().Be(1, "it changes nothing");
        var again = Report(at, null, null, ReceiptStatus.Failed);
        again.CurrentStageId.Should().Be("wait");
        Ended(Report(again, null, null, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Report(again, "still_running"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
        Ended(Report(again, null), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonResultNotDeclared);
        Ended(Report(again, "passed", null), DesktopDirectiveKinds.Escalate, "missing_action_done");
    }

    // ── versions and the activity catalog ───────────────────────────────

    [Test]
    public void Only_a_flow_with_these_calls_needs_engine_18()
    {
        foreach (var stages in new[] { new[] { Merge }, new[] { Wait(), Fix }, new[] { Deploy, Teardown() } })
        {
            CatalogFlowPolicy.RequiredEngine(Flow("", stages)).Should().Be(18);
            IReadOnlyList<BrainFlowProblem> ProblemsAt(int engine)
            {
                var file = SampleSubFlows.File("sample", Flow("", stages), change: d => d["requires"]!["engine"] = $">={engine}");
                return BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems;
            }
            ProblemsAt(18).Should().BeEmpty();
            ProblemsAt(17).Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
        }
        CatalogFlowPolicy.RequiredEngine(Flow("", Git("a", "merge"))).Should().Be(9);
    }

    [Test]
    public void The_catalog_says_what_they_take_and_report()
    {
        JsonNode Key(string type, string key) => BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())["calls"]!.AsArray()
            .Single(c => c!["type"]!.GetValue<string>() == type)!["keys"]!.AsArray().Single(k => k!["key"]!.GetValue<string>() == key)!;
        Key("git_action", "merge_pull_request").ToJsonString().Should().Be(
            """{"key":"merge_pull_request","since_engine":18,"changes_something":true,"delivers":true,"params":{}}""");
        Key("tracker_action", "forge.pr.checks.wait").ToJsonString().Should().Be(
            """{"key":"forge.pr.checks.wait","since_engine":18,"changes_something":false,"delivers":false,"params":{"deadline_minutes":{"type":"whole_number","required":false,"fill":false,"min":1},"pr":{"type":"id","required":false,"fill":true,"max_chars":100}},"results":[{"result":"passed"},{"result":"checks_failed"},{"result":"still_running","needs_param":"deadline_minutes"}]}""");
        Key("tracker_action", "preview.teardown").ToJsonString().Should().Be(
            """{"key":"preview.teardown","since_engine":18,"changes_something":true,"delivers":false,"params":{"environment_id":{"type":"text","required":true,"fill":true,"fill_only":true,"max_chars":100}}}""");
    }

    [TestCase("## Merging a pull request")]
    [TestCase("## Taking a preview down")]
    public void The_readme_example_is_a_valid_flow(string heading)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!System.IO.File.Exists(Path.Combine(dir!.FullName, "flows", "brain", "README.md"))) dir = dir.Parent;
        var spec = System.IO.File.ReadAllText(Path.Combine(dir.FullName, "flows", "brain", "README.md")).Split(heading)[1].Split("```json")[1].Split("```")[0];
        CatalogFlowPolicy.ValidateSpec(spec).Should().BeEmpty();
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(18);
    }

    // ── on the real runtime ─────────────────────────────────────────────

    private readonly ShiftedClock _clock = new();
    private CellPool _pool;
    private TestCell? _cell;

    [TearDown]
    public async Task TearDown()
    {
        _clock.Shift = TimeSpan.Zero;
        if (_cell is not null) await _cell.DisposeAsync();
        _cell = null;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(string flow, params string[] capabilities)
    {
        var r = StartRequest(flow, _pool);
        return _cell!.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-1", Caller = r.Caller, WorkflowId = flow, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities!.Concat(capabilities).ToList(), RunContext = r.RunContext,
        }, default));
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(CellPool pool, params string[] stages)
    {
        var flow = pool == CellPool.Desktop ? "desktop-triage" : "plan";
        _cell = await BuildCellAsync(_pool = pool, new[] { SampleSubFlows.File(flow, Flow("", stages)) }, _clock);
        var started = await TryStartAsync(flow, "calls_and_fill", "pr_delivery");
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
        return started.Value!;
    }

    [Test]
    public async Task A_client_without_pr_delivery_starts_no_run([Values("merge", "wait")] string call, [Values] bool inChild)
    {
        var flow = call == "merge" ? Flow("", S("first"), Merge) : Flow("", S("first"), Wait(), Fix);
        _cell = await BuildCellAsync(_pool = CellPool.Saas, inChild
            ? new[] { SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", flow) }
            : new[] { SampleSubFlows.File("plan", flow) });

        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        NeedsUpdate(await TryStartAsync("plan", "calls_and_fill", "data_calls"));
        (await TryStartAsync("plan", "calls_and_fill", "pr_delivery")).Ok.Should().BeTrue("neither works on a list, so data_calls is not needed");
        NeedsUpdate(await TryStartAsync("plan", "calls_and_fill", "data_calls"));
    }

    [Test]
    public async Task A_client_without_preview_teardown_starts_no_run_that_needs_it([Values] bool inChild)
    {
        var flow = Flow("", Deploy, Teardown());
        _cell = await BuildCellAsync(_pool = CellPool.Saas, inChild
            ? new[] { SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", flow) }
            : new[] { SampleSubFlows.File("plan", flow) });

        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        NeedsUpdate(await TryStartAsync("plan", "calls_and_fill", "data_calls", "pr_delivery"));
        (await TryStartAsync("plan", "calls_and_fill", "preview_teardown")).Ok.Should().BeTrue("the two capabilities are apart");
        NeedsUpdate(await TryStartAsync("plan", "calls_and_fill", "data_calls", "pr_delivery"));
    }

    private async Task<(long Deleted, int Closed)> SweepAsync() => (await RetainAsync(), await CloseParkedAsync());

    private async Task<long> RetainAsync()
    {
        using var metrics = new DesktopCellRetentionMetrics();
        return await new DesktopCellRetentionService(_cell!.Services.GetRequiredService<IServiceScopeFactory>(), _cell.Services.GetRequiredService<BrainCellOptions>(),
            _clock, metrics, NullLogger<DesktopCellRetentionService>.Instance).SweepOnceAsync(default);
    }

    private Task<int> CloseParkedAsync() => new BrainCellParkedRunService(_cell!.Services.GetRequiredService<IServiceScopeFactory>(),
        _cell.Services.GetRequiredService<BrainCellOptions>(), _clock, NullLogger<BrainCellParkedRunService>.Instance).SweepOnceAsync(default);

    private static StepReceipt Waited(string result) => new() { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Result = result };

    private Task<BrainCellResult<InternalCellDirectiveResponse>> ExpireAsync(InternalCellDirectiveResponse at) => _cell!.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
    {
        RunId = "run-1", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = true,
    }, default));

    [Test]
    public async Task Without_a_deadline_a_run_is_left_alone_however_long_the_checks_take([Values(CellPool.Desktop, CellPool.Saas)] CellPool pool)
    {
        var at = await StartAsync(pool, Wait(), S("next"), Fix);
        _clock.Shift = TimeSpan.FromDays(60);
        (await SweepAsync()).Should().Be((0, 0));
        (await ExpireParkedAsync(at)).Should().BeFalse("the bridge decides this itself, whoever calls it");

        // A client that comes back after a long sleep gets the same step again, whatever its gateway says about the time.
        var back = await ExpireAsync(at);
        back.Ok.Should().BeTrue($"{back.StatusCode} {back.Error}");
        (back.Value!.BookmarkToken, back.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId).Should().Be((at.BookmarkToken, "wait"));

        var next = await _cell!.NextAsync(back.Value, "wait", Waited("passed"));
        next.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("next");
        // Elsa dates the update by the real clock, so only retention, which dates the end of the wait itself, can tell here.
        (await RetainAsync()).Should().Be(0, "its age counts again from the end of the wait");

        _clock.Shift += TimeSpan.FromDays(3);
        var (deleted, closed) = await SweepAsync();
        (deleted + closed).Should().Be(0, "running runs are never ended or deleted by age");
    }

    private Task<bool> ExpireParkedAsync(InternalCellDirectiveResponse at) => ExpireParkedAsync(at.ElsaInstanceId);

    private async Task<bool> ExpireParkedAsync(string id)
    {
        using var scope = _cell!.Services.CreateScope();
        return await ((ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>())
            .ExpireParkedRunAsync(id, BrainCellParkedRunService.IdleBefore(_clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours), default);
    }

    [Test]
    public async Task With_a_deadline_the_usual_limits_count_from_the_deadline([Values(CellPool.Desktop, CellPool.Saas)] CellPool pool)
    {
        const int days = 10;
        var at = await StartAsync(pool, Wait($"{{\"deadline_minutes\": {days * 24 * 60}}}", Three), S("next"), Fix);
        _clock.Shift = TimeSpan.FromDays(days) - TimeSpan.FromHours(1);
        (await SweepAsync()).Should().Be((0, 0));

        // Just over: the client may be about to say still_running.
        _clock.Shift = TimeSpan.FromDays(days) + TimeSpan.FromHours(BrainCellOptions.DefaultParkedRunHours - 1);
        (await SweepAsync()).Should().Be((0, 0));
        (await ExpireParkedAsync(at)).Should().BeFalse();
        // Sent again, the step keeps its deadline.
        (await ExpireAsync(at)).Value!.BookmarkToken.Should().Be(at.BookmarkToken);

        _clock.Shift = TimeSpan.FromDays(days) + TimeSpan.FromHours(BrainCellOptions.DefaultParkedRunHours + 1);
        (await RetainAsync()).Should().Be(0, "unfinished runs are never deleted by retention");
        (await ExpireParkedAsync(at)).Should().BeFalse("running runs are never ended by age");
    }

    [Test]
    public async Task Retention_leaves_unfinished_wait_run_open_past_deadline()
    {
        await StartAsync(CellPool.Desktop, Wait("""{"deadline_minutes": 14400}""", Three), S("next"), Fix);
        _clock.Shift = TimeSpan.FromDays(10) + TimeSpan.FromHours(BrainCellOptions.DefaultRunRetentionHours - 1);
        (await RetainAsync()).Should().Be(0);
        _clock.Shift += TimeSpan.FromHours(2);
        (await RetainAsync()).Should().Be(0);
    }

    [Test]
    public async Task Retention_leaves_unfinished_run_open_after_persons_card_closes()
    {
        var at = await StartAsync(CellPool.Desktop, Wait("""{"deadline_minutes": 60}""", Three), S("next"), Fix);
        async Task Card(bool open)
        {
            var told = await _cell!.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-1", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                ResumeState = ResumeState.Interrupted, StepWaitsForPerson = open,
            }, default));
            told.Ok.Should().BeTrue($"{told.StatusCode} {told.Error}");
        }
        await Card(true);
        _clock.Shift = TimeSpan.FromHours(BrainCellOptions.DefaultRunMaxAgeHours + 1);
        (await RetainAsync()).Should().Be(0, "the card is open");
        await Card(false);
        (await RetainAsync()).Should().Be(0);
        _clock.Shift += TimeSpan.FromHours(BrainCellOptions.DefaultRunMaxAgeHours + 1);
        (await RetainAsync()).Should().Be(0, "unfinished runs are never deleted by retention");
    }

    [Test]
    public async Task The_ledger_names_the_steps_own_action([Values("push", null)] string? sent)
    {
        var at = await StartAsync(CellPool.Saas, Merge, S("next"));
        await _cell!.NextAsync(at, "merge", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = sent });
        var state = await _cell.ExportStateAsync(at.ElsaInstanceId);
        DesktopEventLedger.ReadEvents(state).Single(e => e.Kind == DesktopRunEventKinds.ActionOutcome).ActionKey.Should().Be("merge_pull_request");
    }

    [Test]
    public async Task The_ledger_names_no_action_for_a_step_without_one()
    {
        var at = await StartAsync(CellPool.Saas, S("look"), Merge);
        await _cell!.NextAsync(at, "look", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, ActionKey = "merge_pull_request" });
        var state = await _cell.ExportStateAsync(at.ElsaInstanceId);
        DesktopEventLedger.ReadEvents(state).Should().NotContain(e => e.ActionKey != null);
    }

    [TestCase("merge", "pr_delivery")]
    [TestCase("wait", "pr_delivery")]
    [TestCase("teardown", "preview_teardown")]
    public async Task A_grandchild_needs_the_capability_too(string call, string capability)
    {
        _cell = await BuildCellAsync(_pool = CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("first"), Sub("run", "sample-grandchild", Plain))),
            SampleSubFlows.File("sample-grandchild", call switch { "merge" => Flow("", Merge), "wait" => Flow("", Wait(), Fix), _ => Flow("", Deploy, Teardown()) }),
        });
        var refused = await TryStartAsync("plan", "calls_and_fill", "data_calls");
        (refused.StatusCode, refused.Error).Should().Be((422, "client_update_required"));
        var started = await TryStartAsync("plan", "calls_and_fill", capability);
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
    }

    [Test]
    public async Task The_same_words_in_a_brief_are_no_wait()
    {
        await StartAsync(CellPool.Saas, S("look", """ "brief": "Say what forge.pr.checks.wait does." """), Merge);
        _clock.Shift = TimeSpan.FromDays(3);
        (await SweepAsync()).Closed.Should().Be(0, "running runs are never ended by age");
    }

    [Test]
    public async Task A_child_that_waits_keeps_its_parents_too()
    {
        _cell = await BuildCellAsync(_pool = CellPool.Desktop, new[]
        {
            SampleSubFlows.File("desktop-triage", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", Wait(), S("next"), Fix), NoInputs),
        }, _clock);
        var parent = await _cell.NextAsync((await TryStartAsync("desktop-triage", "calls_and_fill", "pr_delivery")).Value!, "first",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        child.Step.StageId.Should().Be("wait");

        _clock.Shift = TimeSpan.FromDays(60);
        (await SweepAsync()).Should().Be((0, 0));
        (await ExpireAsync(parent)).Ok.Should().BeFalse("the child is still waiting");
        (await _cell.ExportStateAsync(child.ElsaInstanceId)).Status.Should().Be(Elsa.Workflows.WorkflowStatus.Running);
    }
}
