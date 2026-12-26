using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.Entities;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Pooling;
using Tamma.Data.Repositories;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Scheduling;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Regression tests for issue #914 and review follow-ups:
/// (1) missing stored bookmark recovery + orphan bookmark pruning;
/// (2) concurrent answers and durable claim fencing on lock loss;
/// (3) deterministic timer race proving the real <c>DelayFor</c> timer contended on the lock;
/// (4) repeated answers after save keeping exact existing 409 error codes;
/// (5) <c>continue</c> + answer recovery;
/// (6) deterministic coded fan-out child IDs on crash + legacy random child ID compatibility;
/// (7) deterministic SaaS event IDs + <see cref="EventRepository"/> deduplication;
/// (8) missing <c>Elsa.Delay</c> timeout bookmark repair.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellResumeAfterKillTests
{
    private const CellPool Pool = CellPool.Desktop;

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private static async Task<TestCell> CreateCellAsync(
        Action<IServiceCollection>? change = null, CellPool pool = Pool, HttpMessageHandler? eventApi = null)
        => await BuildCellAsync(pool, new[]
        {
            SampleSubFlows.File("plan", Flow("",
                S("first"),
                Gate("ask", """ "timeout": "none" """),
                S("second"),
                Gate("ask_two", """ "timeout": "none" """),
                S("last"))),
            SampleSubFlows.File("timed", Flow("",
                S("first"),
                Gate("ask", """ "timeout_seconds": 1 """),
                S("last"))),
            SampleSubFlows.File("plain-gate", Flow("",
                S("first"),
                Gate("ask"),
                S("last"))),
            SampleSubFlows.File("retry-loop", Flow("",
                S("work", """ "max_retries": 2 """),
                S("last"))),
            SampleSubFlows.File("outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("run", "sample-child"),
                S("after"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"))),
        }, eventApi: eventApi, change: change);

    private static async Task<InternalCellDirectiveResponse> StartAsync(TestCell cell, string flow, CellPool pool = Pool)
    {
        var res = await cell.Bridge(b => b.StartAsync(StartRequest(flow, pool), default));
        res.Ok.Should().BeTrue($"start '{flow}' failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static InternalCellNextStepRequest NextReq(
        InternalCellDirectiveResponse at, string stage, List<InternalChildResult>? children = null, StepReceipt? receipt = null, CellPool pool = Pool)
        => new()
        {
            RunId = "run-914",
            Caller = Caller(pool),
            ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken,
            StepSeq = 1,
            StageId = stage,
            Receipt = receipt ?? Done(),
            Children = children,
        };

    private static InternalCellRespondRequest AnswerReq(InternalCellDirectiveResponse at, string choice, CellPool pool = Pool)
        => new()
        {
            RunId = "run-914",
            Caller = Caller(pool),
            ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken,
            WaitId = ((InternalCellDecision.AwaitHuman)at.Decision).Wait.WaitId,
            Choice = choice,
            AnsweredBy = AnsweredBy.User,
        };

    private static async Task DeleteBookmarkRowAsync(TestCell cell, string bookmarkId)
    {
        using var scope = cell.Services.CreateScope();
        var deleted = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .DeleteAsync(new BookmarkFilter { BookmarkId = bookmarkId });
        deleted.Should().Be(1, "the test setup must simulate a bookmark row removed before crash");
    }

    private static async Task<List<StoredBookmark>> BookmarksOfAsync(TestCell cell, string instanceId)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId })).ToList();
    }

    private static async Task<List<DesktopRunEvent>> EventsOfAsync(TestCell cell, string instanceId)
    {
        using var scope = cell.Services.CreateScope();
        var instance = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        return DesktopEventLedger.ReadEvents(instance.WorkflowState);
    }

    // ── (1) Stored bookmark row gone, saved state still waits ───────────

    [Test]
    public async Task NextStep_succeeds_once_when_stored_bookmark_row_is_gone_but_saved_state_still_waits()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");

        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);

        var retry = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        retry.Ok.Should().BeTrue($"retry after missing bookmark row failed: {retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var secondTry = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (secondTry.Ok, secondTry.StatusCode, secondTry.Error).Should().Be((false, 409, "awaiting_human"));

        var events = await EventsOfAsync(cell, first.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.AwaitingHuman).Should().Be(1);
    }

    [Test]
    public async Task Respond_succeeds_once_when_stored_bookmark_row_is_gone_but_saved_state_still_waits()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        var wait = await cell.NextAsync(first, "first", Done());
        wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        await DeleteBookmarkRowAsync(cell, wait.BookmarkToken);

        var retry = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default));
        retry.Ok.Should().BeTrue($"respond retry after missing bookmark row failed: {retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");

        var secondTry = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default));
        (secondTry.Ok, secondTry.StatusCode, secondTry.Error).Should().Be((false, 409, "not_awaiting_human"));

        var events = await EventsOfAsync(cell, first.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(1);
    }

    [Test]
    public async Task FanIn_NextStep_succeeds_once_when_stored_bookmark_row_is_gone()
    {
        await using var cell = await CreateCellAsync();
        var start = await StartAsync(cell, "outer");
        var spawned = await cell.NextAsync(start, "start", Done());
        var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Single();

        var childDone = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken,
            WorkflowVersion = "x",
            PackVersion = "x",
            Decision = new InternalCellDecision.Execute(child.Step),
        }, "look", Done());
        childDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await DeleteBookmarkRowAsync(cell, spawned.BookmarkToken);

        var children = new List<InternalChildResult>
        {
            new() { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Completed },
        };
        var retry = await cell.Bridge(b => b.NextStepAsync(NextReq(spawned, "run", children), default));
        retry.Ok.Should().BeTrue($"fan-in retry failed: {retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("after");

        var repeat = await cell.Bridge(b => b.NextStepAsync(NextReq(spawned, "run", children), default));
        (repeat.Ok, repeat.StatusCode, repeat.Error).Should().Be((false, 409, "stale_bookmark"));
    }

    [Test]
    public async Task Recovery_prunes_orphan_bookmark_rows_left_by_a_crash_before_state_save()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");

        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);
        using (var scope = cell.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
            {
                Id = "orphan-bm-from-killed-burst",
                WorkflowInstanceId = first.ElsaInstanceId,
                ActivityTypeName = WaitForHumanResponseActivity.HumanWaitBookmarkName,
                Hash = "orphan-hash",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        var retry = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        retry.Ok.Should().BeTrue($"retry failed: {retry.StatusCode} {retry.Error}");
        var nextToken = retry.Value!.BookmarkToken;

        var rows = await BookmarksOfAsync(cell, first.ElsaInstanceId);
        rows.Select(b => b.Id).Should().NotContain("orphan-bm-from-killed-burst");
        rows.Select(b => b.Id).Should().Contain(nextToken);
    }

    // ── (2) Two answers at once & durable fencing on lock loss ──────────

    [Test]
    public async Task Two_concurrent_next_steps_on_a_stuck_run_execute_the_work_only_once()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);

        var results = await Task.WhenAll(
            cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default)),
            cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default)));

        results.Count(r => r.Ok).Should().Be(1);
        var failed = results.Single(r => !r.Ok);
        (failed.StatusCode, failed.Error).Should().Be((409, "awaiting_human"));

        var events = await EventsOfAsync(cell, first.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.AwaitingHuman).Should().Be(1);
    }

    [Test]
    public async Task Two_concurrent_human_answers_on_a_stuck_run_execute_the_work_only_once()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        var wait = await cell.NextAsync(first, "first", Done());
        await DeleteBookmarkRowAsync(cell, wait.BookmarkToken);

        var results = await Task.WhenAll(
            cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default)),
            cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default)));

        results.Count(r => r.Ok).Should().Be(1);
        var failed = results.Single(r => !r.Ok);
        (failed.StatusCode, failed.Error).Should().Be((409, "not_awaiting_human"));

        var events = await EventsOfAsync(cell, first.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(1);
    }

    [Test]
    public async Task Lock_loss_cancels_owner_and_lock_timeout_returns_existing_503_instance_unavailable()
    {
        var fence = new InMemoryRunClaimFence();
        var lostLock = new Mock<IDistributedLock>();
        var lostCts = new CancellationTokenSource();
        var handle = new Mock<IDistributedSynchronizationHandle>();
        handle.SetupGet(h => h.HandleLostToken).Returns(lostCts.Token);
        handle.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var callCount = 0;
        lostLock.Setup(l => l.AcquireAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns((TimeSpan? _, CancellationToken _) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    // Simulate lock lost right after acquisition -> HandleLostToken is cancelled.
                    lostCts.Cancel();
                    return ValueTask.FromResult(handle.Object);
                }
                // Simulate living owner holding lock past timeout -> TimeoutException.
                throw new TimeoutException("Another cell holds the lock.");
            });
        var passLock = new Mock<IDistributedLock>();
        var passHandle = new Mock<IDistributedSynchronizationHandle>();
        passHandle.SetupGet(h => h.HandleLostToken).Returns(CancellationToken.None);
        passHandle.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);
        passLock.Setup(l => l.AcquireAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(passHandle.Object));

        var providerMock = new Mock<IDistributedLockProvider>();
        providerMock.Setup(p => p.CreateLock(It.IsAny<string>()))
            .Returns((string name) => name.StartsWith("workflow-instance:", StringComparison.Ordinal)
                ? lostLock.Object
                : passLock.Object);
        var provider = providerMock.Object;

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton(provider);
            services.AddSingleton<IRunClaimFence>(fence);
        });

        var first = await StartAsync(cell, "plan");

        // Call 1: HandleLostToken fires -> bridge returns existing retryable 503 instance_unavailable.
        var lostRes = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (lostRes.Ok, lostRes.StatusCode, lostRes.Error).Should().Be((false, 503, "instance_unavailable"));

        // Call 2: living owner timeout -> bridge returns existing retryable 503 instance_unavailable.
        var busyRes = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (busyRes.Ok, busyRes.StatusCode, busyRes.Error).Should().Be((false, 503, "instance_unavailable"));
    }

    [Test]
    public async Task Fenced_out_owner_cannot_drain_remote_events_after_new_owner_bumps_generation()
    {
        var fence = new InMemoryRunClaimFence();
        var genA = await fence.AcquireAsync("inst-fence-1", CancellationToken.None);
        using var scopeA = WorkflowRunClaimContext.Push(new RunClaimLease("inst-fence-1", genA, CancellationToken.None, fence));

        // Owner B takes over and bumps generation.
        var genB = await fence.AcquireAsync("inst-fence-1", CancellationToken.None);
        genB.Should().BeGreaterThan(genA);

        // Owner A's ambient FlushFence must now refuse event drains.
        EventPersistenceMiddleware.FlushFence.Value.Should().NotBeNull();
        (await EventPersistenceMiddleware.FlushFence.Value!(CancellationToken.None)).Should().BeFalse();
        await FluentActions.Awaiting(() => WorkflowRunClaimContext.ThrowIfLostAsync(CancellationToken.None))
            .Should().ThrowAsync<RunClaimLostException>();
    }

    // ── (3) Answer against timer: PROVES timer actually contended ───────

    [Test]
    public async Task Human_answer_and_DelayFor_timer_contend_on_lock_and_answer_wins_once()
    {
        var lockProvider = new ContendingDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            services.AddSingleton<IRunClaimFence>(fence);
        });
        var caller = Caller(Pool);

        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-timer-race-1",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Timer race",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-timer-race-1",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var instanceKey = WorkflowInstanceLock.KeyForInstance(wait.ElsaInstanceId);
        lockProvider.AcquireCount(instanceKey).Should().Be(1, "NextStepAsync acquired the lock once");

        // Delete the human-wait bookmark row (simulating an earlier kill after claim).
        using (var scope = sp.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { BookmarkId = wait.BookmarkToken });
        }

        // Hold lock #2 (RespondAsync) until lock contender #3 (the real DelayFor timer!) arrives!
        var timerContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lockProvider.ConfigureContention(instanceKey,
            onSecondHeld: () => releaseAnswer.Task,
            onThirdArrived: () => timerContended.TrySetResult(),
            onThirdReleased: () => timerFinished.TrySetResult());

        var answerTask = Task.Run(async () =>
        {
            using var scope = sp.CreateScope();
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            return await bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-timer-race-1",
                Caller = caller,
                ElsaInstanceId = wait.ElsaInstanceId,
                BookmarkToken = wait.BookmarkToken,
                WaitId = humanWait.WaitId,
                Choice = "approve",
                AnsweredBy = AnsweredBy.User,
            }, default);
        });

        // Prove the real DelayFor timer fired and actively contended for the SAME lock while RespondAsync held it.
        await timerContended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseAnswer.TrySetResult();

        var answerResult = await answerTask;
        await timerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lockProvider.AcquireCount(instanceKey).Should().Be(3,
            "lock must be acquired by NextStepAsync (#1), RespondAsync (#2), AND the real DelayFor timer (#3)");

        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        var resolutions = events.Where(e =>
            e.Kind is DesktopRunEventKinds.Resumed or DesktopRunEventKinds.HumanWaitExpired).ToList();
        resolutions.Should().ContainSingle("exactly one of RespondAsync or DelayFor may resolve the wait");

        if (resolutions[0].Kind == DesktopRunEventKinds.Resumed)
        {
            answerResult.Ok.Should().BeTrue();
            answerResult.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                .Which.Step.StageId.Should().Be("implement");
        }
        else
        {
            using var scope = sp.CreateScope();
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            inst.Status.Should().Be(WorkflowStatus.Finished);
        }
    }

    [Test]
    public async Task DelayFor_timer_wins_lock_while_RespondAsync_contends_and_resolves_once()
    {
        var lockProvider = new ContendingDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            services.AddSingleton<IRunClaimFence>(fence);
        });
        var caller = Caller(Pool);

        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-timer-race-2",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Timer wins race",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-timer-race-2",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var instanceKey = WorkflowInstanceLock.KeyForInstance(wait.ElsaInstanceId);
        using (var scope = sp.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { BookmarkId = wait.BookmarkToken });
        }

        // Let the DelayFor timer take lock #2 first, pause it until RespondAsync arrives as contender #3!
        var timerAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lockProvider.ConfigureContention(instanceKey,
            onSecondHeld: () => { timerAcquired.TrySetResult(); return respondArrived.Task; },
            onThirdArrived: () => respondArrived.TrySetResult(),
            onThirdReleased: () => { });

        await timerAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        BrainCellResult<InternalCellDirectiveResponse> respondResult;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            respondResult = await bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-timer-race-2",
                Caller = caller,
                ElsaInstanceId = wait.ElsaInstanceId,
                BookmarkToken = wait.BookmarkToken,
                WaitId = humanWait.WaitId,
                Choice = "approve",
                AnsweredBy = AnsweredBy.User,
            }, default);
        }

        lockProvider.AcquireCount(instanceKey).Should().Be(3,
            "NextStepAsync (#1), DelayFor timer (#2), and RespondAsync (#3) all serialized on the same lock");

        // Timer expired the wait and finished the run; RespondAsync replays Halt(WaitExpired) without double-running.
        respondResult.Ok.Should().BeTrue();
        respondResult.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);

        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
        events.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(0);
    }

    // ── (4) Answer repeated after success: refused as today ─────────────

    [Test]
    public async Task Repeated_answers_after_save_keep_exact_existing_409_error_codes()
    {
        await using var cell = await CreateCellAsync();

        var stepFlow = await BuildCellAsync(Pool, new[]
        {
            SampleSubFlows.File("two", Flow("", S("a"), S("b"))),
        });
        await using (stepFlow)
        {
            var s1 = await StartAsync(stepFlow, "two");
            var s2 = await stepFlow.NextAsync(s1, "a", Done());
            var repeatStep = await stepFlow.Bridge(b => b.NextStepAsync(NextReq(s1, "a"), default));
            (repeatStep.Ok, repeatStep.StatusCode, repeatStep.Error).Should().Be((false, 409, "stale_bookmark"));

            var done = await stepFlow.NextAsync(s2, "b", Done());
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
            var repeatFinished = await stepFlow.Bridge(b => b.NextStepAsync(NextReq(s2, "b"), default));
            (repeatFinished.Ok, repeatFinished.StatusCode, repeatFinished.Error).Should().Be((false, 409, "instance_finished"));
        }

        var first = await StartAsync(cell, "plan");
        var wait1 = await cell.NextAsync(first, "first", Done());
        var repeatAtWait = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (repeatAtWait.Ok, repeatAtWait.StatusCode, repeatAtWait.Error).Should().Be((false, 409, "awaiting_human"));

        var second = await cell.RespondAsync(wait1, ((InternalCellDecision.AwaitHuman)wait1.Decision).Wait.WaitId, "approve");
        var repeatWaitAtStep = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait1, "approve"), default));
        (repeatWaitAtStep.Ok, repeatWaitAtStep.StatusCode, repeatWaitAtStep.Error).Should().Be((false, 409, "not_awaiting_human"));

        var wait2 = await cell.NextAsync(second, "second", Done());
        wait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        var repeatOldWaitAtNewWait = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait1, "approve"), default));
        (repeatOldWaitAtNewWait.Ok, repeatOldWaitAtNewWait.StatusCode, repeatOldWaitAtNewWait.Error)
            .Should().Be((false, 409, "stale_bookmark"));

        var last = await cell.RespondAsync(wait2, ((InternalCellDecision.AwaitHuman)wait2.Decision).Wait.WaitId, "approve");
        var ended = await cell.NextAsync(last, "last", Done());
        ended.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var repeatWaitAfterRoutedEnd = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait2, "approve"), default));
        repeatWaitAfterRoutedEnd.Ok.Should().BeTrue();
        repeatWaitAfterRoutedEnd.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var plainFirst = await StartAsync(cell, "plain-gate");
        var plainWait = await cell.NextAsync(plainFirst, "first", Done());
        var plainLast = await cell.RespondAsync(plainWait, ((InternalCellDecision.AwaitHuman)plainWait.Decision).Wait.WaitId, "approve");
        var plainEnd = await cell.NextAsync(plainLast, "last", Done());
        plainEnd.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var repeatWaitAfterEnd = await cell.Bridge(b => b.RespondAsync(AnswerReq(plainWait, "approve"), default));
        (repeatWaitAfterEnd.Ok, repeatWaitAfterEnd.StatusCode, repeatWaitAfterEnd.Error)
            .Should().Be((false, 409, "instance_finished"));
    }

    // ── (5) continue and then the answer ────────────────────────────────

    [Test]
    public async Task Continue_and_then_next_step_recovers_a_stuck_step_run()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);

        var continued = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-914",
            ElsaInstanceId = first.ElsaInstanceId,
            Caller = Caller(Pool),
        }, default));
        continued.Ok.Should().BeTrue($"continue failed: {continued.StatusCode} {continued.Error}");
        continued.Value!.BookmarkToken.Should().Be(first.BookmarkToken);

        var advanced = await cell.Bridge(b => b.NextStepAsync(NextReq(continued.Value!, "first"), default));
        advanced.Ok.Should().BeTrue($"next-step after continue failed: {advanced.StatusCode} {advanced.Error}");
        advanced.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
    }

    [Test]
    public async Task Continue_and_then_respond_recovers_a_stuck_human_wait_run()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        var wait = await cell.NextAsync(first, "first", Done());
        await DeleteBookmarkRowAsync(cell, wait.BookmarkToken);

        var continued = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-914",
            ElsaInstanceId = wait.ElsaInstanceId,
            Caller = Caller(Pool),
        }, default));
        continued.Ok.Should().BeTrue($"continue failed: {continued.StatusCode} {continued.Error}");
        continued.Value!.BookmarkToken.Should().Be(wait.BookmarkToken);

        var advanced = await cell.Bridge(b => b.RespondAsync(AnswerReq(continued.Value!, "approve"), default));
        advanced.Ok.Should().BeTrue($"respond after continue failed: {advanced.StatusCode} {advanced.Error}");
        advanced.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");
    }

    [Test]
    public async Task Suspension_expiry_recovers_a_stuck_step_run_without_bookmark_claimed()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");
        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);

        var expired = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-914",
            Caller = Caller(Pool),
            ElsaInstanceId = first.ElsaInstanceId,
            BookmarkToken = first.BookmarkToken,
            ResumeState = ResumeState.Interrupted,
            Expired = true,
        }, default));
        expired.Ok.Should().BeTrue($"expired resume failed: {expired.StatusCode} {expired.Error}");
        expired.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.RunExpired);
    }

    // ── (6) Point 2: coded fan-out deterministic child IDs ──────────────

    [Test]
    public async Task Coded_fan_out_reuses_deterministic_children_after_kill_before_parent_save_and_keeps_legacy_ids()
    {
        await using var sp = await BuildCodedCellAsync();
        var caller = Caller(Pool);

        // Start desktop-issue-cycle with fanout:2 (coded SpawnAsync).
        InternalCellDirectiveResponse start;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var r = await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-fanout-crash",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Fan-out crash", Summary = string.Empty, Labels = new() { "fanout:2", "tamma:chore" }, Language = "csharp" },
                ProtocolVersion = "v2",
            }, default);
            r.Ok.Should().BeTrue($"{r.StatusCode} {r.Error}");
            start = r.Value!;
        }

        // Simulate SIGKILL right after the 2 coded fan-out children were saved, BEFORE parent resumed to AwaitChildren.
        // Note: on a real SIGKILL, the catch block does NOT run (unlike an exception), so we simulate it by leaving
        // the children persisted and aborting via OperationCanceledException (which bypasses the cancellation catch).
        List<string> childrenBeforeContinue;
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            using var killCts = new CancellationTokenSource();
            bridge.BeforeFanOutResumeForTesting = () => { killCts.Cancel(); throw new OperationCanceledException(killCts.Token); };
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-crash",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, killCts.Token)).Should().ThrowAsync<OperationCanceledException>();

            var all = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { start.ElsaInstanceId } })).ToList();
            childrenBeforeContinue = all.Select(c => c.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
            childrenBeforeContinue.Should().HaveCount(2, "both children were already created before the kill");
        }

        // Calling continue must reuse the EXACT same 2 children and create ZERO duplicates!
        InternalCellDirectiveResponse continued;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var r = await bridge.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-fanout-crash",
                ElsaInstanceId = start.ElsaInstanceId,
                Caller = caller,
            }, default);
            r.Ok.Should().BeTrue($"{r.StatusCode} {r.Error}");
            continued = r.Value!;

            var spawned = continued.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
            spawned.Select(c => c.ElsaInstanceId).OrderBy(x => x, StringComparer.Ordinal)
                .Should().Equal(childrenBeforeContinue, "continue must reuse the existing children, never create a second set");

            var allAfter = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { start.ElsaInstanceId } })).ToList();
            allAfter.Should().HaveCount(2, "no duplicate child instances may exist");
        }

        // Complete both children and fan-in the parent.
        var children = ((InternalCellDecision.SpawnSubWorkflows)continued.Decision).Body.Children;
        foreach (var child in children)
        {
            using var scope = sp.CreateScope();
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var bm = child.BookmarkToken;
            var stage = child.Step.StageId;
            uint seq = 1;
            InternalCellDirectiveResponse? childResp = null;
            for (var guard = 0; guard < 6; guard++)
            {
                var r = await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-fanout-crash",
                    Caller = caller,
                    ElsaInstanceId = child.ElsaInstanceId,
                    BookmarkToken = bm,
                    StepSeq = seq++,
                    StageId = stage,
                    Receipt = ValidReceipt(testsPassed: true, lintPassed: true),
                }, default);
                r.Ok.Should().BeTrue($"child stage '{stage}' failed: {r.StatusCode} {r.Error}");
                childResp = r.Value!;
                if (childResp.Decision is InternalCellDecision.Complete) break;
                var nextStep = childResp.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
                bm = childResp.BookmarkToken;
                stage = nextStep.StageId;
            }
            childResp!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        }

        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var joined = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-crash",
                Caller = caller,
                ElsaInstanceId = continued.ElsaInstanceId,
                BookmarkToken = continued.BookmarkToken,
                StepSeq = 2,
                StageId = "implement",
                Receipt = ValidReceipt(),
                Children = children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList(),
            }, default);
            joined.Ok.Should().BeTrue($"fan-in failed: {joined.StatusCode} {joined.Error}");
        }

        // Legacy compatibility: a run ALREADY waiting at AwaitChildren with an old non-deterministic
        // random child ID must still continue and fan-in cleanly.
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var legacyStart = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-fanout-legacy",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Legacy fan-out", Summary = string.Empty, Labels = new() { "fanout:2", "tamma:chore" }, Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
            var legacySpawn = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-legacy",
                Caller = caller,
                ElsaInstanceId = legacyStart.ElsaInstanceId,
                BookmarkToken = legacyStart.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
            var spawnedChildren = ((InternalCellDecision.SpawnSubWorkflows)legacySpawn.Decision).Body.Children;

            // Complete both children via the bridge, then rewrite child 0's ID in the persisted parent
            // state & instance store to a legacy non-deterministic random ID to prove runs already
            // waiting at AwaitChildren with old random IDs still show up in ActiveAsync and fan-in cleanly.
            foreach (var child in spawnedChildren)
            {
                var c1 = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-fanout-legacy", Caller = caller, ElsaInstanceId = child.ElsaInstanceId,
                    BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = child.Step.StageId,
                    Receipt = ValidReceipt(),
                }, default)).Value!;
                var c2 = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-fanout-legacy", Caller = caller, ElsaInstanceId = c1.ElsaInstanceId,
                    BookmarkToken = c1.BookmarkToken, StepSeq = 2, StageId = ((InternalCellDecision.Execute)c1.Decision).Step.StageId,
                    Receipt = ValidReceipt(testsPassed: true, lintPassed: true),
                }, default)).Value!;
                c2.Decision.Should().BeOfType<InternalCellDecision.Complete>();
            }

            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var stateSerializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            var parentInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = legacyStart.ElsaInstanceId }))!;
            var oldId = spawnedChildren[0].ElsaInstanceId;
            var legacyRandomId = "legacy-rand-" + Guid.NewGuid().ToString("N")[..12];
            var serialized = stateSerializer.Serialize(parentInst.WorkflowState);
            parentInst.WorkflowState = stateSerializer.Deserialize(
                serialized.Replace(oldId, legacyRandomId, StringComparison.Ordinal));
            await instStore.SaveAsync(parentInst);

            var oldChildInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = oldId }))!;
            var childSerialized = stateSerializer.Serialize(oldChildInst.WorkflowState);
            var legacyChildState = stateSerializer.Deserialize(
                childSerialized.Replace(oldId, legacyRandomId, StringComparison.Ordinal));
            await instStore.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = legacyRandomId,
                DefinitionId = oldChildInst.DefinitionId,
                DefinitionVersionId = oldChildInst.DefinitionVersionId,
                ParentWorkflowInstanceId = legacyStart.ElsaInstanceId,
                Status = oldChildInst.Status,
                SubStatus = oldChildInst.SubStatus,
                WorkflowState = legacyChildState,
                CreatedAt = oldChildInst.CreatedAt,
                UpdatedAt = oldChildInst.UpdatedAt,
            });

            var legacyChildIds = new[] { legacyRandomId, spawnedChildren[1].ElsaInstanceId };
            var legacyJoin = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-legacy",
                Caller = caller,
                ElsaInstanceId = legacySpawn.ElsaInstanceId,
                BookmarkToken = legacySpawn.BookmarkToken,
                StepSeq = 2,
                StageId = "implement",
                Receipt = ValidReceipt(),
                Children = legacyChildIds.Select(id => new InternalChildResult { ElsaInstanceId = id, Outcome = ChildOutcome.Completed }).ToList(),
            }, default);
            legacyJoin.Ok.Should().BeTrue($"legacy fan-in failed: {legacyJoin.StatusCode} {legacyJoin.Error}");
        }
    }

    // ── (7) Point 3: deterministic SaaS event IDs & EventRepository dedup ──

    [Test]
    public async Task Brain_event_ids_are_deterministic_on_replay_unique_across_honest_loops_and_deduplicated_by_EventRepository()
    {
        var capture = new EventCaptureHandler();
        await using var cell = await CreateCellAsync(pool: CellPool.Saas, eventApi: capture);

        // Start a retry-loop flow, fail "work" twice (same stage twice!), then succeed -> complete.
        var s0 = await StartAsync(cell, "retry-loop", CellPool.Saas);
        var s1 = await cell.Bridge(b => b.NextStepAsync(NextReq(s0, "work", receipt: new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer }, pool: CellPool.Saas), default));
        s1.Ok.Should().BeTrue();
        var s2 = await cell.Bridge(b => b.NextStepAsync(NextReq(s1.Value!, "work", receipt: Done(), pool: CellPool.Saas), default));
        s2.Ok.Should().BeTrue();
        var s3 = await cell.Bridge(b => b.NextStepAsync(NextReq(s2.Value!, "last", receipt: Done(), pool: CellPool.Saas), default));
        s3.Ok.Should().BeTrue();

        var allEmitted = capture.Events;
        allEmitted.Should().NotBeEmpty();
        allEmitted.Should().OnlyContain(e => e.Id != Guid.Empty);
        // Honest events across a same-stage retry loop must NEVER share an Id.
        allEmitted.Select(e => e.Id).Should().OnlyHaveUniqueItems(
            "every honest brain event (even repeated stages in a retry loop) must have a unique deterministic Id");

        // Replaying the exact same ledger/stream position produces identical IDs.
        DesktopEventLedger.LedgerEventId(s0.ElsaInstanceId, 3, "BRAIN.STAGE.CHANGED")
            .Should().Be(DesktopEventLedger.LedgerEventId(s0.ElsaInstanceId, 3, "BRAIN.STAGE.CHANGED"));
        DesktopEventLedger.LedgerEventId(s0.ElsaInstanceId, 3, "BRAIN.STAGE.CHANGED")
            .Should().NotBe(DesktopEventLedger.LedgerEventId(s0.ElsaInstanceId, 4, "BRAIN.STAGE.CHANGED"));
        DesktopEventLedger.StreamEventId(s0.ElsaInstanceId, 1, BrainWaitEvents.StepWaiting)
            .Should().Be(DesktopEventLedger.StreamEventId(s0.ElsaInstanceId, 1, BrainWaitEvents.StepWaiting));
        DesktopEventLedger.StreamEventId(s0.ElsaInstanceId, 1, BrainWaitEvents.StepWaiting)
            .Should().NotBe(DesktopEventLedger.StreamEventId(s0.ElsaInstanceId, 2, BrainWaitEvents.StepWaiting));

        // Prove EventRepository.AppendAsync really drops equal IDs (1 row stored when appended twice).
        var tenantId = Guid.NewGuid();
        var dbName = "tamma-dedup-" + Guid.NewGuid().ToString("N");
        var dbOpts = new DbContextOptionsBuilder<TenantDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new Mock<ITenantDbContextFactory>();
        factory.Setup(f => f.CreateAsync(tenantId, It.IsAny<CancellationToken>()))
            .Returns(() => new ValueTask<TenantDbContext>(new TenantDbContext(dbOpts)));
        var tc = new Mock<ITenantContext>();
        tc.SetupGet(x => x.TenantId).Returns(tenantId);
        var repo = new EventRepository(factory.Object, tc.Object);

        var dupId = DesktopEventLedger.LedgerEventId(s0.ElsaInstanceId, 1, "BRAIN.RUN.FINISHED");
        await repo.AppendAsync(new DomainEvent { Id = dupId, TenantId = tenantId, Type = "BRAIN.RUN.FINISHED", Data = "{}", Tags = "{}", Metadata = "{}" });
        await repo.AppendAsync(new DomainEvent { Id = dupId, TenantId = tenantId, Type = "BRAIN.RUN.FINISHED", Data = "{}", Tags = "{}", Metadata = "{}" });

        await using var verifyDb = new TenantDbContext(dbOpts);
        (await verifyDb.DomainEvents.CountAsync(e => e.Id == dupId)).Should().Be(1,
            "EventRepository.AppendAsync must drop duplicate events carrying the same deterministic Id");
    }

    // ── (8) Point 4: missing Elsa.Delay bookmark repair ─────────────────

    [Test]
    public async Task Missing_Elsa_Delay_bookmark_row_is_repaired_and_question_expires()
    {
        await using var sp = await BuildCodedCellAsync();
        var caller = Caller(Pool);

        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-delay-repair",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Delay repair",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-delay-repair",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Delete the Elsa.Delay row AND clear its in-memory timer (simulating a kill that lost the
        // timeout bookmark row followed by a process restart!).
        using (var scope = sp.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var delayBm = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = wait.ElsaInstanceId }))
                .Single(b => b.Name == "Elsa.Delay");
            await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = delayBm.Id });
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { delayBm.Id });

            (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = wait.ElsaInstanceId }))
                .Should().NotContain(b => b.Name == "Elsa.Delay");
        }

        // Startup repair restores the missing Elsa.Delay row and re-arms SingleFireScheduler.
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var repaired = await bridge.RepairMissingDelayBookmarksAsync(default);
            repaired.Should().Be(1);
        }

        // Wait for the repaired timer to fire and expire the question.
        await ElsaRuntimeHarness.WaitForFinishedAsync(sp, wait.ElsaInstanceId);
        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static StepReceipt ValidReceipt(bool? testsPassed = null, bool? lintPassed = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        TestsPassed = testsPassed,
        LintPassed = lintPassed,
    };

    private static async Task<List<DesktopRunEvent>> EventsOfSpAsync(ServiceProvider sp, string instanceId)
    {
        using var scope = sp.CreateScope();
        var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        return DesktopEventLedger.ReadEvents(inst.WorkflowState);
    }

    private static async Task<ServiceProvider> BuildCodedCellAsync(Action<IServiceCollection>? customize = null)
    {
        IServiceCollection services = new ServiceCollection();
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
        services.AddSingleFireScheduler();
        WrapRuntimeWithDistributedLock(services);
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = Pool, CellId = "coded-fanout-cell",
            Key = new byte[32], PackVersion = "tamma-elsa@test", EnableFullV3 = true,
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        customize?.Invoke(services);
        var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);
        await SampleFlowCell.SeedAsync(sp);
        return sp;
    }

    private static void WrapRuntimeWithDistributedLock(IServiceCollection services)
    {
        var runtimeDesc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(runtimeDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowRuntime),
            sp =>
            {
                var inner = runtimeDesc switch
                {
                    { ImplementationInstance: IWorkflowRuntime i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowRuntime)f(sp),
                    { ImplementationType: { } t } => (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return new DistributedLockingWorkflowRuntime(
                    inner,
                    sp.GetService<IDistributedLockProvider>(),
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromSeconds(10),
                    sp.GetService<IWorkflowScheduler>(),
                    claimFence: sp.GetService<IRunClaimFence>());
            },
            runtimeDesc.Lifetime));
    }

    private sealed class EventCaptureHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(Guid Id, string Type)> _events = new();
        public List<(Guid Id, string Type)> Events => _events.ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("events", out var arr))
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var g) ? g : Guid.Empty;
                        var type = el.TryGetProperty("eventType", out var tEl) ? tEl.GetString() ?? "" : "";
                        _events.Enqueue((id, type));
                    }
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    private sealed class ContendingDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _arrivals = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (Func<Task> OnSecondHeld, Action OnThirdArrived, Action OnThirdReleased)> _hooks = new(StringComparer.Ordinal);

        public int AcquireCount(string name) => _counts.GetValueOrDefault(name, 0);

        public void ConfigureContention(string name, Func<Task> onSecondHeld, Action onThirdArrived, Action onThirdReleased)
            => _hooks[name] = (onSecondHeld, onThirdArrived, onThirdReleased);

        public IDistributedLock CreateLock(string name)
            => new GateLock(name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), _counts, _arrivals, _hooks);

        private sealed class GateLock(
            string name,
            SemaphoreSlim gate,
            ConcurrentDictionary<string, int> counts,
            ConcurrentDictionary<string, int> arrivals,
            ConcurrentDictionary<string, (Func<Task> OnSecondHeld, Action OnThirdArrived, Action OnThirdReleased)> hooks) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                var arrival = arrivals.AddOrUpdate(name, 1, (_, c) => c + 1);
                if (arrival == 3 && hooks.TryGetValue(name, out var h3))
                    h3.OnThirdArrived();

                var ok = timeout is null || timeout == Timeout.InfiniteTimeSpan
                    ? await WaitForeverAsync(cancellationToken)
                    : await gate.WaitAsync(timeout.Value, cancellationToken);
                if (!ok) throw new TimeoutException($"Timed out waiting for lock '{name}'.");

                var acquired = counts.AddOrUpdate(name, 1, (_, c) => c + 1);
                if (acquired == 2 && hooks.TryGetValue(name, out var h2))
                    await h2.OnSecondHeld();

                Action? onRelease = acquired == 3 && hooks.TryGetValue(name, out var hr) ? hr.OnThirdReleased : null;
                return new Handle(gate, onRelease);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => await AcquireAsync(timeout, cancellationToken);

            private async Task<bool> WaitForeverAsync(CancellationToken ct)
            {
                await gate.WaitAsync(ct);
                return true;
            }

            private sealed class Handle(SemaphoreSlim gate, Action? onRelease) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        gate.Release();
                        onRelease?.Invoke();
                    }
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }
}
