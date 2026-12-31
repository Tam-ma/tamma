using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A flow that runs another flow, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellSubFlowBridgeTests
{
    private const CellPool Pool = CellPool.Saas;
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    // ── flows ───────────────────────────────────────────────────────────

    private const string Outcomes = """ "outcomes": {"found": "complete", "missing": "escalate"} """;

    /// <summary>One step whose result picks each way a child can end; <c>wait</c> pauses for a person.</summary>
    private static BrainFlowFile Child(string id = "sample-child") => SampleSubFlows.File(id, Flow(Outcomes, S("look", """
        "result": ["found", "missing", "plain", "gave_up", "stopped", "wait"],
        "routes": { "found": {"end": "found"}, "missing": {"end": "missing"}, "plain": "complete", "gave_up": "escalate", "stopped": "halt",
                    "wait": {"ask": {"choices": {"yes": {"end": "found"}, "no": "halt"}}}, "failed": "escalate" }
        """)), Contract);

    private const string Routes = """
        "routes": { "found": {"goto": "after"}, "missing": {"goto": "other"}, "completed": {"goto": "after"}, "escalated": {"goto": "gave"}, "halted": {"goto": "stop"} }
        """;

    /// <summary>Each stage after the child stands for one route, so the next step tells which was taken.</summary>
    private static BrainFlowFile Parent() => SampleSubFlows.File("plan", Flow("",
        S("first"), Sub("run", "sample-child", Routes, inputs: """{"target": "docs"}""", more: """, "reads_stages": ["first"] """),
        S("after", """ "reads_stages": ["run"], "routes": {"pass": "complete"} """), S("other", """ "routes": {"pass": "complete"} """),
        S("gave", """ "routes": {"pass": "complete"} """), S("stop")));

    // ── calls ───────────────────────────────────────────────────────────

    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(Pool, flows);

    private async Task<InternalCellDirectiveResponse> StartAsync(string flow = "plan", string? runId = null)
    {
        var res = await TryStartAsync(flow, runId);
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    /// <summary>Starts a run and takes it past its small step <c>first</c>, to the child; <paramref name="crash"/> happens there.</summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(string flow, string? runId, Func<Task>? crash = null)
    {
        var r = StartRequest(flow, Pool);
        var started = await BridgeAsync(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, WorkflowId = flow, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
        if (started.Value is not { Decision: InternalCellDecision.Execute { Step.StageId: "first" } } first) return started;
        return await BridgeAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, ElsaInstanceId = first.ElsaInstanceId, BookmarkToken = first.BookmarkToken,
            StepSeq = 1, StageId = "first", Receipt = Step(),
        }, default), crash);
    }

    private async Task<BrainCellResult<T>> BridgeAsync<T>(Func<ElsaBrainCellBridgeService, Task<BrainCellResult<T>>> call, Func<Task>? crash = null)
    {
        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.BeforeFanOutResumeForTesting = crash;
        return await call(bridge);
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(
        InternalCellDirectiveResponse at, string waitId, string choice, AnsweredBy? by)
        => BridgeAsync(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = waitId, Choice = choice, AnsweredBy = by,
        }, default));

    private async Task SetPropertyAsync(string instanceId, string key, string value)
    {
        using var scope = _cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        instance.WorkflowState.Properties[key] = value;
        await store.SaveAsync(instance);
    }

    private static StepReceipt Step(string? result = null, ReceiptStatus status = ReceiptStatus.Succeeded)
        => new() { Status = status, ExecutedRole = BrainRole.Developer, Result = result };

    private static SpawnSubWorkflowsBody Spawned(InternalCellDirectiveResponse at)
        => at.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;

    private static InternalCellDirectiveResponse ChildOf(InternalCellDirectiveResponse parent) => At(Spawned(parent).Children.Single());

    /// <summary>Where a child stands, in the shape the helpers take.</summary>
    private static InternalCellDirectiveResponse At(InternalChildSpawn c) => new()
    {
        ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x",
        Decision = new InternalCellDecision.Execute(c.Step),
    };

    private static InternalCaller Other(string tenant = "tenant-d15", string seat = "seat-d15")
        => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = Pool };

    private Task<BrainCellResult<InternalCellDirectiveResponse>> JoinAsync(InternalCellDirectiveResponse parent, string childId,
        ChildOutcome outcome, StepReceipt? receipt = null, InternalCaller? caller = null, string? token = null, string stage = "run")
        => BridgeAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = caller ?? Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = token ?? parent.BookmarkToken,
            StepSeq = 2, StageId = stage, Receipt = receipt ?? new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = childId, Outcome = outcome } },
        }, default));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(string id, InternalCaller? caller = null)
        => BridgeAsync(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = caller ?? Caller(Pool), ElsaInstanceId = id }, default));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> ResumeAsync(InternalCellDirectiveResponse at, bool expired = false)
        => BridgeAsync(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            ResumeState = ResumeState.Interrupted, Expired = expired,
        }, default));

    private async Task<ActiveRunDto> ActiveAsync(string rootId)
        => (await BridgeAsync(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool) }, default))).Value!.Runs.Single(r => r.ElsaInstanceId == rootId);

    private static string StageOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId;

    private async Task<List<WorkflowInstance>> InstancesAsync()
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).ToList();
    }

    private async Task<int> LiveAsync() => (await InstancesAsync()).Count(i => i.Status == WorkflowStatus.Running);

    // ── a run with a child ──────────────────────────────────────────────

    [Test]
    public async Task A_child_runs_and_the_parent_goes_on_with_its_result()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();

        var body = Spawned(parent);
        (body.StageId, body.AwaitAll).Should().Be(("run", true));
        var child = body.Children.Single();
        (child.WorkflowId, child.Role, child.Step.StageId).Should().Be(("sample-child", BrainRole.Developer, "look"));
        child.Inputs.Should().Equal(new Dictionary<string, string> { ["target"] = "docs" });
        child.ReadsStages.Should().Equal("first");
        body.ChildStates!.Single().Should().BeEquivalentTo(new { ChildRunId = child.ElsaInstanceId, State = ChildRunState.Running });

        var childState = await _cell.ExportStateAsync(child.ElsaInstanceId);
        foreach (var owned in new[] { ElsaBrainCellBridgeService.PropTenant, ElsaBrainCellBridgeService.PropSeat, ElsaBrainCellBridgeService.PropPool })
            ElsaBrainCellBridgeService.PropString(childState, owned).Should().Be(ElsaBrainCellBridgeService.PropString(await _cell.ExportStateAsync(parent.ElsaInstanceId), owned));

        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed)).Error.Should().Be("child_not_finished");
        (await _cell.NextAsync(At(child), "look", Step("found"))).Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var after = (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed)).Value!;
        StageOf(after).Should().Be("after");
        after.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.ReadsStages.Should().Equal("run");
        (await _cell.NextAsync(after, "after", Step())).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [TestCase("found", ChildOutcome.Completed, "after")]
    [TestCase("plain", ChildOutcome.Completed, "after")]
    [TestCase("missing", ChildOutcome.Escalated, "other")]
    [TestCase("gave_up", ChildOutcome.Escalated, "gave")]
    [TestCase("stopped", ChildOutcome.Halted, "stop")]
    public async Task The_cells_own_record_picks_the_route(string result, ChildOutcome claimed, string stage)
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        var child = ChildOf(parent);
        await _cell.NextAsync(child, "look", Step(result));

        var wrong = claimed == ChildOutcome.Completed ? ChildOutcome.Halted : ChildOutcome.Completed;
        (await JoinAsync(parent, child.ElsaInstanceId, wrong)).Error.Should().Be("child_outcome_mismatch");
        // What the client says in its own receipt never picks the route.
        StageOf((await JoinAsync(parent, child.ElsaInstanceId, claimed, new StepReceipt { Status = ReceiptStatus.Succeeded, Result = "missing" })).Value!)
            .Should().Be(stage);
    }

    [Test]
    public async Task A_completed_child_the_client_could_not_use_is_not_completed()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        await _cell.NextAsync(ChildOf(parent), "look", Step("found"));
        StageOf((await JoinAsync(parent, ChildOf(parent).ElsaInstanceId, ChildOutcome.Completed, new StepReceipt { Status = ReceiptStatus.Failed })).Value!)
            .Should().Be("gave");
    }

    /// <summary>Endings that must never pass for completed.</summary>
    private static IEnumerable<TestCaseData> NotCompleted()
    {
        const string undo = """ "only_on_fail": true """;
        yield return new TestCaseData(new[] { S("look"), Gate("ok") }, "decline", ReceiptStatus.Succeeded, "gave").SetName("{m}(not_delivered)");
        yield return new TestCaseData(new[] { S("look", """ "on_fail": {"goto": "u"} """), S("u", undo) }, "undo", ReceiptStatus.Succeeded, "gave").SetName("{m}(failed_and_undone)");
        yield return new TestCaseData(new[] { S("look", """ "on_fail": {"goto": "u"} """), S("u", undo) }, "undo", ReceiptStatus.Failed, "gave").SetName("{m}(undo_failed)");
        yield return new TestCaseData(new[] { S("look"), S("b") }, "cancel", ReceiptStatus.Succeeded, "stop").SetName("{m}(cancelled)");
        yield return new TestCaseData(new[] { S("look"), S("b") }, "expire", ReceiptStatus.Succeeded, "stop").SetName("{m}(expired)");
    }

    [TestCaseSource(nameof(NotCompleted))]
    public async Task A_child_that_ended_another_way_is_never_completed(string[] stages, string how, ReceiptStatus second, string stage)
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", """
            "routes": { "completed": {"goto": "after"}, "escalated": {"goto": "gave"}, "halted": {"goto": "stop"} }
            """), S("after"), S("gave"), S("stop"))), SampleSubFlows.File("sample-child", Flow("", stages)));
        var parent = await StartAsync();
        var child = ChildOf(parent);
        switch (how)
        {
            case "decline":
                var gate = await _cell.NextAsync(child, "look", Step());
                await _cell.RespondAsync(gate, ((InternalCellDecision.AwaitHuman)gate.Decision).Wait.WaitId, "decline");
                break;
            case "undo":
                await _cell.NextAsync(await _cell.NextAsync(child, "look", Step(status: ReceiptStatus.Failed)), "u", Step(status: second));
                break;
            case "cancel":
                (await CancelAsync(child.ElsaInstanceId)).Ok.Should().BeTrue();
                break;
            case "expire":
                (await ResumeAsync(child, expired: true)).Ok.Should().BeTrue();
                break;
        }
        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed)).Error.Should().Be("child_outcome_mismatch");
        StageOf((await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Halted)).Value!).Should().Be(stage);
    }

    // ── results that do not belong here ─────────────────────────────────

    [Test]
    public async Task Only_this_parents_child_is_accepted_from_its_owner_and_once()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        var child = ChildOf(parent);
        var otherParent = await StartAsync();
        await _cell.NextAsync(child, "look", Step("found"));
        await _cell.NextAsync(ChildOf(otherParent), "look", Step("found"));

        (await JoinAsync(parent, "made-up", ChildOutcome.Completed)).Error.Should().Be("fan_in_mismatch");
        (await JoinAsync(parent, ChildOf(otherParent).ElsaInstanceId, ChildOutcome.Completed)).Error.Should().Be("fan_in_mismatch");
        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed, caller: Other(tenant: "tenant-x"))).StatusCode.Should().Be(404);
        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed, caller: Other(seat: "seat-x"))).StatusCode.Should().Be(404);
        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed, stage: "after")).Error.Should().Be("stage_mismatch");

        var after = (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed)).Value!;
        (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed)).Error.Should().Be("stale_bookmark", "a repeat changes nothing");
        (await JoinAsync(after, child.ElsaInstanceId, ChildOutcome.Completed, stage: "after")).Error.Should().Be("children_only_at_fan_in", "a late one neither");
        StageOf((await ResumeAsync(after)).Value!).Should().Be("after");
    }

    [Test]
    public async Task Only_the_owner_can_drive_or_cancel_a_child()
    {
        await CellAsync(Parent(), Child());
        var child = ChildOf(await StartAsync());
        foreach (var caller in new[] { Other(tenant: "tenant-x"), Other(seat: "seat-x") })
        {
            (await BridgeAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run", Caller = caller, ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "look", Receipt = Step("found"),
            }, default))).StatusCode.Should().Be(404);
            (await CancelAsync(child.ElsaInstanceId, caller)).StatusCode.Should().Be(404);
            (await BridgeAsync(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = caller, ElsaInstanceId = child.ElsaInstanceId }, default)))
                .StatusCode.Should().Be(404);
        }
    }

    [Test]
    public async Task No_text_from_a_childs_client_reaches_the_cell()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        var waiting = await _cell.NextAsync(ChildOf(parent), "look", new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = "wait", Notes = "PRIVATE_NOTE",
        });
        var wait = ((InternalCellDecision.AwaitHuman)waiting.Decision).Wait;
        // The child is not one of the registered jobs, and its waits still follow the catalog rules.
        (await BridgeAsync(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = waiting.ElsaInstanceId, BookmarkToken = waiting.BookmarkToken,
            WaitId = wait.WaitId, Choice = "yes", AnsweredBy = AnsweredBy.Auto,
        }, default))).Error.Should().Be("approval_requires_user");
        await _cell.RespondAsync(waiting, wait.WaitId, "yes", "PRIVATE_ANSWER");
        await JoinAsync(parent, waiting.ElsaInstanceId, ChildOutcome.Completed, new StepReceipt { Status = ReceiptStatus.Succeeded, Notes = "PRIVATE_JOIN" });

        foreach (var instance in await InstancesAsync())
            JsonSerializer.Serialize(instance.WorkflowState).Should().NotContain("PRIVATE_").And.NotContain("Private summary");
    }

    /// <summary>A success whose fixed words say otherwise moves a catalog flow on as little as any other.</summary>
    [TestCase("step.failed", false)]
    [TestCase("tracker_action.denied", false)]
    [TestCase("project_probe.unsupported", false)]
    [TestCase("skipped", false)]
    [TestCase("git_action.no_remote; cancelled", false)]
    [TestCase("tracker_action.a_new_word", false)]
    [TestCase("git_action.no_remote", true)]
    [TestCase("git_action.merged_locally_no_pr; hash_missing", true)]
    [TestCase("It is in step.failed form.", true)]
    public async Task A_success_that_its_own_words_deny_is_none(string notes, bool goesOn)
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), S("look"), S("after"))));
        var next = await _cell.NextAsync(await StartAsync(), "look", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Notes = notes });
        var stage = (next.Decision as InternalCellDecision.Execute)?.Step.StageId;
        if (goesOn) stage.Should().Be("after");
        else stage.Should().NotBe("after");
        foreach (var instance in await InstancesAsync())
            JsonSerializer.Serialize(instance.WorkflowState).Should().NotContain(notes);
    }

    /// <summary>The same for the receipt that brings a child's result to its parent. How the child itself ended still comes from the cell.</summary>
    [TestCase("found", ChildOutcome.Completed, "step.failed", "gave")]
    [TestCase("found", ChildOutcome.Completed, "sub_flow.a_new_word", "gave")]
    [TestCase("found", ChildOutcome.Completed, "git_action.no_remote", "after")]
    [TestCase("missing", ChildOutcome.Escalated, "step.failed", "other")]
    [TestCase("stopped", ChildOutcome.Halted, "step.failed", "stop")]
    public async Task A_join_that_its_own_words_deny_is_none(string result, ChildOutcome ended, string notes, string stage)
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        await _cell.NextAsync(ChildOf(parent), "look", Step(result));
        StageOf((await JoinAsync(parent, ChildOf(parent).ElsaInstanceId, ended, new StepReceipt { Status = ReceiptStatus.Succeeded, Notes = notes })).Value!)
            .Should().Be(stage);
    }

    // Results the parent has routes for: one goes on, one is a question, one is the person's stop.
    private const string Endings = """ "outcomes": {"done": "complete", "not_available": "complete", "stopped_by_person": "complete", "no": "complete"} """;
    private const string EndingsContract = """
        { "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done", "not_available", "stopped_by_person", "no"] } ] }
        """;

    private static BrainFlowFile ChildWithEndings() => SampleSubFlows.File("sample-child", Flow(Endings, S("look", """
        "result": ["done", "not_available", "stopped_by_person", "no", "wait"],
        "routes": { "done": {"end": "done"}, "not_available": {"end": "not_available"}, "stopped_by_person": {"end": "stopped_by_person"}, "no": {"end": "no"}, "failed": "escalate",
                    "wait": {"ask": {"choices": {"on": {"end": "done"}, "stop": {"end": "stopped_by_person"}, "no": {"end": "no"}}}} }
        """)), EndingsContract);

    private static BrainFlowFile ParentOfEndings(string stopped, string no = "\"halt\"") => SampleSubFlows.File("plan",
        Flow(""" "outcomes": {"needs_person": "escalate", "over": "complete"} """,
            S("first"), Sub("run", "sample-child", $$"""
                "routes": { "done": {"goto": "after"}, "not_available": {"ask": {"choices": {"on": {"goto": "after"} } } }, "stopped_by_person": {{stopped}},
                            "no": {{no}}, "completed": "next", "escalated": {"ask": {"answers": "orchestrator"} }, "halted": "halt" }
                """), S("after")));

    private static readonly string?[] Joins = { null, "step.failed", "sub_flow.a_new_word", "sent as failed" };

    private static StepReceipt Join(string? how) => how == "sent as failed"
        ? new() { Status = ReceiptStatus.Failed }
        : new() { Status = ReceiptStatus.Succeeded, Result = "done", Notes = how };

    /// <summary>Takes a run to where its child ended with <paramref name="result"/>, by a person's choice or by its step, and joins it.</summary>
    private async Task<InternalCellDirectiveResponse> EndedAsync(BrainFlowFile parentFlow, string result, bool byPerson, string? how)
    {
        await CellAsync(parentFlow, ChildWithEndings());
        var parent = await StartAsync();
        var child = ChildOf(parent);
        if (byPerson)
        {
            var waiting = await _cell.NextAsync(child, "look", Step("wait"));
            var choice = result switch { "done" => "on", "no" => "no", _ => "stop" };
            (await AnswerAsync(waiting, ((InternalCellDecision.AwaitHuman)waiting.Decision).Wait.WaitId, choice, AnsweredBy.User)).Ok.Should().BeTrue();
        }
        else await _cell.NextAsync(child, "look", Step(result));
        return (await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Completed, Join(how))).Value!;
    }

    /// <summary>The person ended the child: the run takes the same end whatever the receipt says that brings it.</summary>
    [Test]
    public async Task A_persons_stop_in_a_child_ends_the_run_whatever_the_receipt_says(
        [ValueSource(nameof(Joins))] string? how, [Values("""{"end": "needs_person"}""", """{"end": "over"}""", "\"halt\"", "\"escalate\"")] string route)
    {
        var r = await EndedAsync(ParentOfEndings(route), "stopped_by_person", byPerson: true, how);
        if (route.Contains("over")) r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        else if (route.Contains("halt")) r.Decision.Should().BeOfType<InternalCellDecision.Halt>();
        else r.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    /// <summary>The same for any other choice of theirs that ends the run.</summary>
    [Test]
    public async Task A_persons_no_in_a_child_ends_the_run_whatever_the_receipt_says(
        [ValueSource(nameof(Joins))] string? how, [Values("\"halt\"", "\"escalate\"", """{"end": "needs_person"}""")] string route)
    {
        var r = await EndedAsync(ParentOfEndings("\"halt\"", no: route), "no", byPerson: true, how);
        if (route.Contains("halt")) r.Decision.Should().BeOfType<InternalCellDecision.Halt>();
        else r.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    /// <summary>A choice of theirs that would complete the run or go on is a good result: it needs the receipt, and without it they are asked.</summary>
    [TestCase("""{"end": "over"}""")]
    [TestCase("""{"goto": "after"}""")]
    public async Task A_persons_choice_that_goes_on_is_asked_again_when_the_receipt_does_not_count(string route)
    {
        var r = await EndedAsync(ParentOfEndings("\"halt\"", no: route), "no", byPerson: true, "step.failed");
        r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.Options.Should().NotContain(o => o.Orchestrator == true);
    }

    [Test]
    public async Task A_result_that_is_a_question_is_asked_whatever_the_receipt_says([ValueSource(nameof(Joins))] string? how)
    {
        var r = await EndedAsync(ParentOfEndings("\"halt\""), "not_available", byPerson: false, how);
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Options.Select(o => o.Id).Should().Contain("on");
        (await AnswerAsync(r, wait.WaitId, "on", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        StageOf((await AnswerAsync(r, wait.WaitId, "on", AnsweredBy.User)).Value!).Should().Be("after");
    }

    /// <summary>The same for a child that names no outcome.</summary>
    [Test]
    public async Task A_child_without_a_named_outcome_is_asked_about_whatever_the_receipt_says([ValueSource(nameof(Joins))] string? how)
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", """
            "routes": { "completed": {"ask": {"choices": {"on": {"goto": "after"} } } }, "escalated": {"goto": "other"}, "halted": "halt" }
            """), S("after"), S("other"))), Leaf());
        var parent = await StartAsync();
        await _cell.NextAsync(ChildOf(parent), "look", Step());
        var r = (await JoinAsync(parent, ChildOf(parent).ElsaInstanceId, ChildOutcome.Completed, Join(how))).Value!;
        r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.Options.Select(o => o.Id).Should().Contain("on");
    }

    /// <summary>A good result, and a stop that only a step reported, need a receipt that counts. A person who had answered in the child is asked themselves.</summary>
    [TestCase("done", false, true)]
    [TestCase("done", true, false)]
    [TestCase("stopped_by_person", false, true)]
    [TestCase("no", false, true)]
    public async Task Any_other_result_is_not_used_when_the_receipt_does_not_count(string result, bool byPerson, bool orchestratorMayAnswer)
    {
        foreach (var how in Joins.Skip(1))
        {
            if (_cell is not null) await _cell.DisposeAsync();
            var r = await EndedAsync(ParentOfEndings("""{"end": "over"}"""), result, byPerson, how);
            var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>($"the receipt was {how}").Subject.Wait;
            wait.Options.Select(o => o.Id).Should().NotContain("on");
            wait.Options.Any(o => o.Orchestrator == true).Should().Be(orchestratorMayAnswer);
        }
    }

    /// <summary>
    /// Whether a receipt counts is worked out once. What is read of the receipt as it was sent is here, each with its reason; all
    /// else takes the one that was worked out.
    /// </summary>
    [Test]
    public void The_receipt_as_it_was_sent_is_read_only_where_its_form_is_checked()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        var code = System.IO.File.ReadAllLines(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell", "BrainCellBridgeService.cs"));
        var reads = new List<(string Method, int Count)>();
        var method = string.Empty;
        foreach (var line in code)
        {
            if (System.Text.RegularExpressions.Regex.Match(line, @"^    (?:public|private|internal) [^=;]*?(\w+)\(") is { Success: true } m) method = m.Groups[1].Value;
            var n = System.Text.RegularExpressions.Regex.Matches(line, @"\brequest\s*[!?]?\.\s*Receipt\b").Count;
            if (n > 0) reads.Add((method, n));
        }
        reads.GroupBy(r => r.Method).ToDictionary(g => g.Key, g => g.Sum(r => r.Count)).Should().BeEquivalentTo(new Dictionary<string, int>
        {
            // The checks of values, before the run is even loaded.
            ["NextStepAsync"] = 1,
            // Hands it once to the checks of its form, and once to the rule.
            ["TryBuildNextStepInputAsync"] = 2,
            // Another call that moves no run: the checks of values, and once to the same rule.
            ["EvaluateAsync"] = 4,
        });
        // The checks of its form return an error or nothing, so nothing of the receipt can come out of them.
        code.Should().ContainSingle(l => l.Contains("SentReceiptError(") && l.TrimStart().StartsWith("private (int Status, string Code)? "));
    }

    // ── waiting for a person ────────────────────────────────────────────

    [Test]
    public async Task The_parent_shows_that_a_child_waits_for_a_person()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync();
        var child = ChildOf(parent);
        (await ActiveAsync(parent.ElsaInstanceId)).ChildStates!.Single().State.Should().Be(ChildRunState.Running);

        var waiting = await _cell.NextAsync(child, "look", Step("wait"));
        var active = await ActiveAsync(parent.ElsaInstanceId);
        active.WaitingFor.Should().Be("children");
        active.ChildStates!.Single().Should().BeEquivalentTo(new { ChildRunId = child.ElsaInstanceId, State = ChildRunState.WaitingForPerson });
        active.Children!.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        BrainCellWire.Serialize(active).Should().Contain("\"state\":\"waiting_for_person\"");

        // Asking again for where the parent is says the same.
        var again = Spawned((await ResumeAsync(parent)).Value!);
        again.ChildStates!.Single().State.Should().Be(ChildRunState.WaitingForPerson);
        again.Children.Should().BeEmpty("no child is at a step");

        await _cell.RespondAsync(waiting, ((InternalCellDecision.AwaitHuman)waiting.Decision).Wait.WaitId, "no");
        StageOf((await JoinAsync(parent, child.ElsaInstanceId, ChildOutcome.Halted)).Value!).Should().Be("stop");
    }

    [Test]
    public async Task An_approval_in_a_child_needs_an_explicit_person()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok"), S("after"))));
        var waiting = await _cell.NextAsync(ChildOf(await StartAsync()), "look", Step());
        var waitId = ((InternalCellDecision.AwaitHuman)waiting.Decision).Wait.WaitId;

        foreach (var by in new AnsweredBy?[] { null, AnsweredBy.Auto })
        {
            var refused = await AnswerAsync(waiting, waitId, "approve", by);
            (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"), $"answered_by was {by?.ToString() ?? "missing"}");
        }
        var approved = await AnswerAsync(waiting, waitId, "approve", AnsweredBy.User);
        approved.Ok.Should().BeTrue(approved.Error);
        StageOf(approved.Value!).Should().Be("after");
    }

    [Test]
    public async Task Starting_again_a_run_that_needs_a_newer_cell_leaves_it_untouched()
    {
        await CellAsync(Parent(), Child());
        var parent = await StartAsync(runId: "run-newer");
        await SetPropertyAsync(parent.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, "99");

        var again = await TryStartAsync("plan", "run-newer");
        (again.StatusCode, again.Error, again.RequiredEngine).Should().Be((409, "needs_newer_cell", 99));

        await SetPropertyAsync(parent.ElsaInstanceId, ElsaBrainCellBridgeService.PropRequiresEngine, BrainEngine.ApiVersion.ToString());
        var resumed = await TryStartAsync("plan", "run-newer");
        resumed.Ok.Should().BeTrue(resumed.Error);
        ChildOf(resumed.Value!).ElsaInstanceId.Should().Be(ChildOf(parent).ElsaInstanceId, "the same child, not a second one");
    }

    // ── a run that has ended is still its owner's only ──────────────────

    [TestCase("finished")]
    [TestCase("cancelled")]
    [TestCase("cancelled child")]
    public async Task A_run_that_has_ended_is_unknown_to_everybody_but_its_owner(string kind)
    {
        InternalCellDirectiveResponse at;
        if (kind == "cancelled child")
        {
            await CellAsync(Parent(), Child());
            var parent = await StartAsync();
            at = ChildOf(parent);
            (await CancelAsync(parent.ElsaInstanceId)).Ok.Should().BeTrue();
        }
        else
        {
            await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), S("last"))));
            at = await StartAsync();
            if (kind == "finished") (await _cell.NextAsync(at, "last", Step())).Decision.Should().BeOfType<InternalCellDecision.Complete>();
            else (await CancelAsync(at.ElsaInstanceId)).Ok.Should().BeTrue();
        }
        (await LiveAsync()).Should().Be(0);

        foreach (var caller in new[] { Other(seat: "seat-other"), Other(tenant: "tenant-other") })
            await UnknownAsync(caller, $"{caller.TenantId}/{caller.SeatId} does not own it");
        foreach (var resume in new[] { true, false })
            (await AskAsync(Caller(Pool), resume)).StatusCode.Should().NotBe(404, "its owner may ask");

        // The same tenant and seat, but the run belongs to another pool than this cell's.
        await SetPropertyAsync(at.ElsaInstanceId, ElsaBrainCellBridgeService.PropPool, CellPool.Desktop.ToWire());
        await UnknownAsync(Caller(Pool), "it is another pool's");

        async Task UnknownAsync(InternalCaller caller, string because)
        {
            foreach (var resume in new[] { true, false })
            {
                var res = await AskAsync(caller, resume);
                (res.StatusCode, res.Error).Should().Be((404, "unknown_instance"), because);
                res.Value.Should().BeNull();
            }
        }

        Task<BrainCellResult<InternalCellDirectiveResponse>> AskAsync(InternalCaller caller, bool resume)
            => BridgeAsync(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = caller, ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                ResumeState = resume ? ResumeState.Interrupted : null,
                WaitId = resume ? null : "wait-1", Choice = resume ? null : "approve", AnsweredBy = resume ? null : AnsweredBy.User,
            }, default));
    }

    // ── three levels ────────────────────────────────────────────────────

    /// <summary>plan → sample-mid → sample-child.</summary>
    private async Task<(InternalCellDirectiveResponse Root, InternalCellDirectiveResponse Mid, InternalCellDirectiveResponse Leaf)> ThreeLevelsAsync()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-mid"), S("after"))),
            SampleSubFlows.File("sample-mid", Flow("", S("first"), Sub("deep", "sample-child"), S("last"))), Leaf());
        var root = await StartAsync();
        var mid = await _cell.NextAsync(ChildOf(root), "first", Step());
        return (root, mid, ChildOf(mid));
    }

    [Test]
    public async Task A_child_can_start_a_child()
    {
        var (root, mid, leaf) = await ThreeLevelsAsync();
        (await ActiveAsync(root.ElsaInstanceId)).Children!.Single().Children!.Single().ElsaInstanceId.Should().Be(leaf.ElsaInstanceId);

        await _cell.NextAsync(leaf, "look", Step());
        (await JoinAsync(root, leaf.ElsaInstanceId, ChildOutcome.Completed)).Error.Should().Be("fan_in_mismatch", "a grandchild belongs to its own parent");
        var last = (await JoinAsync(mid, leaf.ElsaInstanceId, ChildOutcome.Completed, stage: "deep")).Value!;
        await _cell.NextAsync(last, "last", Step());
        StageOf((await JoinAsync(root, mid.ElsaInstanceId, ChildOutcome.Completed)).Value!).Should().Be("after");
    }

    [Test]
    public async Task Cancelling_the_root_cancels_every_level()
    {
        var (root, mid, leaf) = await ThreeLevelsAsync();
        (await CancelAsync(root.ElsaInstanceId)).Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>();
        (await LiveAsync()).Should().Be(0);
        (await BridgeAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = leaf.ElsaInstanceId, BookmarkToken = leaf.BookmarkToken, StepSeq = 1, StageId = "look", Receipt = Step(),
        }, default))).Error.Should().Be("instance_finished");

        // Each says so when its client asks, as often as it asks.
        foreach (var at in new[] { leaf, leaf, mid, root })
        {
            var ended = (await ResumeAsync(at)).Value!;
            ended.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            ended.EndedByCell.Should().BeTrue();
        }
    }

    [Test]
    public async Task An_answer_that_comes_after_a_cancel_hears_about_the_cancel()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Gate("ok"))));
        var at = await StartAsync();
        var wait = at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (await CancelAsync(at.ElsaInstanceId)).Value!.EndedByCell.Should().BeTrue();
        var late = (await AnswerAsync(at, wait.WaitId, "approve", AnsweredBy.User)).Value!;
        late.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        late.EndedByCell.Should().BeTrue();
    }

    [Test]
    public async Task A_run_that_a_receipt_ended_says_how_on_a_resume_and_not_that_the_cell_ended_it()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), S("mid"), S("last"))));
        var at = await StartAsync();
        // An earlier wait ran out of time, and the run went on.
        await SetPropertyAsync(at.ElsaInstanceId, DesktopStepMailbox.RanOutProperty, "true");
        var last = await _cell.NextAsync(at, "mid", Step());
        last.EndedByCell.Should().BeNull();
        var done = await _cell.NextAsync(last, "last", Step());
        BrainCellWire.Serialize(done).Should().NotContain("ended_by_cell");

        var resumed = (await ResumeAsync(last)).Value!;
        resumed.Should().BeEquivalentTo(done);
        resumed.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task When_the_root_expires_every_level_ends()
    {
        var (root, _, _) = await ThreeLevelsAsync();
        (await ResumeAsync(root, expired: true)).Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.RunExpired);
        (await LiveAsync()).Should().Be(0);
    }

    [Test]
    public async Task The_deadline_for_forgotten_runs_ends_every_level()
    {
        var (root, _, _) = await ThreeLevelsAsync();
        using (var scope = _cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(root.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default)).Should().BeTrue();
        }
        (await LiveAsync()).Should().Be(0);
        var ended = (await ResumeAsync(root)).Value!;
        ended.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.RunExpired);
        ended.EndedByCell.Should().BeTrue();
    }

    [Test]
    public async Task A_question_two_levels_down_shows_at_the_top_and_keeps_the_run_open()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("first"), Sub("deep", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok"))));
        var root = await StartAsync();
        var mid = await _cell.NextAsync(ChildOf(root), "first", Step());
        await _cell.NextAsync(ChildOf(mid), "look", Step());

        (await ActiveAsync(root.ElsaInstanceId)).ChildStates!.Single().Should()
            .BeEquivalentTo(new { ChildRunId = mid.ElsaInstanceId, State = ChildRunState.WaitingForPerson });
        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        (await bridge.ExpireParkedRunAsync(root.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default)).Should().BeFalse();
        (await LiveAsync()).Should().Be(3);
    }

    // ── a crash between the spawn and the saved parent ──────────────────

    private static Task Crash() => throw new InvalidOperationException("the cell went down");

    [Test]
    public async Task A_crash_after_the_child_started_neither_loses_it_nor_starts_another()
    {
        await CellAsync(Parent(), Child());
        (await TryStartAsync("plan", "run-crash", Crash)).Error.Should().Be("fan_out_failed");
        var before = (await InstancesAsync()).Single(i => i.ParentWorkflowInstanceId is not null);
        before.Status.Should().Be(WorkflowStatus.Running, "the client may already have been told about it");

        var parent = await StartAsync(runId: "run-crash");
        ChildOf(parent).ElsaInstanceId.Should().Be(before.Id);
        ChildOf(await StartAsync(runId: "run-crash")).Should().BeEquivalentTo(ChildOf(parent), "a start sent again says the same");
        (await InstancesAsync()).Should().HaveCount(2);

        await _cell.NextAsync(ChildOf(parent), "look", Step("found"));
        StageOf((await JoinAsync(parent, before.Id, ChildOutcome.Completed)).Value!).Should().Be("after");
    }

    [Test]
    public async Task A_run_left_between_the_two_is_listed_and_can_be_picked_up_or_closed()
    {
        await CellAsync(Parent(), Child());
        await TryStartAsync("plan", "run-crash", Crash);
        var root = (await InstancesAsync()).Single(i => i.ParentWorkflowInstanceId is null);
        var active = await ActiveAsync(root.Id);
        active.WaitingFor.Should().Be("children");
        InternalCellDirectiveResponse at = new()
        {
            ElsaInstanceId = root.Id, BookmarkToken = active.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.NotDelivered(),
        };
        Spawned((await ResumeAsync(at)).Value!).Children.Should().ContainSingle();

        await TryStartAsync("plan", "run-crash-2", Crash);
        var second = (await InstancesAsync()).Single(i => i.ParentWorkflowInstanceId is null && i.Id != root.Id);
        at = new()
        {
            ElsaInstanceId = second.Id, BookmarkToken = (await ActiveAsync(second.Id)).BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.NotDelivered(),
        };
        (await ResumeAsync(at, expired: true)).Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.RunExpired);
        (await InstancesAsync()).Where(i => i.Id == second.Id || i.ParentWorkflowInstanceId == second.Id).Should().OnlyContain(i => i.Status == WorkflowStatus.Finished);
    }

    [Test]
    public async Task A_child_that_never_got_to_a_step_is_started_afresh_under_the_same_id()
    {
        await CellAsync(Parent(), Child());
        await TryStartAsync("plan", "run-crash", Crash);
        var half = (await InstancesAsync()).Single(i => i.ParentWorkflowInstanceId is not null);
        half.WorkflowState.Properties.Remove(DesktopStepMailbox.DirectiveProperty);
        using (var scope = _cell.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(half);

        var child = ChildOf(await StartAsync(runId: "run-crash"));
        child.ElsaInstanceId.Should().Be(half.Id);
        (await _cell.NextAsync(child, "look", Step("found"))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_crash_after_the_wait_was_claimed_is_repaired_too()
    {
        await CellAsync(Parent(), Child());
        await TryStartAsync("plan", "run-crash", Crash);
        var root = (await InstancesAsync()).Single(i => i.ParentWorkflowInstanceId is null);
        using (var scope = _cell.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().DeleteAsync(new BookmarkFilter { WorkflowInstanceId = root.Id });
        ChildOf(await StartAsync(runId: "run-crash")).Should().NotBeNull();
        (await InstancesAsync()).Should().HaveCount(2);
    }

    // ── versions ────────────────────────────────────────────────────────

    [Test]
    public async Task Flows_that_cannot_be_started_together_are_refused_at_load()
    {
        await CellAsync(Leaf());
        await FluentActions.Awaiting(() => BuildCellAsync(Pool, new[] { Parent() })).Should().ThrowAsync<InvalidOperationException>().WithMessage("*plan@1.0.0*");
    }
}
