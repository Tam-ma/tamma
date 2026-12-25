using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The person sees every run of theirs that is still open, the longest waiting first, and can end any of them without
/// its token: a run at a question is kept until then, also when the computer that has the token is gone.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellOpenRunsTests
{
    private const CellPool Pool = CellPool.Desktop;
    private const string Private = "PRIVATE-QUESTION-5e2a";
    private static readonly InternalCaller Other = Seat("tenant-d15", "seat-other");
    private TestCell _cell = null!;

    [SetUp]
    public async Task SetUp() => _cell = await BuildCellAsync(Pool, new[]
    {
        SampleSubFlows.File("plan", Flow("", S("first"), Gate("ok", $$""" "timeout": "none", "human_approval_question": "{{Private}}" """), S("last"))),
        SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("run", "sample-child"))),
        SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok", """ "timeout": "none" """))),
        SampleSubFlows.File("sample-merges", Flow("", Git("merge", "merge_pull_request"), S("last"))),
        SampleSubFlows.File("merges", Flow("", Git("merge", "merge_pull_request"), S("last"))),
        SampleSubFlows.File("outer-merge", Flow("", S("start"), SampleSubFlows.Sub("run", "sample-merges"))),
    });

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private static InternalCaller Seat(string tenant, string seat) => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = Pool };

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private async Task<(string RunId, InternalCellDirectiveResponse At)> StartAsync(string flow = "plan", InternalCaller? caller = null)
    {
        var t = StartRequest(flow, Pool);
        var request = new InternalCellStartRequest
        {
            RunId = t.RunId, Caller = caller ?? Caller(Pool), WorkflowId = t.WorkflowId, Issue = t.Issue,
            ProtocolVersion = t.ProtocolVersion, RunContext = t.RunContext,
            Capabilities = t.Capabilities!.Append("calls_and_fill").Append("pr_delivery").ToList(),
        };
        var res = await _cell.Bridge(b => b.StartAsync(request, default));
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return (t.RunId, res.Value!);
    }

    private async Task<(string RunId, InternalCellDirectiveResponse At)> AtAQuestionAsync()
    {
        var (id, at) = await StartAsync();
        at = await _cell.NextAsync(at, "first", Done());
        at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        return (id, at);
    }

    private async Task<OpenRunsResponse> OpenAsync(InternalCaller? caller = null, OpenRunDto? after = null)
    {
        var res = await _cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = caller ?? Caller(Pool),
            After = after is null ? null : new OpenRunsAfter { WaitingSinceMs = after.WaitingSinceMs, RunId = after.RunId },
        }, default));
        res.Ok.Should().BeTrue(res.Error);
        return res.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(string runId, InternalCaller? caller = null)
        => _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = runId, Caller = caller ?? Caller(Pool) }, default));

    private async Task ChangeAsync(string instanceId, Action<Elsa.Workflows.Management.Entities.WorkflowInstance> change)
    {
        using var scope = _cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        change(instance);
        await store.SaveAsync(instance);
    }

    private Task WaitingSinceAsync(string instanceId, DateTimeOffset at) => ChangeAsync(instanceId, i => i.UpdatedAt = at);

    [Test]
    public async Task The_longest_waiting_run_is_first_with_its_stage_and_since_when_and_never_the_question()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = await AtAQuestionAsync();
        var old = await AtAQuestionAsync();
        var step = await StartAsync();
        await WaitingSinceAsync(recent.At.ElsaInstanceId, now.AddHours(-1));
        await WaitingSinceAsync(old.At.ElsaInstanceId, now.AddDays(-9));

        var open = await OpenAsync();

        open.More.Should().BeFalse();
        open.Runs.Select(r => r.RunId).Should().Equal(old.RunId, recent.RunId, step.RunId);
        var first = open.Runs[0];
        (first.WorkflowId, first.StageId, first.WaitingFor, first.WaitsForPerson).Should().Be(("plan", "ok", "human", true));
        first.WaitingSinceMs.Should().Be(now.AddDays(-9).ToUnixTimeMilliseconds());
        first.StageLabel.Should().NotBeEmpty();
        first.RunContext!.DeviceId.Should().Be("dev-1");
        first.WaitKind.Should().Be("action_approval");
        first.ReasonCode.Should().NotBeNullOrEmpty();
        first.WaitId.Should().Be(((InternalCellDecision.AwaitHuman)old.At.Decision).Wait.WaitId);
        (open.Runs[2].WaitingFor, open.Runs[2].WaitsForPerson, open.Runs[2].WaitKind, open.Runs[2].ReasonCode).Should().Be(("step", false, null, null));
        BrainCellWire.Serialize(open).Should().NotContain(Private).And.NotContain("token").And.NotContain("elsa");
    }

    [Test]
    public async Task A_question_in_a_part_of_the_run_counts_from_when_it_was_asked()
    {
        var (runId, root) = await StartAsync("outer");
        root = await _cell.NextAsync(root, "start", Done());
        var child = root.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        await _cell.NextAsync(new() { ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step) }, "look", Done());
        var asked = DateTimeOffset.UtcNow.AddDays(-3);
        await WaitingSinceAsync(child.ElsaInstanceId, asked);

        var run = (await OpenAsync()).Runs.Should().ContainSingle("a part is not a run of its own").Subject;

        (run.RunId, run.StageId, run.WaitingFor, run.WaitsForPerson, run.WaitingSinceMs)
            .Should().Be((runId, "run", "children", true, asked.ToUnixTimeMilliseconds()));
        run.WaitKind.Should().Be("action_approval", "the kind is that of the question below");

        (await CancelAsync(runId)).Ok.Should().BeTrue();
        (await OpenAsync()).Runs.Should().BeEmpty();
        using var scope = _cell.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = child.ElsaInstanceId }))!
            .Status.Should().Be(WorkflowStatus.Finished, "its parts end with it");
    }

    [Test]
    public async Task A_run_the_list_of_active_runs_leaves_out_or_cannot_read_is_listed_and_can_be_ended()
    {
        var stuck = await AtAQuestionAsync();
        var broken = await AtAQuestionAsync();
        // Stopped while it was moving (a crash), and one whose stored wait is damaged.
        await ChangeAsync(stuck.At.ElsaInstanceId, i => { i.SubStatus = WorkflowSubStatus.Executing; i.WorkflowState.SubStatus = WorkflowSubStatus.Executing; });
        await ChangeAsync(broken.At.ElsaInstanceId, i => i.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{\"Kind\": [");

        var active = await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool) }, default));
        active.Value!.Runs.Should().NotContain(r => r.RunId == stuck.RunId);
        (await OpenAsync()).Runs.Select(r => r.RunId).Should().BeEquivalentTo(stuck.RunId, broken.RunId);

        foreach (var id in new[] { stuck.RunId, broken.RunId })
        {
            var res = await CancelAsync(id);
            res.Ok.Should().BeTrue($"cancel failed: {res.StatusCode} {res.Error}");
        }
        (await OpenAsync()).Runs.Should().BeEmpty();
    }

    [Test]
    public async Task The_list_of_active_runs_says_when_an_open_run_is_not_in_it()
    {
        async Task<ActiveRunsResponse> ActiveAsync(string? thread = null)
            => (await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool), ThreadId = thread }, default))).Value!;
        var moving = await AtAQuestionAsync();
        (await ActiveAsync()).More.Should().BeFalse();
        await ChangeAsync(moving.At.ElsaInstanceId, i => { i.SubStatus = WorkflowSubStatus.Executing; i.WorkflowState.SubStatus = WorkflowSubStatus.Executing; });
        (await ActiveAsync()).More.Should().BeTrue("it is open, and only just moving");
        (await ActiveAsync("another-thread")).More.Should().BeFalse("it is not one that was asked for");
        await CancelAsync(moving.RunId);

        for (var i = 0; i < ElsaBrainCellBridgeService.MaxActiveRuns; i++) await StartAsync();
        var full = await ActiveAsync();
        (full.Runs.Count, full.More).Should().Be((ElsaBrainCellBridgeService.MaxActiveRuns, false));
        await StartAsync();
        full = await ActiveAsync();
        (full.Runs.Count, full.More).Should().Be((ElsaBrainCellBridgeService.MaxActiveRuns, true));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_cancel_names_an_action_that_was_handed_out_and_may_have_been_done(bool inAPart)
    {
        var (runId, at) = await StartAsync(inAPart ? "outer-merge" : "merges");
        if (inAPart)
        {
            var child = (await _cell.NextAsync(at, "start", Done())).Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            at = new() { ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step) };
        }

        foreach (var _ in new[] { 1, 2 })
            (await CancelAsync(runId)).Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().Equal("merge_pull_request");

        // The receipt that was on its way finds the run over; asking again gives the ending, which names it too.
        var late = await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = "merge",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
        }, default));
        (late.StatusCode, late.Error).Should().Be((409, "instance_finished"));
        var ending = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, ResumeState = ResumeState.Interrupted,
        }, default));
        ending.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().Equal("merge_pull_request");
    }

    [Test]
    public async Task An_action_of_a_part_that_was_ended_before_is_not_one_of_this_cancel()
    {
        var (runId, at) = await StartAsync("outer-merge");
        var child = (await _cell.NextAsync(at, "start", Done())).Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var part = await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = runId, Caller = Caller(Pool), ElsaInstanceId = child.ElsaInstanceId }, default));
        part.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().Equal("merge_pull_request");

        (await CancelAsync(runId)).Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().BeNull();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_cancel_says_what_the_run_had_done(bool inAPart)
    {
        var (runId, at) = await StartAsync(inAPart ? "outer-merge" : "merges");
        (await CancelAsync((await StartAsync("merges")).RunId)).Value!.DoneActions.Should().BeNull("only on its way");
        if (inAPart)
        {
            var child = (await _cell.NextAsync(at, "start", Done())).Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            at = new() { ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step) };
        }
        at = await _cell.NextAsync(at, "merge", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });

        foreach (var _ in new[] { 1, 2 })
        {
            var cancelled = (await CancelAsync(runId)).Value!;
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().BeNull();
            cancelled.DoneActions.Should().Equal("merge_pull_request");
        }
    }

    [Test]
    public async Task A_cancel_of_a_finished_run_says_how_it_ended_and_what_it_had_done()
    {
        var (runId, at) = await StartAsync("merges");
        at = await _cell.NextAsync(at, "merge", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });
        await _cell.NextAsync(at, "last", Done());

        var late = (await CancelAsync(runId)).Value!;

        late.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        late.DoneActions.Should().Equal("merge_pull_request");
    }

    [Test]
    public async Task Another_seat_or_tenant_neither_sees_nor_ends_a_run()
    {
        var mine = await AtAQuestionAsync();
        var theirs = await StartAsync(caller: Other);

        (await OpenAsync(Other)).Runs.Should().ContainSingle().Which.RunId.Should().Be(theirs.RunId);
        (await OpenAsync(Seat("tenant-other", Caller(Pool).SeatId))).Runs.Should().BeEmpty();
        foreach (var caller in new[] { Other, Seat("tenant-other", Caller(Pool).SeatId), Seat(Caller(Pool).TenantId, "") })
        {
            var res = await CancelAsync(mine.RunId, caller);
            (res.StatusCode, res.Error).Should().Be((404, "unknown_instance"));
        }
        (await CancelAsync("run-nobody-has")).StatusCode.Should().Be(404);
        (await CancelAsync("")).StatusCode.Should().Be(400);
        (await OpenAsync()).Runs.Should().ContainSingle().Which.RunId.Should().Be(mine.RunId);
    }

    [Test]
    public async Task A_run_with_no_recorded_seat_is_nobodys()
    {
        var run = await AtAQuestionAsync();
        await ChangeAsync(run.At.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "");

        foreach (var caller in new[] { Caller(Pool), Seat(Caller(Pool).TenantId, "") })
        {
            (await OpenAsync(caller)).Runs.Should().BeEmpty();
            (await CancelAsync(run.RunId, caller)).StatusCode.Should().Be(404);
        }
    }

    [Test]
    public async Task Ending_a_run_by_its_id_is_the_same_cancel_and_safe_to_repeat()
    {
        var run = await AtAQuestionAsync();

        var first = await CancelAsync(run.RunId);
        var again = await CancelAsync(run.RunId);
        var byInstance = await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = run.RunId, Caller = Caller(Pool), ElsaInstanceId = run.At.ElsaInstanceId,
        }, default));

        first.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        BrainCellWire.Serialize(again.Value!).Should().Be(BrainCellWire.Serialize(first.Value!));
        BrainCellWire.Serialize(byInstance.Value!).Should().Be(BrainCellWire.Serialize(first.Value!));
    }

    [Test]
    public async Task More_says_that_the_list_is_cut_at_its_bound()
    {
        var first = await StartAsync();
        for (var i = 1; i < ElsaBrainCellBridgeService.MaxOpenRuns; i++) await StartAsync();
        (await OpenAsync()).More.Should().BeFalse();
        await StartAsync();

        var open = await OpenAsync();

        (open.Runs.Count, open.More).Should().Be((ElsaBrainCellBridgeService.MaxOpenRuns, true));
        open.Runs[0].RunId.Should().Be(first.RunId);
        var rest = await OpenAsync(after: open.Runs[^1]);
        (rest.Runs.Count, rest.More).Should().Be((1, false));
        open.Runs.Should().NotContain(r => r.RunId == rest.Runs[0].RunId);
        (await OpenAsync(after: rest.Runs[0])).Runs.Should().BeEmpty();
    }

    [Test]
    public async Task Runs_that_wait_since_the_same_moment_are_each_on_one_page()
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var run = await AtAQuestionAsync();
            // Apart by less than the millisecond that the caller sees.
            await WaitingSinceAsync(run.At.ElsaInstanceId, DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds()).AddTicks(9 - i));
            ids.Add(run.RunId);
        }
        ids.Sort(StringComparer.Ordinal);

        var all = (await OpenAsync()).Runs;

        all.Select(r => r.RunId).Should().Equal(ids);
        (await OpenAsync(after: all[0])).Runs.Select(r => r.RunId).Should().Equal(ids.Skip(1));
    }
}
