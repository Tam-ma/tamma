using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// An issue cycle that waits for its subtasks says so when its client lost the answer: each part where it is now, and the
/// same bookmark to report them at. It answered 500 before, since only a store flow's parts were read again.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellContinueParentTests
{
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32] });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<DesktopCellRetentionMetrics>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [TestCase("tamma:chore", 2, "implement", BrainRole.Implementer)]
    [TestCase("tamma:feature", 1, "design", BrainRole.Planner)]
    public async Task The_parts_come_back_where_they_are_until_the_parent_goes_on(string kind, int parts, string first, BrainRole role)
    {
        var labels = parts > 1 ? new List<string> { kind, $"fanout:{parts}" } : new List<string> { kind };
        var root = await Ok(Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-1", Caller = Caller(), WorkflowId = C.RootWorkflowId, ProtocolVersion = "v2",
            Issue = new IssueContext { Title = "t", Summary = string.Empty, Labels = labels, Language = "csharp" },
        }, default)));
        var spawned = await Ok(Bridge(b => b.NextStepAsync(Next(root.ElsaInstanceId, root.BookmarkToken, C.Plan), default)));
        var children = Body(spawned).Children;
        children.Should().HaveCount(parts).And.OnlyContain(c => c.Step.StageId == first && c.Role == role);

        var again = await ContinueAsync(root.ElsaInstanceId);
        again.BookmarkToken.Should().Be(spawned.BookmarkToken);
        Body(again).Should().BeEquivalentTo(Body(spawned), o => o.Excluding(b => b.ChildStates));
        Body(again).ChildStates!.Select(c => (c.ChildRunId, c.State)).Should().Equal(children.Select(c => (c.ElsaInstanceId, ChildRunState.Running)));
        if (parts == 1) return;

        // One part moves on by a step, and one ends: the first is given where it is, the second no more.
        var moved = await Ok(Bridge(b => b.NextStepAsync(Next(children[0].ElsaInstanceId, children[0].BookmarkToken, first), default)));
        await EndAsync(children[1], first);
        var part = Body(await ContinueAsync(root.ElsaInstanceId)).Children.Single();
        (part.ElsaInstanceId, part.BookmarkToken, part.Step.StageId).Should().Be((children[0].ElsaInstanceId, moved.BookmarkToken, C.Verify));

        // All ended: nothing is left to do but to report them, at the same bookmark.
        await Ok(Bridge(b => b.NextStepAsync(Next(children[0].ElsaInstanceId, moved.BookmarkToken, C.Verify), default)));
        var all = await ContinueAsync(root.ElsaInstanceId);
        (Body(all).Children.Count, Body(all).ChildStates!.Count, all.BookmarkToken).Should().Be((0, 0, spawned.BookmarkToken));
        var on = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = root.ElsaInstanceId, BookmarkToken = all.BookmarkToken, StepSeq = 2, StageId = C.Implement, Receipt = Good(C.Implement),
            Children = children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList(),
        }, default)));
        on.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(C.Verify);
    }

    private async Task EndAsync(InternalChildSpawn part, string first)
    {
        var at = await Ok(Bridge(b => b.NextStepAsync(Next(part.ElsaInstanceId, part.BookmarkToken, first), default)));
        (await Ok(Bridge(b => b.NextStepAsync(Next(part.ElsaInstanceId, at.BookmarkToken, C.Verify), default)))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    private static SpawnSubWorkflowsBody Body(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;

    private Task<InternalCellDirectiveResponse> ContinueAsync(string id)
        => Ok(Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "run-1", Caller = Caller(), ElsaInstanceId = id }, default)));

    private static InternalCellNextStepRequest Next(string id, string bookmark, string stage) => new()
    {
        RunId = "run-1", Caller = Caller(), ElsaInstanceId = id, BookmarkToken = bookmark, StepSeq = 1, StageId = stage, Receipt = Good(stage),
    };

    private static StepReceipt Good(string stage) => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = stage == C.Verify ? true : null, LintPassed = stage == C.Verify ? true : null, ReviewApproved = stage == C.Review ? true : null,
        ActionOutcome = C.ActionKeyForStage(stage) is null && stage != C.Sync ? null : ActionOutcome.Done,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
    };

    private static async Task<InternalCellDirectiveResponse> Ok(Task<BrainCellResult<InternalCellDirectiveResponse>> call)
    {
        var result = await call;
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private static InternalCaller Caller() => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
}
