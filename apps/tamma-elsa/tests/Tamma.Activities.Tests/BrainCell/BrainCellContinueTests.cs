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
/// A computer that lost the last answer asks where its run stands. It gets that again, whatever it is: a step, a
/// question, the parts of the run, or the ending. The run does not move and gets no more time for it.
/// </summary>
[TestFixture(CellPool.Saas)]
[TestFixture(CellPool.Desktop)]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellContinueTests
{
    private readonly CellPool _pool;
    private TestCell _cell = null!;

    public BrainCellContinueTests(CellPool pool) => _pool = pool;

    [SetUp]
    public async Task SetUp() => _cell = await BuildCellAsync(_pool, new[]
    {
        SampleSubFlows.File("plan", Flow("", S("first"), Gate("ok", """ "timeout": "none" """), S("last"))),
        SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("run", "sample-child"))),
        SampleSubFlows.File("sample-child", Flow("", S("look"), S("write"))),
    });

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private async Task<InternalCellDirectiveResponse> StartAsync(string flow)
    {
        var res = await _cell.Bridge(b => b.StartAsync(StartRequest(flow, _pool), default));
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> ContinueAsync(string instanceId, InternalCaller? caller = null)
        => _cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "any", ElsaInstanceId = instanceId, Caller = caller ?? Caller(_pool) }, default));

    private async Task<Elsa.Workflows.Management.Entities.WorkflowInstance> StoredAsync(string id)
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }))!;
    }

    private async Task<List<DesktopRunEvent>> EventsAsync(string id) => DesktopEventLedger.ReadEvents((await StoredAsync(id)).WorkflowState);

    /// <summary>The same answer, twice, with nothing changed but one event each time.</summary>
    private async Task StaysAsItWasAsync(InternalCellDirectiveResponse lost)
    {
        var before = await StoredAsync(lost.ElsaInstanceId);
        var events = await EventsAsync(lost.ElsaInstanceId);

        for (var n = 1; n <= 2; n++)
        {
            var again = await ContinueAsync(lost.ElsaInstanceId);
            again.Ok.Should().BeTrue($"{again.StatusCode} {again.Error}");
            var val = again.Value!;
            val.OwnerSince.Should().NotBeNull("continue returns ownership metadata");
            val.Capabilities.Should().NotBeNull("continue returns run capabilities");
            val.ProtocolVersion.Should().NotBeNullOrEmpty("continue returns run protocol version");
            // Strip continue-only head/ownership metadata to compare the directive envelope byte-for-byte.
            val.OwnerSince = lost.OwnerSince;
            val.StartDevice = lost.StartDevice;
            val.Capabilities = lost.Capabilities;
            val.ProtocolVersion = lost.ProtocolVersion;
            val.DeliversChanges = lost.DeliversChanges;
            val.ApprovalChanges = lost.ApprovalChanges;
            BrainCellWire.Serialize(val).Should().Be(BrainCellWire.Serialize(lost));

            var after = await StoredAsync(lost.ElsaInstanceId);
            after.UpdatedAt.Should().Be(before.UpdatedAt, "a quiet run gets no more time");
            (after.Status, after.SubStatus).Should().Be((before.Status, before.SubStatus));
            var added = (await EventsAsync(lost.ElsaInstanceId)).Skip(events.Count).ToList();
            added.Select(e => e.Kind).Should().Equal(Enumerable.Repeat(DesktopRunEventKinds.Continued, n));
        }
    }

    [Test]
    public async Task A_step_comes_back_and_its_receipt_still_counts()
    {
        var at = await _cell.NextAsync(await StartAsync("plan"), "first", Done());
        at = await AnswerAsync(at, "approve");
        at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("last");

        await StaysAsItWasAsync(at);

        (await _cell.NextAsync(at, "last", Done())).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_question_comes_back_and_can_be_answered()
    {
        var at = await _cell.NextAsync(await StartAsync("plan"), "first", Done());
        at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        await StaysAsItWasAsync(at);

        (await AnswerAsync(at, "approve")).Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    [Test]
    public async Task The_parts_of_a_run_come_back_where_they_are_and_a_part_can_be_asked_for_itself()
    {
        var root = await _cell.NextAsync(await StartAsync("outer"), "start", Done());
        var child = root.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        await StaysAsItWasAsync(root);

        var part = await _cell.NextAsync(new() { ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step) }, "look", Done());
        await StaysAsItWasAsync(part);

        var now = (await ContinueAsync(root.ElsaInstanceId)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        (now.ElsaInstanceId, now.BookmarkToken, now.Step.StageId).Should().Be((part.ElsaInstanceId, part.BookmarkToken, "write"));
    }

    [Test]
    public async Task An_ended_run_says_how_and_records_nothing()
    {
        var at = await StartAsync("plan");
        (await _cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "any", ElsaInstanceId = at.ElsaInstanceId, Caller = Caller(_pool) }, default))).Ok.Should().BeTrue();
        var events = await EventsAsync(at.ElsaInstanceId);

        var ended = (await ContinueAsync(at.ElsaInstanceId)).Value!;

        ended.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        ended.EndedByCell.Should().BeTrue();
        (await EventsAsync(at.ElsaInstanceId)).Should().HaveCount(events.Count);
    }

    [Test]
    public async Task Another_seat_tenant_or_pool_gets_the_answer_for_a_run_that_does_not_exist()
    {
        var at = await StartAsync("plan");
        var events = await EventsAsync(at.ElsaInstanceId);
        var mine = Caller(_pool);
        foreach (var other in new[]
        {
            new InternalCaller { TenantId = mine.TenantId, SeatId = "seat-other", SeatTier = mine.SeatTier, Pool = _pool },
            new InternalCaller { TenantId = "tenant-other", SeatId = mine.SeatId, SeatTier = mine.SeatTier, Pool = _pool },
        })
        {
            var refused = await ContinueAsync(at.ElsaInstanceId, other);
            var missing = await ContinueAsync("no-such-run", other);
            (refused.StatusCode, refused.Error).Should().Be((404, "unknown_instance"));
            (missing.StatusCode, missing.Error).Should().Be((refused.StatusCode, refused.Error));
        }
        (await EventsAsync(at.ElsaInstanceId)).Should().HaveCount(events.Count);
    }

    private async Task<InternalCellDirectiveResponse> AnswerAsync(InternalCellDirectiveResponse at, string choice)
    {
        var res = await _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "any", Caller = Caller(_pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = ((InternalCellDecision.AwaitHuman)at.Decision).Wait.WaitId, Choice = choice, AnsweredBy = AnsweredBy.User,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return res.Value!;
    }
}
