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
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Results;
using Elsa.Workflows.State;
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
        Action<IServiceCollection>? change = null, CellPool pool = Pool, HttpMessageHandler? eventApi = null,
        bool resumeUnclaimed = true)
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
        }, eventApi: eventApi, change: services =>
        {
            if (resumeUnclaimed)
            {
                var existing = services.LastOrDefault(d => d.ServiceType == typeof(BrainCellOptions))?.ImplementationInstance as BrainCellOptions;
                if (existing is not null)
                    existing.ResumeUnclaimed = true;
            }
            change?.Invoke(services);
        });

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
        var acqA = (await fence.AcquireAsync("inst-fence-1", createIfMissing: true, CancellationToken.None))!;
        using var scopeA = WorkflowRunClaimContext.Push(new RunClaimLease("inst-fence-1", acqA.Generation, CancellationToken.None, fence));

        // Owner B takes over and bumps generation.
        var acqB = (await fence.AcquireAsync("inst-fence-1", createIfMissing: false, CancellationToken.None))!;
        acqB.Generation.Should().BeGreaterThan(acqA.Generation);

        // Owner A's ambient FlushFence must now refuse event drains.
        EventPersistenceMiddleware.FlushFence.Value.Should().NotBeNull();
        (await EventPersistenceMiddleware.FlushFence.Value!(CancellationToken.None)).Should().BeFalse();
        await FluentActions.Awaiting(() => WorkflowRunClaimContext.ThrowIfLostAsync(CancellationToken.None))
            .Should().ThrowAsync<RunClaimLostException>();
    }

    [Test]
    public async Task Caller_OperationCanceledException_propagates_while_lock_loss_returns_503()
    {
        await using var sp = await BuildCodedCellAsync();
        var caller = Caller(Pool);

        InternalCellDirectiveResponse start;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-caller-cancel",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Caller cancel",
                    Summary = string.Empty,
                    Labels = new() { "fanout:2", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
        }

        // Throwing OperationCanceledException inside a bridge call when the lock was NOT lost
        // must propagate OperationCanceledException (not be swallowed into 503 instance_unavailable).
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new OperationCanceledException("simulated cut-off request");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-caller-cancel",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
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

        // Simulate an earlier new-cell kill right after atomically claiming the human-wait bookmark + storing "approve".
        using (var scope = sp.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var prevClaim = (await fence.AcquireAsync(wait.ElsaInstanceId, createIfMissing: false, default))!;
            var approveJson = JsonSerializer.Serialize(new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                [DesktopStepMailbox.InputHumanAnsweredBy] = "user",
                [DesktopStepMailbox.InputHumanChoice] = "approve",
                [DesktopStepMailbox.InputHumanWaitId] = humanWait.WaitId,
            });
            var claimed = await fence.TryClaimBookmarkAsync(
                wait.ElsaInstanceId, prevClaim.Generation, wait.BookmarkToken, approveJson,
                allowUnclaimedRecovery: false,
                deleteBookmarkFallback: async t => await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = wait.BookmarkToken }, t) > 0,
                default);
            claimed.Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);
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
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var prevClaim = (await fence.AcquireAsync(wait.ElsaInstanceId, createIfMissing: false, default))!;
            var approveJson = JsonSerializer.Serialize(new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                [DesktopStepMailbox.InputHumanAnsweredBy] = "user",
                [DesktopStepMailbox.InputHumanChoice] = "approve",
                [DesktopStepMailbox.InputHumanWaitId] = humanWait.WaitId,
            });
            var claimed = await fence.TryClaimBookmarkAsync(
                wait.ElsaInstanceId, prevClaim.Generation, wait.BookmarkToken, approveJson,
                allowUnclaimedRecovery: false,
                deleteBookmarkFallback: async t => await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = wait.BookmarkToken }, t) > 0,
                default);
            claimed.Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);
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

        // Replaying the exact same wait/content produces identical IDs (no timestamp or seq counter);
        // changing the choice or turn anchor produces a distinct ID.
        var approveId = DesktopEventLedger.LedgerEventId(
            s0.ElsaInstanceId, "bm-wait-1", "BRAIN.RUN.RESUMED", waitId: "w-1", choice: "approve", answeredBy: "user");
        approveId.Should().Be(DesktopEventLedger.LedgerEventId(
            s0.ElsaInstanceId, "bm-wait-1", "BRAIN.RUN.RESUMED", waitId: "w-1", choice: "approve", answeredBy: "user"));
        approveId.Should().NotBe(DesktopEventLedger.LedgerEventId(
            s0.ElsaInstanceId, "bm-wait-1", "BRAIN.RUN.RESUMED", waitId: "w-1", choice: "decline", answeredBy: "user"));
        approveId.Should().NotBe(DesktopEventLedger.LedgerEventId(
            s0.ElsaInstanceId, "bm-wait-2", "BRAIN.RUN.RESUMED", waitId: "w-1", choice: "approve", answeredBy: "user"));

        var streamA = DesktopEventLedger.StreamEventId(
            s0.ElsaInstanceId, "bm-step-1", BrainWaitEvents.StepWaiting, "work", "info",
            new Dictionary<string, object?> { ["seq"] = 1, ["waitedMs"] = 10, ["stage"] = "work" });
        var streamB = DesktopEventLedger.StreamEventId(
            s0.ElsaInstanceId, "bm-step-1", BrainWaitEvents.StepWaiting, "work", "info",
            new Dictionary<string, object?> { ["seq"] = 99, ["waitedMs"] = 9999, ["stage"] = "work" });
        streamA.Should().Be(streamB, "timing and sequence counters must not change deterministic stream event ids");
        streamA.Should().NotBe(DesktopEventLedger.StreamEventId(
            s0.ElsaInstanceId, "bm-step-2", BrainWaitEvents.StepWaiting, "work", "info",
            new Dictionary<string, object?> { ["stage"] = "work" }));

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

        await repo.AppendAsync(new DomainEvent { Id = approveId, TenantId = tenantId, Type = "BRAIN.RUN.RESUMED", Data = "{}", Tags = "{}", Metadata = "{}" });
        await repo.AppendAsync(new DomainEvent { Id = approveId, TenantId = tenantId, Type = "BRAIN.RUN.RESUMED", Data = "{}", Tags = "{}", Metadata = "{}" });

        await using var verifyDb = new TenantDbContext(dbOpts);
        (await verifyDb.DomainEvents.CountAsync(e => e.Id == approveId)).Should().Be(1,
            "EventRepository.AppendAsync must drop duplicate events carrying the same deterministic Id");
    }

    [Test]
    public async Task Ordinary_non_brain_agent_events_still_arrive()
    {
        var capture = new EventCaptureHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton<IConfiguration>(cfg);
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Saas);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, cfg));
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        var runner = sp.GetRequiredService<IWorkflowRunner>();
        var result = await runner.RunAsync(new EmitOrdinaryAgentEventActivity());
        result.WorkflowState.Status.Should().Be(WorkflowStatus.Finished);

        capture.Events.Should().ContainSingle(e => e.Type == "AGENT.ORDINARY.TEST");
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

    // ── (9) Round 3 Point 2: transient failure inside SpawnAsync catch ──

    [Test]
    public async Task Coded_fan_out_keeps_started_children_on_transient_failure_and_recovers_on_retry()
    {
        await using var sp = await BuildCodedCellAsync();
        var caller = Caller(Pool);

        InternalCellDirectiveResponse start;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-fanout-transient",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Fan-out transient error",
                    Summary = string.Empty,
                    Labels = new() { "fanout:2", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
        }

        // Throw a non-cancellation error AFTER the 2 children were created so execution goes
        // straight through SpawnAsync's catch block and returns 500 fan_out_failed.
        List<string> childrenAfterFailure;
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new InvalidOperationException("transient DB hiccup");
            var failed = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-transient",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default);
            (failed.Ok, failed.StatusCode, failed.Error).Should().Be((false, 500, "fan_out_failed"));

            var all = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { start.ElsaInstanceId } })).ToList();
            all.Should().HaveCount(2);
            all.Should().OnlyContain(c => c.SubStatus == WorkflowSubStatus.Suspended,
                "started children must stay suspended instead of being cancelled into a permanent fan_out_failed loop");
            childrenAfterFailure = all.Select(c => c.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        // Retry via ContinueAsync: must pick up the exact same 2 children and advance to AwaitChildren!
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var recovered = await bridge.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-fanout-transient",
                ElsaInstanceId = start.ElsaInstanceId,
                Caller = caller,
            }, default);
            recovered.Ok.Should().BeTrue($"retry after SpawnAsync catch failed: {recovered.StatusCode} {recovered.Error}");
            var spawned = recovered.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
            spawned.Select(c => c.ElsaInstanceId).OrderBy(x => x, StringComparer.Ordinal)
                .Should().Equal(childrenAfterFailure);
        }
    }

    // ── (10) Round 4 Point 1: TAMMA_BRAIN_CELL_RESUME_UNCLAIMED switch ──

    [Test]
    public async Task Unclaimed_missing_bookmark_is_refused_untouched_when_ResumeUnclaimed_is_off_and_freed_when_on()
    {
        // Verify env var binding defaults to false and honors TAMMA_BRAIN_CELL_RESUME_UNCLAIMED=true.
        var baseKey = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var defaultCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CELL_POOL"] = "desktop",
                ["CELL_ID"] = "cell-switch-test",
                ["TAMMA_BRAIN_CELL_KEY"] = baseKey,
            })
            .Build();
        BrainCellOptions.FromConfiguration(defaultCfg).ResumeUnclaimed
            .Should().BeFalse("must default OFF for mixed-image rolling deploy");

        var enabledCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CELL_POOL"] = "desktop",
                ["CELL_ID"] = "cell-switch-test",
                ["TAMMA_BRAIN_CELL_KEY"] = baseKey,
                ["TAMMA_BRAIN_CELL_RESUME_UNCLAIMED"] = "true",
            })
            .Build();
        BrainCellOptions.FromConfiguration(enabledCfg).ResumeUnclaimed.Should().BeTrue();

        var fence = new InMemoryRunClaimFence();
        await using var cellOff = await CreateCellAsync(
            resumeUnclaimed: false,
            change: services => services.AddSingleton<IRunClaimFence>(fence));

        var first = await StartAsync(cellOff, "plan");
        // Simulate an OLD cell deleting the bookmark row without recording a fenced claim,
        // and leave an orphan bookmark row behind.
        await DeleteBookmarkRowAsync(cellOff, first.BookmarkToken);
        using (var scope = cellOff.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
            {
                Id = "orphan-must-stay-untouched",
                WorkflowInstanceId = first.ElsaInstanceId,
                ActivityTypeName = WaitForHumanResponseActivity.HumanWaitBookmarkName,
                Hash = "orphan-hash",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        // With ResumeUnclaimed OFF (default): refused with today's 409 bookmark_claimed and ZERO changes!
        var refused = await cellOff.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (refused.Ok, refused.StatusCode, refused.Error).Should().Be((false, 409, "bookmark_claimed"));
        (await BookmarksOfAsync(cellOff, first.ElsaInstanceId))
            .Select(b => b.Id).Should().Contain("orphan-must-stay-untouched",
                "when ResumeUnclaimed is off, nothing on the unclaimed run may be modified or pruned");

        // A claim recorded by a NEW cell resumes immediately even when ResumeUnclaimed is OFF!
        var fencedRun = await StartAsync(cellOff, "plan");
        using (var scope = cellOff.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill right after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(NextReq(fencedRun, "first"), default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(fencedRun.ElsaInstanceId).Should().BeTrue();
        var resumedFenced = await cellOff.Bridge(b => b.NextStepAsync(NextReq(fencedRun, "first"), default));
        resumedFenced.Ok.Should().BeTrue($"fenced claim must resume immediately with switch off: {resumedFenced.StatusCode} {resumedFenced.Error}");
        fence.HasStoredInput(fencedRun.ElsaInstanceId).Should().BeFalse("stored input must be cleared once next state is saved");

        // With ResumeUnclaimed ON: a run stuck before the fix (no claim row at all) IS freed!
        await using var cellOn = await CreateCellAsync(resumeUnclaimed: true);
        var stuck = await StartAsync(cellOn, "plan");
        await DeleteBookmarkRowAsync(cellOn, stuck.BookmarkToken);

        var freed = await cellOn.Bridge(b => b.NextStepAsync(NextReq(stuck, "first"), default));
        freed.Ok.Should().BeTrue($"ResumeUnclaimed=true must free pre-fix stuck run: {freed.StatusCode} {freed.Error}");
        freed.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
    }

    // ── (11) Round 3 Point 4: eraser & retention claims, tombstones, unknown ids ──

    [Test]
    public async Task Seat_eraser_and_retention_take_claims_keep_tombstones_and_skip_unknown_ids()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        IServiceProvider? providerRef = null;
        var fence = new InMemoryRunClaimFence(clock, async (id, ct) =>
        {
            using var scope = providerRef!.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = id }, ct) is not null;
        });

        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<DesktopCellRetentionMetrics>();
            services.AddScoped<BrainCellSeatEraser>();
        });
        providerRef = sp;
        var caller = Caller(Pool);

        // Unknown instance id must NOT create a claim row.
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var unknown = await bridge.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-unknown",
                ElsaInstanceId = "does-not-exist-916",
                Caller = caller,
            }, default);
            (unknown.Ok, unknown.StatusCode, unknown.Error).Should().Be((false, 404, "unknown_instance"));
        }
        fence.Contains("does-not-exist-916").Should().BeFalse("unknown ids must never create claim rows");

        // Start a run, take a prior writer generation, then erase the seat: eraser bumps generation
        // (invalidating the prior writer) and leaves a tombstone behind.
        InternalCellDirectiveResponse run;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            run = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-erase-fence",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Erase fence", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
        }

        var priorWriter = (await fence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, default))!;
        using (var scope = sp.CreateScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
            var erased = await eraser.EraseAsync(caller, default);
            erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
            erased.Value!.Deleted.Should().Be(1);
        }

        (await fence.IsCurrentAsync(run.ElsaInstanceId, priorWriter.Generation, default)).Should().BeFalse(
            "erasing must bump the run's claim generation so a late writer is fenced out");
        fence.Contains(run.ElsaInstanceId).Should().BeTrue(
            "erasing must leave a tombstone claim row behind until no late writer is possible");

        // Tombstone retention is 7 days (DefaultTombstoneRetention).
        PostgresRunClaimFence.DefaultTombstoneRetention.Should().Be(TimeSpan.FromDays(7));
        (await fence.PruneExpiredTombstonesAsync(clock.GetUtcNow() - PostgresRunClaimFence.DefaultTombstoneRetention, default))
            .Should().Be(0);
        clock.Advance(PostgresRunClaimFence.DefaultTombstoneRetention + TimeSpan.FromMinutes(1));
        (await fence.PruneExpiredTombstonesAsync(clock.GetUtcNow() - PostgresRunClaimFence.DefaultTombstoneRetention, default))
            .Should().Be(1);
        fence.Contains(run.ElsaInstanceId).Should().BeFalse();
    }

    [Test]
    public async Task Eraser_and_retention_pass_claim_into_BulkDelete_and_fail_when_another_writer_bumps_claim()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        IServiceProvider? providerRef = null;
        var fence = new InMemoryRunClaimFence(clock, async (id, ct) =>
        {
            using var scope = providerRef!.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = id }, ct) is not null;
        });

        var bumpBeforeDelete = false;
        var observedLeasesInBulkDelete = 0;

        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<DesktopCellRetentionMetrics>();
            services.AddScoped<BrainCellSeatEraser>();

            var mgrDesc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceManager));
            services.Remove(mgrDesc);
            services.Add(new ServiceDescriptor(
                typeof(IWorkflowInstanceManager),
                s =>
                {
                    var inner = mgrDesc.ImplementationFactory is not null
                        ? (IWorkflowInstanceManager)mgrDesc.ImplementationFactory(s)
                        : (IWorkflowInstanceManager)ActivatorUtilities.CreateInstance(s, mgrDesc.ImplementationType!);
                    return BulkDeleteProxy.Wrap(inner, async (ids, ct) =>
                    {
                        var leases = WorkflowRunClaimContext.CurrentLeases;
                        if (leases.Count > 0) Interlocked.Increment(ref observedLeasesInBulkDelete);
                        if (bumpBeforeDelete)
                        {
                            foreach (var id in ids)
                                await fence.AcquireAsync(id, createIfMissing: false, ct);
                            await WorkflowRunClaimContext.ThrowIfLostAsync(ct);
                        }
                    });
                },
                mgrDesc.Lifetime));
        });
        providerRef = sp;
        var caller = Caller(Pool);

        InternalCellDirectiveResponse run;
        using (var scope = sp.CreateScope())
        {
            run = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
            {
                RunId = "run-delete-fenced",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Delete fence", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
        }

        // 1. Eraser: another writer takes a newer claim before BulkDeleteAsync -> erase fails (503 seat_busy), run stays!
        bumpBeforeDelete = true;
        using (var scope = sp.CreateScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
            var erased = await eraser.EraseAsync(caller, default);
            (erased.Ok, erased.StatusCode, erased.Error).Should().Be((false, 503, "seat_busy"));
        }
        observedLeasesInBulkDelete.Should().Be(1, "AsyncLocal claim lease must reach BrainCellSeatEraser's BulkDeleteAsync");
        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId })).Should().NotBeNull();
        }

        // 2. Retention: advance past retention window; another writer bumps claim before BulkDeleteAsync -> delete fails, run stays!
        clock.Advance(TimeSpan.FromHours(BrainCellOptions.DefaultRunRetentionHours + 2));
        var retention = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            clock,
            sp.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        var deleted = await retention.SweepOnceAsync(default);
        deleted.Should().Be(0);
        observedLeasesInBulkDelete.Should().Be(2, "AsyncLocal claim lease must reach DesktopCellRetentionService's BulkDeleteAsync");
        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId })).Should().NotBeNull();
        }
    }

    // ── (12) Round 5 Point 1: first accepted answer counts, stored with claim ──

    [Test]
    public async Task Approve_killed_after_claim_then_decline_runs_approve_and_rejects_decline_with_409()
    {
        var capture = new EventCaptureHandler();
        var fence = new InMemoryRunClaimFence();
        await using var cell = await CreateCellAsync(
            pool: CellPool.Saas,
            eventApi: capture,
            resumeUnclaimed: false,
            change: services => services.AddSingleton<IRunClaimFence>(fence));

        var s0 = await StartAsync(cell, "plan", CellPool.Saas);
        var wait = await cell.NextAsync(s0, "first", Done());
        wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Approve claims the bookmark and stores the answer in the claim row, then dies right after claim.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill right after claim");
            await FluentActions.Awaiting(() => bridge.RespondAsync(AnswerReq(wait, "approve", CellPool.Saas), default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        (await BookmarksOfAsync(cell, wait.ElsaInstanceId)).Select(b => b.Id).Should().NotContain(wait.BookmarkToken);
        fence.HasStoredInput(wait.ElsaInstanceId).Should().BeTrue();

        // A differing answer ("decline") arrives: the stored "approve" MUST execute and advance the run
        // to stage "second", while "decline" is NOT reported as accepted (returns 409 not_awaiting_human).
        var declined = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "decline", CellPool.Saas), default));
        (declined.Ok, declined.StatusCode, declined.Error).Should().Be((false, 409, "not_awaiting_human"));

        fence.HasStoredInput(wait.ElsaInstanceId).Should().BeFalse("stored input must be cleared once next state is saved");

        // Verify the run moved to Execute("second") (approve took effect!) and only "approve" was emitted.
        var continued = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-914",
            ElsaInstanceId = wait.ElsaInstanceId,
            Caller = Caller(CellPool.Saas),
        }, default));
        continued.Ok.Should().BeTrue($"{continued.StatusCode} {continued.Error}");
        continued.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");

        var resumedEvents = capture.Events.Where(e => e.Type == "BRAIN.RUN.RESUMED").ToList();
        resumedEvents.Should().ContainSingle("only the first accepted answer (approve) may run and emit");
        resumedEvents[0].RawJson.Should().Contain("\"approve\"");
        resumedEvents[0].RawJson.Should().NotContain("\"decline\"");
    }

    [Test]
    public async Task Managed_exception_after_claim_keeps_stored_input_and_finishes_on_retry_without_replacement()
    {
        var fence = new InMemoryRunClaimFence();
        var failNextBookmarkSave = false;
        await using var cell = await CreateCellAsync(
            pool: CellPool.Saas,
            resumeUnclaimed: false,
            change: services =>
            {
                services.AddSingleton<IRunClaimFence>(fence);
                var bmDesc = services.Last(d => d.ServiceType == typeof(IBookmarkStore));
                services.Remove(bmDesc);
                services.Add(new ServiceDescriptor(
                    typeof(IBookmarkStore),
                    sp =>
                    {
                        var inner = bmDesc.ImplementationFactory is not null
                            ? (IBookmarkStore)bmDesc.ImplementationFactory(sp)
                            : (IBookmarkStore)ActivatorUtilities.CreateInstance(sp, bmDesc.ImplementationType!);
                        return new AbortOnBookmarkSaveStore(inner, () => failNextBookmarkSave,
                            () => new InvalidOperationException("transient bookmark store error"));
                    },
                    bmDesc.Lifetime));
            });

        // Case A: after a transient exception, the stored "approve" stays and a different answer ("decline")
        // finishes "approve" without replacing it (returning 409 not_awaiting_human).
        var s0 = await StartAsync(cell, "plan", CellPool.Saas);
        var wait = await cell.NextAsync(s0, "first", Done());
        wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        string preFailStateJson;
        using (var scope = cell.Services.CreateScope())
        {
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            preFailStateJson = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(inst.WorkflowState);
        }

        failNextBookmarkSave = true;
        await FluentActions.Awaiting(() => cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve", CellPool.Saas), default)))
            .Should().ThrowAsync<InvalidOperationException>();
        failNextBookmarkSave = false;

        (await BookmarksOfAsync(cell, wait.ElsaInstanceId)).Select(b => b.Id).Should().NotContain(wait.BookmarkToken,
            "claimed bookmark row is never restored after a transient exception");
        fence.HasStoredInput(wait.ElsaInstanceId).Should().BeTrue(
            "stored claim input stays until saved state consumes the claimed bookmark");

        // Restore in-memory WorkflowState (modeling DB rollback) and send a differing answer ("decline"):
        // stored "approve" finishes first -> run advances to "second", "decline" is rejected with 409.
        using (var scope = cell.Services.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            inst.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(preFailStateJson);
            await instStore.SaveAsync(inst);
        }
        var declined = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "decline", CellPool.Saas), default));
        (declined.Ok, declined.StatusCode, declined.Error).Should().Be((false, 409, "not_awaiting_human"));
        fence.HasStoredInput(wait.ElsaInstanceId).Should().BeFalse("stored input cleared once state advanced");

        var contA = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-914",
            ElsaInstanceId = wait.ElsaInstanceId,
            Caller = Caller(CellPool.Saas),
        }, default));
        contA.Ok.Should().BeTrue($"{contA.StatusCode} {contA.Error}");
        contA.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");

        // Case B: retrying the SAME answer ("approve") after a transient exception goes through cleanly.
        var s1 = await StartAsync(cell, "plan", CellPool.Saas);
        var waitB = await cell.NextAsync(s1, "first", Done());
        string preFailStateJsonB;
        using (var scope = cell.Services.CreateScope())
        {
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = waitB.ElsaInstanceId }))!;
            preFailStateJsonB = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(inst.WorkflowState);
        }

        failNextBookmarkSave = true;
        await FluentActions.Awaiting(() => cell.Bridge(b => b.RespondAsync(AnswerReq(waitB, "approve", CellPool.Saas), default)))
            .Should().ThrowAsync<InvalidOperationException>();
        failNextBookmarkSave = false;

        using (var scope = cell.Services.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = waitB.ElsaInstanceId }))!;
            inst.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(preFailStateJsonB);
            await instStore.SaveAsync(inst);
        }
        var retried = await cell.Bridge(b => b.RespondAsync(AnswerReq(waitB, "approve", CellPool.Saas), default));
        retried.Ok.Should().BeTrue($"retrying the same answer after transient failure must succeed: {retried.StatusCode} {retried.Error}");
        retried.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");
        fence.HasStoredInput(waitB.ElsaInstanceId).Should().BeFalse();
    }

    // ── (12b) Round 5 Point 2: refusal changes nothing (children untouched) ──

    [Test]
    public async Task Refusal_changes_nothing_before_closing_children_and_child_refusal_does_not_cancel_child()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await CreateCellAsync(
            resumeUnclaimed: false,
            change: services => services.AddSingleton<IRunClaimFence>(fence));

        // Case A: parent's AwaitChildren bookmark missing with no stored claim ->
        // expiry must refuse with 409 bookmark_claimed BEFORE closing any children!
        var startA = await StartAsync(cell, "outer");
        var spawnedA = await cell.NextAsync(startA, "start", Done());
        var childA = spawnedA.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Single();
        await DeleteBookmarkRowAsync(cell, spawnedA.BookmarkToken);

        var refusedParent = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-914",
            Caller = Caller(Pool),
            ElsaInstanceId = spawnedA.ElsaInstanceId,
            BookmarkToken = spawnedA.BookmarkToken,
            ResumeState = ResumeState.Interrupted,
            Expired = true,
        }, default));
        (refusedParent.Ok, refusedParent.StatusCode, refusedParent.Error).Should().Be((false, 409, "bookmark_claimed"));

        using (var scope = cell.Services.CreateScope())
        {
            var childInst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = childA.ElsaInstanceId }))!;
            childInst.Status.Should().Be(WorkflowStatus.Running, "refused parent expiry must not close or cancel children");
            childInst.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        }

        // Case B: parent bookmark intact, CHILD's Execute bookmark missing with no stored claim ->
        // CloseExpiredChildrenAsync must pass 409 bookmark_claimed up and NOT cancel the child!
        var startB = await StartAsync(cell, "outer");
        var spawnedB = await cell.NextAsync(startB, "start", Done());
        var childB = spawnedB.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Single();
        await DeleteBookmarkRowAsync(cell, childB.BookmarkToken);

        var refusedChild = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-914",
            Caller = Caller(Pool),
            ElsaInstanceId = spawnedB.ElsaInstanceId,
            BookmarkToken = spawnedB.BookmarkToken,
            ResumeState = ResumeState.Interrupted,
            Expired = true,
        }, default));
        (refusedChild.Ok, refusedChild.StatusCode, refusedChild.Error).Should().Be((false, 409, "bookmark_claimed"));

        using (var scope = cell.Services.CreateScope())
        {
            var childInst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = childB.ElsaInstanceId }))!;
            childInst.Status.Should().Be(WorkflowStatus.Running, "refused child resume must not fall through to CancelAsync");
            childInst.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        }

        // Case C (Round 6 Point 6): expiry with TWO children where child #2's bookmark is missing ->
        // ALL children must be checked before closing child #1, so child #1 stays Running/Suspended!
        var fenceMulti = new InMemoryRunClaimFence();
        await using var spMulti = await BuildCodedCellAsync(services => services.AddSingleton<IRunClaimFence>(fenceMulti));
        var callerMulti = Caller(Pool);
        InternalCellDirectiveResponse fanOutC;
        using (var scope = spMulti.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var sC = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-multi-child-expiry",
                Caller = callerMulti,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Multi child expiry check",
                    Summary = string.Empty,
                    Labels = new() { "fanout:2", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            fanOutC = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-multi-child-expiry",
                Caller = callerMulti,
                ElsaInstanceId = sC.ElsaInstanceId,
                BookmarkToken = sC.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        var childrenC = fanOutC.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        childrenC.Should().HaveCount(2);
        // Delete child #2's bookmark row (no stored claim, switch off).
        using (var scope = spMulti.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { BookmarkId = childrenC[1].BookmarkToken });
        }
        using (var scope = spMulti.CreateScope())
        {
            var refusedMulti = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-multi-child-expiry",
                Caller = callerMulti,
                ElsaInstanceId = fanOutC.ElsaInstanceId,
                BookmarkToken = fanOutC.BookmarkToken,
                ResumeState = ResumeState.Interrupted,
                Expired = true,
            }, default);
            (refusedMulti.Ok, refusedMulti.StatusCode, refusedMulti.Error).Should().Be((false, 409, "bookmark_claimed"));
        }
        using (var scope = spMulti.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var child1 = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = childrenC[0].ElsaInstanceId }))!;
            var child2 = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = childrenC[1].ElsaInstanceId }))!;
            child1.Status.Should().Be(WorkflowStatus.Running, "child #1 must NOT be closed when child #2 fails the pre-check");
            child1.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
            child2.Status.Should().Be(WorkflowStatus.Running);
        }
    }

    // ── (12c) Round 6 Points 4 & 5: timely human answer & deterministic empty waitId ──

    [Test]
    public async Task Timely_human_answer_stored_with_claim_survives_deadline_passed_before_continue()
    {
        var clock = new ManualClockTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var fence = new InMemoryRunClaimFence(clock);
        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IRunClaimFence>(fence);
        });
        var caller = Caller(Pool);

        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var s0 = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-timely-answer",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Timely answer",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:60", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-timely-answer",
                Caller = caller,
                ElsaInstanceId = s0.ElsaInstanceId,
                BookmarkToken = s0.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Snapshot state before claim, then claim "approve" IN TIME (10s before deadline) and abort before save.
        clock.Advance(TimeSpan.FromSeconds(50));
        string preFailJson;
        using (var scope = sp.CreateScope())
        {
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            preFailJson = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(inst.WorkflowState);
        }
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated kill after claim");
            await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-timely-answer",
                Caller = caller,
                ElsaInstanceId = wait.ElsaInstanceId,
                BookmarkToken = wait.BookmarkToken,
                WaitId = humanWait.WaitId,
                Choice = "approve",
                AnsweredBy = AnsweredBy.User,
            }, default)).Should().ThrowAsync<InvalidOperationException>();
        }
        using (var scope = sp.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            inst.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(preFailJson);
            await instStore.SaveAsync(inst);
        }

        // Advance clock WELL PAST the 60s deadline, then call /continue (nobody sends the answer again).
        clock.Advance(TimeSpan.FromMinutes(10));
        using (var scope = sp.CreateScope())
        {
            var cont = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-timely-answer",
                ElsaInstanceId = wait.ElsaInstanceId,
                Caller = caller,
            }, default);
            cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
            cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                .Which.Step.StageId.Should().Be("implement");
        }

        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == "approve");
        events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
    }

    [Test]
    public async Task Git_flow_empty_wait_id_is_deterministic_across_pre_save_retry_and_distinct_between_honest_waits()
    {
        var capture = new EventCaptureHandler();
        await using var sp = await BuildCodedCellAsync(services =>
        {
            services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Saas);
            services.AddSingleton(new BrainCellOptions
            {
                Enabled = true, Pool = CellPool.Saas, CellId = "git-waitid-cell",
                Key = new byte[32], PackVersion = "tamma-elsa@test", EnableFullV3 = true, ResumeUnclaimed = true,
            });
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
                .Build();
            services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
                new HttpClient(capture) { BaseAddress = new Uri("http://tamma.test") },
                NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance,
                cfg));
        }, enableEventPersistence: true);
        var caller = Caller(CellPool.Saas);

        InternalCellDirectiveResponse hygieneStep;
        string preHygieneStateJson;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var s0 = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-git-waitid",
                Caller = caller,
                WorkflowId = RepoGitPolicy.GitCommitPushId,
                Issue = new IssueContext { Title = "Git waitId", Summary = string.Empty, Labels = new(), Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
            hygieneStep = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-git-waitid",
                Caller = caller,
                ElsaInstanceId = s0.ElsaInstanceId,
                BookmarkToken = s0.BookmarkToken,
                StepSeq = 1,
                StageId = RepoGitPolicy.Stage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "staged" },
            }, default)).Value!;

            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = hygieneStep.ElsaInstanceId }))!;
            preHygieneStateJson = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(inst.WorkflowState);
        }

        // First attempt advances hygiene-check -> approve (empty WaitId in git-commit-push flow).
        InternalCellDirectiveResponse wait1;
        using (var scope = sp.CreateScope())
        {
            wait1 = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-git-waitid",
                Caller = caller,
                ElsaInstanceId = hygieneStep.ElsaInstanceId,
                BookmarkToken = hygieneStep.BookmarkToken,
                StepSeq = 2,
                StageId = RepoGitPolicy.HygieneCheck,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "clean" },
            }, default)).Value!;
        }
        var waitId1 = wait1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
        waitId1.Should().StartWith("wait-").And.HaveLength(16);

        // Roll back WorkflowState to before hygiene-check save (simulating pre-save kill after sending waiting event) and replay!
        using (var scope = sp.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = hygieneStep.ElsaInstanceId }))!;
            inst.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(preHygieneStateJson);
            await instStore.SaveAsync(inst);
        }
        InternalCellDirectiveResponse wait2;
        using (var scope = sp.CreateScope())
        {
            wait2 = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-git-waitid",
                Caller = caller,
                ElsaInstanceId = hygieneStep.ElsaInstanceId,
                BookmarkToken = hygieneStep.BookmarkToken,
                StepSeq = 2,
                StageId = RepoGitPolicy.HygieneCheck,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "clean" },
            }, default)).Value!;
        }
        var waitId2 = wait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
        waitId2.Should().Be(waitId1, "empty waitId must be derived deterministically from run + saved bookmark anchor");

        var waitingEvents = capture.Events.Where(e => e.Type == "BRAIN.RUN.AWAITING_HUMAN").ToList();
        waitingEvents.Should().HaveCount(2, "both attempts emitted BRAIN.RUN.AWAITING_HUMAN");
        waitingEvents.Select(e => e.Id).Distinct().Should().ContainSingle(
            "same deterministic waitId keeps the exact same event id across a pre-save kill");

        // Second distinct run / anchor produces a different waitId.
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var other0 = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-git-waitid-2",
                Caller = caller,
                WorkflowId = RepoGitPolicy.GitCommitPushId,
                Issue = new IssueContext { Title = "Git waitId 2", Summary = string.Empty, Labels = new(), Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
            var other1 = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-git-waitid-2",
                Caller = caller,
                ElsaInstanceId = other0.ElsaInstanceId,
                BookmarkToken = other0.BookmarkToken,
                StepSeq = 1,
                StageId = RepoGitPolicy.Stage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "staged" },
            }, default)).Value!;
            var otherWait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-git-waitid-2",
                Caller = caller,
                ElsaInstanceId = other1.ElsaInstanceId,
                BookmarkToken = other1.BookmarkToken,
                StepSeq = 2,
                StageId = RepoGitPolicy.HygieneCheck,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "clean" },
            }, default)).Value!;
            var otherWaitId = otherWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
            otherWaitId.Should().NotBe(waitId1);
        }
    }

    // ── (13) Round 3 Point 6: delay repair retries after scheduler failure ──

    [Test]
    public async Task Delay_repair_retries_after_scheduler_failure_without_restart()
    {
        var failScheduleOnce = false;
        await using var sp = await BuildCodedCellAsync(services =>
        {
            var schedDesc = services.Last(d => d.ServiceType == typeof(IWorkflowScheduler));
            services.Remove(schedDesc);
            services.Add(new ServiceDescriptor(
                typeof(IWorkflowScheduler),
                s =>
                {
                    var inner = schedDesc.ImplementationFactory is not null
                        ? (IWorkflowScheduler)schedDesc.ImplementationFactory(s)
                        : (IWorkflowScheduler)ActivatorUtilities.CreateInstance(s, schedDesc.ImplementationType!);
                    return new FailOnceWorkflowScheduler(inner, () =>
                    {
                        if (!failScheduleOnce) return false;
                        failScheduleOnce = false;
                        return true;
                    });
                },
                schedDesc.Lifetime));
        });
        var caller = Caller(Pool);

        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-delay-sched-fail",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Delay scheduler failure",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-delay-sched-fail",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }

        using (var scope = sp.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var delayBm = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = wait.ElsaInstanceId }))
                .Single(b => b.Name == "Elsa.Delay");
            await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = delayBm.Id });
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { delayBm.Id });
        }

        // First repair attempt fails during ScheduleAtAsync -> rolls back the saved row and reports Failed=1.
        failScheduleOnce = true;
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var (repaired1, failed1) = await bridge.RepairMissingDelayBookmarksWithStatusAsync(default);
            (repaired1, failed1).Should().Be((0, 1));
        }

        // Second repair attempt (without restarting the host!) succeeds and the question expires.
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var (repaired2, failed2) = await bridge.RepairMissingDelayBookmarksWithStatusAsync(default);
            (repaired2, failed2).Should().Be((1, 0));
        }

        await ElsaRuntimeHarness.WaitForFinishedAsync(sp, wait.ElsaInstanceId);
        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
    }

    [Test]
    public async Task Delay_repair_does_not_skip_run_when_earlier_run_finishes_between_batches()
    {
        await using var sp = await BuildCodedCellAsync();
        var caller = Caller(Pool);

        async Task<InternalCellDirectiveResponse> StartTimedWaitAsync(string runId)
        {
            using var scope = sp.CreateScope();
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = runId,
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = runId,
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            return (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }

        var wA = await StartTimedWaitAsync("run-keyset-a");
        var wB = await StartTimedWaitAsync("run-keyset-b");
        var ordered = new[] { wA, wB }.OrderBy(w => w.ElsaInstanceId, StringComparer.Ordinal).ToArray();
        var firstWait = ordered[0];
        var secondWait = ordered[1];

        // Delete both Elsa.Delay rows and clear their schedules.
        using (var scope = sp.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            foreach (var w in ordered)
            {
                var delayBm = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = w.ElsaInstanceId }))
                    .Single(b => b.Name == "Elsa.Delay");
                await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = delayBm.Id });
                await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { delayBm.Id });
            }
        }

        // Batch size 1: right after batch 1 finishes, complete run #1 (declining its gate finishes it!).
        // Offset pagination would shift run #2 from index 1 to 0 and skip it; keyset/id-snapshot visits both.
        var batchNum = 0;
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.DelayRepairBatchSizeForTesting = 1;
            bridge.AfterDelayRepairBatchForTesting = async () =>
            {
                if (++batchNum == 1)
                {
                    using var inner = sp.CreateScope();
                    var b2 = inner.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var abort = await b2.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-keyset-finish",
                        Caller = caller,
                        ElsaInstanceId = firstWait.ElsaInstanceId,
                        BookmarkToken = firstWait.BookmarkToken,
                        WaitId = ((InternalCellDecision.AwaitHuman)firstWait.Decision).Wait.WaitId,
                        Choice = "abort",
                        AnsweredBy = AnsweredBy.User,
                    }, default);
                    abort.Ok.Should().BeTrue($"{abort.StatusCode} {abort.Error}");
                }
            };

            var (repaired, failed) = await bridge.RepairMissingDelayBookmarksWithStatusAsync(default);
            (repaired, failed).Should().Be((2, 0));
        }

        // Second run MUST NOT have been skipped: its repaired timer fires and expires it cleanly.
        await ElsaRuntimeHarness.WaitForFinishedAsync(sp, secondWait.ElsaInstanceId);
        var events = await EventsOfSpAsync(sp, secondWait.ElsaInstanceId);
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
    }

    [Test]
    public async Task Caller_cancellation_keeps_OperationCanceledException_under_active_claim_lease()
    {
        var fence = new InMemoryRunClaimFence();
        var acq = (await fence.AcquireAsync("inst-cancel-1", createIfMissing: true, CancellationToken.None))!;
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        using var scope = WorkflowRunClaimContext.Push(
            new RunClaimLease("inst-cancel-1", acq.Generation, CancellationToken.None, fence));

        // Caller cancellation must throw OperationCanceledException, never RunClaimLostException!
        await FluentActions.Awaiting(() => WorkflowRunClaimContext.ThrowIfLostAsync(callerCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task WorkflowSeeder_retries_transient_startup_failure_without_flow_store()
    {
        var attempts = 0;
        var fenceMock = new Mock<IRunClaimFence>();
        fenceMock.SetupGet(f => f.IsReady).Returns(() => attempts >= 16);
        fenceMock.SetupGet(f => f.FailureReason).Returns(() => attempts >= 16 ? null : "claim_fence_failed");
        fenceMock.Setup(f => f.EnsureSchemaAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) =>
            {
                if (Interlocked.Increment(ref attempts) < 16)
                    throw new InvalidOperationException("transient DB outage");
                return Task.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.UseWorkflowManagement());
        await using var sp = services.BuildServiceProvider();

        var readiness = new WorkflowSeedReadiness();
        var fakeTime = new FastTimeProvider();
        var seeder = new WorkflowSeeder(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            brainCell: new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "retry-cell", Key = new byte[32] },
            readiness: readiness,
            flowStore: null,
            time: fakeTime,
            claimFence: fenceMock.Object);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await seeder.StartAsync(cts.Token);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!readiness.IsReady && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(25, cts.Token);
        await seeder.StopAsync(CancellationToken.None);

        readiness.IsReady.Should().BeTrue("WorkflowSeeder must retry transient startup failure even without a flow store");
        attempts.Should().BeGreaterThanOrEqualTo(16);
    }

    // ── (14) A timer that cannot read the run tries again (the start replay is in DesktopCodingDisputeBridgeTests) ──

    [TestCase(false)]
    [TestCase(true)]
    public async Task Timer_export_failure_retries_via_scheduler_and_stored_approval_counts(bool nullState)
    {
        var fence = new InMemoryRunClaimFence();
        var failNextExport = false;
        var exportFailures = 0;

        await using var sp = await BuildCodedCellAsync(
            customize: services =>
            {
                services.AddSingleton<IRunClaimFence>(fence);
                var schedDesc = services.Last(d => d.ServiceType == typeof(IScheduler));
                services.Remove(schedDesc);
                services.AddSingleton<IScheduler>(s => new SingleFireScheduler(
                    s.GetRequiredService<IServiceScopeFactory>(),
                    s.GetRequiredService<ICronParser>(),
                    s.GetRequiredService<TimeProvider>(),
                    NullLogger<SingleFireScheduler>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(25) });
            },
            wrapInnerRuntime: inner => new FailOnceExportWorkflowRuntime(inner, () =>
            {
                if (!failNextExport) return false;
                failNextExport = false;
                Interlocked.Increment(ref exportFailures);
                return true;
            }, nullState));

        var caller = Caller(Pool);
        InternalCellDirectiveResponse wait;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var start = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-r7-export-fail",
                Caller = caller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Timer export failure retry",
                    Summary = string.Empty,
                    Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default)).Value!;
            wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r7-export-fail",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            }, default)).Value!;
        }
        var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Snapshot committed state before claim, accept "approve" in time, abort after claim (simulating kill before save).
        string preFailJson;
        using (var scope = sp.CreateScope())
        {
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            preFailJson = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(inst.WorkflowState);
        }
        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated kill after claim");
            await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-r7-export-fail",
                Caller = caller,
                ElsaInstanceId = wait.ElsaInstanceId,
                BookmarkToken = wait.BookmarkToken,
                WaitId = humanWait.WaitId,
                Choice = "approve",
                AnsweredBy = AnsweredBy.User,
            }, default)).Should().ThrowAsync<InvalidOperationException>();
        }
        using (var scope = sp.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            inst.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(preFailJson);
            await instStore.SaveAsync(inst);
        }

        // Arm a one-shot ExportStateAsync failure right before the DelayFor timer fires:
        // attempt #1 must propagate the exception so SingleFireScheduler retries it (NOT skip StoredClaimFinisher and expire),
        // and attempt #2 must finish the stored timely approval!
        failNextExport = true;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline && fence.HasStoredInput(wait.ElsaInstanceId))
            await Task.Delay(25);

        Volatile.Read(ref exportFailures).Should().Be(1, "the first timer fire must hit the transient ExportStateAsync failure and propagate it");
        fence.HasStoredInput(wait.ElsaInstanceId).Should().BeFalse("SingleFireScheduler retry must finish the stored approval");

        using (var scope = sp.CreateScope())
        {
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
            inst.Status.Should().Be(WorkflowStatus.Running, "stored approval must win, not expire");
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty]);
            dir!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
            dir.StageId.Should().Be("implement");
        }
        var events = await EventsOfSpAsync(sp, wait.ElsaInstanceId);
        events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == "approve");
        events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
    }

    // ── Parent projection and cancel with stored accepted receipts ──────

    [TestCase("push")]
    [TestCase("open_pull_request")]
    [TestCase("merge")]
    [TestCase("merge_pull_request")]
    public async Task Run_own_next_step_respond_and_open_give_each_delivery_step_once(string actionKey)
    {
        async Task<(TestCell Cell, InMemoryRunClaimFence Fence, InternalCellStartRequest Req, string RunId, InternalCellDirectiveResponse AtAct)> SetupInterruptedFinalDeliveryAsync(string suffix)
        {
            var fence = new InMemoryRunClaimFence();
            var cell = await BuildCellAsync(CellPool.Desktop, new[]
            {
                SampleSubFlows.File("root-deliver", Flow("", S("prep"),
                    S("act", $$""" "call": {"type": "git_action", "key": "{{actionKey}}"} """, "bookkeeping"))),
            }, change: services => services.AddSingleton<IRunClaimFence>(fence));

            var req = StartRequest("root-deliver", CellPool.Desktop);
            var runId = $"run-own-{actionKey}-{suffix}";
            var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = req.Caller, WorkflowId = "root-deliver", Issue = req.Issue,
                ProtocolVersion = req.ProtocolVersion,
                Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill", "pr_delivery" }).ToList(),
                RunContext = req.RunContext,
            }, default))).Value!;
            var atAct = await cell.NextAsync(s0, "prep", Done());

            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atAct.ElsaInstanceId,
                    BookmarkToken = atAct.BookmarkToken, StageId = "act", StepSeq = 2,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeTrue();
            return (cell, fence, req, runId, atAct);
        }

        // 1. Exact repeat of next-step returns Complete.
        {
            var (cell, fence, req, runId, atAct) = await SetupInterruptedFinalDeliveryAsync("same");
            await using var _ = cell;
            var same = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atAct.ElsaInstanceId,
                BookmarkToken = atAct.BookmarkToken, StageId = "act", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default));
            same.Ok.Should().BeTrue($"{same.StatusCode} {same.Error}");
            same.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeFalse();
        }

        // 2. Different next-step receipt returns 409 instance_finished.
        {
            var (cell, fence, req, runId, atAct) = await SetupInterruptedFinalDeliveryAsync("diff");
            await using var _ = cell;
            var diff = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atAct.ElsaInstanceId,
                BookmarkToken = atAct.BookmarkToken, StageId = "act", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ActionOutcome = ActionOutcome.Denied },
            }, default));
            (diff.Ok, diff.StatusCode, diff.Error).Should().Be((false, 409, "instance_finished"));
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeFalse();
        }

        // 3. Respond without resume_state returns 409 instance_finished.
        {
            var (cell, fence, req, runId, atAct) = await SetupInterruptedFinalDeliveryAsync("resp");
            await using var _ = cell;
            var resp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atAct.ElsaInstanceId,
                BookmarkToken = atAct.BookmarkToken, WaitId = "w-unused", Choice = "approve",
            }, default));
            (resp.Ok, resp.StatusCode, resp.Error).Should().Be((false, 409, "instance_finished"));
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeFalse();
        }

        // 4. Respond with resume_state returns Complete.
        {
            var (cell, fence, req, runId, atAct) = await SetupInterruptedFinalDeliveryAsync("resumestate");
            await using var _ = cell;
            var rs = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atAct.ElsaInstanceId,
                BookmarkToken = atAct.BookmarkToken, ResumeState = ResumeState.Suspended,
            }, default));
            rs.Ok.Should().BeTrue($"{rs.StatusCode} {rs.Error}");
            rs.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeFalse();
        }

        // 5. /open stays read-only: lists the still-running run without advancing or clearing its claim.
        {
            var (cell, fence, req, runId, atAct) = await SetupInterruptedFinalDeliveryAsync("open");
            await using var _ = cell;
            var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
            {
                Caller = req.Caller,
            }, default));
            open.Ok.Should().BeTrue($"{open.StatusCode} {open.Error}");
            var openRun = open.Value!.Runs.Should().ContainSingle().Subject;
            openRun.RunId.Should().Be(runId);
            openRun.WaitsForPerson.Should().BeFalse();
            fence.HasStoredInput(atAct.ElsaInstanceId).Should().BeTrue();
        }
    }

    // ── Read-only active/open listing with pending claims, barriers, newer engine, damaged rows, and busy runs ──

    [TestCase(false)]
    [TestCase(true)]
    public async Task Active_read_only_with_concurrent_callers_and_barrier_never_hands_out_finished_step(bool finishesRun)
    {
        var fence = new InMemoryRunClaimFence();
        var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptNextFindMany = 0;

        var flowStages = finishesRun
            ? Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))
            : Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"), S("after"));

        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("concurrent-list-flow", flowStages),
        }, change: services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
            var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
            services.Remove(desc);
            services.Add(new ServiceDescriptor(
                typeof(IWorkflowInstanceStore),
                sp =>
                {
                    var inner = desc.ImplementationFactory is not null
                        ? (IWorkflowInstanceStore)desc.ImplementationFactory(sp)
                        : (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, desc.ImplementationType!);
                    return SaveGateInstanceStoreProxy.Wrap(inner,
                        onFindManyAsync: async () =>
                        {
                            if (Interlocked.Exchange(ref interceptNextFindMany, 0) == 1)
                            {
                                barrierEntered.TrySetResult();
                                await barrierRelease.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("concurrent-list-flow", CellPool.Desktop);
        var runId = $"run-barrier-{(finishesRun ? "end" : "next")}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "concurrent-list-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;
        var atPush = await cell.NextAsync(s0, "prep", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                BookmarkToken = atPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeTrue();

        // Caller A starts /active and pauses at the store-read barrier.
        Volatile.Write(ref interceptNextFindMany, 1);
        var callerAActiveTask = Task.Run(() => cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = req.Caller, DeviceId = req.RunContext!.DeviceId, ThreadId = req.RunContext.ThreadId,
        }, default)));

        await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Caller B finishes the pending claim while Caller A is paused at the barrier.
        var callerBCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
        }, default));
        callerBCont.Ok.Should().BeTrue($"{callerBCont.StatusCode} {callerBCont.Error}");
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeFalse();

        // Release Caller A so it completes reading instances and projecting the list.
        barrierRelease.TrySetResult();
        var callerAActive = await callerAActiveTask.WaitAsync(TimeSpan.FromSeconds(10));
        callerAActive.Ok.Should().BeTrue($"{callerAActive.StatusCode} {callerAActive.Error}");

        if (finishesRun)
        {
            callerAActive.Value!.Runs.Should().BeEmpty();
        }
        else
        {
            var listed = callerAActive.Value!.Runs.Should().ContainSingle().Subject;
            listed.ElsaInstanceId.Should().Be(atPush.ElsaInstanceId);
            // Single consistent snapshot observes either the post-advance "after" step or hides the pending step;
            // it must NEVER hand out the finished "push_step".
            if (listed.Decision is InternalCellDecision.Execute exec)
            {
                exec.Step.StageId.Should().Be("after");
            }
            else
            {
                listed.Decision.Should().BeNull();
                listed.DecisionUnreadable.Should().BeTrue();
                listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);
            }
        }
    }

    // ── Parent /continue and /respond(resume_state) child reconciliation guards ──

    // ── Cancel records accepted action without advancing to the next step ──

    [TestCase(false)]
    [TestCase(true)]
    public async Task Cancel_ends_run_and_stays_repeatable_when_stored_claim_is_unrecoverable(bool isChild)
    {
        var fence = new InMemoryRunClaimFence();
        var flows = isChild
            ? new[]
            {
                SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("deliver", "sample-child", SampleSubFlows.Plain), S("after"))),
                SampleSubFlows.File("sample-child", Flow("", S("prep"), S("after_child"))),
            }
            : new[]
            {
                SampleSubFlows.File("outer", Flow("", S("prep"), S("after"))),
            };
        await using var cell = await BuildCellAsync(CellPool.Desktop, flows, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-cancel-corrupt-{(isChild ? "child" : "root")}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities, RunContext = req.RunContext,
        }, default))).Value!;

        InternalCellDirectiveResponse target = s0;
        if (isChild)
        {
            var parentWaiting = await cell.NextAsync(s0, "start", Done());
            var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            target = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
                WorkflowVersion = parentWaiting.WorkflowVersion, PackVersion = parentWaiting.PackVersion,
                Decision = new InternalCellDecision.Execute(childSpawn.Step),
            };
        }

        // Plant a corrupt stored claim JSON that cannot be deserialized.
        var acq = await fence.AcquireAsync(target.ElsaInstanceId, createIfMissing: true, default);
        await fence.TryClaimBookmarkAsync(target.ElsaInstanceId, acq!.Generation, target.BookmarkToken,
            "{not-valid-json", allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        fence.HasStoredInput(target.ElsaInstanceId).Should().BeTrue();

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        fence.HasStoredInput(target.ElsaInstanceId).Should().BeFalse();

        var repeat = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        repeat.Ok.Should().BeTrue($"{repeat.StatusCode} {repeat.Error}");
        repeat.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
    }

    // ── Interrupted cancel between action-record save and terminal end save (all endpoints) ──

    // ── Consistent single-snapshot listings when a claim starts and finishes mid-list ──

    // ── Unified child ownership, engine checks, and newer-engine child cancel refusal ──

    // ── Cancel action recording for multi-call after_calls and coded git-commit-push ──

    // ── /open paging keeps a pending child question's sort time stable across pages ──

    // ── A. Unified root cancel mark: 3-level tree with finished leaf, half-cancelled, direct child, sweep, erasure ──

    // ── B. Lists: unreadable/mismatched-id rows never silently dropped, unready fence returns 503 ──

    // ── C. Parent /continue reads child state and claim from ONE snapshot AFTER last reconcile ──

    // ── D. Child ownership across all tree walks + never delete existing child with unreadable directive ──

    // ── E. Actions: per-occurrence closing, no top-level outcome with after_calls, shared by completion & cancel ──

    // ── Guarded stored-claim entry across nested continue and parent-link mismatch ──

    // ── Half-cancelled child and explicit child /cancel finish through highest marked ancestor ──

    // ── Cancel recovery sweep rotates past waiting runs, recovers direct child, isolates bad rows ──

    // ── Retention protects unfinished cancels, counts from ending, locks parent before child ──

    // ── Unreadable rows never trust raw payload, deduplicate ids, and map storage errors to 503 ──

    // ── Spawn deletes child only if proven unstarted (corrupt history refused) ──

    // ── Cumulative done-action summary survives 256-event rolling ledger eviction ──

    private sealed class RecordingDistributedLockProvider(List<string> acquired) : Medallion.Threading.IDistributedLockProvider
    {
        public Medallion.Threading.IDistributedLock CreateLock(string name) => new RecLock(name, acquired);
        private sealed class RecLock(string name, List<string> acquired) : Medallion.Threading.IDistributedLock
        {
            public string Name => name;
            public Medallion.Threading.IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default) => Acquire(timeout, cancellationToken);
            public ValueTask<Medallion.Threading.IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default) => new(Acquire(timeout, cancellationToken));
            public Medallion.Threading.IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default) { lock (acquired) acquired.Add(name); return new RecHandle(); }
            public ValueTask<Medallion.Threading.IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => new(Acquire(timeout, cancellationToken));
        }
        private sealed class RecHandle : Medallion.Threading.IDistributedSynchronizationHandle
        {
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NonReentrantTrackingLockProvider(
        System.Collections.Concurrent.ConcurrentDictionary<string, int> active, Action onDoubleLock) : Medallion.Threading.IDistributedLockProvider
    {
        public Medallion.Threading.IDistributedLock CreateLock(string name) => new TrackingLock(name, active, onDoubleLock);

        private sealed class TrackingLock(
            string name, System.Collections.Concurrent.ConcurrentDictionary<string, int> active, Action onDoubleLock) : Medallion.Threading.IDistributedLock
        {
            public string Name => name;
            public Medallion.Threading.IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => Acquire(timeout, cancellationToken);
            public ValueTask<Medallion.Threading.IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => new(Acquire(timeout, cancellationToken));
            public Medallion.Threading.IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                if (active.AddOrUpdate(name, 1, (_, c) => c + 1) > 1) onDoubleLock();
                return new Handle(name, active);
            }
            public ValueTask<Medallion.Threading.IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => new(Acquire(timeout, cancellationToken));
        }

        private sealed class Handle(string name, System.Collections.Concurrent.ConcurrentDictionary<string, int> active) : Medallion.Threading.IDistributedSynchronizationHandle
        {
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose() => active.AddOrUpdate(name, 0, (_, c) => Math.Max(0, c - 1));
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class ToggleReadyClaimFence : IRunClaimFence
    {
        private readonly InMemoryRunClaimFence _inner = new();
        public bool Ready { get; set; } = true;
        public bool IsReady => Ready;
        public string? FailureReason => Ready ? null : "claim_fence_failed";
        public Task EnsureSchemaAsync(CancellationToken ct = default) => _inner.EnsureSchemaAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => _inner.AcquireAsync(instanceId, createIfMissing, ct);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct)
            => _inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => _inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => _inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => _inner.PruneExpiredTombstonesAsync(olderThan, ct);
    }

    public class SaveGateInstanceStoreProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private Action<Elsa.Workflows.Management.Entities.WorkflowInstance>? _onSave;
        private Func<Task>? _onFindManyAsync;
        private Func<Task>? _onAfterFindManyAsync;
        private Func<WorkflowInstanceFilter, Task>? _onFindManyWithFilter;

        public static IWorkflowInstanceStore Wrap(
            IWorkflowInstanceStore inner,
            Action<Elsa.Workflows.Management.Entities.WorkflowInstance>? onSave = null,
            Func<Task>? onFindManyAsync = null,
            Func<Task>? onAfterFindManyAsync = null,
            Func<WorkflowInstanceFilter, Task>? onFindManyWithFilter = null)
        {
            var proxy = Create<IWorkflowInstanceStore, SaveGateInstanceStoreProxy>();
            var typed = (SaveGateInstanceStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._onSave = onSave;
            typed._onFindManyAsync = onFindManyAsync;
            typed._onAfterFindManyAsync = onAfterFindManyAsync;
            typed._onFindManyWithFilter = onFindManyWithFilter;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (_onSave is not null
                && targetMethod?.Name is nameof(IWorkflowInstanceStore.SaveAsync) or nameof(IWorkflowInstanceStore.UpdateAsync)
                && args is [Elsa.Workflows.Management.Entities.WorkflowInstance inst, ..])
            {
                _onSave(inst);
            }
            if ((_onFindManyAsync is not null || _onAfterFindManyAsync is not null || _onFindManyWithFilter is not null)
                && targetMethod?.Name == nameof(IWorkflowInstanceStore.FindManyAsync)
                && args is [WorkflowInstanceFilter filter, CancellationToken ct])
            {
                return InvokeFindManyAsync(filter, ct);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private async ValueTask<IEnumerable<Elsa.Workflows.Management.Entities.WorkflowInstance>> InvokeFindManyAsync(
            WorkflowInstanceFilter filter, CancellationToken ct)
        {
            if (_onFindManyWithFilter is not null) await _onFindManyWithFilter(filter).ConfigureAwait(false);
            if (_onFindManyAsync is not null)
                await _onFindManyAsync().ConfigureAwait(false);
            var result = await _inner.FindManyAsync(filter, ct).ConfigureAwait(false);
            if (_onAfterFindManyAsync is not null)
                await _onAfterFindManyAsync().ConfigureAwait(false);
            return result;
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static StepReceipt ValidReceipt(bool? testsPassed = null, bool? lintPassed = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        TestsPassed = testsPassed,
        LintPassed = lintPassed,
    };

    private static async Task<List<DesktopRunEvent>> EventsOfSpAsync(IServiceProvider sp, string instanceId)
    {
        using var scope = sp.CreateScope();
        var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        return DesktopEventLedger.ReadEvents(inst.WorkflowState);
    }

    private static async Task<ElsaRuntimeHarness.Host> BuildCodedCellAsync(
        Action<IServiceCollection>? customize = null, bool enableEventPersistence = false,
        Func<IWorkflowRuntime, IWorkflowRuntime>? wrapInnerRuntime = null)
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
            if (enableEventPersistence) elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        services.AddSingleFireScheduler();
        WrapRuntimeWithDistributedLock(services, wrapInnerRuntime);
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = Pool, CellId = "coded-fanout-cell",
            Key = new byte[32], PackVersion = "tamma-elsa@test", EnableFullV3 = true,
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        customize?.Invoke(services);
        var sp = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(sp);
        return sp;
    }

    private static void WrapRuntimeWithDistributedLock(
        IServiceCollection services, Func<IWorkflowRuntime, IWorkflowRuntime>? wrapInnerRuntime = null)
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
                if (wrapInnerRuntime is not null)
                    inner = wrapInnerRuntime(inner);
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

#pragma warning disable CS0618
    private sealed class FailOnceExportWorkflowRuntime(IWorkflowRuntime inner, Func<bool> shouldFailExport, bool nullState) : IWorkflowRuntime
    {
        public async ValueTask<IWorkflowClient> CreateClientAsync(CancellationToken cancellationToken = default)
            => new Client(await inner.CreateClientAsync(cancellationToken).ConfigureAwait(false), shouldFailExport, nullState);

        public async ValueTask<IWorkflowClient> CreateClientAsync(string? workflowInstanceId, CancellationToken cancellationToken = default)
            => new Client(await inner.CreateClientAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false), shouldFailExport, nullState);

        public Task<CanStartWorkflowResult> CanStartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => inner.CanStartWorkflowAsync(definitionId, options);
        public Task<WorkflowExecutionResult> StartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => inner.StartWorkflowAsync(definitionId, options);
        public Task<ICollection<WorkflowExecutionResult>> StartWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => inner.StartWorkflowsAsync(activityTypeName, bookmarkPayload, options);
        public Task<WorkflowExecutionResult?> TryStartWorkflowAsync(string definitionId, Elsa.Workflows.Runtime.Parameters.StartWorkflowRuntimeParams? options = null) => inner.TryStartWorkflowAsync(definitionId, options);
        public Task<WorkflowExecutionResult?> ResumeWorkflowAsync(string workflowInstanceId, Elsa.Workflows.Runtime.Parameters.ResumeWorkflowRuntimeParams? options = null) => inner.ResumeWorkflowAsync(workflowInstanceId, options);
        public Task<ICollection<WorkflowExecutionResult>> ResumeWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => inner.ResumeWorkflowsAsync(activityTypeName, bookmarkPayload, options);
        public Task<Elsa.Workflows.Runtime.Results.TriggerWorkflowsResult> TriggerWorkflowsAsync(string activityTypeName, object bookmarkPayload, Elsa.Workflows.Runtime.Options.TriggerWorkflowsOptions? options = null) => inner.TriggerWorkflowsAsync(activityTypeName, bookmarkPayload, options);
        public Task<WorkflowExecutionResult> ExecuteWorkflowAsync(Elsa.Workflows.Runtime.Matches.WorkflowMatch match, Elsa.Workflows.Runtime.Params.ExecuteWorkflowParams? options = null) => inner.ExecuteWorkflowAsync(match, options);
        public Task<Elsa.Workflows.Runtime.Results.CancellationResult> CancelWorkflowAsync(string workflowInstanceId, CancellationToken cancellationToken = default) => inner.CancelWorkflowAsync(workflowInstanceId, cancellationToken);
        public Task<IEnumerable<Elsa.Workflows.Runtime.Matches.WorkflowMatch>> FindWorkflowsAsync(Elsa.Workflows.Runtime.Filters.WorkflowsFilter filter, CancellationToken cancellationToken = default) => inner.FindWorkflowsAsync(filter, cancellationToken);
        public Task<WorkflowState?> ExportWorkflowStateAsync(string workflowInstanceId, CancellationToken cancellationToken = default) => inner.ExportWorkflowStateAsync(workflowInstanceId, cancellationToken);
        public Task ImportWorkflowStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default) => inner.ImportWorkflowStateAsync(workflowState, cancellationToken);
        public Task UpdateBookmarkAsync(StoredBookmark bookmark, CancellationToken cancellationToken = default) => inner.UpdateBookmarkAsync(bookmark, cancellationToken);
        public Task<long> CountRunningWorkflowsAsync(Elsa.Workflows.Runtime.Requests.CountRunningWorkflowsRequest request, CancellationToken cancellationToken = default) => inner.CountRunningWorkflowsAsync(request, cancellationToken);

        private sealed class Client(IWorkflowClient inner, Func<bool> shouldFailExport, bool nullState) : IWorkflowClient
        {
            public string WorkflowInstanceId => inner.WorkflowInstanceId;
            public Task<CreateWorkflowInstanceResponse> CreateInstanceAsync(CreateWorkflowInstanceRequest request, CancellationToken cancellationToken = default) => inner.CreateInstanceAsync(request, cancellationToken);
            public Task<RunWorkflowInstanceResponse> RunInstanceAsync(RunWorkflowInstanceRequest request, CancellationToken cancellationToken = default) => inner.RunInstanceAsync(request, cancellationToken);
            public Task<RunWorkflowInstanceResponse> CreateAndRunInstanceAsync(CreateAndRunWorkflowInstanceRequest request, CancellationToken cancellationToken = default) => inner.CreateAndRunInstanceAsync(request, cancellationToken);
            public Task CancelAsync(CancellationToken cancellationToken = default) => inner.CancelAsync(cancellationToken);
            public Task<WorkflowState> ExportStateAsync(CancellationToken cancellationToken = default)
                => shouldFailExport()
                    ? nullState
                        ? Task.FromResult<WorkflowState>(null!)
                        : Task.FromException<WorkflowState>(new InvalidOperationException("transient export failure"))
                    : inner.ExportStateAsync(cancellationToken);
            public Task<bool> InstanceExistsAsync(CancellationToken cancellationToken = default) => inner.InstanceExistsAsync(cancellationToken);
            public Task ImportStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default) => inner.ImportStateAsync(workflowState, cancellationToken);
        }
    }
#pragma warning restore CS0618

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class AbortOnBookmarkSaveStore(
        IBookmarkStore inner, Func<bool> shouldAbort, Func<Exception>? exceptionFactory = null) : IBookmarkStore
    {
        public ValueTask SaveAsync(StoredBookmark record, CancellationToken cancellationToken = default)
        {
            if (shouldAbort())
                throw exceptionFactory?.Invoke() ?? new OperationCanceledException("simulated kill before WorkflowState save");
            return inner.SaveAsync(record, cancellationToken);
        }

        public ValueTask SaveManyAsync(IEnumerable<StoredBookmark> records, CancellationToken cancellationToken = default)
        {
            if (shouldAbort())
                throw exceptionFactory?.Invoke() ?? new OperationCanceledException("simulated kill before WorkflowState save");
            return inner.SaveManyAsync(records, cancellationToken);
        }

        public ValueTask<StoredBookmark?> FindAsync(BookmarkFilter filter, CancellationToken cancellationToken = default)
            => inner.FindAsync(filter, cancellationToken);

        public ValueTask<IEnumerable<StoredBookmark>> FindManyAsync(BookmarkFilter filter, CancellationToken cancellationToken = default)
            => inner.FindManyAsync(filter, cancellationToken);

        public ValueTask<long> DeleteAsync(BookmarkFilter filter, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(filter, cancellationToken);
    }

    private sealed class FailOnceWorkflowScheduler(IWorkflowScheduler inner, Func<bool> shouldFail) : IWorkflowScheduler
    {
        public ValueTask ScheduleAtAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken ct = default)
            => inner.ScheduleAtAsync(taskName, request, at, ct);

        public ValueTask ScheduleAtAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset at, CancellationToken ct = default)
        {
            if (shouldFail()) throw new InvalidOperationException("simulated scheduler failure");
            return inner.ScheduleAtAsync(taskName, request, at, ct);
        }

        public ValueTask ScheduleRecurringAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken ct = default)
            => inner.ScheduleRecurringAsync(taskName, request, startAt, interval, ct);

        public ValueTask ScheduleRecurringAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, DateTimeOffset startAt, TimeSpan interval, CancellationToken ct = default)
            => inner.ScheduleRecurringAsync(taskName, request, startAt, interval, ct);

        public ValueTask ScheduleCronAsync(string taskName, ScheduleNewWorkflowInstanceRequest request, string cronExpression, CancellationToken ct = default)
            => inner.ScheduleCronAsync(taskName, request, cronExpression, ct);

        public ValueTask ScheduleCronAsync(string taskName, ScheduleExistingWorkflowInstanceRequest request, string cronExpression, CancellationToken ct = default)
            => inner.ScheduleCronAsync(taskName, request, cronExpression, ct);

        public ValueTask UnscheduleAsync(string taskName, CancellationToken ct = default)
            => inner.UnscheduleAsync(taskName, ct);
    }

    private sealed class EventCaptureHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(Guid Id, string Type, string RawJson)> _events = new();
        public List<(Guid Id, string Type, string RawJson)> Events => _events.ToList();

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
                        _events.Enqueue((id, type, el.GetRawText()));
                    }
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    private sealed class EmitOrdinaryAgentEventActivity : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context)
        {
            TammaEventEmitter.Emit(context, this, null, new TammaEvent
            {
                EventType = "AGENT.ORDINARY.TEST",
                Status = "success",
                Data = new Dictionary<string, object?> { ["ok"] = true },
            });
        }
    }

    private sealed class ManualClockTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FastTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var fastDue = dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.FromMilliseconds(10);
            var fastPeriod = period == Timeout.InfiniteTimeSpan ? period : TimeSpan.FromMilliseconds(10);
            return System.CreateTimer(callback, state, fastDue, fastPeriod);
        }
    }

    public class BulkDeleteProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceManager _inner = null!;
        private Func<IEnumerable<string>, CancellationToken, Task> _beforeBulkDelete = null!;

        public static IWorkflowInstanceManager Wrap(
            IWorkflowInstanceManager inner,
            Func<IEnumerable<string>, CancellationToken, Task> beforeBulkDelete)
        {
            var proxy = Create<IWorkflowInstanceManager, BulkDeleteProxy>();
            var typed = (BulkDeleteProxy)(object)proxy;
            typed._inner = inner;
            typed._beforeBulkDelete = beforeBulkDelete;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowInstanceManager.BulkDeleteAsync)
                && args is [WorkflowInstanceFilter filter, CancellationToken ct])
            {
                var task = InvokeBulkDeleteAsync(filter, ct);
                return targetMethod.ReturnType == typeof(ValueTask<long>) ? new ValueTask<long>(task) : task;
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private async Task<long> InvokeBulkDeleteAsync(WorkflowInstanceFilter filter, CancellationToken ct)
        {
            await _beforeBulkDelete(filter.Ids ?? Array.Empty<string>(), ct).ConfigureAwait(false);
            return await _inner.BulkDeleteAsync(filter, ct).ConfigureAwait(false);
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

    [Test]
    public async Task Retention_ChildAdvancesBetweenReadAndLock_DeletesNothing()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var fence = new InMemoryRunClaimFence();
        Func<string, Task>? beforeAcquire = null;
        var lockProvider = new InterceptingLockProvider(name => beforeAcquire is { } fn ? fn(name) : Task.CompletedTask);

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<DesktopCellRetentionMetrics>();
        });

        var root = await StartWithRunIdAsync(cell, "outer", "run-ret-advance");
        var spawned = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-ret-advance", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

        // Advance past idle cutoff (46h) but stay below hard max age (166h).
        clock.Advance(TimeSpan.FromHours(60));
        var childLockKey = WorkflowInstanceLock.KeyForInstance(child.ElsaInstanceId);
        var moved = false;
        beforeAcquire = async key =>
        {
            if (!moved && string.Equals(key, childLockKey, StringComparison.Ordinal))
            {
                moved = true;
                // Second cell advances the child right before retention acquires the child's lock.
                await SetUpdatedAtAsync(cell, child.ElsaInstanceId, clock.GetUtcNow());
            }
        };

        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);

        var deleted = await retention.SweepOnceAsync(default);
        moved.Should().BeTrue();
        deleted.Should().Be(0, "a child advancing between read and lock must prevent any deletion");
        using (var scope = cell.Services.CreateScope())
        {
            var remaining = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).Select(i => i.Id).ToList();
            remaining.Should().Contain(root.ElsaInstanceId).And.Contain(child.ElsaInstanceId);
        }
    }

    [Test]
    public async Task Spawn_UnstartedChildCreatedWithTempRetryCapability_IsStartedAfresh()
    {
        var fence = new InMemoryRunClaimFence();
        var interceptChildCreate = true;
        string? interruptedChildId = null;

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
            DecorateWorkflowRuntime(services, inner =>
                CreateOnlyChildRuntimeProxy.Wrap(inner, (childId, req) =>
                {
                    if (interceptChildCreate && !string.IsNullOrEmpty(req.ParentId))
                    {
                        interceptChildCreate = false;
                        interruptedChildId = childId;
                        return true;
                    }
                    return false;
                }));
        });

        var startReq = StartRequest("outer", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.TemporaryErrorRetry);
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;

        var interrupted = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        interrupted.Ok.Should().BeFalse();
        interruptedChildId.Should().NotBeNull();

        // Confirm the real creation path persisted the child with PropTemporaryErrorRetryEligible = "true".
        var createdState = await ReadStateAsync(cell, interruptedChildId!);
        createdState.Properties.Should().ContainKey(ElsaBrainCellBridgeService.PropTemporaryErrorRetryEligible);

        // Continuing the parent must delete the unstarted child and start it afresh under the same id.
        var resumed = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        resumed.Ok.Should().BeTrue($"unstarted child with temporary_error_retry enabled must start afresh: {resumed.StatusCode} {resumed.Error}");
        var body = resumed.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().ContainSingle(c => c.ElsaInstanceId == interruptedChildId);
    }

    private static async Task<bool> ExpireAsync(TestCell cell, string rootId, DateTimeOffset idleBefore)
    {
        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        return await bridge.ExpireParkedRunAsync(rootId, idleBefore, default);
    }

    private static async Task<InternalCellDirectiveResponse> StartWithRunIdAsync(TestCell cell, string flow, string runId)
    {
        var baseReq = StartRequest(flow, Pool);
        var req = new InternalCellStartRequest
        {
            RunId = runId,
            Caller = baseReq.Caller,
            WorkflowId = baseReq.WorkflowId,
            Issue = baseReq.Issue,
            ProtocolVersion = baseReq.ProtocolVersion,
            Capabilities = baseReq.Capabilities,
            RunContext = baseReq.RunContext,
        };
        var res = await cell.Bridge(b => b.StartAsync(req, default));
        res.Ok.Should().BeTrue($"start '{flow}' failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task<Elsa.Workflows.Management.Entities.WorkflowInstance> InstanceAsync(TestCell cell, string id)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindManyAsync(new WorkflowInstanceFilter { Id = id })).Single();
    }

    private static async Task<WorkflowState> ReadStateAsync(TestCell cell, string id)
        => (await InstanceAsync(cell, id)).WorkflowState;

    private static async Task SetUpdatedAtAsync(TestCell cell, string id, DateTimeOffset updatedAt)
        => await MutateInstanceAsync(cell, id, i => i.UpdatedAt = updatedAt);

    private static async Task MutateInstanceAsync(TestCell cell, string id, Action<Elsa.Workflows.Management.Entities.WorkflowInstance> mutate)
    {
        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var inst = (await store.FindManyAsync(new WorkflowInstanceFilter { Id = id })).Single();
        mutate(inst);
        await store.SaveAsync(inst);
    }

    private static void DecorateInstanceStore(IServiceCollection services, Func<IWorkflowInstanceStore, IWorkflowInstanceStore> wrap)
    {
        var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
        {
            var inner = desc switch
            {
                { ImplementationInstance: IWorkflowInstanceStore i } => i,
                { ImplementationFactory: { } f } => (IWorkflowInstanceStore)f(sp),
                { ImplementationType: { } t } => (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException(),
            };
            return wrap(inner);
        }, desc.Lifetime));
    }

    private static void DecorateDefinitionStore(
        IServiceCollection services,
        Func<Elsa.Workflows.Management.IWorkflowDefinitionStore, Elsa.Workflows.Management.IWorkflowDefinitionStore> wrap)
    {
        var desc = services.Last(d => d.ServiceType == typeof(Elsa.Workflows.Management.IWorkflowDefinitionStore));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(Elsa.Workflows.Management.IWorkflowDefinitionStore), sp =>
        {
            var inner = desc switch
            {
                { ImplementationInstance: Elsa.Workflows.Management.IWorkflowDefinitionStore i } => i,
                { ImplementationFactory: { } f } => (Elsa.Workflows.Management.IWorkflowDefinitionStore)f(sp),
                { ImplementationType: { } t } => (Elsa.Workflows.Management.IWorkflowDefinitionStore)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException(),
            };
            return wrap(inner);
        }, desc.Lifetime));
    }

    public class RecordingDefinitionStoreProxy : System.Reflection.DispatchProxy
    {
        private Elsa.Workflows.Management.IWorkflowDefinitionStore _inner = null!;
        private Action<Elsa.Workflows.Management.Filters.WorkflowDefinitionFilter> _onFind = null!;

        public static Elsa.Workflows.Management.IWorkflowDefinitionStore Wrap(
            Elsa.Workflows.Management.IWorkflowDefinitionStore inner,
            Action<Elsa.Workflows.Management.Filters.WorkflowDefinitionFilter> onFind)
        {
            var proxy = Create<Elsa.Workflows.Management.IWorkflowDefinitionStore, RecordingDefinitionStoreProxy>();
            var typed = (RecordingDefinitionStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._onFind = onFind;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(Elsa.Workflows.Management.IWorkflowDefinitionStore.FindManyAsync)
                && args is { Length: > 0 }
                && args[0] is Elsa.Workflows.Management.Filters.WorkflowDefinitionFilter filter)
            {
                _onFind(filter);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class CustomOrderedSweepFence(List<(string Id, DateTimeOffset UpdatedAt)> orderedRows) : IRunClaimFence
    {
        private readonly InMemoryRunClaimFence _inner = new();

        public bool IsReady => _inner.IsReady;
        public string? FailureReason => _inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => _inner.EnsureSchemaAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
            => _inner.AcquireAsync(instanceId, createIfMissing, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
            => _inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(
            string instanceId, long generation, string bookmarkId, string inputJson,
            bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct)
            => _inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
            => _inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct)
            => _inner.PruneExpiredTombstonesAsync(olderThan, ct);

        public Task<(bool Supported, (DateTimeOffset UpdatedAt, string Id)? UpperBound, (DateTimeOffset UpdatedAt, string Id)? StartAfter)>
            ReadSweepRoundBoundsAsync(
                WorkflowStatus status, WorkflowSubStatus? subStatus, DateTimeOffset? beforeUpdatedAt,
                Func<int, int>? pickOffset, CancellationToken ct)
        {
            if (status != WorkflowStatus.Running || subStatus is not null || beforeUpdatedAt is null || orderedRows.Count == 0)
                return Task.FromResult<(bool, (DateTimeOffset, string)?, (DateTimeOffset, string)?)>((true, null, null));

            var upper = (orderedRows[^1].UpdatedAt, orderedRows[^1].Id);
            if (pickOffset is null || orderedRows.Count <= 1)
                return Task.FromResult<(bool, (DateTimeOffset, string)?, (DateTimeOffset, string)?)>((true, upper, null));

            var startIdx = pickOffset(orderedRows.Count);
            (DateTimeOffset, string)? startAfter = startIdx <= 0 ? null : (orderedRows[startIdx - 1].UpdatedAt, orderedRows[startIdx - 1].Id);
            return Task.FromResult<(bool, (DateTimeOffset, string)?, (DateTimeOffset, string)?)>((true, upper, startAfter));
        }

        public Task<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?> ReadOrderedSweepPageAsync(
            WorkflowStatus status, WorkflowSubStatus? subStatus, DateTimeOffset? beforeUpdatedAt,
            (DateTimeOffset UpdatedAt, string Id)? afterCursor,
            (DateTimeOffset UpdatedAt, string Id)? atMostCursor,
            int take, CancellationToken ct)
        {
            if (status != WorkflowStatus.Running || subStatus is not null || beforeUpdatedAt is null)
                return Task.FromResult<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?>(Array.Empty<(string, DateTimeOffset)>());

            var start = 0;
            if (afterCursor is { } after)
            {
                var idx = orderedRows.FindIndex(r => r.UpdatedAt == after.UpdatedAt && string.Equals(r.Id, after.Id, StringComparison.Ordinal));
                start = idx >= 0 ? idx + 1 : orderedRows.Count;
            }
            var end = orderedRows.Count;
            if (atMostCursor is { } atMost)
            {
                var idx = orderedRows.FindIndex(r => r.UpdatedAt == atMost.UpdatedAt && string.Equals(r.Id, atMost.Id, StringComparison.Ordinal));
                if (idx >= 0) end = Math.Min(end, idx + 1);
            }
            IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)> slice = start >= end
                ? Array.Empty<(string, DateTimeOffset)>()
                : orderedRows.Skip(start).Take(Math.Min(take, end - start)).ToList();
            return Task.FromResult<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?>(slice);
        }
    }

    private static void DecorateInstanceManager(IServiceCollection services, Func<IWorkflowInstanceManager, IWorkflowInstanceManager> wrap)
    {
        var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceManager));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceManager), sp =>
        {
            var inner = desc switch
            {
                { ImplementationInstance: IWorkflowInstanceManager i } => i,
                { ImplementationFactory: { } f } => (IWorkflowInstanceManager)f(sp),
                { ImplementationType: { } t } => (IWorkflowInstanceManager)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException(),
            };
            return wrap(inner);
        }, desc.Lifetime));
    }

    public class FaultingInstanceManagerProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceManager _inner = null!;
        private Action _beforeBulkDelete = null!;

        public static IWorkflowInstanceManager Wrap(IWorkflowInstanceManager inner, Action beforeBulkDelete)
        {
            var proxy = Create<IWorkflowInstanceManager, FaultingInstanceManagerProxy>();
            var typed = (FaultingInstanceManagerProxy)(object)proxy;
            typed._inner = inner;
            typed._beforeBulkDelete = beforeBulkDelete;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowInstanceManager.BulkDeleteAsync))
                _beforeBulkDelete();
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    public class CreateOnlyChildRuntimeProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowRuntime _inner = null!;
        private Func<string, Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest, bool> _shouldInterrupt = null!;

        public static IWorkflowRuntime Wrap(
            IWorkflowRuntime inner,
            Func<string, Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest, bool> shouldInterrupt)
        {
            var proxy = Create<IWorkflowRuntime, CreateOnlyChildRuntimeProxy>();
            var typed = (CreateOnlyChildRuntimeProxy)(object)proxy;
            typed._inner = inner;
            typed._shouldInterrupt = shouldInterrupt;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowRuntime.CreateClientAsync))
            {
                var task = (ValueTask<IWorkflowClient>)targetMethod.Invoke(_inner, args)!;
                return WrapClientAsync(task, _shouldInterrupt);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static async ValueTask<IWorkflowClient> WrapClientAsync(
            ValueTask<IWorkflowClient> task,
            Func<string, Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest, bool> shouldInterrupt)
        {
            var client = await task.ConfigureAwait(false);
            return CreateOnlyChildClientProxy.Wrap(client, shouldInterrupt);
        }
    }

    public class CreateOnlyChildClientProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowClient _inner = null!;
        private Func<string, Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest, bool> _shouldInterrupt = null!;

        public static IWorkflowClient Wrap(
            IWorkflowClient inner,
            Func<string, Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest, bool> shouldInterrupt)
        {
            var proxy = Create<IWorkflowClient, CreateOnlyChildClientProxy>();
            var typed = (CreateOnlyChildClientProxy)(object)proxy;
            typed._inner = inner;
            typed._shouldInterrupt = shouldInterrupt;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowClient.CreateAndRunInstanceAsync)
                && args is { Length: >= 2 }
                && args[0] is Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest req
                && args[1] is CancellationToken ct
                && _shouldInterrupt(_inner.WorkflowInstanceId, req))
            {
                return CreateOnlyAndInterruptAsync(_inner, req, ct);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static async Task<Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceResponse> CreateOnlyAndInterruptAsync(
            IWorkflowClient inner,
            Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest req,
            CancellationToken ct)
        {
            await inner.CreateInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = req.WorkflowDefinitionHandle,
                CorrelationId = req.CorrelationId,
                Name = req.Name,
                Input = req.Input,
                Properties = req.Properties,
                ParentId = req.ParentId,
            }, ct).ConfigureAwait(false);
            throw new InvalidOperationException("simulated_kill_after_child_create_before_run");
        }
    }

    private sealed class InterceptingLockProvider(Func<string, Task> beforeAcquire) : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        public IDistributedLock CreateLock(string name) => new LockImpl(name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), beforeAcquire);

        private sealed class LockImpl(string name, SemaphoreSlim gate, Func<string, Task> beforeAcquire) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                await beforeAcquire(name).ConfigureAwait(false);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                return new Handle(gate);
            }
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => Acquire(timeout, ct);
            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await AcquireAsync(timeout, ct).ConfigureAwait(false);
            private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    internal static void DecorateWorkflowRuntime(IServiceCollection services, Func<IWorkflowRuntime, IWorkflowRuntime> wrap)
    {
        var desc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp =>
        {
            var inner = desc switch
            {
                { ImplementationInstance: IWorkflowRuntime i } => i,
                { ImplementationFactory: { } f } => (IWorkflowRuntime)f(sp),
                { ImplementationType: { } t } => (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException(),
            };
            return wrap(inner);
        }, desc.Lifetime));
    }

    public class FaultingInstanceStoreProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private Action<WorkflowInstanceFilter> _beforeQuery = null!;

        public static IWorkflowInstanceStore Wrap(IWorkflowInstanceStore inner, Action<WorkflowInstanceFilter> beforeQuery)
        {
            var proxy = Create<IWorkflowInstanceStore, FaultingInstanceStoreProxy>();
            var typed = (FaultingInstanceStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._beforeQuery = beforeQuery;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (args is { Length: > 0 } && args[0] is WorkflowInstanceFilter filter
                && targetMethod?.Name is nameof(IWorkflowInstanceStore.FindManyAsync) or nameof(IWorkflowInstanceStore.SummarizeManyAsync))
            {
                _beforeQuery(filter);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    public class FaultingExportRuntimeProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowRuntime _inner = null!;
        private Action<string> _beforeExport = null!;

        public static IWorkflowRuntime Wrap(IWorkflowRuntime inner, Action<string> beforeExport)
        {
            var proxy = Create<IWorkflowRuntime, FaultingExportRuntimeProxy>();
            var typed = (FaultingExportRuntimeProxy)(object)proxy;
            typed._inner = inner;
            typed._beforeExport = beforeExport;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowRuntime.CreateClientAsync))
            {
                var task = (ValueTask<IWorkflowClient>)targetMethod.Invoke(_inner, args)!;
                return WrapClientAsync(task, _beforeExport);
            }
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static async ValueTask<IWorkflowClient> WrapClientAsync(ValueTask<IWorkflowClient> task, Action<string> beforeExport)
        {
            var client = await task.ConfigureAwait(false);
            return FaultingExportClientProxy.Wrap(client, beforeExport);
        }
    }

    public class FaultingExportClientProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowClient _inner = null!;
        private Action<string> _beforeExport = null!;

        public static IWorkflowClient Wrap(IWorkflowClient inner, Action<string> beforeExport)
        {
            var proxy = Create<IWorkflowClient, FaultingExportClientProxy>();
            var typed = (FaultingExportClientProxy)(object)proxy;
            typed._inner = inner;
            typed._beforeExport = beforeExport;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IWorkflowClient.ExportStateAsync))
                _beforeExport(_inner.WorkflowInstanceId);
            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class BoundedPoolDistributedLockProvider(int maxPoolSize) : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyGates = new(StringComparer.Ordinal);
        private int _active;
        private int _peak;

        public int PeakConcurrentLeases => Volatile.Read(ref _peak);
        public void ResetPeak() => Interlocked.Exchange(ref _peak, Volatile.Read(ref _active));

        public IDistributedLock CreateLock(string name)
            => new PooledLock(this, name, _keyGates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)));

        private void EnterSlot()
        {
            var current = Interlocked.Increment(ref _active);
            if (current > maxPoolSize)
            {
                Interlocked.Decrement(ref _active);
                throw new TimeoutException($"Bounded lock pool exhausted ({current} > {maxPoolSize}).");
            }
            int prev;
            while (current > (prev = Volatile.Read(ref _peak)))
                Interlocked.CompareExchange(ref _peak, current, prev);
        }

        private void ExitSlot() => Interlocked.Decrement(ref _active);

        private sealed class PooledLock(BoundedPoolDistributedLockProvider owner, string name, SemaphoreSlim gate) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                owner.EnterSlot();
                var acquired = false;
                try
                {
                    acquired = timeout is null || timeout == Timeout.InfiniteTimeSpan
                        ? await WaitForeverAsync(ct)
                        : await gate.WaitAsync(timeout.Value, ct);
                    if (!acquired) throw new TimeoutException($"Timed out acquiring lock '{name}'.");
                    return new Handle(owner, gate);
                }
                catch
                {
                    if (!acquired) owner.ExitSlot();
                    throw;
                }
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await AcquireAsync(timeout, ct);

            private async Task<bool> WaitForeverAsync(CancellationToken ct) { await gate.WaitAsync(ct); return true; }

            private sealed class Handle(BoundedPoolDistributedLockProvider owner, SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        gate.Release();
                        owner.ExitSlot();
                    }
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private sealed class SelectiveBlockingLockProvider : IDistributedLockProvider
    {
        private readonly HashSet<string> _blocked = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public void BlockKey(string key) => _blocked.Add(key);

        public IDistributedLock CreateLock(string name)
            => new SelectiveLock(this, name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)));

        private sealed class SelectiveLock(SelectiveBlockingLockProvider owner, string name, SemaphoreSlim gate) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                if (owner._blocked.Contains(name))
                    throw new TimeoutException($"Lock '{name}' is held by another worker.");
                await gate.WaitAsync(ct);
                return new Handle(gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => owner._blocked.Contains(name) ? null : await AcquireAsync(timeout, ct);

            private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private sealed class LockOrderRecordingProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private readonly HashSet<string> _currentlyHeld = new(StringComparer.Ordinal);
        private readonly List<(string Acquired, HashSet<string> HeldAtAcquire)> _history = new();

        public void Clear() { lock (_sync) { _history.Clear(); } }

        public bool ChildAcquiredWhileParentHeld(string parentKey, string childKey)
        {
            lock (_sync)
                return _history.Any(h => string.Equals(h.Acquired, childKey, StringComparison.Ordinal) && h.HeldAtAcquire.Contains(parentKey));
        }

        public IDistributedLock CreateLock(string name)
            => new RecordingLock(this, name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)));

        private sealed class RecordingLock(LockOrderRecordingProvider owner, string name, SemaphoreSlim gate) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                await gate.WaitAsync(ct);
                lock (owner._sync)
                {
                    owner._history.Add((name, new HashSet<string>(owner._currentlyHeld, StringComparer.Ordinal)));
                    owner._currentlyHeld.Add(name);
                }
                return new Handle(owner, name, gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await AcquireAsync(timeout, ct);

            private sealed class Handle(LockOrderRecordingProvider owner, string name, SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        lock (owner._sync) owner._currentlyHeld.Remove(name);
                        gate.Release();
                    }
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text)> Messages { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(categoryName, Messages);
        public void Dispose() { }

        private sealed class Sink(string category, ConcurrentQueue<(string Category, string Text)> messages) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var msg = formatter(state, exception);
                if (exception is not null) msg += " " + exception;
                messages.Enqueue((category, msg));
            }
        }
    }
}
