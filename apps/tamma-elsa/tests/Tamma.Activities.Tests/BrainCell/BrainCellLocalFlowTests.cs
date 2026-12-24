using System.Text.Json.Nodes;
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

/// <summary>Running a small shared flow that lives in the client (<c>local_flow.run</c>), engine 19.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellLocalFlowTests
{
    private const string Bare = """{"flow": "run.worktrees.prepare"}""";
    private const string Named = """{"flow": "run.worktrees.prepare", "repository": {"fill": "{pick.repo}"}}""";
    private const string Reads = """ "reads_stages": ["pick"] """;
    private const string Each = Plain + """, "for_each": {"from_stage": "list", "max": 8} """;
    private static readonly string Pick = S("pick", """ "output": {"local": {"repo": {"max_chars": 100}}} """);

    private static string Entry(string? parameters) => $"\"type\": \"tracker_action\", \"key\": \"local_flow.run\"{(parameters is null ? "" : $", \"params\": {parameters}")}";
    private static string Prepare(string? parameters = Bare, string fields = "") => Call("prepare", Entry(parameters), fields);

    // ── the call ────────────────────────────────────────────────────────

    [TestCase(Bare, "", """{"type":"tracker_action","action":"local_flow.run","params":{"flow":"run.worktrees.prepare"}}""")]
    [TestCase(Named, Reads, """{"type":"tracker_action","action":"local_flow.run","params":{"flow":"run.worktrees.prepare","repository":{"fill":"{pick.repo}"}}}""")]
    public void The_client_gets_the_flow_and_its_params(string parameters, string fields, string wire)
    {
        Accepted("", Pick, Prepare(parameters, fields));
        var step = CatalogFlowPolicy.StepFor(Send(Begin(null, "", Pick, Prepare(parameters, fields))));
        BrainCellWire.Serialize(step.ExactCalls.Single()).Should().Be(wire);
    }

    [TestCase(null)]
    [TestCase("""{"repository": {"fill": "{pick.repo}"}}""")]
    [TestCase("""{"flow": "run.other"}""")]
    [TestCase("""{"flow": 1}""")]
    [TestCase("""{"flow": null}""")]
    [TestCase("""{"flow": {"fill": "{pick.repo}"}}""")]
    public void The_flow_is_one_of_the_catalog(string? parameters) => Refused("param 'flow' of local_flow.run is one of", "", Pick, Prepare(parameters, Reads));

    [TestCase("\"repo-1\"")]
    [TestCase("12")]
    [TestCase("null")]
    [TestCase("""{"fill": "{input.repo}"}""")]
    [TestCase("""{"fill": "org/{pick.repo}"}""")]
    [TestCase("""{"from": "pick.repo"}""")]
    public void A_repository_is_only_ever_what_an_earlier_stage_handed_back(string repository)
        => Refused("param 'repository' of run.worktrees.prepare is", """ "inputs": {"repo": ["a", "b"]} """, Pick,
            Prepare($"{{\"flow\": \"run.worktrees.prepare\", \"repository\": {repository}}}", Reads));

    [Test]
    public void Anything_else_is_refused()
    {
        Refused("run.worktrees.prepare has no param", "", Prepare("""{"flow": "run.worktrees.prepare", "path": "x"}"""));
        Refused("not in reads_stages", "", Pick, Prepare(Named));
        Refused("takes a field of output.local", "", S("pick", """ "output": {"report": {"repo": {"enum": ["a", "b"]}}} """), Prepare(Named, Reads));
        Refused("cannot be in after", "", After("a", $"{{{Entry(Bare)}}}"));
        Refused("for_each is only allowed on a work stage", "", S("list"), Prepare(fields: """ "for_each": {"from_stage": "list"} """));
    }

    [Test]
    public void A_later_stage_can_use_what_it_handed_back()
    {
        const string local = """ "output": {"local": {"branch": {"max_chars": 200}, "checkout_id": {"max_chars": 100}}} """;
        Accepted("", Prepare(fields: local), S("work", """ "reads_stages": ["prepare"], "brief": {"fill": "Work on {prepare.branch}."} """));
        Refused("does not hand back 'path'", "", Prepare(fields: """ "output": {"local": {"path": {"max_chars": 100}}} """));
        Refused("does not hand back 'sections'", "", Prepare(fields: """ "output": {"local": {"sections": ["branch"]}} """));
        Refused("output has only local", "", Prepare(fields: """ "output": {"report": {"ok": {"bool": true}}} """));
        foreach (var caps in new[] { """{"max_items": 1}""", """{"max_items": 1, "max_chars": 200}""" })
            Refused("'branch' has only max_chars", "", Prepare(fields: $$""" "output": {"local": {"branch": {{caps}} } } """));
    }

    [Test]
    public void The_stage_that_picks_the_repository_cannot_be_skipped()
        => Refused("reads_stages 'pick' can be skipped on the way here", "", S("ask", """ "result": ["one", "none"], "routes": {"one": "next", "none": {"goto": "prepare"}} """),
            Pick, Prepare(Named, Reads));

    [Test]
    public void It_changes_nothing_so_it_may_be_tried_again()
    {
        var at = Begin(null, "", Prepare(fields: """ "max_retries": 1 """), S("work"));
        CatalogFlowPolicy.StepFor(at).MaxRetries.Should().Be(1);
        Send(at, action: ActionOutcome.Done, role: null).CurrentStageId.Should().Be("work");
        var again = Send(at, ReceiptStatus.Failed, role: null);
        again.CurrentStageId.Should().Be("prepare");
        Ended(Send(again, ReceiptStatus.Failed, role: null), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Send(at, ReceiptStatus.Failed, action: ActionOutcome.Denied, role: null), DesktopDirectiveKinds.Escalate, "blocked");
        Ended(Send(again, role: null), DesktopDirectiveKinds.Escalate, "missing_action_done");
        SampleSubFlows.File("plan", Flow("", Pick, Prepare(Named, Reads))).Should().Match<BrainFlowFile>(f => !new BrainFlowFacts(f).DeliversChanges);
    }

    // ── left out, the repository is the target's ────────────────────────

    private static IReadOnlyList<BrainFlowProblem> ProblemsOf(BrainFlowFile file) => BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems;

    [Test]
    public void A_flow_that_no_other_can_start_must_name_the_repository()
    {
        ProblemsOf(SampleSubFlows.File("plan", Flow("", Prepare()))).Should().ContainSingle(p => p.Detail.Contains("stage 'prepare' leaves out 'repository'"));
        ProblemsOf(SampleSubFlows.File("plan", Flow("", Pick, Prepare(Named, Reads)))).Should().BeEmpty();
        ProblemsOf(SampleSubFlows.File("sample-child", Flow("", Prepare()))).Should().BeEmpty("another flow may start it for a target");
    }

    [Test]
    public void A_caller_without_targets_cannot_start_a_flow_that_leaves_it_out()
    {
        var child = SampleSubFlows.File("sample-child", Flow("", Prepare(), S("work")));
        IReadOnlyList<BrainFlowSubflows.RefusedFlow> Check(BrainFlowFile start, params string[] caller)
            => BrainFlowSubflows.Check(SampleSubFlows.WithEngines(new[] { SampleSubFlows.File("plan", Flow("", caller)), start })).Refused;

        Check(child, S("list"), Sub("parts", "sample-child", Each)).Should().BeEmpty();
        Check(child, S("list"), Sub("run", "sample-child", Plain)).Should().ContainSingle()
            .Which.Problems.Should().ContainSingle(p => p.Detail.Contains("stage 'prepare' leaves out 'repository'"));
        Check(SampleSubFlows.File("sample-child", Flow("", Pick, Prepare(Named, Reads))), S("list"), Sub("run", "sample-child", Plain)).Should().BeEmpty();
        Check(child, S("list"), Sub("parts", "sample-child", Each), Sub("run", "sample-child", Plain)).Should().ContainSingle("a second stage has no targets")
            .Which.Problems.Should().ContainSingle(p => p.Detail.Contains("stage 'prepare' leaves out 'repository'"));
    }

    // ── versions and the activity catalog ───────────────────────────────

    [Test]
    public void Only_a_flow_with_this_call_needs_engine_19()
    {
        var spec = Flow("", Pick, Prepare(Named, Reads));
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(19);
        IReadOnlyList<BrainFlowProblem> ProblemsAt(int engine) => ProblemsOf(SampleSubFlows.File("sample", spec, change: d => d["requires"]!["engine"] = $">={engine}"));
        ProblemsAt(19).Should().BeEmpty();
        ProblemsAt(18).Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
        CatalogFlowPolicy.RequiredEngine(Flow("", Git("a", "merge_pull_request"))).Should().Be(18);
    }

    [Test]
    public void The_catalog_lists_each_flow_with_its_params_and_results()
    {
        var key = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())["calls"]!.AsArray()
            .Single(c => c!["type"]!.GetValue<string>() == "tracker_action")!["keys"]!.AsArray().Single(k => k!["key"]!.GetValue<string>() == "local_flow.run")!;
        key.ToJsonString().Should().Be(
            """{"key":"local_flow.run","since_engine":19,"changes_something":false,"delivers":false,"params":{"flow":{"type":"text","required":true,"fill":false,"values":["run.worktrees.prepare"]}},"flows":[{"flow":"run.worktrees.prepare","since_engine":19,"capability":"local_flows","params":{"repository":{"type":"text","required":false,"fill":true,"fill_only":true,"from_target":true,"max_chars":100}},"result":{"branch":{"type":"text","required":true},"checkout_id":{"type":"text","required":true},"repository":{"type":"text","required":true}}}]}""");
        foreach (var flow in key["flows"]!.AsArray()) flow!["params"]!.AsObject().ContainsKey("flow").Should().BeFalse("that name is the flow itself");
        key["flows"]!.AsArray().Select(f => f!["capability"]!.GetValue<string>()).Should().OnlyHaveUniqueItems("an older client must not get a flow it does not have");
    }

    [Test]
    public void The_readme_examples_are_valid_flows()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!System.IO.File.Exists(Path.Combine(dir!.FullName, "flows", "brain", "README.md"))) dir = dir.Parent;
        var section = System.IO.File.ReadAllText(Path.Combine(dir.FullName, "flows", "brain", "README.md")).Split("## Running a shared flow of the client")[1].Split("\n## ")[0];
        var specs = section.Split("```json").Skip(1).Select(s => s.Split("```")[0]).ToList();
        specs.Should().HaveCount(2);
        foreach (var spec in specs) CatalogFlowPolicy.ValidateSpec(spec).Should().BeEmpty();
        specs.Select(CatalogFlowPolicy.RequiredEngine).Should().Equal(11, 19);
        BrainFlowSubflows.Check(SampleSubFlows.WithEngines(new[] { SampleSubFlows.File("plan", specs[0]), SampleSubFlows.File("sample-repository", specs[1]) })).Refused.Should().BeEmpty();
    }

    // ── on the real runtime ─────────────────────────────────────────────

    private const CellPool Pool = CellPool.Saas;
    private TestCell? _cell;

    [TearDown]
    public async Task TearDown()
    {
        if (_cell is not null) await _cell.DisposeAsync();
        _cell = null;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(params string[] capabilities)
    {
        var r = StartRequest("plan", Pool);
        return _cell!.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-1", Caller = r.Caller, WorkflowId = "plan", Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities!.Concat(capabilities).ToList(), RunContext = r.RunContext,
        }, default));
    }

    [Test]
    public async Task A_client_without_local_flows_starts_no_run_that_needs_it([Values] bool inChild)
    {
        _cell = await BuildCellAsync(Pool, inChild
            ? new[] { SampleSubFlows.File("plan", Flow("", S("list"), Sub("parts", "sample-child", Each))), SampleSubFlows.File("sample-child", Flow("", Prepare())) }
            : new[] { SampleSubFlows.File("plan", Flow("", Pick, Prepare(Named, Reads))) });

        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        NeedsUpdate(await TryStartAsync("calls_and_fill", "for_each_flows", "data_calls", "pr_delivery", "preview_teardown"));
        var started = await TryStartAsync("calls_and_fill", "for_each_flows", "local_flows");
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}: data_calls is not needed");
        NeedsUpdate(await TryStartAsync("calls_and_fill", "for_each_flows", "data_calls"));
    }

    [Test]
    public async Task A_grandchild_needs_the_capability_too()
    {
        _cell = await BuildCellAsync(Pool, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("list"), Sub("parts", "sample-grandchild", Each))),
            SampleSubFlows.File("sample-grandchild", Flow("", Prepare())),
        });
        var refused = await TryStartAsync("calls_and_fill", "for_each_flows", "data_calls");
        (refused.StatusCode, refused.Error).Should().Be((422, "client_update_required"));
        var started = await TryStartAsync("calls_and_fill", "for_each_flows", "local_flows");
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
    }

    [Test]
    public async Task Every_child_prepares_its_own_checkout_first()
    {
        _cell = await BuildCellAsync(Pool, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("list"), Sub("parts", "sample-child", Plain + """, "for_each": {"from_stage": "list", "max": 8, "mode": "parallel"} """))),
            SampleSubFlows.File("sample-child", Flow("", Prepare(), S("work"))),
        });
        var spawned = await _cell.NextAsync((await TryStartAsync("calls_and_fill", "for_each_flows", "local_flows")).Value!, "list",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 });
        var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Select(c => c.Target).Should().Equal("target-0", "target-1");
        foreach (var child in children)
        {
            BrainCellWire.Serialize(child.Step.ExactCalls.Single()).Should().Be("""{"type":"tracker_action","action":"local_flow.run","params":{"flow":"run.worktrees.prepare"}}""");
            var next = await _cell.NextAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step),
            }, "prepare", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });
            next.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("work");
        }
    }
}
