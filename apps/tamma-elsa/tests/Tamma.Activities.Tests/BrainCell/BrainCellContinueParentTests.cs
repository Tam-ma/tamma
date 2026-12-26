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

    [Test]
    public async Task A_part_that_waits_for_a_person_is_listed_as_waiting_and_continues_at_its_question()
    {
        var root = await Ok(Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-wait", Caller = Caller(), WorkflowId = C.RootWorkflowId, ProtocolVersion = "v2",
            Issue = new IssueContext { Title = "t", Summary = string.Empty, Labels = new() { "tamma:feature" }, Language = "csharp" },
        }, default)));
        var spawned = await Ok(Bridge(b => b.NextStepAsync(Next(root.ElsaInstanceId, root.BookmarkToken, C.Plan), default)));
        var child = Body(spawned).Children.Single();

        // Drive the desktop-coding part to a real question (stuck self-review settle approval).
        var redSha = new string('a', 64);
        static List<CodingCheck> AllDone(string stage)
            => DesktopCodingPolicy.RequiredChecks(stage)
                .Select(id => new CodingCheck { Id = id, Status = DesktopCodingPolicy.StatusDone, Evidence = $"ran {id}: ok" })
                .ToList();
        var at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-wait", Caller = Caller(), ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
            StepSeq = 1, StageId = DesktopCodingPolicy.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(DesktopCodingPolicy.Design) } },
        }, default)));
        at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = DesktopCodingPolicy.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt
                {
                    Checks = AllDone(DesktopCodingPolicy.Red), TestsWritten = 3, TestsFailed = 3,
                    FailReason = DesktopCodingPolicy.FailAssertion, RedTestsSha256 = redSha,
                },
            },
        }, default)));
        for (var i = 0; i < 3; i++)
        {
            at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                StepSeq = 1, StageId = DesktopCodingPolicy.Green,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, TestsPassed = true,
                    Coding = new CodingReceipt { Checks = AllDone(DesktopCodingPolicy.Green), RedTestsSha256 = redSha },
                },
            }, default)));
            if (i == 0)
            {
                at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                    StepSeq = 1, StageId = DesktopCodingPolicy.Refactor,
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded, TestsPassed = true,
                        Coding = new CodingReceipt { Checks = AllDone(DesktopCodingPolicy.Refactor), RedTestsSha256 = redSha },
                    },
                }, default)));
            }
            at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                StepSeq = 1, StageId = DesktopCodingPolicy.Verify,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
                    Coding = new CodingReceipt { Checks = AllDone(DesktopCodingPolicy.Verify) },
                },
            }, default)));
            at = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                StepSeq = 1, StageId = DesktopCodingPolicy.SelfReview,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "major", Category = "acceptance" } },
                    Coding = new CodingReceipt { Checks = AllDone(DesktopCodingPolicy.SelfReview) },
                },
            }, default)));
        }
        var asked = await Ok(Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-wait", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = DesktopCodingPolicy.SettleOrchestrator,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Settle = new SettleReceipt { Decision = "revise", Reason = "because", Direction = "Sort by raw value.", Rationale = "the reason" },
            },
        }, default)));
        var wait = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Parent's continue names the part as WaitingForPerson in ChildStates, with no step to run for it.
        var parentAgain = await ContinueAsync(root.ElsaInstanceId);
        parentAgain.BookmarkToken.Should().Be(spawned.BookmarkToken);
        Body(parentAgain).Children.Should().BeEmpty();
        Body(parentAgain).ChildStates!.Select(s => (s.ChildRunId, s.State))
            .Should().Equal((child.ElsaInstanceId, ChildRunState.WaitingForPerson));

        // Continue on the part itself then gives its open question.
        var childAgain = await ContinueAsync(child.ElsaInstanceId);
        childAgain.BookmarkToken.Should().Be(asked.BookmarkToken);
        childAgain.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.Should().BeEquivalentTo(wait);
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
