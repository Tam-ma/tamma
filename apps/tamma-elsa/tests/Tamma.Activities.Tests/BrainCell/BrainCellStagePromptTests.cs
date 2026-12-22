using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellForEachTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A stage that names a prompt of the prompt store (<c>prompt</c>), engine 13. The step carries its text in parts.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellStagePromptTests
{
    private const string Pair = """{"role":"security","action":"threat-model"}""";
    /// <summary>What the run keeps: no texts.</summary>
    private const string Parts = """{"parts":[{"source":"role","role":"security"},{"source":"action","role":"security","action":"threat-model"},{"source":"step"}]}""";
    private const string Prompt = $""" "brief": "Look at the sample.", "prompt": {Pair} """;

    private static string With(string prompt) => $""" "brief": "Look at the sample.", "prompt": {prompt} """;

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void A_stage_where_an_agent_works_may_name_a_stored_prompt()
    {
        Accepted("", S("a", Prompt));
        Accepted("", S("a", Prompt, "review_vote"));
        Accepted("", S("a", """ "output": {"local": {"notes": {"max_chars": 100}}} """),
            S("b", $$""" "brief": {"fill": "Use {a.notes}"}, "reads_stages": ["a"], "prompt": {{Pair}} """));
        Accepted("", S("list"), Each("each", "list", Prompt));
    }

    [Test]
    public void Only_the_form_of_the_names_is_checked()
    {
        foreach (var name in new[] { "made-up", "threat_model", "9", new string('a', 64) })
            Accepted("", S("a", With($$"""{"role":"{{name}}","action":"{{name}}"}""")));
        foreach (var name in new[] { "", " ", "Security", "a/b", "..", "a.md", "a\\n", new string('a', 65) })
        {
            Refused("prompt.role and prompt.action are", "", S("a", With($$"""{"role":"{{name}}","action":"threat-model"}""")));
            Refused("prompt.role and prompt.action are", "", S("a", With($$"""{"role":"security","action":"{{name}}"}""")));
        }
        Refused("prompt.role and prompt.action are", "", S("a", With("""{"role":null,"action":"threat-model"}""")));
    }

    [Test]
    public void It_has_a_role_and_an_action_and_nothing_else()
    {
        foreach (var prompt in new[]
                 {
                     """{"role":"security"}""", """{"action":"threat-model"}""", "{}", "\"security/threat-model\"", "[]",
                     """{"role":"security","action":"threat-model","variables":{}}""",
                     """{"role":"security","action":"threat-model","Text":"x"}""",
                 })
            Refused("catalog spec JSON is invalid", "", S("a", With(prompt)));
    }

    [Test]
    public void Only_a_stage_with_an_agent_of_its_own_can_have_it()
    {
        foreach (var kind in new[] { "gate", "bookkeeping" })
            Refused("prompt is only allowed on work and review_vote stages", "", S("a", Prompt, kind));
        Refused("prompt cannot be used with sub_flow", "", S("a"), Sub("b", "sample-child", $"\"prompt\": {Pair}, {Plain}"));
    }

    [Test]
    public void The_brief_stays_required()
    {
        Refused("a stage with prompt needs a brief", "", S("a", $"\"prompt\": {Pair}"));
        Refused("a stage with prompt needs a brief", "", S("a", $"\"brief\": \" \", \"prompt\": {Pair}"));
        Accepted("", S("a"));
    }

    [Test]
    public void Only_a_flow_with_a_prompt_needs_engine_13()
    {
        var spec = Flow("", S("a", Prompt));
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(13);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("a"))).Should().Be(1);
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(13);

        var file = SampleSubFlows.File("sample", spec);
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=13", ">=12"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    // ── the step ────────────────────────────────────────────────────────

    private static JsonObject Step(CatalogFlowState s) => JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(s)!)!.AsObject();

    private static JsonObject Names(CatalogFlowState s, string stage)
    {
        var step = Step(s);
        ((string)step["stage_id"]!).Should().Be(stage);
        step["prompt"]!.ToJsonString().Should().Be(Parts);
        return step;
    }

    [Test]
    public void The_step_names_the_prompt_next_to_its_own_brief()
    {
        var step = Names(Begin(null, "", S("a", Prompt)), "a");
        ((string)step["brief"]!).Should().Be("Look at the sample.");
        ((string)step["role"]!).Should().Be("developer", "the prompt's role is not who does the work");
    }

    [Test]
    public void A_retry_and_a_revise_round_name_it_again()
    {
        var s = Begin(null, "", S("a", Prompt + """, "max_retries": 1 """), S("check", Prompt + """, "on_revise_stage": "a" """));
        Names(s, "a");
        s = Fail(s);
        Names(s, "a");
        s = Send(s);
        Names(s, "check");
        s = Send(s, ReceiptStatus.NeedsRevision);
        ((string)Names(s, "a")["brief"]!).Should().Contain("Revision round 1");
    }

    [Test]
    public void A_panel_a_step_per_target_an_undo_and_a_finally_stage_name_it()
    {
        const string more = Prompt + ",";
        var panel = Names(Begin(null, "", S("vote", more + """ "seats": ["tester", "devops"], "pass": "all" """, "review_vote")), "vote");
        panel["seats"]!.AsArray().Should().HaveCount(2);

        var s = Send(Begin(null, "", S("list"), Each("each", "list", Prompt)));
        Names(s, "each")["for_each"].Should().NotBeNull();

        s = Begin(null, "", S("a", """ "on_fail": {"goto": "undo"} """), S("undo", more + """ "only_on_fail": true """), S("last", more + """ "finally": true """));
        s = Fail(s);
        Names(s, "undo");
        Names(Send(s), "last");
    }

    [Test]
    public void A_step_without_it_is_what_it_was()
    {
        string Wire(params string[] stages) => CatalogFlowPolicy.StepJsonFor(Begin(null, "", stages))!;
        Wire(S("a", """ "brief": "Look at the sample." """)).Should().Be(
            """{"stage_id":"a","role":"developer","recommended_tier":"balanced","brief":"Look at the sample.","acceptance_checks":[],"exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","grep","glob"]}],"max_retries":0}""");
        Wire(S("a", """ "seats": ["tester"], "pass": "all" """, "review_vote")).Should().Be(
            """{"stage_id":"a","role":"developer","recommended_tier":"balanced","brief":"a","acceptance_checks":[],"exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","grep","glob"]}],"max_retries":0,"output_schema":"review_vote","review_vote":true,"seats":["tester"],"pass":"all"}""");
        Wire(S("a", """ "action_key": "close" """, "bookkeeping")).Should().Be(
            """{"stage_id":"a","role":"developer","recommended_tier":"fast","brief":"a","acceptance_checks":[],"exact_calls":[{"type":"tracker_action","action":"close"}],"max_retries":0}""");
        CatalogFlowPolicy.StepJsonFor(Send(Begin(null, "", S("list"), Each("each", "list")))).Should().Be(
            """{"stage_id":"each","role":"developer","recommended_tier":"balanced","brief":"each","acceptance_checks":[],"exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","grep","glob"]}],"max_retries":0,"for_each":{"from_stage":"list","max":32,"mode":"sequential","on_error":"stop"}}""");
    }

    // ── the client could not use it ─────────────────────────────────────

    private static CatalogFlowState Unusable(CatalogFlowState s, string reason = "prompt.template_invalid", string? items = null)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Failed, ReasonCode = reason, ExecutedRole = items is null ? null : BrainRole.Developer,
            Items = items is null ? null : JsonSerializer.Deserialize<List<StepReceiptItem>>(items),
        });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
    }

    [Test]
    public void The_step_fails_with_the_reason_and_takes_no_retry()
    {
        const string reason = "prompt.template_invalid";
        const string retries = Prompt + """, "max_retries": 2 """;
        Ended(Unusable(Begin(null, "", S("a", retries), S("b")), reason), DesktopDirectiveKinds.Escalate, reason);
        Ended(Unusable(Send(Begin(null, "", S("list"), Each("each", "list", retries))), reason), DesktopDirectiveKinds.Escalate, reason);

        var asked = Unusable(Begin(null, "", S("a", retries + """, "routes": {"failed": "ask"} """)), reason);
        CatalogFlowPolicy.IsAwaitingApproval(asked).Should().BeTrue("it takes the stage's own failed route");
        Names(Answer(asked, "retry"), "a");
    }

    [TestCase("\"on_fail\": {\"goto\": \"undo\"}")]
    [TestCase("\"routes\": {\"failed\": {\"goto\": \"undo\"}}")]
    public void What_was_done_before_is_undone_and_a_step_that_never_started_is_not(string failed)
    {
        var undo = S("undo", """ "only_on_fail": true, "reads_stages": ["a", "b"] """);
        Ended(Unusable(Begin(null, "", S("a", $"{Prompt}, {failed}"), S("b", failed), undo)), DesktopDirectiveKinds.Escalate, "prompt.template_invalid");

        var s = Unusable(Send(Begin(null, "", S("a", failed), S("b", $"{Prompt}, {failed}"), undo)));
        (s.CurrentStageId, s.FailedStageId, s.FailedReasonCode).Should().Be(("undo", "b", "prompt.template_invalid"));
        Step(s)["reads_stages"]!.ToJsonString().Should().Be("[\"a\"]", "b left nothing to read");
        Ended(Send(s), DesktopDirectiveKinds.Escalate, "failed_and_undone");

        // An earlier attempt of the same stage may have changed something.
        s = Unusable(Fail(Begin(null, "", S("a", $"{Prompt}, {failed}, \"max_retries\": 1"), S("b"), S("undo", """ "only_on_fail": true """))));
        s.CurrentStageId.Should().Be("undo");
    }

    [Test]
    public void The_reason_is_not_believed_once_a_target_was_changed()
    {
        var s = Send(Begin(null, "", S("list"), Each("each", "list", Prompt)));
        Ended(Unusable(s, items: """[{"id":"target-0","status":"succeeded"},{"id":"target-1","status":"failed","reason_code":"failed"}]"""),
            DesktopDirectiveKinds.Escalate, "targets_failed");
    }

    // ── the start (what the catalog lists is in BrainCellWorkflowCatalogTests) ──

    private TestCell? _cell;

    [TearDown]
    public async Task TearDown()
    {
        if (_cell is not null) await _cell.DisposeAsync();
        _cell = null;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(string runId, params string[] capabilities)
    {
        var r = StartRequest("plan", CellPool.Saas);
        r.Capabilities!.AddRange(capabilities);
        return _cell!.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
    }

    private async Task<int> RunsAsync()
    {
        using var scope = _cell!.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Count();
    }

    /// <summary>Three texts, the last of them the brief exactly as sent.</summary>
    private static bool HasTexts(InternalStep step)
        => step.Prompt is { Parts: [{ Text.Length: > 0 }, { Text.Length: > 0 }, var last] } && last.Text == step.Brief;

    private static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));

    [Test]
    public async Task A_client_that_does_not_know_prompts_starts_no_run()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", S("a", Prompt))) });
        NeedsUpdate(await StartAsync("run-1"));
        (await RunsAsync()).Should().Be(0);

        var started = await StartAsync("run-1", "stage_prompts");
        started.Ok.Should().BeTrue(started.Error);
        ((InternalCellDecision.Execute)started.Value!.Decision).Step.Should().Match<InternalStep>(step => HasTexts(step));
        BrainCellWire.Serialize(((InternalCellDecision.Execute)started.Value.Decision).Step.Prompt!).Should().Be(
            """{"parts":[{"source":"role","role":"security","text":"Made-up text of security/_system for {{target}}."},{"source":"action","role":"security","action":"threat-model","text":"Made-up text of security/threat-model for {{target}}."},{"source":"step","text":"Look at the sample."}]}""");
        NeedsUpdate(await StartAsync("run-1"));
        (await RunsAsync()).Should().Be(1);
        var again = (await StartAsync("run-1", "stage_prompts")).Value!;
        HasTexts(((InternalCellDecision.Execute)again.Decision).Step).Should().BeTrue("a start sent again gets the whole step");
    }

    [Test]
    public async Task The_list_of_active_runs_leaves_the_prompt_out_also_of_a_child()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("a", Prompt), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("look", Prompt))),
        });
        async Task<ActiveRunDto> ActiveAsync()
            => (await _cell!.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(CellPool.Saas) }, default))).Value!.Runs.Single();
        static void HasNone(ActiveRunDto run, string stage)
        {
            var step = ((InternalCellDecision.Execute)run.Decision!).Step;
            (step.StageId, step.Brief, step.Prompt).Should().Be((stage, "Look at the sample.", null));
        }

        var at = (await StartAsync("run-1", "stage_prompts")).Value!;
        HasNone(await ActiveAsync(), "a");
        var spawned = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-1", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken!, StepSeq = 1, StageId = "a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
        }, default));
        spawned.Ok.Should().BeTrue(spawned.Error);
        HasNone((await ActiveAsync()).Children!.Single(), "look");
    }

    [Test]
    public async Task A_prompt_two_flows_down_counts_and_reaches_the_client()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-mid", Plain))),
            SampleSubFlows.File("sample-mid", Flow("", S("a", """ "brief": "x" """), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("look", Prompt))),
        });
        NeedsUpdate(await StartAsync("run-1"));
        (await RunsAsync()).Should().Be(0);

        var at = (await StartAsync("run-1", "stage_prompts")).Value!;
        var (id, token) = (at.ElsaInstanceId, at.BookmarkToken);
        foreach (var stage in new[] { "first", "a" })
        {
            var next = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-1", Caller = Caller(CellPool.Saas), ElsaInstanceId = id, BookmarkToken = token!, StepSeq = 1, StageId = stage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            }, default));
            next.Ok.Should().BeTrue(next.Error);
            var child = next.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            (id, token) = (child.ElsaInstanceId, child.BookmarkToken);
            if (stage == "a") HasTexts(child.Step).Should().BeTrue();
        }
    }

    [Test]
    public async Task The_reason_is_only_taken_on_a_failed_step_with_a_prompt()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", S("plain"), S("a", Prompt + """, "max_retries": 2 """))) });
        var at = (await StartAsync("run-1", "stage_prompts")).Value!;
        Task<BrainCellResult<InternalCellDirectiveResponse>> Send(string stage, ReceiptStatus status, string? reason) => _cell!.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-1", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken!, StepSeq = 1, StageId = stage,
            Receipt = new StepReceipt { Status = status, ExecutedRole = BrainRole.Developer, ReasonCode = reason },
        }, default));
        async Task Refuses(string stage, ReceiptStatus status, string reason, string code)
        {
            var res = await Send(stage, status, reason);
            (res.StatusCode, res.Error).Should().Be((400, code));
        }

        await Refuses("plain", ReceiptStatus.Failed, "prompt.template_invalid", "unexpected_reason_code");
        at = (await Send("plain", ReceiptStatus.Succeeded, null)).Value!;
        await Refuses("a", ReceiptStatus.Succeeded, "prompt.template_invalid", "unexpected_reason_code");
        foreach (var other in new[] { "prompt_template_invalid", "prompt.not_found" }) await Refuses("a", ReceiptStatus.Failed, other, "invalid_reason_code");

        var end = await Send("a", ReceiptStatus.Failed, "prompt.template_invalid");
        end.Ok.Should().BeTrue(end.Error);
        end.Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        BrainCellWire.Serialize<InternalCellDecision>(end.Value.Decision).Should().Contain("\"prompt.template_invalid\"");
    }

    [Test]
    public async Task A_flow_without_a_prompt_asks_nothing_new()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", S("a"))) });
        (await StartAsync("run-1")).Ok.Should().BeTrue();
    }

    [Test]
    public async Task The_last_part_is_the_brief_as_sent_in_a_retry_a_revise_round_and_a_step_per_target()
    {
        var briefs = await BriefsAsync(
            new[] { S("a", Prompt + """, "max_retries": 1 """), S("check", Prompt + """, "on_revise_stage": "a" """), S("list", Prompt), Each("each", "list", Prompt) },
            ("a", ReceiptStatus.Failed), ("a", ReceiptStatus.Succeeded), ("check", ReceiptStatus.NeedsRevision), ("a", ReceiptStatus.Succeeded),
            ("check", ReceiptStatus.Succeeded), ("list", ReceiptStatus.Succeeded), ("each", null));
        briefs[3].Should().Contain("Revision round 1");
    }

    [Test]
    public async Task With_a_template_the_last_part_is_the_unfilled_brief()
    {
        var filled = $$""" "brief": {"fill": "Use {a.notes}"}, "reads_stages": ["a"], "prompt": {{Pair}} """;
        var briefs = await BriefsAsync(
            new[]
            {
                S("a", Prompt + """, "output": {"local": {"notes": {"max_chars": 100}}} """),
                S("b", filled + """, "max_retries": 1 """), S("vote", filled + """, "seats": ["tester", "devops"], "pass": "all" """, "review_vote"),
            },
            ("a", ReceiptStatus.Succeeded), ("b", ReceiptStatus.Failed), ("b", ReceiptStatus.Succeeded), ("vote", null));
        briefs.Should().Equal("Look at the sample.", "b", "b", "vote");
    }

    /// <summary>The briefs of a run through the bridge. Each step's last part must be its brief.</summary>
    private async Task<List<string>> BriefsAsync(string[] stages, params (string Stage, ReceiptStatus? Reply)[] path)
    {
        Accepted("", stages);
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", stages)) });
        var res = await StartAsync("run-1", "stage_prompts", "calls_and_fill", "seats", "for_each");
        var briefs = new List<string>();
        foreach (var (stage, reply) in path)
        {
            res.Ok.Should().BeTrue(res.Error);
            var at = res.Value!;
            var step = ((InternalCellDecision.Execute)at.Decision).Step;
            step.StageId.Should().Be(stage);
            HasTexts(step).Should().BeTrue(stage);
            briefs.Add(step.Brief);
            if (reply is { } status)
                res = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-1", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken!, StepSeq = 1, StageId = stage,
                    Receipt = new StepReceipt { Status = status, ExecutedRole = BrainRole.Developer },
                }, default));
        }
        return briefs;
    }
}
