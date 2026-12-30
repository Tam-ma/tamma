using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellEachChildTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>One child flow per target, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellEachChildBridgeTests
{
    private const CellPool Pool = CellPool.Saas;
    private const string Parallel = """ "max": 8, "mode": "parallel" """;
    private TestCell _cell = null!;
    private BrainCellEngine10BridgeTests.EventApi _api = null!;

    [SetUp]
    public void SetUp() => _api = new();

    [TearDown]
    public async Task TearDown()
    {
        if (_cell is not null) await _cell.DisposeAsync();
        _api.Dispose();
    }

    // ── flows and calls ─────────────────────────────────────────────────

    /// <summary>One step whose result picks how the child ends; <c>wait</c> pauses for a person.</summary>
    private static BrainFlowFile Child(string? contract = NoInputs) => SampleSubFlows.File("sample-child", Flow("", S("look", """
        "result": ["fine", "gave_up", "stopped", "wait"],
        "routes": { "fine": "complete", "gave_up": "escalate", "stopped": "halt", "wait": {"ask": {"choices": {"yes": "complete", "no": "halt"}}} }
        """)), contract);

    private static BrainFlowFile Plan(params string[] stages) => SampleSubFlows.File("plan", Flow("", stages.Prepend(S("list")).ToArray()));
    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(Pool, flows, eventApi: _api);

    private async Task<BrainCellResult<T>> BridgeAsync<T>(Func<ElsaBrainCellBridgeService, Task<BrainCellResult<T>>> call, Func<Task>? crash = null)
    {
        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.BeforeFanOutResumeForTesting = crash;
        return await call(bridge);
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(string runId = "run", bool declare = true, string[]? also = null)
    {
        var r = StartRequest("plan", Pool);
        if (declare) r.Capabilities!.Add("for_each_flows");
        r.Capabilities!.AddRange(also ?? Array.Empty<string>());
        return BridgeAsync(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = r.Caller, WorkflowId = "plan", Issue = r.Issue, ProtocolVersion = r.ProtocolVersion, Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(
        InternalCellDirectiveResponse at, string stage, StepReceipt receipt, List<InternalChildResult>? children = null, Func<Task>? crash = null)
        => BridgeAsync(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = stage,
            Receipt = receipt, Children = children,
        }, default), crash);

    private static StepReceipt Done(string? result = null, int? targets = null)
        => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = result, Targets = targets };

    /// <summary>A run that waits for the first children.</summary>
    private async Task<InternalCellDirectiveResponse> SpawnedAsync(int targets, string[]? also = null)
    {
        var started = await TryStartAsync(also: also);
        started.Ok.Should().BeTrue($"start failed: {started.StatusCode} {started.Error}");
        var res = await SendAsync(started.Value!, "list", Done(targets: targets));
        res.Ok.Should().BeTrue($"listing failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static SpawnSubWorkflowsBody Body(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
    private static string[] TargetsOf(InternalCellDirectiveResponse at) => Body(at).Children.Select(c => c.Target!).ToArray();

    private static InternalCellDirectiveResponse At(InternalChildSpawn c) => new()
    {
        ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step),
    };

    private async Task EndChildrenAsync(InternalCellDirectiveResponse parent, params string[] results)
    {
        foreach (var (child, result) in Body(parent).Children.Zip(results)) await _cell.NextAsync(At(child), "look", Done(result));
    }

    /// <summary>Reports every child of the answer: <c>ok</c>, <c>conflict</c>, <c>escalated</c>, <c>halted</c>, <c>none</c> to leave it out.</summary>
    private Task<BrainCellResult<InternalCellDirectiveResponse>> JoinAsync(InternalCellDirectiveResponse parent, string[] reported, ReceiptStatus? status = null, string[]? outcomes = null, string? notes = null)
    {
        var children = Body(parent).Children;
        return SendAsync(parent, "parts", new StepReceipt
        {
            Status = status ?? (reported.All(r => r == "ok") ? ReceiptStatus.Succeeded : ReceiptStatus.Failed),
            Notes = notes,
            Items = children.Zip(reported).Where(c => c.Second != "none").Select(c => new StepReceiptItem
            {
                Id = c.First.Target, Status = c.Second switch { "ok" => "succeeded", "halted" or "cancelled" => "unknown", _ => "failed" },
                ReasonCode = c.Second switch { "ok" => null, "halted" => "interrupted", "cancelled" => "cancelled", "conflict" => "merge_conflict", _ => "failed" },
            }).ToList(),
        }, children.Zip(outcomes ?? reported).Select(c => new InternalChildResult
        {
            ElsaInstanceId = c.First.ElsaInstanceId,
            Outcome = c.Second switch { "ok" or "conflict" or "none" => ChildOutcome.Completed, "escalated" => ChildOutcome.Escalated, _ => ChildOutcome.Halted },
        }).ToList());
    }

    private async Task<InternalCellDirectiveResponse> JoinedAsync(InternalCellDirectiveResponse parent, params string[] reported)
    {
        var res = await JoinAsync(parent, reported);
        res.Ok.Should().BeTrue($"fan-in failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private const string Halts = """ "routes": {"completed": "next", "escalated": "halt", "halted": "halt"} """;

    /// <summary>One child ends as told: <c>person</c> stops it, or it reports a result of its own.</summary>
    private async Task EndAsync(InternalChildSpawn child, string how)
    {
        var at = await _cell.NextAsync(At(child), "look", Done(how == "person" ? "wait" : how));
        if (how == "person") await _cell.RespondAsync(at, WaitOf(at).WaitId, "no");
    }

    private static string CodeOf(InternalCellDirectiveResponse at)
        => JsonSerializer.Serialize(at.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code, BrainCellWire.Options).Trim('"');

    // The client's own words for it never count.
    [TestCase("cancelled", "person", "fine")]
    [TestCase("cancelled", "person", "person")]
    [TestCase("policy_violation", "person", "stopped")]
    [TestCase("policy_violation", "person", "gave_up")]
    [TestCase("policy_violation", "stopped", "fine")]
    public async Task The_stage_is_cancelled_only_when_nothing_but_a_person_stopped_its_children(string code, string first, string second)
    {
        await CellAsync(Plan(EachChild(fields: Halts, each: Parallel), S("after")), Child());
        var at = await SpawnedAsync(2);
        await EndAsync(Body(at).Children[0], first);
        await EndAsync(Body(at).Children[1], second);
        static string Said(string how) => how switch { "fine" => "ok", "gave_up" => "escalated", "stopped" => "cancelled", _ => "halted" };
        CodeOf(await JoinedAsync(at, Said(first), Said(second))).Should().Be(code);
    }

    [TestCase("cancelled", "person", "fine")]
    [TestCase("policy_violation", "person", "stopped")]
    [TestCase("policy_violation", "stopped", "person")]
    public async Task One_child_after_the_other_counts_the_same(string code, string first, string second)
    {
        await CellAsync(Plan(EachChild(fields: Halts, each: """ "max": 8, "on_error": "continue" """), S("after")), Child());
        var at = await SpawnedAsync(2);
        await EndAsync(Body(at).Children.Single(), first);
        at = await JoinedAsync(at, "halted");
        await EndAsync(Body(at).Children.Single(), second);
        CodeOf(await JoinedAsync(at, second == "fine" ? "ok" : "halted")).Should().Be(code);
    }

    private static void Is(BrainCellResult<InternalCellDirectiveResponse> res, int status, string code) => (res.StatusCode, res.Error).Should().Be((status, code));
    private static string StageOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId;
    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private async Task<List<WorkflowInstance>> ChildrenAsync(string parentId)
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Where(i => i.ParentWorkflowInstanceId == parentId).ToList();
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> ResumeAsync(InternalCellDirectiveResponse at, bool expired = false)
        => BridgeAsync(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = expired,
        }, default));

    // ── the start ───────────────────────────────────────────────────────

    [Test]
    public async Task A_client_that_does_not_know_it_starts_no_run()
    {
        await CellAsync(Plan(EachChild()), Child());
        Is(await TryStartAsync(declare: false, also: new[] { "for_each" }), 422, "client_update_required");
        (await ChildrenAsync("")).Should().BeEmpty();
        using (var scope = _cell.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Should().BeEmpty();
        (await TryStartAsync()).Ok.Should().BeTrue();
        Is(await TryStartAsync(declare: false), 422, "client_update_required");
    }

    [Test]
    public async Task Use_in_a_child_flow_counts_too()
    {
        await CellAsync(Plan(Sub("run", "sample-mid")), SampleSubFlows.File("sample-mid", Flow("", S("list"), EachChild())), Child());
        Is(await TryStartAsync(declare: false), 422, "client_update_required");
        (await TryStartAsync()).Ok.Should().BeTrue();
    }

    // ── the wire ────────────────────────────────────────────────────────

    [Test]
    public async Task The_answer_has_a_child_per_target_and_no_names()
    {
        const string takes = """
            { "inputs": [ {"name": "index", "meaning": "Which part.", "required": true}, {"name": "count", "meaning": "How many.", "required": false}, {"name": "tone", "meaning": "How.", "required": true} ],
              "outputs": [ {"name": "status", "meaning": "How it ended.", "codes": ["done"]} ] }
            """;
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks + """, "output": {"local": {"notes": {"max_items": 5}}} """, inputs: """{"tone": "plain"}"""),
            S("after", """ "reads_stages": ["parts"] """)), Child(takes));
        var start = (await TryStartAsync()).Value!;
        start.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.CountTargets.Should().BeTrue();
        var parent = (await SendAsync(start, "list", Done(targets: 3))).Value!;

        var body = Body(parent);
        TargetsOf(parent).Should().Equal("target-0", "target-1", "target-2");
        body.Children.Select(c => c.ElsaInstanceId).Should().OnlyHaveUniqueItems();
        body.Children[1].Inputs.Should().BeEquivalentTo(new Dictionary<string, string> { ["tone"] = "plain", ["index"] = "1", ["count"] = "3" });
        body.ChildStates!.Select(s => s.Target).Should().Equal("target-0", "target-1", "target-2");
        var json = JsonSerializer.SerializeToNode(body, BrainCellWire.Options)!;
        json["for_each"]!.ToJsonString().Should().Be("""{"from_stage":"list","max":8,"mode":"parallel","on_error":"stop"}""");
        json["output"]!.ToJsonString().Should().Be("""{"local":{"notes":{"max_items":5}}}""");

        await EndChildrenAsync(parent, "fine", "fine", "fine");
        var after = await JoinedAsync(parent, "ok", "ok", "ok");
        after.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.ReadsStages.Should().Equal("parts");
        var state = await _cell.ExportStateAsync(parent.ElsaInstanceId);
        foreach (var child in await ChildrenAsync(parent.ElsaInstanceId))
            foreach (var owned in new[] { ElsaBrainCellBridgeService.PropTenant, ElsaBrainCellBridgeService.PropSeat, ElsaBrainCellBridgeService.PropPool })
                ElsaBrainCellBridgeService.PropString(child.WorkflowState, owned).Should().Be(ElsaBrainCellBridgeService.PropString(state, owned));
    }

    [Test]
    public async Task One_child_without_for_each_answers_as_before()
    {
        await CellAsync(Plan(Sub("run", "sample-child", Asks)), Child());
        var parent = (await SendAsync((await TryStartAsync(declare: false)).Value!, "list", Done())).Value!;
        var json = BrainCellWire.Serialize(Body(parent));
        foreach (var field in new[] { "\"for_each\"", "\"output\"", "\"target\"", "\"count_targets\"", "\"inputs\"" }) json.Should().NotContain(field);
        // Same id rule as before, so a child that a crash cut off is found again.
        Is(await SendAsync(parent, "run", new StepReceipt { Status = ReceiptStatus.Succeeded, Items = new() }), 400, "unexpected_items");
    }

    [Test]
    public async Task The_number_of_targets_is_checked()
    {
        await CellAsync(Plan(EachChild(fields: Asks)), Child());
        var start = (await TryStartAsync()).Value!;
        Is(await SendAsync(start, "list", Done(targets: -1)), 400, "invalid_targets");
        var parent = (await SendAsync(start, "list", Done(targets: 1))).Value!;
        Is(await SendAsync(At(Body(parent).Children[0]), "look", Done("fine", targets: 1)), 400, "unexpected_targets");
    }

    [Test]
    public async Task A_child_may_make_the_list()
    {
        const string lists = """
            { "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] }, { "name": "parts", "meaning": "What it found." } ] }
            """;
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("first"), Sub("list", "sample-lister"), EachChild(each: Parallel))),
            SampleSubFlows.File("sample-lister", Flow("", S("find")), lists), Child());
        var spawn = (await SendAsync((await TryStartAsync()).Value!, "first", Done())).Value!;
        Body(spawn).CountTargets.Should().BeTrue();
        await _cell.NextAsync(At(Body(spawn).Children.Single()), "find", Done());
        var children = new List<InternalChildResult> { new() { ElsaInstanceId = Body(spawn).Children[0].ElsaInstanceId, Outcome = ChildOutcome.Completed } };
        var parts = await SendAsync(spawn, "list", new StepReceipt { Status = ReceiptStatus.Succeeded, Targets = 2 }, children);
        TargetsOf(parts.Value!).Should().Equal("target-0", "target-1");
    }

    // ── the end of the children ─────────────────────────────────────────

    [Test]
    public async Task The_cells_own_record_decides()
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks)), Child());
        var parent = await SpawnedAsync(3);
        Is(await JoinAsync(parent, new[] { "ok", "ok", "ok" }), 409, "child_not_finished");
        await EndChildrenAsync(parent, "fine", "gave_up", "stopped");
        var real = new[] { "ok", "escalated", "halted" };

        // Never the other way round, and nothing but a merge conflict against a completed child.
        Is(await JoinAsync(parent, new[] { "ok", "ok", "halted" }, outcomes: real), 409, "child_outcome_mismatch");
        Is(await JoinAsync(parent, new[] { "ok", "conflict", "halted" }, outcomes: real), 409, "child_outcome_mismatch");
        Is(await JoinAsync(parent, new[] { "escalated", "escalated", "halted" }, outcomes: real), 409, "child_outcome_mismatch");
        Is(await JoinAsync(parent, real, outcomes: new[] { "ok", "ok", "halted" }), 409, "child_outcome_mismatch");
        // Every child of the answer, each once.
        Is(await JoinAsync(parent, new[] { "ok", "none", "halted" }, outcomes: real), 400, "invalid_items");
        Is(await SendAsync(parent, "parts", new StepReceipt { Status = ReceiptStatus.Succeeded },
            Body(parent).Children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList()), 400, "invalid_items");

        WaitOf(await JoinedAsync(parent, real)).ReasonCode.Should().Be("child_escalated");
        Is(await JoinAsync(parent, real), 409, "awaiting_human");
    }

    [Test]
    public async Task A_receipt_that_failed_with_nothing_but_successes_is_refused()
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks)), Child());
        var parent = await SpawnedAsync(1);
        await EndChildrenAsync(parent, "fine");
        Is(await JoinAsync(parent, new[] { "ok" }, ReceiptStatus.Failed), 400, "invalid_items");
    }

    /// <summary>A success whose fixed words say otherwise joins nothing: the stage failed as a whole, and no part is called a failed one.</summary>
    [TestCase("step.failed", false)]
    [TestCase("sub_flow.a_new_word", false)]
    [TestCase("git_action.no_remote", true)]
    public async Task A_join_that_its_own_words_deny_is_none(string notes, bool goesOn)
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks), S("after")), Child());
        var parent = await SpawnedAsync(2);
        await EndChildrenAsync(parent, "fine", "fine");
        var joined = await JoinAsync(parent, new[] { "ok", "ok" }, notes: notes);
        joined.Ok.Should().BeTrue($"{joined.StatusCode} {joined.Error}");
        if (goesOn)
        {
            StageOf(joined.Value!).Should().Be("after");
            return;
        }
        WaitOf(joined.Value!).ReasonCode.Should().Be("child_escalated");
        var state = JsonSerializer.Serialize(await _cell.ExportStateAsync(parent.ElsaInstanceId));
        state.Should().NotContain(notes).And.NotContain("merge_conflict");

        // Nothing was brought together, so a person who starts the stage again starts these flows again.
        var again = await _cell.RespondAsync(joined.Value!, WaitOf(joined.Value!).WaitId, "retry");
        TargetsOf(again).Should().Equal("target-0", "target-1");
        await EndChildrenAsync(again, "fine", "fine");
        StageOf(await JoinedAsync(again, "ok", "ok")).Should().Be("after");
    }

    /// <summary>One after the other, no further flow is started after it, also where a failed part would not stop them. What was joined before stays.</summary>
    [TestCase("ok", "fine")]
    [TestCase("escalated", "gave_up")]
    public async Task After_a_join_that_its_own_words_deny_no_further_flow_starts(string reported, string ended)
    {
        await CellAsync(Plan(EachChild(each: """ "max": 8, "on_error": "continue" """, fields: Asks), S("after")), Child());
        var at = await SpawnedAsync(3);
        await EndChildrenAsync(at, "fine");
        at = await JoinedAsync(at, "ok");
        await EndChildrenAsync(at, ended);
        var joined = await JoinAsync(at, new[] { reported }, ReceiptStatus.Succeeded, notes: "step.failed");
        joined.Ok.Should().BeTrue($"{joined.StatusCode} {joined.Error}");
        WaitOf(joined.Value!).ReasonCode.Should().Be("child_escalated");
        (await ChildrenAsync(at.ElsaInstanceId)).Should().HaveCount(2);
        TargetsOf(await _cell.RespondAsync(joined.Value!, WaitOf(joined.Value!).WaitId, "retry")).Should().Equal("target-1");
    }

    /// <summary>A flow that a person stopped stays stopped, whatever the words beside it.</summary>
    [Test]
    public async Task A_stop_by_a_person_wins_over_a_join_that_its_own_words_deny()
    {
        await CellAsync(Plan(EachChild(fields: Halts, each: Parallel), S("after")), Child());
        var at = await SpawnedAsync(2);
        await EndAsync(Body(at).Children[0], "person");
        await EndAsync(Body(at).Children[1], "fine");
        CodeOf((await JoinAsync(at, new[] { "halted", "ok" }, ReceiptStatus.Succeeded, notes: "step.failed")).Value!).Should().Be("cancelled");
    }

    [Test]
    public async Task After_a_merge_conflict_a_person_starts_only_that_part_again()
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks), S("after")), Child());
        var parent = await SpawnedAsync(3);
        await EndChildrenAsync(parent, "fine", "fine", "stopped");
        var asked = await JoinedAsync(parent, "ok", "conflict", "halted");
        var again = await _cell.RespondAsync(asked, WaitOf(asked).WaitId, "retry");
        TargetsOf(again).Should().Equal("target-1", "target-2");
        Body(again).Children.Select(c => c.ElsaInstanceId).Should().NotIntersectWith(Body(parent).Children.Select(c => c.ElsaInstanceId));
        await EndChildrenAsync(again, "fine", "fine");
        StageOf(await JoinedAsync(again, "ok", "ok")).Should().Be("after");
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(5);
    }

    [Test]
    public async Task Sequential_starts_one_after_the_other()
    {
        await CellAsync(Plan(EachChild(), S("after")), Child());
        var at = await SpawnedAsync(3);
        for (var n = 0; n < 3; n++)
        {
            TargetsOf(at).Should().Equal($"target-{n}");
            (await ChildrenAsync(at.ElsaInstanceId)).Should().HaveCount(n + 1);
            await EndChildrenAsync(at, "fine");
            at = await JoinedAsync(at, "ok");
        }
        StageOf(at).Should().Be("after");
    }

    [Test]
    public async Task A_child_that_waits_for_a_person_does_not_hold_up_the_others()
    {
        await CellAsync(Plan(EachChild(each: Parallel), S("after")), Child());
        var parent = await SpawnedAsync(3);
        var waiting = await _cell.NextAsync(At(Body(parent).Children[0]), "look", Done("wait"));
        await _cell.NextAsync(At(Body(parent).Children[1]), "look", Done("fine"));

        var now = Body((await ResumeAsync(parent)).Value!);
        now.Children.Select(c => c.Target).Should().Equal("target-2");
        now.ChildStates!.Select(s => (s.Target, s.State))
            .Should().Equal(("target-0", ChildRunState.WaitingForPerson), ("target-1", ChildRunState.Ended), ("target-2", ChildRunState.Running));
        await _cell.NextAsync(At(now.Children[0]), "look", Done("fine"));

        await _cell.RespondAsync(waiting, WaitOf(waiting).WaitId, "yes");
        StageOf(await JoinedAsync(parent, "ok", "ok", "ok")).Should().Be("after");
    }

    [Test]
    public async Task A_refused_delivery_in_one_child_ends_the_run_as_not_delivered()
    {
        await CellAsync(Plan(EachChild(each: """ "max": 8, "on_error": "continue" """, fields: Asks)),
            SampleSubFlows.File("sample-child", Flow("", S("look"), S("send", """ "call": {"type": "git_action", "key": "push"}, "human_approval_action": "git.push" """, "bookkeeping"))));
        var parent = await SpawnedAsync(2, new[] { "calls_and_fill" });
        var asked = await _cell.NextAsync(At(Body(parent).Children.Single()), "look", Done());
        await _cell.RespondAsync(asked, WaitOf(asked).WaitId, "decline");
        (await JoinedAsync(parent, "escalated")).Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(1, "no new child starts after it");
    }

    /// <summary>Pushes, but only after a person said yes.</summary>
    private static BrainFlowFile Pushes() => SampleSubFlows.File("sample-child",
        Flow("", S("look"), S("send", """ "call": {"type": "git_action", "key": "push"}, "human_approval_action": "git.push" """, "bookkeeping")));

    private async Task RefuseAsync(InternalChildSpawn child)
    {
        var asked = await _cell.NextAsync(At(child), "look", Done());
        await _cell.RespondAsync(asked, WaitOf(asked).WaitId, "decline");
    }

    /// <summary>The cell's own deadline for a run whose client stays away.</summary>
    private async Task<bool> DeadlineAsync(string id)
    {
        using var scope = _cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        return await bridge.ExpireParkedRunAsync(id, DateTimeOffset.UtcNow.AddDays(1), default);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_refusal_counts_also_when_the_client_never_reports_it(bool clientSaysSo)
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks)), Pushes());
        var parent = await SpawnedAsync(2, new[] { "calls_and_fill" });
        await RefuseAsync(Body(parent).Children[0]);
        if (clientSaysSo) (await ResumeAsync(parent, expired: true)).Value!.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        else (await DeadlineAsync(parent.ElsaInstanceId)).Should().BeTrue();

        (await TryStartAsync(also: new[] { "calls_and_fill" })).Value!.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(2).And.OnlyContain(c => c.Status == WorkflowStatus.Finished);
        _api.Ends(parent.ElsaInstanceId).Should().ContainSingle().Which.ToString().Should().Contain("not_delivered").And.NotContain("run_expired");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_refusal_two_levels_down_counts_too(bool clientSaysSo)
    {
        await CellAsync(Plan(Sub("run", "sample-mid")), SampleSubFlows.File("sample-mid", Flow("", S("list"), EachChild(each: Parallel))), Pushes());
        var root = (await SendAsync((await TryStartAsync(also: new[] { "calls_and_fill" })).Value!, "list", Done())).Value!;
        var mid = (await SendAsync(At(Body(root).Children.Single()), "list", Done(targets: 2))).Value!;
        await RefuseAsync(Body(mid).Children[1]);
        if (clientSaysSo) (await ResumeAsync(root, expired: true)).Ok.Should().BeTrue();
        else (await DeadlineAsync(root.ElsaInstanceId)).Should().BeTrue();

        (await TryStartAsync(also: new[] { "calls_and_fill" })).Value!.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        foreach (var id in new[] { root.ElsaInstanceId, mid.ElsaInstanceId })
            _api.Ends(id).Should().ContainSingle().Which.ToString().Should().Contain("not_delivered");
    }

    [Test]
    public async Task A_cancel_stays_a_cancel()
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks)), Pushes());
        var parent = await SpawnedAsync(2, new[] { "calls_and_fill" });
        await RefuseAsync(Body(parent).Children[0]);
        var res = await BridgeAsync(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId }, default));
        res.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
    }

    [Test]
    public async Task A_client_that_restarts_can_still_report_every_child()
    {
        await CellAsync(Plan(EachChild(each: Parallel), S("after")), Child());
        var parent = await SpawnedAsync(3);
        await EndChildrenAsync(parent, "fine", "fine", "fine");

        // All it has is what the cell tells it now.
        var now = Body((await ResumeAsync(parent)).Value!);
        now.Children.Should().BeEmpty();
        now.ChildStates!.Select(s => (s.ChildRunId, s.Target, s.State)).Should()
            .Equal(Body(parent).Children.Select(c => (c.ElsaInstanceId, c.Target, ChildRunState.Ended)));
        BrainCellWire.Serialize(now.ChildStates![0]).Should().Contain("\"state\":\"ended\"");
        var active = await BridgeAsync(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool) }, default));
        active.Value!.Runs.Single().ChildStates.Should().BeEquivalentTo(now.ChildStates);
        StageOf(await JoinedAsync(parent, "ok", "ok", "ok")).Should().Be("after");
    }

    // ── repeats, crashes and the end of the parent ──────────────────────

    [Test]
    public async Task The_same_receipt_many_times_starts_each_child_once()
    {
        await CellAsync(Plan(EachChild(), S("after")), Child());
        var start = (await TryStartAsync()).Value!;
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendAsync(start, "list", Done(targets: 2))));
        var parent = all.Single(r => r.Ok).Value!;
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(1);
        await EndChildrenAsync(parent, "fine");
        var joins = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => JoinAsync(parent, new[] { "ok" })));
        TargetsOf(joins.Single(r => r.Ok).Value!).Should().Equal("target-1");
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(2);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_crash_while_the_children_start_neither_loses_nor_doubles_one(bool someWereNotSaved)
    {
        await CellAsync(Plan(EachChild(each: Parallel)), Child());
        var start = (await TryStartAsync()).Value!;
        Is(await SendAsync(start, "list", Done(targets: 3), crash: () => throw new InvalidOperationException("crash")), 500, "fan_out_failed");
        var before = await ChildrenAsync(start.ElsaInstanceId);
        before.Should().HaveCount(3);
        if (someWereNotSaved)
        {
            using var scope = _cell.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().DeleteAsync(new WorkflowInstanceFilter { Id = before[1].Id });
        }
        var parent = (await TryStartAsync()).Value!;
        TargetsOf(parent).Should().Equal("target-0", "target-1", "target-2");
        Body(parent).Children.Select(c => c.ElsaInstanceId).Should().BeEquivalentTo(before.Select(c => c.Id));
        (await ChildrenAsync(parent.ElsaInstanceId)).Should().HaveCount(3);
        Body((await TryStartAsync()).Value!).Children.Should().BeEquivalentTo(Body(parent).Children);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task The_end_of_the_parent_ends_every_child_with_one_event_each(bool cancel)
    {
        await CellAsync(Plan(EachChild(each: Parallel)), Child());
        var parent = await SpawnedAsync(3);
        await _cell.NextAsync(At(Body(parent).Children[0]), "look", Done("fine"));
        if (cancel) await BridgeAsync(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId }, default));
        else (await ResumeAsync(parent, expired: true)).Ok.Should().BeTrue();

        var children = await ChildrenAsync(parent.ElsaInstanceId);
        children.Should().HaveCount(3).And.OnlyContain(c => c.Status == WorkflowStatus.Finished);
        foreach (var id in children.Select(c => c.Id).Append(parent.ElsaInstanceId)) _api.Ends(id).Should().ContainSingle();
    }

    [Test]
    public async Task No_text_of_the_client_is_kept()
    {
        await CellAsync(Plan(EachChild(each: Parallel, fields: Asks)), Child());
        var parent = await SpawnedAsync(1);
        await _cell.NextAsync(At(Body(parent).Children[0]), "look", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = "fine", Notes = "PRIVATE_A" });
        Is(await SendAsync(parent, "parts", new StepReceipt
        {
            Status = ReceiptStatus.Failed, Items = new() { new StepReceiptItem { Id = "target-0", Status = "failed", ReasonCode = "PRIVATE_B" } },
        }, new() { new InternalChildResult { ElsaInstanceId = Body(parent).Children[0].ElsaInstanceId, Outcome = ChildOutcome.Completed } }), 400, "invalid_items");
        await JoinedAsync(parent, "ok");
        foreach (var instance in (await ChildrenAsync(parent.ElsaInstanceId)).Select(i => i.WorkflowState).Append(await _cell.ExportStateAsync(parent.ElsaInstanceId)))
            JsonSerializer.Serialize(instance).Should().NotContain("PRIVATE_").And.NotContain("Private summary");
    }
}
