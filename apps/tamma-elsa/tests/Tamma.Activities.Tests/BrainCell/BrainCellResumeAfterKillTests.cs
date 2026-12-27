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
            var legacyRandomId = SeatErasureKeys.BrainInstanceIdPrefix + "legacy-rand-" + Guid.NewGuid().ToString("N")[..12];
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
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(delayBm.Id);
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { wait.ElsaInstanceId, delayBm.Id });

            (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = wait.ElsaInstanceId }))
                .Should().NotContain(b => b.Name == "Elsa.Delay");
        }

        // Wait past the 1 s deadline, then run the indexed sweep: fires directly from state without inserting a bookmark row.
        await Task.Delay(1200);
        var sweep = new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            sp.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.Zero,
        };
        var fired = await sweep.SweepOnceAsync(default);
        fired.Should().Be(1);

        // The question expires cleanly without ever inserting a bookmark row.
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

    // ── (11) Erase and retention delayed-write refusal and unknown ids ──

    [Test]
    public async Task Erase_and_retention_refuse_delayed_writes_and_skip_unknown_instances()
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
            services.AddSingleton<ISeatErasureStore>(new InMemorySeatErasureStore(clock));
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

        // Check delayed writes after erasure.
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

        (await fence.IsCurrentAsync(run.ElsaInstanceId, priorWriter.Generation, default)).Should().BeFalse();
        fence.Contains(run.ElsaInstanceId).Should().BeFalse("seat erasure removes claim rows too");

        // Retention deletes the instance, claim row, and owner row in one step.
        var retCaller = new InternalCaller { TenantId = "tenant-ret", SeatId = "seat-ret", SeatTier = SeatTier.Pro, Pool = Pool };
        InternalCellDirectiveResponse retRun;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            retRun = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-ret-fence",
                Caller = retCaller,
                WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = "Retention fence", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
        }

        using (var scope = sp.CreateScope())
        {
            var cancelled = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().CancelAsync(new InternalCellCancelRequest
            {
                RunId = "run-ret-fence",
                Caller = retCaller,
                ElsaInstanceId = retRun.ElsaInstanceId,
            }, default);
            cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        }

        var priorRetWriter = (await fence.AcquireAsync(retRun.ElsaInstanceId, createIfMissing: false, default))!;
        clock.Advance(TimeSpan.FromHours(BrainCellOptions.DefaultRunRetentionHours + 2));
        var retention = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            clock,
            sp.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        (await retention.SweepOnceAsync(default)).Should().Be(1);

        (await fence.IsCurrentAsync(retRun.ElsaInstanceId, priorRetWriter.Generation, default)).Should().BeFalse(
            "retention removes the claim row so a late writer is fenced out");
        fence.Contains(retRun.ElsaInstanceId).Should().BeFalse(
            "retention deletes the claim row together with the instance and owner row");
    }

    [Test]
    public async Task Retention_checks_the_current_claim_and_erase_removes_the_run()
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
            services.AddSingleton<ISeatErasureStore>(new InMemorySeatErasureStore(clock));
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

        // 1. Retention: finish the run via explicit cancel, advance past retention window; another writer bumps claim before delete -> delete fails, run stays!
        using (var scope = sp.CreateScope())
        {
            var cancelled = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().CancelAsync(new InternalCellCancelRequest
            {
                RunId = "run-delete-fenced", Caller = caller, ElsaInstanceId = run.ElsaInstanceId,
            }, default);
            cancelled.Ok.Should().BeTrue();
        }
        bumpBeforeDelete = true;
        clock.Advance(TimeSpan.FromHours(BrainCellOptions.DefaultRunRetentionHours + 2));
        var retention = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            clock,
            sp.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        var deleted = await retention.SweepOnceAsync(default);
        deleted.Should().Be(0);
        observedLeasesInBulkDelete.Should().Be(1, "AsyncLocal claim lease must reach DesktopCellRetentionService's delete");
        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId })).Should().NotBeNull();
        }

        // 2. Eraser: deletes the run and its claim row.
        bumpBeforeDelete = false;
        var priorWriter = (await fence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, default))!;
        using (var scope = sp.CreateScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
            var erased = await eraser.EraseAsync(caller, default);
            erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
            erased.Value!.Deleted.Should().Be(1);
        }
        (await fence.IsCurrentAsync(run.ElsaInstanceId, priorWriter.Generation, default)).Should().BeFalse();
        fence.Contains(run.ElsaInstanceId).Should().BeFalse();
        using (var scope = sp.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId })).Should().BeNull();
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
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(delayBm.Id);
            await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { wait.ElsaInstanceId, delayBm.Id });
        }

        await Task.Delay(1200);
        var sweep = new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            sp.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.Zero,
            BackoffBase = TimeSpan.FromMilliseconds(10),
            BeforeLockForTesting = _ =>
            {
                if (failScheduleOnce)
                {
                    failScheduleOnce = false;
                    throw new IOException("transient failure on first sweep");
                }
                return Task.CompletedTask;
            },
        };

        // First attempt fails -> backs off without inserting a bookmark row and reports 0 handled.
        failScheduleOnce = true;
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        using (var scope = sp.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = wait.ElsaInstanceId }))
                .Should().NotContain(b => b.Name == "Elsa.Delay", "sweep never inserts bookmark rows");
        }

        // After short backoff, the next sweep fires the due deadline directly from state and expires the question.
        await Task.Delay(50);
        (await sweep.SweepOnceAsync(default)).Should().Be(1);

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
                await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(delayBm.Id);
                await sp.GetRequiredService<IScheduler>().ClearScheduleAsync(new[] { w.ElsaInstanceId, delayBm.Id });
            }
        }

        // Complete run #1 before the sweep runs; run #2's overdue deadline is still picked up by due_at and fired.
        using (var inner = sp.CreateScope())
        {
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

        await Task.Delay(1200);
        var sweepOptions = new BrainCellOptions
        {
            Enabled = true, Pool = Pool, CellId = string.Empty,
            Key = new byte[32], PackVersion = "tamma-elsa@test", EnableFullV3 = true,
        };
        var sweep = new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sweepOptions,
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            sp.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.Zero,
            BatchSize = 1,
        };

        (await sweep.SweepOnceAsync(default)).Should().Be(1);

        // Second run MUST NOT have been skipped: its overdue deadline fires directly from state and expires it cleanly.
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

    [TestCase("push", "continue")]
    [TestCase("push", "active")]
    [TestCase("push", "resume_state")]
    [TestCase("push", "fan_in")]
    [TestCase("open_pull_request", "continue")]
    [TestCase("merge", "continue")]
    [TestCase("merge_pull_request", "continue")]
    public async Task Parent_continue_active_and_resume_state_give_each_child_step_once(string actionKey, string entryPoint)
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("", S("start"), Gate("ok", """ "timeout": "none" """),
                SampleSubFlows.Sub("deliver", "sample-child", SampleSubFlows.Plain), S("after"))),
            SampleSubFlows.File("sample-child", Flow("", S("prep"),
                S("act", $$""" "call": {"type": "git_action", "key": "{{actionKey}}"} """, "bookkeeping"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var startRes = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}",
            Caller = req.Caller,
            WorkflowId = "outer",
            Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion,
            Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill", "pr_delivery" }).ToList(),
            RunContext = req.RunContext,
        }, default));
        startRes.Ok.Should().BeTrue($"{startRes.StatusCode} {startRes.Error}");
        var s0 = startRes.Value!;
        var parentAtGate = await cell.NextAsync(s0, "start", Done());
        var gateWait = parentAtGate.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var parentWaiting = await cell.RespondAsync(parentAtGate, gateWait.WaitId, "approve");
        var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().ContainSingle().Subject;

        var childAtPrep = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawn.ElsaInstanceId,
            BookmarkToken = childSpawn.BookmarkToken,
            WorkflowVersion = parentWaiting.WorkflowVersion,
            PackVersion = parentWaiting.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawn.Step),
        };
        var childAtAct = await cell.NextAsync(childAtPrep, "prep", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = $"run-once-{actionKey}-{entryPoint}",
                Caller = req.Caller,
                ElsaInstanceId = childAtAct.ElsaInstanceId,
                BookmarkToken = childAtAct.BookmarkToken,
                StageId = "act",
                StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeTrue();

        // Parent's own next-step and respond (without resume_state) never return the child's finished step.
        var pNextSame = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = s0.ElsaInstanceId,
            BookmarkToken = s0.BookmarkToken, StageId = "start", StepSeq = 1, Receipt = Done(),
        }, default));
        (pNextSame.Ok, pNextSame.StatusCode, pNextSame.Error).Should().Be((false, 409, "stale_bookmark"));

        var pNextDiff = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = s0.ElsaInstanceId,
            BookmarkToken = s0.BookmarkToken, StageId = "start", StepSeq = 1,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer },
        }, default));
        (pNextDiff.Ok, pNextDiff.StatusCode, pNextDiff.Error).Should().Be((false, 409, "stale_bookmark"));

        var pRespSame = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentAtGate.ElsaInstanceId,
            BookmarkToken = parentAtGate.BookmarkToken, WaitId = gateWait.WaitId, Choice = "approve",
        }, default));
        (pRespSame.Ok, pRespSame.StatusCode, pRespSame.Error).Should().Be((false, 409, "not_awaiting_human"));

        var pRespDiff = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentAtGate.ElsaInstanceId,
            BookmarkToken = parentAtGate.BookmarkToken, WaitId = gateWait.WaitId, Choice = "decline",
        }, default));
        (pRespDiff.Ok, pRespDiff.StatusCode, pRespDiff.Error).Should().Be((false, 409, "not_awaiting_human"));

        // Now exercise the target recovery entry point: finished child step must never be handed out again.
        if (entryPoint == "fan_in")
        {
            // Fan-in verification locks the child through the single run entry, settling its accepted final receipt cleanly.
            var pChildrenReport = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
                BookmarkToken = parentWaiting.BookmarkToken, StageId = "deliver", StepSeq = 2, Receipt = Done(),
                Children = new() { new InternalChildResult { ElsaInstanceId = childAtAct.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
            }, default));
            pChildrenReport.Ok.Should().BeTrue($"{pChildrenReport.StatusCode} {pChildrenReport.Error}");
            pChildrenReport.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("after");
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeFalse();
            (await EventsOfAsync(cell, childAtAct.ElsaInstanceId))
                .Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == actionKey && e.ActionOutcome == "done");
            return;
        }

        if (entryPoint == "continue")
        {
            var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
            }, default));
            cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
            cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeFalse();
        }
        else if (entryPoint == "active")
        {
            // /active is read-only: it lists the pending child without a decision (decision_unreadable: not_readable),
            // never hands out its finished step, and leaves its claim untouched until a mutating call finishes it.
            var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = req.Caller, DeviceId = req.RunContext!.DeviceId, ThreadId = req.RunContext.ThreadId,
            }, default));
            active.Ok.Should().BeTrue($"{active.StatusCode} {active.Error}");
            var listedChild = active.Value!.Runs.Should().ContainSingle().Subject.Children.Should().ContainSingle().Subject;
            listedChild.ElsaInstanceId.Should().Be(childAtAct.ElsaInstanceId);
            listedChild.Decision.Should().BeNull();
            listedChild.DecisionUnreadable.Should().BeTrue();
            listedChild.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeTrue();

            var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
            }, default));
            cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
            cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeFalse();
        }
        else
        {
            var resumed = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
                BookmarkToken = parentWaiting.BookmarkToken, ResumeState = ResumeState.Suspended,
            }, default));
            resumed.Ok.Should().BeTrue($"{resumed.StatusCode} {resumed.Error}");
            resumed.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeFalse();
        }

        var childEvents = await EventsOfAsync(cell, childAtAct.ElsaInstanceId);
        childEvents.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == actionKey && e.ActionOutcome == "done");

        // Parent can now finish cleanly with the child's completed outcome.
        var afterFanIn = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-once-{actionKey}-{entryPoint}", Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
            BookmarkToken = parentWaiting.BookmarkToken, StageId = "deliver", StepSeq = 2, Receipt = Done(),
            Children = new() { new InternalChildResult { ElsaInstanceId = childAtAct.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
        }, default));
        afterFanIn.Ok.Should().BeTrue($"{afterFanIn.StatusCode} {afterFanIn.Error}");
        afterFanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("after");
    }

    [Test]
    public async Task Nested_tree_continue_and_active_give_each_grandchild_step_once()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("root-flow", Flow("", S("r1"), SampleSubFlows.Sub("call_mid", "sample-mid", SampleSubFlows.Plain), S("r2"))),
            SampleSubFlows.File("sample-mid", Flow("", S("m1"), SampleSubFlows.Sub("call_leaf", "sample-leaf", SampleSubFlows.Plain), S("m2"))),
            SampleSubFlows.File("sample-leaf", Flow("", S("l1"), S("l_push", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("root-flow", CellPool.Desktop);
        var r0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-nested-once", Caller = req.Caller, WorkflowId = "root-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(r0, "r1", Done());
        var midSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var midWait = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = midSpawn.ElsaInstanceId, BookmarkToken = midSpawn.BookmarkToken,
            WorkflowVersion = rootWait.WorkflowVersion, PackVersion = rootWait.PackVersion,
            Decision = new InternalCellDecision.Execute(midSpawn.Step),
        }, "m1", Done());
        var leafSpawn = midWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var leafAtPush = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = leafSpawn.ElsaInstanceId, BookmarkToken = leafSpawn.BookmarkToken,
            WorkflowVersion = midWait.WorkflowVersion, PackVersion = midWait.PackVersion,
            Decision = new InternalCellDecision.Execute(leafSpawn.Step),
        }, "l1", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-nested-once", Caller = req.Caller, ElsaInstanceId = leafAtPush.ElsaInstanceId,
                BookmarkToken = leafAtPush.BookmarkToken, StageId = "l_push", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // Calling /continue on the ROOT reconciles two levels down without handing out leaf's finished step.
        var rootCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-nested-once", Caller = req.Caller, ElsaInstanceId = rootWait.ElsaInstanceId,
        }, default));
        rootCont.Ok.Should().BeTrue($"{rootCont.StatusCode} {rootCont.Error}");
        fence.HasStoredInput(leafAtPush.ElsaInstanceId).Should().BeFalse();

        var midCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-nested-once", Caller = req.Caller, ElsaInstanceId = midWait.ElsaInstanceId,
        }, default));
        midCont.Ok.Should().BeTrue($"{midCont.StatusCode} {midCont.Error}");
        midCont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().BeEmpty();
    }

    [Test]
    public async Task Active_gives_each_root_step_once_after_accepted_final_receipt()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("root-push", Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("root-push", CellPool.Desktop);
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-root-active-once", Caller = req.Caller, WorkflowId = "root-push", Issue = req.Issue,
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
                RunId = "run-root-active-once", Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                BookmarkToken = atPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // /active is read-only: lists the still-running root with workflow, stage, and times,
        // without a decision (decision_unreadable: not_readable), and leaves the stored claim untouched.
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = req.Caller, DeviceId = req.RunContext!.DeviceId, ThreadId = req.RunContext.ThreadId,
        }, default));
        active.Ok.Should().BeTrue($"{active.StatusCode} {active.Error}");
        var listed = active.Value!.Runs.Should().ContainSingle().Subject;
        listed.ElsaInstanceId.Should().Be(atPush.ElsaInstanceId);
        listed.WorkflowId.Should().Be("root-push");
        listed.StageId.Should().Be("push_step");
        listed.StartedAtMs.Should().BeGreaterThan(0);
        listed.UpdatedAtMs.Should().BeGreaterThan(0);
        listed.Decision.Should().BeNull();
        listed.DecisionUnreadable.Should().BeTrue();
        listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeTrue();

        // /open is read-only too: lists the still-running root without advancing or clearing the claim.
        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = req.Caller,
        }, default));
        open.Ok.Should().BeTrue($"{open.StatusCode} {open.Error}");
        open.Value!.Runs.Should().ContainSingle().Which.RunId.Should().Be("run-root-active-once");
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeTrue();

        // /continue finishes the stored claim and completes the run.
        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-root-active-once", Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
        }, default));
        cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
        cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeFalse();

        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = req.Caller, DeviceId = req.RunContext!.DeviceId, ThreadId = req.RunContext.ThreadId,
        }, default))).Value!.Runs.Should().BeEmpty();
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default)))
            .Value!.Runs.Should().BeEmpty();
    }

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

    [Test]
    public async Task Active_and_open_list_newer_engine_damaged_claim_and_busy_runs_beside_healthy_ones()
    {
        var fence = new InMemoryRunClaimFence();
        var locks = new ContendingDistributedLockProvider();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("mixed-flow", Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"), S("after"))),
        }, change: services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<IDistributedLockProvider>(locks);
            services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(
                o => o.LockAcquisitionTimeout = TimeSpan.FromMilliseconds(150));
        });

        async Task<(string RunId, InternalCellDirectiveResponse At)> StartMixedAsync(string suffix)
        {
            var req = StartRequest("mixed-flow", CellPool.Desktop);
            var runId = $"run-mixed-{suffix}";
            var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = req.Caller, WorkflowId = "mixed-flow", Issue = req.Issue,
                ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
                RunContext = req.RunContext,
            }, default))).Value!;
            return (runId, s0);
        }

        var (healthyId, healthy) = await StartMixedAsync("healthy");
        var (newerId, newer) = await StartMixedAsync("newer");
        var (damagedClaimId, damagedClaim) = await StartMixedAsync("damaged-claim");
        var (damagedDirId, damagedDir) = await StartMixedAsync("damaged-dir");
        var (busyId, busy) = await StartMixedAsync("busy");

        // 1. Run accepted by a newer engine with a pending claim.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = newer.ElsaInstanceId }))!;
            inst.WorkflowState.Properties["Tamma:BrainCell:RequiresEngine"] = (Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion + 5).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await store.SaveAsync(inst);
        }
        var acqNewer = await fence.AcquireAsync(newer.ElsaInstanceId, createIfMissing: true, default);
        await fence.TryClaimBookmarkAsync(newer.ElsaInstanceId, acqNewer!.Generation, newer.BookmarkToken,
            ClaimInputCodec.Serialize(new Dictionary<string, object> { [DesktopStepMailbox.InputReceipt] = "{}" }),
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);

        // 2. Run with damaged claim JSON.
        var acqDamaged = await fence.AcquireAsync(damagedClaim.ElsaInstanceId, createIfMissing: true, default);
        await fence.TryClaimBookmarkAsync(damagedClaim.ElsaInstanceId, acqDamaged!.Generation, damagedClaim.BookmarkToken,
            "{corrupt-json", allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);

        // 3. Run with damaged directive JSON while suspended.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = damagedDir.ElsaInstanceId }))!;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{\"Kind\": [";
            await store.SaveAsync(inst);
        }

        // 4. Busy run with a pending claim whose distributed lock is currently held by another worker.
        var acqBusy = await fence.AcquireAsync(busy.ElsaInstanceId, createIfMissing: true, default);
        await fence.TryClaimBookmarkAsync(busy.ElsaInstanceId, acqBusy!.Generation, busy.BookmarkToken,
            ClaimInputCodec.Serialize(new Dictionary<string, object> { [DesktopStepMailbox.InputReceipt] = "{}" }),
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        await using var heldBusyLock = await locks.AcquireLockAsync(
            WorkflowInstanceLock.KeyForInstance(busy.ElsaInstanceId), TimeSpan.FromSeconds(5), default);

        // /active returns 200 immediately without waiting on locks, lists ALL 5 runs (none dropped),
        // marks the 4 non-readable runs without a decision, and leaves the healthy run whole!
        var caller = Caller(CellPool.Desktop);
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default));
        active.Ok.Should().BeTrue($"{active.StatusCode} {active.Error}");
        active.Value!.More.Should().BeFalse();
        active.Value.Runs.Select(r => r.RunId).Should().BeEquivalentTo(new[] { healthyId, newerId, damagedClaimId, damagedDirId, busyId });

        var listedHealthy = active.Value.Runs.Single(r => r.RunId == healthyId);
        listedHealthy.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        listedHealthy.DecisionUnreadable.Should().BeNull();

        foreach (var id in new[] { newerId, damagedClaimId, busyId })
        {
            var listed = active.Value.Runs.Single(r => r.RunId == id);
            listed.WorkflowId.Should().Be("mixed-flow");
            listed.StartedAtMs.Should().BeGreaterThan(0);
            listed.UpdatedAtMs.Should().BeGreaterThan(0);
            listed.Decision.Should().BeNull();
            listed.DecisionUnreadable.Should().BeTrue();
            listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);
        }

        var listedDamagedDir = active.Value.Runs.Single(r => r.RunId == damagedDirId);
        listedDamagedDir.Decision.Should().BeNull();
        listedDamagedDir.DecisionUnreadable.Should().BeTrue();
        listedDamagedDir.DecisionUnreadableReason.Should().Be(UnreadableReason.NotDecodable);

        // All claims remain untouched (read-only list never mutates them).
        fence.HasStoredInput(newer.ElsaInstanceId).Should().BeTrue();
        fence.HasStoredInput(damagedClaim.ElsaInstanceId).Should().BeTrue();
        fence.HasStoredInput(busy.ElsaInstanceId).Should().BeTrue();

        // /open also succeeds without waiting on locks and lists all 5 open runs.
        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default));
        open.Ok.Should().BeTrue($"{open.StatusCode} {open.Error}");
        open.Value!.Runs.Select(r => r.RunId).Should().BeEquivalentTo(new[] { healthyId, newerId, damagedClaimId, damagedDirId, busyId });
    }

    [Test]
    public async Task Open_hides_question_details_while_answer_claim_is_pending()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await CreateCellAsync(change: services => services.AddSingleton<IRunClaimFence>(fence));
        var s0 = await StartAsync(cell, "plan");
        var atAsk = await cell.NextAsync(s0, "first", Done());
        var wait = atAsk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
            await FluentActions.Awaiting(() => bridge.RespondAsync(AnswerReq(atAsk, "approve"), default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(atAsk.ElsaInstanceId).Should().BeTrue();

        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(Pool) }, default));
        open.Ok.Should().BeTrue($"{open.StatusCode} {open.Error}");
        var listed = open.Value!.Runs.Should().ContainSingle().Subject;
        listed.WaitsForPerson.Should().BeFalse();
        listed.WaitId.Should().BeNull();
        listed.WaitKind.Should().BeNull();
        fence.HasStoredInput(atAsk.ElsaInstanceId).Should().BeTrue();
    }

    [Test]
    public async Task Active_and_open_handle_unreadable_stored_run_context()
    {
        await using var cell = await CreateCellAsync();
        var seatA = Caller(Pool);
        var seatB = new InternalCaller { TenantId = seatA.TenantId, SeatId = "seat-other-ctx", SeatTier = SeatTier.Pro, Pool = Pool };

        async Task<(string RunId, InternalCellDirectiveResponse At)> StartForAsync(InternalCaller caller, string runId, RunContext? ctx)
        {
            var t = StartRequest("plan", Pool);
            var res = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = caller, WorkflowId = "plan", Issue = t.Issue,
                ProtocolVersion = t.ProtocolVersion, Capabilities = t.Capabilities, RunContext = ctx,
            }, default));
            res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
            return (runId, res.Value!);
        }

        var (otherBadId, otherBad) = await StartForAsync(seatB, "run-ctx-other-bad",
            new RunContext { DeviceId = "dev-b", ThreadId = "th-b", ProjectId = "proj-b", Origin = RunOrigin.Chat });
        var (noCtxId, _) = await StartForAsync(seatA, "run-ctx-none", null);

        // Corrupt the other seat's stored RunContext: must NEVER set more=true for seatA.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = otherBad.ElsaInstanceId }))!;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunContext] = "{unreadable-context";
            await store.SaveAsync(inst);
        }

        // SeatA has only a run with NO stored context at all: device/thread/project filter excludes it with more=false.
        var byDevNoCtx = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA, DeviceId = "dev-a" }, default));
        byDevNoCtx.Ok.Should().BeTrue();
        byDevNoCtx.Value!.Runs.Should().BeEmpty();
        byDevNoCtx.Value.More.Should().BeFalse("no stored context and another seat's unreadable context must not set more=true");

        var byThreadNoCtx = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA, ThreadId = "th-a" }, default));
        byThreadNoCtx.Ok.Should().BeTrue();
        byThreadNoCtx.Value!.Runs.Should().BeEmpty();
        byThreadNoCtx.Value.More.Should().BeFalse();

        // Now test all unreadable stored RunContext forms for seatA:
        //  (1) malformed JSON, (2) stored null value, (3) blank string, (4) JSON failing RunContextRules.IsValid.
        var (ownBadId, ownBad) = await StartForAsync(seatA, "run-ctx-own-bad",
            new RunContext { DeviceId = "dev-a", ThreadId = "th-a", ProjectId = "proj-a", Origin = RunOrigin.Chat });
        object?[] unreadablePayloads =
        {
            "{unreadable-context",
            null,
            "",
            "   ",
            """{"device_id":"bad id!","thread_id":"th-a","origin":"chat"}""",
            """{"device_id":"dev-a","thread_id":"th-a","project_id":"../escape","origin":"chat"}""",
        };
        foreach (var payload in unreadablePayloads)
        {
            using (var scope = cell.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = ownBad.ElsaInstanceId }))!;
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunContext] = payload!;
                await store.SaveAsync(inst);
            }

            // With a device filter, thread filter, or project filter: run is left out and more=true!
            var byDevice = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA, DeviceId = "dev-a" }, default));
            byDevice.Ok.Should().BeTrue();
            byDevice.Value!.Runs.Should().BeEmpty();
            byDevice.Value.More.Should().BeTrue($"stored payload '{payload ?? "<null>"}' must mark filtered /active incomplete");

            var byThread = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA, ThreadId = "th-a" }, default));
            byThread.Ok.Should().BeTrue();
            byThread.Value!.Runs.Should().BeEmpty();
            byThread.Value.More.Should().BeTrue($"stored payload '{payload ?? "<null>"}' must mark thread-filtered /active incomplete");

            var byProject = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA, ProjectId = "proj-a" }, default));
            byProject.Ok.Should().BeTrue();
            byProject.Value!.Runs.Should().BeEmpty();
            byProject.Value.More.Should().BeTrue($"stored payload '{payload ?? "<null>"}' must mark project-filtered /active incomplete");

            // Without a filter: both seatA runs stay listed with RunContext=null, more=false.
            var unfiltered = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = seatA }, default));
            unfiltered.Ok.Should().BeTrue();
            unfiltered.Value!.More.Should().BeFalse();
            unfiltered.Value.Runs.Select(r => r.RunId).Should().BeEquivalentTo(new[] { noCtxId, ownBadId });
            unfiltered.Value.Runs.Single(r => r.RunId == ownBadId).RunContext.Should().BeNull();

            // /open has no context filter and lists both runs (unreadable context stays listed with RunContext=null).
            var openA = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = seatA }, default));
            openA.Ok.Should().BeTrue();
            openA.Value!.Runs.Select(r => r.RunId).Should().BeEquivalentTo(new[] { noCtxId, ownBadId });
            openA.Value.Runs.Single(r => r.RunId == ownBadId).RunContext.Should().BeNull();
        }

        // Another seat's own listing still sees only its own run.
        var openB = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = seatB }, default));
        openB.Ok.Should().BeTrue();
        openB.Value!.Runs.Select(r => r.RunId).Should().Equal(new[] { otherBadId });
    }

    // ── Parent /continue and /respond(resume_state) child reconciliation guards ──

    [TestCase("newer_engine")]
    [TestCase("unreadable_step")]
    [TestCase("wrong_pool")]
    [TestCase("wrong_tenant")]
    [TestCase("wrong_seat")]
    [TestCase("wrong_parent")]
    [TestCase("corrupt_claim_json")]
    [TestCase("busy_lock")]
    public async Task Parent_continue_and_resume_state_leave_child_claim_untouched_when_guard_fails(string guardCase)
    {
        var fence = new InMemoryRunClaimFence();
        var locks = new ContendingDistributedLockProvider();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("deliver", "sample-child", SampleSubFlows.Plain), S("after"))),
            SampleSubFlows.File("sample-child", Flow("", S("prep"), S("act", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
        }, change: services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<IDistributedLockProvider>(locks);
            services.Configure<Elsa.Common.DistributedHosting.DistributedLockingOptions>(
                o => o.LockAcquisitionTimeout = TimeSpan.FromMilliseconds(150));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-guard-{guardCase}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;
        var parentWaiting = await cell.NextAsync(s0, "start", Done());
        var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childAtAct = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
            WorkflowVersion = parentWaiting.WorkflowVersion, PackVersion = parentWaiting.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawn.Step),
        }, "prep", Done());

        if (guardCase == "corrupt_claim_json")
        {
            var acq = await fence.AcquireAsync(childAtAct.ElsaInstanceId, createIfMissing: true, default);
            await fence.TryClaimBookmarkAsync(childAtAct.ElsaInstanceId, acq!.Generation, childAtAct.BookmarkToken,
                "{corrupt-claim-json", allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        }
        else
        {
            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = childAtAct.ElsaInstanceId,
                    BookmarkToken = childAtAct.BookmarkToken, StageId = "act", StepSeq = 2,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }
        }
        fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeTrue();

        // Mutate child state or hold child lock to exercise the specific guard.
        IAsyncDisposable? heldChildLock = null;
        try
        {
            if (guardCase == "busy_lock")
            {
                heldChildLock = await locks.AcquireLockAsync(
                    WorkflowInstanceLock.KeyForInstance(childAtAct.ElsaInstanceId), TimeSpan.FromSeconds(5), default);
            }
            else if (guardCase != "corrupt_claim_json")
            {
                using var scope = cell.Services.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childAtAct.ElsaInstanceId }))!;
                switch (guardCase)
                {
                    case "newer_engine":
                        inst.WorkflowState.Properties["Tamma:BrainCell:RequiresEngine"] = (Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion + 5).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "unreadable_step":
                        var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
                        inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir with { StepJson = "{\"exact_calls\":[{\"type\":\"unknown_v99\"}]}" });
                        break;
                    case "wrong_pool":
                        inst.WorkflowState.Properties["Tamma:BrainCell:Pool"] = "saas";
                        break;
                    case "wrong_tenant":
                        inst.WorkflowState.Properties["Tamma:BrainCell:TenantId"] = "other-tenant";
                        break;
                    case "wrong_seat":
                        inst.WorkflowState.Properties["Tamma:BrainCell:SeatId"] = "other-seat";
                        break;
                    case "wrong_parent":
                        inst.WorkflowState.Properties["Tamma:BrainCell:ParentInstanceId"] = "other-parent-id";
                        break;
                }
                await store.SaveAsync(inst);
            }

            // Parent /continue succeeds 200 OK, shows child WITHOUT an executable step, and leaves child's claim untouched!
            var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
            }, default));
            cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
            cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeTrue();

            // Parent /respond(resume_state) also succeeds 200 OK, shows child WITHOUT a step, and leaves child's claim untouched!
            var resumed = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
                BookmarkToken = parentWaiting.BookmarkToken, ResumeState = ResumeState.Suspended,
            }, default));
            resumed.Ok.Should().BeTrue($"{resumed.StatusCode} {resumed.Error}");
            resumed.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
            fence.HasStoredInput(childAtAct.ElsaInstanceId).Should().BeTrue();
        }
        finally
        {
            if (heldChildLock is not null)
                await heldChildLock.DisposeAsync();
        }
    }

    // ── Cancel records accepted action without advancing to the next step ──

    [TestCase("push", "open_pull_request", false)]
    [TestCase("push", "open_pull_request", true)]
    [TestCase("open_pull_request", "merge", false)]
    [TestCase("open_pull_request", "merge", true)]
    public async Task Cancel_after_accepted_delivery_records_done_without_advancing_to_next_action(
        string acceptedAction, string unissuedNextAction, bool isChild)
    {
        var fence = new InMemoryRunClaimFence();
        var chain = Flow("", S("prep"),
            S("first_act", $$""" "call": {"type": "git_action", "key": "{{acceptedAction}}"} """, "bookkeeping"),
            S("second_act", $$""" "call": {"type": "git_action", "key": "{{unissuedNextAction}}"} """, "bookkeeping"),
            S("after"));
        var flows = isChild
            ? new[]
            {
                SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("deliver", "sample-child", SampleSubFlows.Plain), S("root_after"))),
                SampleSubFlows.File("sample-child", chain),
            }
            : new[] { SampleSubFlows.File("outer", chain) };

        await using var cell = await BuildCellAsync(CellPool.Desktop, flows, change: services => services.AddSingleton<IRunClaimFence>(fence));
        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-cancel-no-advance-{acceptedAction}-{unissuedNextAction}-{(isChild ? "ch" : "rt")}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion,
            Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill", "pr_delivery" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;

        InternalCellDirectiveResponse atFirstAct;
        if (isChild)
        {
            var parentWaiting = await cell.NextAsync(s0, "start", Done());
            var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            atFirstAct = await cell.NextAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
                WorkflowVersion = parentWaiting.WorkflowVersion, PackVersion = parentWaiting.PackVersion,
                Decision = new InternalCellDecision.Execute(childSpawn.Step),
            }, "prep", Done());
        }
        else
        {
            atFirstAct = await cell.NextAsync(s0, "prep", Done());
        }

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated interruption");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = atFirstAct.ElsaInstanceId,
                BookmarkToken = atFirstAct.BookmarkToken, StageId = "first_act", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        var halt = cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
        halt.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.Value.DoneActions.Should().Equal(new[] { acceptedAction });
        halt.Reason.OpenActions.Should().BeNullOrEmpty("neither the completed action nor the unissued next action may appear in OpenActions");

        var evs = await EventsOfAsync(cell, atFirstAct.ElsaInstanceId);
        evs.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == acceptedAction && e.ActionOutcome == "done");
        evs.Should().Contain(e => e.Kind == DesktopRunEventKinds.Cancelled);

        // Repeat cancel stays idempotent.
        var repeat = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        repeat.Ok.Should().BeTrue($"{repeat.StatusCode} {repeat.Error}");
        repeat.Value!.DoneActions.Should().Equal(new[] { acceptedAction });
        repeat.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
        (await EventsOfAsync(cell, atFirstAct.ElsaInstanceId))
            .Count(e => e.Kind == DesktopRunEventKinds.ActionOutcome).Should().Be(1);
    }

    [TestCase(1, true)]
    [TestCase(5, false)]
    public async Task Cancel_retries_transient_save_error_and_returns_503_if_persistent_without_losing_claim(
        int failuresBeforeSuccess, bool shouldSucceedOnFirstCancel)
    {
        var fence = new InMemoryRunClaimFence();
        var remainingFailures = 0;
        var committedSnapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, SaveGateInstanceStoreProxy.CommittedSnapshot>(StringComparer.Ordinal);

        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("pr_step", """ "call": {"type": "git_action", "key": "open_pull_request"} """, "bookkeeping"))),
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
                        onSave: inst =>
                        {
                            if (inst.Status == WorkflowStatus.Running
                                && Interlocked.Decrement(ref remainingFailures) >= 0)
                                throw new IOException("simulated transient storage outage");
                        },
                        serializer: sp.GetRequiredService<IWorkflowStateSerializer>(),
                        committedSnapshots: committedSnapshots);
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-cancel-db-err-{failuresBeforeSuccess}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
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

        Volatile.Write(ref remainingFailures, failuresBeforeSuccess);
        var res = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));

        if (shouldSucceedOnFirstCancel)
        {
            res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
            res.Value!.DoneActions.Should().Equal(new[] { "push" });
            res.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
            fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeFalse();
        }
        else
        {
            res.Ok.Should().BeFalse();
            (res.StatusCode, res.Error).Should().Be((503, "instance_unavailable"));
            fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeTrue("persistent storage outage must leave claim intact");
            using (var scope = cell.Services.CreateScope())
            {
                var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = atPush.ElsaInstanceId }))!;
                inst.Status.Should().Be(WorkflowStatus.Running, "run must stay untouched when action record cannot be saved");
            }

            // Once storage recovers, retrying /cancel succeeds and preserves the accepted push action!
            Volatile.Write(ref remainingFailures, 0);
            var retry = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
            }, default));
            retry.Ok.Should().BeTrue($"{retry.StatusCode} {retry.Error}");
            retry.Value!.DoneActions.Should().Equal(new[] { "push" });
            retry.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Cancel_after_accepted_action_receipt_preserves_done_actions_for_root_and_child(bool isChild)
    {
        var fence = new InMemoryRunClaimFence();
        var flows = isChild
            ? new[]
            {
                SampleSubFlows.File("outer", Flow("", S("start"), SampleSubFlows.Sub("deliver", "sample-child", SampleSubFlows.Plain), S("after"))),
                SampleSubFlows.File("sample-child", Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"), S("after_child"))),
            }
            : new[]
            {
                SampleSubFlows.File("outer", Flow("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"), S("after"))),
            };
        await using var cell = await BuildCellAsync(CellPool.Desktop, flows, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-cancel-done-{(isChild ? "child" : "root")}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;

        InternalCellDirectiveResponse atPush;
        if (isChild)
        {
            var parentWaiting = await cell.NextAsync(s0, "start", Done());
            var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            atPush = await cell.NextAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
                WorkflowVersion = parentWaiting.WorkflowVersion, PackVersion = parentWaiting.PackVersion,
                Decision = new InternalCellDecision.Execute(childSpawn.Step),
            }, "prep", Done());
        }
        else
        {
            atPush = await cell.NextAsync(s0, "prep", Done());
        }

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

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        var halt = cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
        halt.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.Value.DoneActions.Should().Contain("push");
        halt.Reason.OpenActions.Should().BeNullOrEmpty();

        // Repeat cancel is idempotent and still reports done actions.
        var repeat = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        repeat.Ok.Should().BeTrue($"{repeat.StatusCode} {repeat.Error}");
        repeat.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        repeat.Value.DoneActions.Should().Contain("push");
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeFalse();
    }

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

        // An unreadable stored claim cannot be settled safely, so cancel defers with 503 and preserves the claim and run state.
        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeFalse();
        (cancelled.StatusCode, cancelled.Error).Should().Be((503, "instance_unavailable"));
        fence.HasStoredInput(target.ElsaInstanceId).Should().BeTrue();

        var repeat = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        repeat.Ok.Should().BeFalse();
        (repeat.StatusCode, repeat.Error).Should().Be((503, "instance_unavailable"));
        fence.HasStoredInput(target.ElsaInstanceId).Should().BeTrue();
    }

    [Test]
    public async Task Cancel_interrupted_after_saving_done_action_keeps_record_and_ends_on_repeat()
    {
        var fence = new InMemoryRunClaimFence();
        var failFinishedSaveOnce = false;
        var savedRunningDoneAction = false;
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("pr_step", """ "call": {"type": "git_action", "key": "open_pull_request"} """, "bookkeeping"),
                S("after"))),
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
                        onSave: inst =>
                        {
                            if (inst.Status == WorkflowStatus.Running
                                && DesktopEventLedger.ReadEvents(inst.WorkflowState)
                                    .Any(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done"))
                                savedRunningDoneAction = true;
                            if (failFinishedSaveOnce && inst.Status == WorkflowStatus.Finished)
                            {
                                failFinishedSaveOnce = false;
                                throw new OperationCanceledException("simulated interruption after saving done action before cancel finishes");
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        const string runId = "run-cancel-between-save-and-end";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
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

        // Interrupt cancel AFTER the done action is durably saved and BEFORE the terminal cancel write commits.
        failFinishedSaveOnce = true;
        await FluentActions.Awaiting(() => cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default))).Should().ThrowAsync<OperationCanceledException>();

        savedRunningDoneAction.Should().BeTrue("done action record must be saved before cancel ends the run");
        fence.HasStoredInput(atPush.ElsaInstanceId).Should().BeFalse("stored claim cleared when done action saved");
        (await EventsOfAsync(cell, atPush.ElsaInstanceId))
            .Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done");

        // Repeat cancel finishes ending the run and still reports the done action.
        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        var halt = cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
        halt.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.Value.DoneActions.Should().Equal(new[] { "push" });
        halt.Reason.OpenActions.Should().BeNullOrEmpty();
    }

    // ── Interrupted cancel between action-record save and terminal end save (all endpoints) ──

    [TestCase("active")]
    [TestCase("open")]
    [TestCase("continue")]
    [TestCase("respond_resume")]
    [TestCase("respond_answer")]
    [TestCase("next_step")]
    [TestCase("start")]
    [TestCase("parked_sweep")]
    [TestCase("cancel")]
    public async Task Cancel_between_action_save_and_end_keeps_step_hidden_and_finishes_on_next_call(string endpoint)
    {
        var fence = new InMemoryRunClaimFence();
        var failFinishedSaveOnce = false;
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("pr_step", """ "call": {"type": "git_action", "key": "open_pull_request"} """, "bookkeeping"),
                S("after"))),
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
                        onSave: inst =>
                        {
                            if (failFinishedSaveOnce && inst.Status == WorkflowStatus.Finished)
                            {
                                failFinishedSaveOnce = false;
                                throw new OperationCanceledException("simulated interruption before terminal save");
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-cancel-mid-{endpoint}";
        var startReq = new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        };
        var s0 = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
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

        // First cancel saves the done action record and stops before the terminal Finished save.
        failFinishedSaveOnce = true;
        await FluentActions.Awaiting(() => cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default))).Should().ThrowAsync<OperationCanceledException>();

        // Now call the target endpoint BEFORE repeating /cancel.
        switch (endpoint)
        {
            case "active":
            {
                var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
                active.Ok.Should().BeTrue();
                var listed = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
                listed.Decision.Should().BeNull("a run with cancel in progress must never hand out a step");
                listed.DecisionUnreadable.Should().BeTrue();
                listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);
                break;
            }
            case "open":
            {
                var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
                open.Ok.Should().BeTrue();
                var listed = open.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
                listed.WaitsForPerson.Should().BeFalse();
                listed.WaitKind.Should().BeNull();
                break;
            }
            case "continue":
            {
                var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                    Capabilities = startReq.Capabilities,
                }, default));
                cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                var halt = cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
                halt.Reason.Code.Should().Be(HaltCode.Cancelled);
                halt.Reason.OpenActions.Should().BeNullOrEmpty();
                cont.Value.EndedByCell.Should().BeTrue();
                break;
            }
            case "respond_resume":
            {
                var resp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                    BookmarkToken = atPush.BookmarkToken, ResumeState = ResumeState.Interrupted,
                    Capabilities = startReq.Capabilities,
                }, default));
                resp.Ok.Should().BeTrue($"{resp.StatusCode} {resp.Error}");
                var halt = resp.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
                halt.Reason.Code.Should().Be(HaltCode.Cancelled);
                halt.Reason.OpenActions.Should().BeNullOrEmpty();
                resp.Value.EndedByCell.Should().BeTrue();
                break;
            }
            case "respond_answer":
            {
                var resp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                    BookmarkToken = atPush.BookmarkToken, WaitId = "wait-any", Choice = "approve",
                    Capabilities = startReq.Capabilities,
                }, default));
                resp.Ok.Should().BeTrue($"{resp.StatusCode} {resp.Error}");
                var halt = resp.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
                halt.Reason.Code.Should().Be(HaltCode.Cancelled);
                halt.Reason.OpenActions.Should().BeNullOrEmpty();
                resp.Value.EndedByCell.Should().BeTrue();
                break;
            }
            case "next_step":
            {
                var next = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                    BookmarkToken = atPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                    Capabilities = startReq.Capabilities,
                }, default));
                (next.StatusCode, next.Error).Should().Be((409, "instance_finished"));
                break;
            }
            case "start":
            {
                var replay = await cell.Bridge(b => b.StartAsync(startReq, default));
                replay.Ok.Should().BeTrue($"{replay.StatusCode} {replay.Error}");
                var halt = replay.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
                halt.Reason.Code.Should().Be(HaltCode.Cancelled);
                halt.Reason.OpenActions.Should().BeNullOrEmpty();
                replay.Value.EndedByCell.Should().BeTrue();
                break;
            }
            case "parked_sweep":
            {
                using var scope = cell.Services.CreateScope();
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var closed = await bridge.FinishInterruptedCancelAsync(atPush.ElsaInstanceId, default);
                closed.Should().BeTrue("cancel recovery must finish an interrupted cancel immediately");
                var evs = await EventsOfAsync(cell, atPush.ElsaInstanceId);
                evs.Should().Contain(e => e.Kind == DesktopRunEventKinds.Cancelled);
                evs.Should().NotContain(e => e.Kind == DesktopRunEventKinds.ParkedExpired);
                break;
            }
            case "cancel":
            {
                var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
                }, default));
                cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
                var halt = cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
                halt.Reason.Code.Should().Be(HaltCode.Cancelled);
                cancelled.Value.DoneActions.Should().Equal(new[] { "push" });
                halt.Reason.OpenActions.Should().BeNullOrEmpty();
                break;
            }
        }

        if (endpoint is not ("active" or "open"))
        {
            using var scope = cell.Services.CreateScope();
            var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = atPush.ElsaInstanceId }))!;
            inst.Status.Should().Be(WorkflowStatus.Finished);
            inst.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            (await EventsOfAsync(cell, atPush.ElsaInstanceId))
                .Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done");
        }
    }

    // ── Consistent single-snapshot listings when a claim starts and finishes mid-list ──

    [TestCase(false)]
    [TestCase(true)]
    public async Task Active_and_open_read_consistent_snapshot_when_claim_starts_and_finishes_mid_list(bool childRun)
    {
        var fence = new InMemoryRunClaimFence();
        var advanceMidList = false;
        Func<Task>? midListCallback = null;
        var findCallCount = 0;

        var flows = childRun
            ? new[]
            {
                SampleSubFlows.File("sample-child", Flow("", S("prep"),
                    S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
                SampleSubFlows.File("outer", Flow("", S("start"),
                    SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                    S("after"))),
            }
            : new[]
            {
                SampleSubFlows.File("outer", Flow("", S("prep"),
                    S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                    S("after"))),
            };

        Func<Task>? afterFindCallback = null;
        await using var cell = await BuildCellAsync(CellPool.Desktop, flows, change: services =>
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
                            if (!advanceMidList) return;
                            var call = Interlocked.Increment(ref findCallCount);
                            if (call == 1 && midListCallback is not null)
                                await midListCallback().ConfigureAwait(false);
                        },
                        onAfterFindManyAsync: async () =>
                        {
                            if (!advanceMidList) return;
                            if (findCallCount == 1 && afterFindCallback is not null)
                            {
                                advanceMidList = false;
                                await afterFindCallback().ConfigureAwait(false);
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var runId = $"run-snap-{(childRun ? "child" : "root")}";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList(),
            RunContext = req.RunContext,
        }, default))).Value!;

        InternalCellDirectiveResponse atPush;
        if (childRun)
        {
            var spawned = await cell.NextAsync(s0, "start", Done());
            var childSpawn = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            atPush = await cell.NextAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
                WorkflowVersion = spawned.WorkflowVersion, PackVersion = spawned.PackVersion,
                Decision = new InternalCellDecision.Execute(childSpawn.Step),
            }, "prep", Done());
        }
        else
        {
            atPush = await cell.NextAsync(s0, "prep", Done());
        }

        // Concurrent claim-and-advance during listing:
        // 1) A concurrent caller claims push_step and pauses before saving while /active reads instances.
        // 2) Right after the instance read, the caller finishes saving the next step and clears the claim.
        // The single consistent snapshot must observe either the pending claim (hiding push_step) or the
        // post-advance state, never an executable push_step.
        var claimEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? workerTask = null;

        midListCallback = async () =>
        {
            workerTask = Task.Run(async () =>
            {
                using var scope = cell.Services.CreateScope();
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = async () =>
                {
                    claimEntered.TrySetResult();
                    await releaseWorker.Task.ConfigureAwait(false);
                };
                var res = await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = atPush.ElsaInstanceId,
                    BookmarkToken = atPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                }, default);
                res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
            });
            await claimEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        afterFindCallback = async () =>
        {
            releaseWorker.TrySetResult();
            if (workerTask is not null)
                await workerTask.WaitAsync(TimeSpan.FromSeconds(5));
        };

        advanceMidList = true;
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        releaseWorker.TrySetResult();
        if (workerTask is not null)
            await workerTask.WaitAsync(TimeSpan.FromSeconds(5));
        active.Ok.Should().BeTrue();
        var listed = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
        if (childRun)
        {
            // Once the child's claim began and finished mid-list, the consistent snapshot must NOT
            // expose the finished child push_step (either omitted as finished or hidden as unreadable).
            var childListed = listed.Children?.SingleOrDefault(c => c.ElsaInstanceId == atPush.ElsaInstanceId);
            if (childListed?.Decision is InternalCellDecision.Execute exec)
                exec.Step.StageId.Should().NotBe("push_step");

            // Also verify a steady-state /active call performs only ONE store read (no per-child queries).
            findCallCount = 0;
            advanceMidList = true;
            midListCallback = null;
            afterFindCallback = null;
            var steady = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
            steady.Ok.Should().BeTrue();
            findCallCount.Should().Be(1, "listing must read roots, children, and claims in one snapshot without per-child queries");
        }
        else
        {
            if (listed.Decision is InternalCellDecision.Execute exec)
                exec.Step.StageId.Should().Be("after",
                    "root listing must observe either the hidden claimed step or the post-advance step, never the finished push_step");
            else
                listed.DecisionUnreadable.Should().BeTrue();
        }
    }

    // ── Unified child ownership, engine checks, and newer-engine child cancel refusal ──

    [Test]
    public async Task Child_ownership_and_engine_checks_guard_listings_cancel_and_expired_resume()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-leaf", Flow("", S("leaf_work"))),
            SampleSubFlows.File("sample-child", Flow("", S("prep"),
                SampleSubFlows.Sub("call_leaf", "sample-leaf", SampleSubFlows.Plain),
                S("after_child"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var startCaps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // (a) Unowned child (tenant/seat/parent-property mismatch) must NOT be shown in /active or /continue
        //     and its grandchild must NOT be projected or read.
        var sA = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-child-own-a", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = startCaps, RunContext = req.RunContext,
        }, default))).Value!;
        var spawnedA = await cell.NextAsync(sA, "start", Done());
        var childA = spawnedA.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childAtLeafA = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childA.ElsaInstanceId, BookmarkToken = childA.BookmarkToken,
            WorkflowVersion = spawnedA.WorkflowVersion, PackVersion = spawnedA.PackVersion,
            Decision = new InternalCellDecision.Execute(childA.Step),
        }, "prep", Done());
        var leafA = childAtLeafA.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        // Mismatch childA's stored seat property (while ParentWorkflowInstanceId column still points to parent).
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childA.ElsaInstanceId }))!;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "other-seat";
            await store.SaveAsync(inst);
        }

        var activeA = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        activeA.Ok.Should().BeTrue();
        var listedA = activeA.Value!.Runs.Single(r => r.RunId == "run-child-own-a");
        listedA.Children.Should().BeNullOrEmpty("unowned child must not be shown in /active or have its grandchildren read");
        listedA.ChildStates.Should().BeNullOrEmpty("unowned child must not be listed in ChildStates");

        // Also check expired respond(resume_state) does NOT finish a pending claim on an unowned child.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childA.ElsaInstanceId }))!;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId;
            await store.SaveAsync(inst);
        }
        // Create a pending claim on leafA, then mark leafA as needing a newer engine.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-child-own-a", Caller = req.Caller, ElsaInstanceId = leafA.ElsaInstanceId,
                BookmarkToken = leafA.BookmarkToken, StageId = "leaf_work", StepSeq = 1, Receipt = Done(),
            }, default)).Should().ThrowAsync<OperationCanceledException>();

            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var leafInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = leafA.ElsaInstanceId }))!;
            leafInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] =
                (Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion + 1).ToString();
            await store.SaveAsync(leafInst);
        }

        // (b) Cancel of root when a descendant needs a newer engine: refuses with 409 needs_newer_cell and changes NOTHING!
        var cancelTooOld = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-child-own-a", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelTooOld.StatusCode.Should().Be(409);
        cancelTooOld.Error.Should().Be("needs_newer_cell");
        fence.HasStoredInput(leafA.ElsaInstanceId).Should().BeTrue("refused cancel must leave newer-engine descendant claim untouched");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = spawnedA.ElsaInstanceId }))!.Status.Should().Be(WorkflowStatus.Running);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = childA.ElsaInstanceId }))!.Status.Should().Be(WorkflowStatus.Running);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = leafA.ElsaInstanceId }))!.Status.Should().Be(WorkflowStatus.Running);
        }

        // (c) Expired respond(resume_state) on root when a descendant needs a newer engine: refuses with 409 needs_newer_cell and changes NOTHING!
        var expiredTooOld = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-child-own-a", Caller = req.Caller, ElsaInstanceId = spawnedA.ElsaInstanceId,
            BookmarkToken = spawnedA.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = startCaps,
        }, default));
        expiredTooOld.StatusCode.Should().Be(409);
        expiredTooOld.Error.Should().Be("needs_newer_cell");
        fence.HasStoredInput(leafA.ElsaInstanceId).Should().BeTrue("expired resume must leave newer-engine descendant claim untouched");
    }

    // ── Cancel action recording for multi-call after_calls and coded git-commit-push ──

    [Test]
    public async Task Cancel_records_definite_outcomes_from_after_calls_and_coded_git_flow()
    {
        // (a) Catalog stage with after_calls = [commit, push]: both done -> DoneActions=["commit","push"], OpenActions empty.
        var fence1 = new InMemoryRunClaimFence();
        await using (var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("after-calls-flow", Flow("",
                S("work_deliver", """ "after": [{"type": "git_action", "key": "commit"}, {"type": "git_action", "key": "push"}] """),
                S("after"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence1)))
        {
            var req = StartRequest("after-calls-flow", CellPool.Desktop);
            var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

            // Subcase a1: both calls done.
            var s1 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-after-both-done", Caller = req.Caller, WorkflowId = "after-calls-flow", Issue = req.Issue,
                ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
            }, default))).Value!;
            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-after-both-done", Caller = req.Caller, ElsaInstanceId = s1.ElsaInstanceId,
                    BookmarkToken = s1.BookmarkToken, StageId = "work_deliver", StepSeq = 1,
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        ExecutedRole = BrainRole.Developer,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                        Calls = new()
                        {
                            new StepReceiptCall { Id = "call-0", Status = "done" },
                            new StepReceiptCall { Id = "call-1", Status = "done" },
                        },
                    },
                    Capabilities = caps,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }

            var c1 = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = "run-after-both-done", Caller = req.Caller, ElsaInstanceId = null,
            }, default));
            c1.Ok.Should().BeTrue($"{c1.StatusCode} {c1.Error}");
            c1.Value!.DoneActions.Should().Equal(new[] { "commit", "push" });
            c1.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();

            // Subcase a2: call-0 done, call-1 unknown -> DoneActions=["commit"], OpenActions=["push"].
            var s2 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-after-partial", Caller = req.Caller, WorkflowId = "after-calls-flow", Issue = req.Issue,
                ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
            }, default))).Value!;
            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-after-partial", Caller = req.Caller, ElsaInstanceId = s2.ElsaInstanceId,
                    BookmarkToken = s2.BookmarkToken, StageId = "work_deliver", StepSeq = 1,
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Failed,
                        Calls = new()
                        {
                            new StepReceiptCall { Id = "call-0", Status = "done" },
                            new StepReceiptCall { Id = "call-1", Status = "unknown" },
                        },
                    },
                    Capabilities = caps,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }

            // Settling the accepted Failed receipt completes the flow's failure route (Escalate) while preserving DoneActions=["commit"].
            var c2 = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = "run-after-partial", Caller = req.Caller, ElsaInstanceId = null,
            }, default));
            c2.Ok.Should().BeTrue($"{c2.StatusCode} {c2.Error}");
            c2.Value!.DoneActions.Should().Equal(new[] { "commit" });
            c2.Value.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        }

        // (b) Coded git-commit-push at push step: accepted "pushed" receipt -> cancel reports DoneActions=["git-commit-push.push"] and OpenActions empty!
        var fence2 = new InMemoryRunClaimFence();
        await using var sp = await BuildCodedCellAsync(services => services.AddSingleton<IRunClaimFence>(fence2));
        var caller = Caller(CellPool.Saas);
        const string gitRunId = "run-git-push-cancel";
        InternalCellDirectiveResponse atGitPush;
        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            atGitPush = (await bridge.StartAsync(new InternalCellStartRequest
            {
                RunId = gitRunId, Caller = caller, WorkflowId = RepoGitPolicy.GitCommitPushId,
                Trigger = RepoGitPolicy.AgentPushTrigger,
                Issue = new IssueContext { Title = "Push", Summary = string.Empty, Labels = new(), Language = "csharp" },
                ProtocolVersion = "v2",
            }, default)).Value!;
            atGitPush.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(RepoGitPolicy.Push);
        }

        using (var scope = sp.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = gitRunId, Caller = caller, ElsaInstanceId = atGitPush.ElsaInstanceId,
                BookmarkToken = atGitPush.BookmarkToken, StageId = RepoGitPolicy.Push, StepSeq = 1,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "pushed", ActionOutcome = ActionOutcome.Done },
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        using (var scope = sp.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var cancelled = await bridge.CancelAsync(new InternalCellCancelRequest
            {
                RunId = gitRunId, Caller = caller, ElsaInstanceId = null,
            }, default);
            cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
            cancelled.Value!.DoneActions.Should().Equal(new[] { "git-commit-push.push" });
            // Settling the accepted final "pushed" receipt completes git-commit-push cleanly.
            cancelled.Value.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        }
    }

    // ── /open paging keeps a pending child question's sort time stable across pages ──

    [Test]
    public async Task Open_paging_keeps_pending_child_question_sort_time_across_pages()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-child", Flow("", S("prep"), Gate("ask", """ "timeout": "none" """), S("after_child"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
            SampleSubFlows.File("simple", Flow("", S("step"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // Start a parent run whose root UpdatedAt is T0, and whose child question UpdatedAt is T2 (T0 < T1 < T2).
        var rootStart = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-open-target", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWaiting = await cell.NextAsync(rootStart, "start", Done());
        var childSpawn = rootWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childId = childSpawn.ElsaInstanceId;
        var childCont = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
            WorkflowVersion = rootWaiting.WorkflowVersion, PackVersion = rootWaiting.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawn.Step),
        }, "prep", Done());
        var wait = childCont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Create a page-1 anchor run at T1 (between root T0 and child question T2).
        var anchorStart = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-open-page1", Caller = req.Caller, WorkflowId = "simple", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;

        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(5);
        var t2 = t0.AddMinutes(10);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWaiting.ElsaInstanceId }))!;
            rInst.UpdatedAt = t0;
            await store.SaveAsync(rInst);

            var aInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = anchorStart.ElsaInstanceId }))!;
            aInst.UpdatedAt = t1;
            await store.SaveAsync(aInst);

            var cInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
            cInst.UpdatedAt = t2;
            await store.SaveAsync(cInst);
        }

        // Page 1 sees anchor at T1 before target at T2.
        var page1 = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
        page1.Ok.Should().BeTrue();
        page1.Value!.Runs.Select(r => r.RunId).Should().Equal(new[] { "run-open-page1", "run-open-target" });
        var cursor = new OpenRunsAfter { WaitingSinceMs = page1.Value.Runs[0].WaitingSinceMs, RunId = page1.Value.Runs[0].RunId };
        page1.Value.Runs[1].WaitingSinceMs.Should().Be(t2.ToUnixTimeMilliseconds());

        // Between page 1 and page 2, the child question's answer is accepted (pending claim before save).
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-open-target", Caller = req.Caller, ElsaInstanceId = childId,
                BookmarkToken = childCont.BookmarkToken, WaitId = wait.WaitId, Choice = wait.Options[0].Id,
                AnsweredBy = AnsweredBy.User, Capabilities = caps, ApprovalChanges = true,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // Page 2 with page 1's cursor must STILL return run-open-target at T2 (never slipping behind cursor to T0),
        // with question details hidden while the answer claim is pending!
        var page2 = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = req.Caller, After = cursor,
        }, default));
        page2.Ok.Should().BeTrue();
        var listed = page2.Value!.Runs.Should().ContainSingle(r => r.RunId == "run-open-target",
            "pending child question must keep its sort time so the run never slips behind the page cursor").Subject;
        listed.WaitingSinceMs.Should().Be(t2.ToUnixTimeMilliseconds());
        listed.WaitsForPerson.Should().BeFalse();
        listed.WaitId.Should().BeNull();
    }

    // ── A. Unified root cancel mark: 3-level tree with finished leaf, half-cancelled, direct child, sweep, erasure ──

    [Test]
    public async Task Cancel_three_level_tree_with_finished_newer_engine_leaf_locks_once_and_finishes_cleanly()
    {
        var fence = new InMemoryRunClaimFence();
        var activeLocks = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var doubleLockDetected = false;
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-leaf", Flow("", S("leaf_work"))),
            SampleSubFlows.File("sample-mid", Flow("", S("m1"),
                SampleSubFlows.Sub("call_leaf", "sample-leaf", SampleSubFlows.Plain),
                S("m_push", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("m2"))),
            SampleSubFlows.File("root-flow", Flow("", S("r1"),
                SampleSubFlows.Sub("call_mid", "sample-mid", SampleSubFlows.Plain),
                S("r2"))),
        }, change: services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<Medallion.Threading.IDistributedLockProvider>(
                new NonReentrantTrackingLockProvider(activeLocks, () => doubleLockDetected = true));
        });

        var req = StartRequest("root-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        const string runId = "run-cancel-3lvl-finleaf";
        var r0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "root-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(r0, "r1", Done());
        var midSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var midWait = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = midSpawn.ElsaInstanceId, BookmarkToken = midSpawn.BookmarkToken,
            WorkflowVersion = rootWait.WorkflowVersion, PackVersion = rootWait.PackVersion,
            Decision = new InternalCellDecision.Execute(midSpawn.Step),
        }, "m1", Done());
        var leafSpawn = midWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var leafDone = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = leafSpawn.ElsaInstanceId, BookmarkToken = leafSpawn.BookmarkToken,
            WorkflowVersion = midWait.WorkflowVersion, PackVersion = midWait.PackVersion,
            Decision = new InternalCellDecision.Execute(leafSpawn.Step),
        }, "leaf_work", Done());
        leafDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Mark the ALREADY-FINISHED leaf as needing a newer engine: cancel MUST skip finished descendants!
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var leafInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = leafSpawn.ElsaInstanceId }))!;
            leafInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] =
                (Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion + 1).ToString();
            await store.SaveAsync(leafInst);
        }

        // Advance mid to m_push, then interrupt after claiming push=done.
        var midAtPush = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = midWait.ElsaInstanceId,
            BookmarkToken = midWait.BookmarkToken, StageId = "call_leaf", StepSeq = 2,
            Receipt = Done(),
            Children = new() { new InternalChildResult { ElsaInstanceId = leafSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
            Capabilities = caps,
        }, default))).Value!;

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = req.Caller, ElsaInstanceId = midAtPush.ElsaInstanceId,
                BookmarkToken = midAtPush.BookmarkToken, StageId = "m_push", StepSeq = 3,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                Capabilities = caps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // Cancel root: must skip the finished newer-engine leaf, take every lock at most once, preserve push=done!
        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        doubleLockDetected.Should().BeFalse("cancel must never acquire the same instance lock twice");
        cancelled.Value!.DoneActions.Should().Equal(new[] { "push" });
        cancelled.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
    }

    [Test]
    public async Task Cancel_half_cancelled_direct_child_sweep_selection_and_erasure()
    {
        var fence = new InMemoryRunClaimFence();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-child", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
        }, clock: clock, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // (1) Half-cancelled run (Finished/Cancelled in Elsa without terminal directive) is treated as
        //     cancel-not-finished-yet BEFORE finished early returns, and listed in /active without a step.
        var sHalf = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-half-cancelled", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = sHalf.ElsaInstanceId }))!;
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            await store.SaveAsync(inst);
        }

        var activeHalf = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        activeHalf.Ok.Should().BeTrue();
        var listedHalf = activeHalf.Value!.Runs.Should().ContainSingle(r => r.RunId == "run-half-cancelled",
            "half-cancelled run without terminal record must still be listed without a step").Subject;
        listedHalf.Decision.Should().BeNull();
        listedHalf.DecisionUnreadable.Should().BeTrue();

        var contHalf = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-half-cancelled", Caller = req.Caller, ElsaInstanceId = sHalf.ElsaInstanceId, Capabilities = caps,
        }, default));
        contHalf.Ok.Should().BeTrue($"{contHalf.StatusCode} {contHalf.Error}");
        contHalf.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        // (2) Root has cancel requested -> direct child call hides step with retryable 503 (never takes parent lock),
        //     AND BrainCellParkedRunService.SweepOnceAsync picks up the fresh run through its own selection!
        var sTree = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-sweep-cancel", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(sTree, "start", Done());
        var childSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        // Simulate cancel requested on root (first durable write before children/root finished).
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWait.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties["Tamma:BrainCell:CancelRequested"] = "cancelled";
            await store.SaveAsync(rInst);
        }

        // Direct call to child must not hand out a step; it finishes cancellation through the marked root.
        var directChildCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-sweep-cancel", Caller = req.Caller, ElsaInstanceId = childSpawn.ElsaInstanceId, Capabilities = caps,
        }, default));
        directChildCont.Ok.Should().BeTrue($"{directChildCont.StatusCode} {directChildCont.Error}");
        directChildCont.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code.Should().Be(HaltCode.Cancelled);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWait.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = childSpawn.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        }

        // Parked-run sweep selects a FRESH marked run (UpdatedAt == now, NOT 24h old!) through SweepOnceAsync and finishes it.
        var sSweep = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-sweep-fresh", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootSweep = await cell.NextAsync(sSweep, "start", Done());
        var childSweep = rootSweep.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootSweep.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties["Tamma:BrainCell:CancelRequested"] = "cancelled";
            await store.SaveAsync(rInst);
        }

        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        var swept = await sweep.SweepOnceAsync(default);
        swept.Should().BeGreaterOrEqualTo(1, "parked-run sweep must select and finish runs with cancel requested");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = rootSweep.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = childSweep.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        }

        // (3) Seat erasure deletes a cancel-requested run directly without finishing cancel first.
        var sErase = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-erase-wins", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = sErase.ElsaInstanceId }))!;
            inst.WorkflowState.Properties["Tamma:BrainCell:CancelRequested"] = "cancelled";
            await store.SaveAsync(inst);
        }
        using (var scope = cell.Services.CreateScope())
        {
            var eraser = ActivatorUtilities.CreateInstance<BrainCellSeatEraser>(scope.ServiceProvider);
            var erased = await eraser.EraseAsync(req.Caller, default);
            erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
            erased.Value!.Deleted.Should().BeGreaterOrEqualTo(1);
        }
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = sErase.ElsaInstanceId })).Should().BeNull();
        }
    }

    // ── B. Lists: unreadable/mismatched-id rows never silently dropped, unready fence returns 503 ──

    [Test]
    public async Task Lists_handle_unreadable_rows_id_mismatch_and_unready_fence()
    {
        var fence = new ToggleReadyClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("simple", Flow("", S("step"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("simple", CellPool.Desktop);
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-list-id-mismatch", Caller = req.Caller, WorkflowId = "simple", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities, RunContext = req.RunContext,
        }, default))).Value!;

        // Corrupt state.Id so it differs from the database row Id: counts as unreadable -> more=true + counter incremented!
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = s0.ElsaInstanceId }))!;
            inst.WorkflowState.Id = "different-state-id";
            await store.SaveAsync(inst);
        }

        var countBefore = BrainCellListDiagnostics.UnreadableRowCount;
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        active.Ok.Should().BeTrue();
        active.Value!.More.Should().BeTrue("a row whose WorkflowState.Id differs from the database row id must set more=true");
        BrainCellListDiagnostics.UnreadableRowCount.Should().BeGreaterThan(countBefore);

        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
        open.Ok.Should().BeTrue();
        open.Value!.More.Should().BeTrue("an unreadable row must also mark /open incomplete");

        // Another tenant also sees more=true because ownership is never trusted from an unreadable/mismatched payload.
        var otherCaller = new InternalCaller { TenantId = "tenant-other", SeatId = "seat-other", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        var countBeforeOther = BrainCellListDiagnostics.UnreadableRowCount;
        var activeOther = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default));
        activeOther.Ok.Should().BeTrue();
        activeOther.Value!.More.Should().BeTrue("an unreadable row without independent owner metadata must mark list incomplete");
        BrainCellListDiagnostics.UnreadableRowCount.Should().Be(countBeforeOther + 1);

        // Unready claim fence -> retryable 503 without running schema work.
        fence.Ready = false;
        var activeUnready = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        activeUnready.StatusCode.Should().Be(503);
        var openUnready = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
        openUnready.StatusCode.Should().Be(503);
    }

    // ── C. Parent /continue reads child state and claim from ONE snapshot AFTER last reconcile ──

    [Test]
    public async Task Parent_continue_reads_child_state_and_claim_from_one_post_reconcile_snapshot()
    {
        var fence = new InMemoryRunClaimFence();
        var claimChildOnRead = false;
        var childFindCalls = 0;
        Func<Task>? claimChildAction = null;

        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-child", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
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
                            if (!claimChildOnRead) return;
                            // Fire AFTER the reconcile pre-load/claim check, right as the child state is loaded.
                            if (Interlocked.Increment(ref childFindCalls) == 2)
                            {
                                claimChildOnRead = false;
                                if (claimChildAction is not null)
                                    await claimChildAction().ConfigureAwait(false);
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        const string runId = "run-parent-post-reconcile";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var parentWait = await cell.NextAsync(s0, "start", Done());
        var childSpawn = parentWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childAtPush = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawn.ElsaInstanceId, BookmarkToken = childSpawn.BookmarkToken,
            WorkflowVersion = parentWait.WorkflowVersion, PackVersion = parentWait.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawn.Step),
        }, "prep", Done());

        // When parent /continue reaches the child read after its last claim check, accept the child's push receipt
        // (committing a durable claim before save). The post-reconcile snapshot must see the pending claim and
        // NEVER hand out push_step in SpawnSubWorkflows.Body.Children!
        claimChildAction = async () =>
        {
            using var scope = cell.Services.CreateScope();
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("claim committed before save");
            try
            {
                await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = req.Caller, ElsaInstanceId = childAtPush.ElsaInstanceId,
                    BookmarkToken = childAtPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                    Capabilities = caps,
                }, default);
            }
            catch (OperationCanceledException) { }
        };

        claimChildOnRead = true;
        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = parentWait.ElsaInstanceId, Capabilities = caps,
        }, default));
        cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
        var body = cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().BeEmpty("child with a claim accepted after reconcile must be shown as pending, never as an executable step");
        body.ChildStates.Should().ContainSingle(s => s.ChildRunId == childAtPush.ElsaInstanceId && s.State == ChildRunState.Running);
    }

    // ── D. Child ownership across all tree walks + never delete existing child with unreadable directive ──

    [Test]
    public async Task Child_ownership_guards_all_tree_walks_and_never_deletes_unreadable_child()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-leaf", Flow("", S("l1"), Gate("leaf_ask", """ "timeout": "none" """), S("l2"))),
            SampleSubFlows.File("sample-mid", Flow("", S("m1"),
                SampleSubFlows.Sub("call_leaf", "sample-leaf", SampleSubFlows.Plain),
                S("m2"))),
            SampleSubFlows.File("root-flow", Flow("", S("r1"),
                SampleSubFlows.Sub("call_mid", "sample-mid", SampleSubFlows.Plain),
                S("r2"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("root-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        const string runId = "run-child-d-checks";
        var r0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "root-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(r0, "r1", Done());
        var midSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var midWait = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = midSpawn.ElsaInstanceId, BookmarkToken = midSpawn.BookmarkToken,
            WorkflowVersion = rootWait.WorkflowVersion, PackVersion = rootWait.PackVersion,
            Decision = new InternalCellDecision.Execute(midSpawn.Step),
        }, "m1", Done());
        var leafSpawn = midWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var leafAtAsk = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = leafSpawn.ElsaInstanceId, BookmarkToken = leafSpawn.BookmarkToken,
            WorkflowVersion = midWait.WorkflowVersion, PackVersion = midWait.PackVersion,
            Decision = new InternalCellDecision.Execute(leafSpawn.Step),
        }, "l1", Done());
        leafAtAsk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // (1) An intermediate ancestor (mid) requiring a newer engine hides leaf's question in /open.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var midInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = midWait.ElsaInstanceId }))!;
            midInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] =
                (Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion + 1).ToString();
            await store.SaveAsync(midInst);
        }
        var openHidden = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
        openHidden.Ok.Should().BeTrue();
        var openRow = openHidden.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
        openRow.WaitsForPerson.Should().BeFalse("a newer-engine ancestor on the way up must hide the descendant question in /open");
        openRow.WaitId.Should().BeNull();

        // (2) ActiveRunDto.ChildInstanceIds must not include an unowned child id.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var midInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = midWait.ElsaInstanceId }))!;
            midInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] =
                Tamma.ElsaServer.BrainFlows.BrainEngine.ApiVersion.ToString();
            midInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "other-seat";
            await store.SaveAsync(midInst);
        }
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        active.Ok.Should().BeTrue();
        var listed = active.Value!.Runs.Single(r => r.RunId == runId);
        listed.ChildInstanceIds.Should().BeNullOrEmpty("unowned child id must not be exposed in ChildInstanceIds");

        // (3) StartSubFlowAsync must NEVER delete an existing child whose directive property is unreadable/corrupt.
        string expectedSpawnChildId;
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWait.ElsaInstanceId }))!;
            var midInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = midWait.ElsaInstanceId }))!;
            var curDir = DesktopStepMailbox.Read(rInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;

            // Compute the exact deterministic SubFlowChildId for curDir.BookmarkId and store an owned child
            // row with a corrupt directive at that id so SpawnSubFlowAsync encounters it directly.
            expectedSpawnChildId = $"{SeatErasureKeys.BrainInstanceIdPrefix}{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{rootWait.ElsaInstanceId}:{curDir.BookmarkId}")))[..32].ToLowerInvariant()}";
            var corruptChild = new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = expectedSpawnChildId,
                DefinitionId = midInst.DefinitionId,
                DefinitionVersionId = midInst.DefinitionVersionId,
                Version = midInst.Version,
                ParentWorkflowInstanceId = rootWait.ElsaInstanceId,
                CorrelationId = midInst.CorrelationId,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
                CreatedAt = midInst.CreatedAt,
                UpdatedAt = midInst.UpdatedAt,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = expectedSpawnChildId,
                    DefinitionId = midInst.DefinitionId,
                    DefinitionVersionId = midInst.DefinitionVersionId,
                    DefinitionVersion = midInst.Version,
                    CorrelationId = midInst.CorrelationId,
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    Properties = new Dictionary<string, object>(midInst.WorkflowState.Properties, StringComparer.Ordinal)
                    {
                        [ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId,
                        [DesktopStepMailbox.DirectiveProperty] = "{corrupt-directive",
                    },
                },
            };
            await store.SaveAsync(corruptChild);

            rInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.SpawnRequest,
                StageId = curDir.StageId,
                BookmarkId = curDir.BookmarkId,
                SubFlow = true,
                AwaitAll = true,
                ChildRequests = curDir.ChildRequests,
                ChildInstanceIds = curDir.ChildInstanceIds,
            });
            await store.SaveAsync(rInst);
        }

        var spawnRetry = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = rootWait.ElsaInstanceId, Capabilities = caps,
        }, default));
        spawnRetry.Ok.Should().BeFalse("unreadable existing child must return a retryable error");
        spawnRetry.StatusCode.Should().Be(503);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = expectedSpawnChildId }))
                .Should().NotBeNull("existing child with unreadable directive must NEVER be deleted");
        }
    }

    // ── E. Actions: per-occurrence closing, no top-level outcome with after_calls, shared by completion & cancel ──

    [Test]
    public async Task Action_attribution_is_per_occurrence_ignores_top_level_on_after_calls_and_shared_by_completion_and_cancel()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("dup-after-flow", Flow("",
                S("work_dup", """ "after": [{"type": "git_action", "key": "push"}, {"type": "git_action", "key": "push"}] """),
                S("after"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("dup-after-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // (1) Two calls with the same action ("push"): call-0 done, call-1 unknown -> push MUST stay in OpenActions!
        var s1 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-dup-push-partial", Caller = req.Caller, WorkflowId = "dup-after-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-dup-push-partial", Caller = req.Caller, ElsaInstanceId = s1.ElsaInstanceId,
                BookmarkToken = s1.BookmarkToken, StageId = "work_dup", StepSeq = 1,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ActionOutcome = ActionOutcome.Done, // top-level must NOT count when after_calls is declared!
                    Calls = new()
                    {
                        new StepReceiptCall { Id = "call-0", Status = "done" },
                        new StepReceiptCall { Id = "call-1", Status = "unknown" },
                    },
                },
                Capabilities = caps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // Settling the accepted Failed receipt records call-0=done and call-1=unknown (ignoring top-level ActionOutcome.Done)
        // and finishes the flow's failure route as Escalate.
        var c1 = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-dup-push-partial", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        c1.Ok.Should().BeTrue($"{c1.StatusCode} {c1.Error}");
        c1.Value!.DoneActions.Should().Equal(new[] { "push" });
        c1.Value.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        (await EventsOfAsync(cell, s1.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"push", (string?)"done") });

        // (2) With after_calls declared and NO calls in receipt: top-level action_outcome MUST NOT record anything!
        var s2 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-after-no-calls", Caller = req.Caller, WorkflowId = "dup-after-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-after-no-calls", Caller = req.Caller, ElsaInstanceId = s2.ElsaInstanceId,
                BookmarkToken = s2.BookmarkToken, StageId = "work_dup", StepSeq = 1,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ExecutedRole = BrainRole.Developer,
                    ActionOutcome = ActionOutcome.Done,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                },
                Capabilities = caps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
        var c2 = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-after-no-calls", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        c2.Ok.Should().BeTrue($"{c2.StatusCode} {c2.Error}");
        c2.Value!.DoneActions.Should().BeNull("top-level action_outcome must not count when after_calls is declared");
        c2.Value.Decision.Should().BeOfType<InternalCellDecision.Escalate>();

        // (2b) Cancelling while work_dup is handed out with no receipt still reports push in OpenActions.
        var s2b = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-after-unreported", Caller = req.Caller, WorkflowId = "dup-after-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var c2b = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-after-unreported", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        c2b.Ok.Should().BeTrue($"{c2b.StatusCode} {c2b.Error}");
        c2b.Value!.DoneActions.Should().BeNull();
        c2b.Value.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().Equal(new[] { "push" });

        // (3) Normal completion records the exact same per-call outcomes via the shared function.
        var s3 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-after-normal-complete", Caller = req.Caller, WorkflowId = "dup-after-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var next3 = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-after-normal-complete", Caller = req.Caller, ElsaInstanceId = s3.ElsaInstanceId,
            BookmarkToken = s3.BookmarkToken, StageId = "work_dup", StepSeq = 1,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                Calls = new()
                {
                    new StepReceiptCall { Id = "call-0", Status = "done" },
                    new StepReceiptCall { Id = "call-1", Status = "done" },
                },
            },
            Capabilities = caps,
        }, default));
        next3.Ok.Should().BeTrue($"{next3.StatusCode} {next3.Error}");
        (await EventsOfAsync(cell, s3.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"push", (string?)"done"), ((string?)"push", (string?)"done") });
    }

    // ── Guarded stored-claim entry across nested continue and parent-link mismatch ──

    [Test]
    public async Task Stored_claim_guard_blocks_nested_continue_and_mismatched_parent_link()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-leaf", Flow("", S("l1"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("l_after"))),
            SampleSubFlows.File("sample-mid", Flow("", S("m1"),
                SampleSubFlows.Sub("call_leaf", "sample-leaf", SampleSubFlows.Plain),
                S("m2"))),
            SampleSubFlows.File("root-flow", Flow("", S("r1"),
                SampleSubFlows.Sub("call_mid", "sample-mid", SampleSubFlows.Plain),
                S("r2"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("root-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // (a) Nested continue: leaf has a pending claim, mid is marked CancelRequested -> root /continue
        //     must NOT execute leaf's stored claim to advance leaf to l_after; mid's cancel ends leaf as parent_cancelled.
        const string runA = "run-claim-nested";
        var r0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runA, Caller = req.Caller, WorkflowId = "root-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(r0, "r1", Done());
        var midSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var midWait = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = midSpawn.ElsaInstanceId, BookmarkToken = midSpawn.BookmarkToken,
            WorkflowVersion = rootWait.WorkflowVersion, PackVersion = rootWait.PackVersion,
            Decision = new InternalCellDecision.Execute(midSpawn.Step),
        }, "m1", Done());
        var leafSpawn = midWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var leafAtPush = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = leafSpawn.ElsaInstanceId, BookmarkToken = leafSpawn.BookmarkToken,
            WorkflowVersion = midWait.WorkflowVersion, PackVersion = midWait.PackVersion,
            Decision = new InternalCellDecision.Execute(leafSpawn.Step),
        }, "l1", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after leaf claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runA, Caller = req.Caller, ElsaInstanceId = leafAtPush.ElsaInstanceId,
                BookmarkToken = leafAtPush.BookmarkToken, StageId = "push_step", StepSeq = 2,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
                Capabilities = caps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();

            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var midInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = midWait.ElsaInstanceId }))!;
            midInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(midInst);
        }

        var rootCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runA, Caller = req.Caller, ElsaInstanceId = rootWait.ElsaInstanceId, Capabilities = caps,
        }, default));
        rootCont.Ok.Should().BeTrue($"{rootCont.StatusCode} {rootCont.Error}");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var leafInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = leafAtPush.ElsaInstanceId }))!;
            leafInst.SubStatus.Should().Be(WorkflowSubStatus.Cancelled,
                "leaf under a marked mid must end cancelled rather than advancing to l_after");
            var leafEvents = DesktopEventLedger.ReadEvents(leafInst.WorkflowState);
            leafEvents.Should().NotContain(e => e.Kind == DesktopRunEventKinds.StageChanged && e.ToStage == "l_after");
            leafEvents.Should().Contain(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done");
        }

        // (b) Parent column vs stored parent property mismatch on a child with a pending claim -> unresolved,
        //     must NOT execute stored claim and must return retryable 503 instance_unavailable.
        const string runB = "run-claim-mismatch";
        var rB0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runB, Caller = req.Caller, WorkflowId = "root-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWaitB = await cell.NextAsync(rB0, "r1", Done());
        var midSpawnB = rootWaitB.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after mid claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runB, Caller = req.Caller, ElsaInstanceId = midSpawnB.ElsaInstanceId,
                BookmarkToken = midSpawnB.BookmarkToken, StageId = "m1", StepSeq = 1,
                Receipt = Done(), Capabilities = caps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();

            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var midInstB = (await store.FindAsync(new WorkflowInstanceFilter { Id = midSpawnB.ElsaInstanceId }))!;
            midInstB.ParentWorkflowInstanceId = "other-parent-id";
            await store.SaveAsync(midInstB);
        }

        var contMismatch = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runB, Caller = req.Caller, ElsaInstanceId = midSpawnB.ElsaInstanceId, Capabilities = caps,
        }, default));
        contMismatch.StatusCode.Should().Be(503, "mismatched parent column vs property must count as unresolved and not execute stored claim");
        fence.HasStoredInput(midSpawnB.ElsaInstanceId).Should().BeTrue("unresolved ancestry must leave stored claim unexecuted");
    }

    // ── Half-cancelled child and explicit child /cancel finish through highest marked ancestor ──

    [Test]
    public async Task Child_cancel_and_half_cancelled_child_finish_through_marked_root_preserving_open_actions()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-child", Flow("", S("prep"),
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // (a) Half-cancelled child under a marked root: direct /continue on child must finish through root
        //     so child ends parent_cancelled and root's open actions include "push".
        var rA = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-half-child-root", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWaitA = await cell.NextAsync(rA, "start", Done());
        var childSpawnA = rootWaitA.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childAtPushA = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawnA.ElsaInstanceId, BookmarkToken = childSpawnA.BookmarkToken,
            WorkflowVersion = rootWaitA.WorkflowVersion, PackVersion = rootWaitA.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawnA.Step),
        }, "prep", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWaitA.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(rInst);

            var cInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childAtPushA.ElsaInstanceId }))!;
            cInst.Status = WorkflowStatus.Finished;
            cInst.SubStatus = WorkflowSubStatus.Cancelled;
            cInst.WorkflowState.Status = WorkflowStatus.Finished;
            cInst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            await store.SaveAsync(cInst);
        }

        var directCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-half-child-root", Caller = req.Caller, ElsaInstanceId = childAtPushA.ElsaInstanceId, Capabilities = caps,
        }, default));
        directCont.Ok.Should().BeTrue($"{directCont.StatusCode} {directCont.Error}");
        directCont.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var rootCancelA = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-half-child-root", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        rootCancelA.Ok.Should().BeTrue();
        rootCancelA.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal(new[] { "push" },
                "child ended through marked root must carry parent_cancelled so root includes its open push action");
        (await EventsOfAsync(cell, childAtPushA.ElsaInstanceId))
            .Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "parent_cancelled");

        // (b) Explicit /cancel on child while root is marked: ends child as parent_cancelled through root.
        var rB = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-direct-child-cancel", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWaitB = await cell.NextAsync(rB, "start", Done());
        var childSpawnB = rootWaitB.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var childAtPushB = await cell.NextAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = childSpawnB.ElsaInstanceId, BookmarkToken = childSpawnB.BookmarkToken,
            WorkflowVersion = rootWaitB.WorkflowVersion, PackVersion = rootWaitB.PackVersion,
            Decision = new InternalCellDecision.Execute(childSpawnB.Step),
        }, "prep", Done());

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWaitB.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(rInst);
        }

        var childCancel = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-direct-child-cancel", Caller = req.Caller, ElsaInstanceId = childAtPushB.ElsaInstanceId,
        }, default));
        childCancel.Ok.Should().BeTrue($"{childCancel.StatusCode} {childCancel.Error}");
        (await EventsOfAsync(cell, childAtPushB.ElsaInstanceId))
            .Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "parent_cancelled");
        var rootCancelB = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-direct-child-cancel", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        rootCancelB.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal(new[] { "push" });
    }

    // ── Cancel recovery sweep rotates past waiting runs, recovers direct child, isolates bad rows ──

    [Test]
    public async Task Cancel_recovery_sweep_rotates_past_waiting_runs_recovers_direct_child_and_isolates_bad_rows()
    {
        var fence = new InMemoryRunClaimFence();
        var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        string? poisonId = null;

        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("wait-flow", Flow("", Gate("ask", """ "timeout": "none" """), S("done_step"))),
            SampleSubFlows.File("sample-child", Flow("", S("c1"), Gate("child_ask", """ "timeout": "none" """))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
        }, change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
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
                        onFindManyWithFilter: filter =>
                        {
                            if (poisonId is not null
                                && (filter.Id == poisonId || (filter.Ids is not null && filter.Ids.Contains(poisonId))))
                                throw new IOException("simulated unreadable row");
                            return Task.CompletedTask;
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("wait-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();

        // 3 older waiting runs ahead of a newer marked run, plus 1 poison unreadable row.
        var waiters = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var w = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = $"run-sweep-wait-{i}", Caller = req.Caller, WorkflowId = "wait-flow", Issue = req.Issue,
                ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
            }, default))).Value!;
            waiters.Add(w.ElsaInstanceId);
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        poisonId = waiters[1];

        var markedLater = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-sweep-marked", Caller = req.Caller, WorkflowId = "wait-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));

        // Directly-marked child (root NOT marked).
        var parentRun = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-sweep-direct-child", Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var parentWait = await cell.NextAsync(parentRun, "start", Done());
        var directChild = parentWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var m = (await store.FindAsync(new WorkflowInstanceFilter { Id = markedLater.ElsaInstanceId }))!;
            m.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(m);

            var c = (await store.FindAsync(new WorkflowInstanceFilter { Id = directChild.ElsaInstanceId }))!;
            c.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(c);
        }

        // Tiny scan window (PageSize=2, MaxScannedPerSweep=2): rotating cursor must reach past the older waiting runs
        // and the unreadable poison row to finish BOTH markedLater AND directChild!
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            PageSize = 2,
            MaxScannedPerSweep = 2,
        };

        var totalClosed = 0;
        for (var round = 0; round < 6; round++)
            totalClosed += await sweep.SweepOnceAsync(default);

        totalClosed.Should().BeGreaterOrEqualTo(2, "rotating sweep must recover both the marked run behind waiting runs and the directly-marked child");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = markedLater.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = directChild.ElsaInstanceId }))!.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            (await store.FindAsync(new WorkflowInstanceFilter { Id = parentWait.ElsaInstanceId }))!.Status.Should().Be(WorkflowStatus.Running);
        }
    }

    // ── Retention protects unfinished cancels, counts from ending, locks parent before child ──

    [Test]
    public async Task Retention_protects_unfinished_cancel_counts_from_ending_and_locks_parent_before_child()
    {
        var fence = new InMemoryRunClaimFence();
        var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var acquiredLocks = new List<string>();
        var recordingLocks = new RecordingDistributedLockProvider(acquiredLocks);

        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("wait-flow", Flow("", Gate("ask", """ "timeout": "none" """), S("done_step"))),
        }, change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<Medallion.Threading.IDistributedLockProvider>(recordingLocks);
        });

        var req = StartRequest("wait-flow", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-ret-old-wait", Caller = req.Caller, WorkflowId = "wait-flow", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;

        // Age the run 8 days (past RunMaxAgeHours) while it waits for a person, then write PropCancelRequested.
        clock.Advance(TimeSpan.FromDays(8));
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = s0.ElsaInstanceId }))!;
            var oldAt = clock.GetUtcNow().AddDays(-8);
            inst.CreatedAt = oldAt;
            inst.UpdatedAt = oldAt;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            await store.SaveAsync(inst);
        }

        using var metrics = new DesktopCellRetentionMetrics();
        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            metrics,
            NullLogger<DesktopCellRetentionService>.Instance);

        (await retention.SweepOnceAsync(default)).Should().Be(0, "retention must NEVER delete an unfinished cancellation");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = s0.ElsaInstanceId })).Should().NotBeNull();
        }

        // Finish the cancel: post-wait retention window must count from the durable cancel ending, NOT immediately delete.
        var finished = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-ret-old-wait", Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        finished.Ok.Should().BeTrue();
        (await retention.SweepOnceAsync(default)).Should().Be(0, "post-wait retention must count from the durable cancel ending");

        // (c) Parent-before-child lock order in retention when leaf.Id sorts BEFORE mid.Id!
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var oldTime = clock.GetUtcNow().AddDays(-10);
            Elsa.Workflows.Management.Entities.WorkflowInstance MakeOld(string id, string? parentId) => new()
            {
                Id = id, DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", Version = 1,
                ParentWorkflowInstanceId = parentId, CorrelationId = "run-ret-order",
                Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Finished,
                CreatedAt = oldTime, UpdatedAt = oldTime,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = id, DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", DefinitionVersion = 1,
                    Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Finished,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = req.Caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                    },
                },
            };
            await store.SaveAsync(MakeOld("tbr-mmm-root", null));
            await store.SaveAsync(MakeOld("tbr-zzz-mid", "tbr-mmm-root"));
            await store.SaveAsync(MakeOld("tbr-aaa-leaf", "tbr-zzz-mid"));
        }

        acquiredLocks.Clear();
        (await retention.SweepOnceAsync(default)).Should().Be(3);
        var treeLocks = acquiredLocks.Where(k => k.Contains("tbr-mmm-root") || k.Contains("tbr-zzz-mid") || k.Contains("tbr-aaa-leaf")).ToList();
        treeLocks.Should().Equal(new[]
        {
            WorkflowInstanceLock.KeyForInstance("tbr-mmm-root"),
            WorkflowInstanceLock.KeyForInstance("tbr-zzz-mid"),
            WorkflowInstanceLock.KeyForInstance("tbr-aaa-leaf"),
        }, "retention must lock parent before child (root -> mid -> leaf), even when leaf id sorts before mid id");

        // (d) Half-cancelled child under a finished/half-cancelled parent is STILL protected from retention.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var oldTime = clock.GetUtcNow().AddDays(-10);
            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = "tbr-hc-root", DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", Version = 1,
                ParentWorkflowInstanceId = null, CorrelationId = "run-ret-hc",
                Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Finished,
                CreatedAt = oldTime, UpdatedAt = oldTime,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = "tbr-hc-root", DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", DefinitionVersion = 1,
                    Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Finished,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = req.Caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                    },
                },
            });
            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = "tbr-hc-child", DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", Version = 1,
                ParentWorkflowInstanceId = "tbr-hc-root", CorrelationId = "run-ret-hc",
                Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Cancelled,
                CreatedAt = oldTime, UpdatedAt = oldTime,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = "tbr-hc-child", DefinitionId = "wait-flow", DefinitionVersionId = "wait-flow:1", DefinitionVersion = 1,
                    Status = WorkflowStatus.Finished, SubStatus = WorkflowSubStatus.Cancelled,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = req.Caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropParentInstance] = "tbr-hc-root",
                    },
                },
            });
        }
        (await retention.SweepOnceAsync(default)).Should().Be(0, "half-cancelled child under a finished parent must still protect the run from retention");
    }

    // ── Unreadable rows never trust raw payload, deduplicate ids, and map storage errors to 503 ──

    [Test]
    public async Task Lists_never_trust_unreadable_payload_dedupe_ids_and_map_storage_errors_to_503()
    {
        var fence = new InMemoryRunClaimFence();
        var throwStorageError = false;
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("simple", Flow("", S("step"))),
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
                        onFindManyAsync: () =>
                        {
                            if (throwStorageError) throw new IOException("simulated db outage");
                            return Task.CompletedTask;
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("simple", CellPool.Desktop);
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-list-unreadable", Caller = req.Caller, WorkflowId = "simple", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = req.Capabilities, RunContext = req.RunContext,
        }, default))).Value!;

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = s0.ElsaInstanceId }))!;
            inst.WorkflowState.Id = "mismatched-id";
            await store.SaveAsync(inst);
        }

        // Another tenant MUST also see more=true because ownership cannot be trusted from an unreadable/mismatched payload.
        var otherCaller = new InternalCaller { TenantId = "tenant-other", SeatId = "seat-other", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        var activeOther = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default));
        activeOther.Ok.Should().BeTrue();
        activeOther.Value!.More.Should().BeTrue("unreadable row without independent owner metadata must mark list incomplete for every caller");

        // Storage error during snapshot read -> typed 503 instance_unavailable.
        throwStorageError = true;
        var activeErr = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, default));
        (activeErr.StatusCode, activeErr.Error).Should().Be((503, "instance_unavailable"));
        var openErr = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = req.Caller }, default));
        (openErr.StatusCode, openErr.Error).Should().Be((503, "instance_unavailable"));

        // Caller cancellation stays an OperationCanceledException (not turned into 503).
        throwStorageError = false;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await FluentActions.Awaiting(() => cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = req.Caller }, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    // ── Spawn deletes child only if proven unstarted (corrupt history refused) ──

    [Test]
    public async Task Spawn_refuses_child_with_corrupt_history_and_commits_initial_child_in_one_save()
    {
        var fence = new InMemoryRunClaimFence();
        var childSaves = new List<(bool HasDirective, int Bookmarks, int Events)>();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("sample-child", Flow("", S("child_work"))),
            SampleSubFlows.File("outer", Flow("", S("start"),
                SampleSubFlows.Sub("call_child", "sample-child", SampleSubFlows.Plain),
                S("after"))),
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
                        onSave: inst =>
                        {
                            if (!string.IsNullOrEmpty(inst.ParentWorkflowInstanceId))
                            {
                                var hasDir = inst.WorkflowState.Properties.ContainsKey(DesktopStepMailbox.DirectiveProperty);
                                var bmCount = inst.WorkflowState.Bookmarks.Count;
                                var evCount = DesktopEventLedger.TryReadEvents(inst.WorkflowState)?.Count ?? -1;
                                childSaves.Add((hasDir, bmCount, evCount));
                            }
                        });
                },
                desc.Lifetime));
        });

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        const string runId = "run-spawn-corrupt-hist";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var rootWait = await cell.NextAsync(s0, "start", Done());
        childSaves.Should().ContainSingle(s => s.HasDirective && s.Bookmarks > 0 && s.Events > 0,
            "initial child creation commits directive, bookmarks, and events together in one save");

        // Create an owned running child with NO directive, NO bookmarks, and CORRUPT event history at the deterministic spawn id.
        string expectedChildId;
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = rootWait.ElsaInstanceId }))!;
            var curDir = DesktopStepMailbox.Read(rInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            expectedChildId = $"{SeatErasureKeys.BrainInstanceIdPrefix}{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{rootWait.ElsaInstanceId}:{curDir.BookmarkId}")))[..32].ToLowerInvariant()}";
            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = expectedChildId, DefinitionId = "sample-child", DefinitionVersionId = "sample-child:1", Version = 1,
                ParentWorkflowInstanceId = rootWait.ElsaInstanceId, CorrelationId = runId,
                Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = expectedChildId, DefinitionId = "sample-child", DefinitionVersionId = "sample-child:1", DefinitionVersion = 1,
                    Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                    Properties = new Dictionary<string, object>
                    {
                        [ElsaBrainCellBridgeService.PropTenant] = req.Caller.TenantId,
                        [ElsaBrainCellBridgeService.PropSeat] = req.Caller.SeatId,
                        [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        [ElsaBrainCellBridgeService.PropParentInstance] = rootWait.ElsaInstanceId,
                        [DesktopStepMailbox.EventsProperty] = "{corrupt-events-json",
                    },
                },
            });

            rInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.SpawnRequest, StageId = curDir.StageId, BookmarkId = curDir.BookmarkId,
                SubFlow = true, AwaitAll = true, ChildRequests = curDir.ChildRequests, ChildInstanceIds = curDir.ChildInstanceIds,
            });
            await store.SaveAsync(rInst);
        }

        var retry = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = rootWait.ElsaInstanceId, Capabilities = caps,
        }, default));
        retry.StatusCode.Should().Be(503, "child with corrupt event history must NOT be deleted as unstarted");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = expectedChildId }))
                .Should().NotBeNull("existing child with corrupt history must stay untouched");
        }
    }

    // ── Cumulative done-action summary survives 256-event rolling ledger eviction ──

    [Test]
    public async Task Cancel_done_actions_survives_rolling_event_eviction()
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[]
        {
            SampleSubFlows.File("outer", Flow("",
                S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"),
                S("after"))),
        }, change: services => services.AddSingleton<IRunClaimFence>(fence));

        var req = StartRequest("outer", CellPool.Desktop);
        var caps = req.Capabilities!.Concat(new[] { "calls_and_fill" }).ToList();
        const string runId = "run-done-evict";
        var s0 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var atAfter = await cell.NextAsync(s0, "push_step", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });

        // Append > 256 subsequent events so the early ActionOutcome("push", "done") falls out of the rolling ledger.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = atAfter.ElsaInstanceId }))!;
            for (var i = 0; i < DesktopStepMailbox.MaxEventsPerRun + 10; i++)
                DesktopEventLedger.AppendTo(inst.WorkflowState.Properties, new DesktopRunEvent { AtMs = 1000 + i, Kind = DesktopRunEventKinds.Continued, StageId = "after" });
            await store.SaveAsync(inst);
        }

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue();
        cancelled.Value!.DoneActions.Should().Contain("push",
            "completed push must stay in cancel's DoneActions even after >256 events evict it from the rolling event list");
        cancelled.Value.DoneActionsIncomplete.Should().BeNull("runs with a cumulative summary must report complete done actions");

        // Fixture without a summary and with a truncated event window.
        const string legacyRunId = "run-done-legacy";
        var s1 = (await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = legacyRunId, Caller = req.Caller, WorkflowId = "outer", Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default))).Value!;
        var atAfterLegacy = await cell.NextAsync(s1, "push_step", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = atAfterLegacy.ElsaInstanceId }))!;
            for (var i = 0; i < DesktopStepMailbox.MaxEventsPerRun + 10; i++)
                DesktopEventLedger.AppendTo(inst.WorkflowState.Properties, new DesktopRunEvent { AtMs = 2000 + i, Kind = DesktopRunEventKinds.Continued, StageId = "after" });
            inst.WorkflowState.Properties.Remove(DesktopStepMailbox.DoneActionsSummaryProperty);
            await store.SaveAsync(inst);
        }
        var cancelledLegacy = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = legacyRunId, Caller = req.Caller, ElsaInstanceId = null,
        }, default));
        cancelledLegacy.Ok.Should().BeTrue();
        cancelledLegacy.Value!.DoneActionsIncomplete.Should().BeTrue(
            "a pre-summary run whose rolling event list has already evicted earlier entries must report DoneActionsIncomplete");
    }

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
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _inner.WaitUntilReadyAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => _inner.AcquireAsync(instanceId, createIfMissing, ct);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null)
            => _inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => _inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => _inner.ClearMissingInstanceClaimAsync(instanceId, generation, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => _inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => _inner.HasStoredInputAsync(instanceId, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => _inner.PruneExpiredTombstonesAsync(olderThan, ct);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => _inner.GetCurrentTimeAsync(ct);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => _inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct) => _inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct) => _inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct) => _inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct);
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct) => _inner.ReleaseSweepLeaseAsync(instanceId, leaseUntil, ct);
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => _inner.SyncDueAtAsync(instanceId, generation, dueAt, ct);
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => _inner.BackfillDueAtAsync(instanceId, dueAt, ct);
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => _inner.BackfillAcceptedAtAsync(ct);
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => _inner.GetBacklogSnapshotAsync(ct);
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => _inner.FindPendingClaimIdsAsync(instanceIds, ct);
        public Task<RunningInstanceSnapshot> ReadRunningSnapshotAsync(IWorkflowInstanceStore instances, IWorkflowStateSerializer? serializer, Elsa.Common.ICompressionCodecResolver? compressionResolver, CancellationToken ct)
            => _inner.ReadRunningSnapshotAsync(instances, serializer, compressionResolver, ct);
    }

    public class SaveGateInstanceStoreProxy : System.Reflection.DispatchProxy
    {
        public sealed record CommittedSnapshot(
            string StateJson, WorkflowStatus Status, WorkflowSubStatus SubStatus, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt);

        private IWorkflowInstanceStore _inner = null!;
        private Action<Elsa.Workflows.Management.Entities.WorkflowInstance>? _onSave;
        private Func<Task>? _onFindManyAsync;
        private Func<Task>? _onAfterFindManyAsync;
        private Func<WorkflowInstanceFilter, Task>? _onFindManyWithFilter;
        private IWorkflowStateSerializer? _serializer;
        private System.Collections.Concurrent.ConcurrentDictionary<string, CommittedSnapshot> _committed = new(StringComparer.Ordinal);

        public static IWorkflowInstanceStore Wrap(
            IWorkflowInstanceStore inner,
            Action<Elsa.Workflows.Management.Entities.WorkflowInstance>? onSave = null,
            Func<Task>? onFindManyAsync = null,
            Func<Task>? onAfterFindManyAsync = null,
            Func<WorkflowInstanceFilter, Task>? onFindManyWithFilter = null,
            IWorkflowStateSerializer? serializer = null,
            System.Collections.Concurrent.ConcurrentDictionary<string, CommittedSnapshot>? committedSnapshots = null)
        {
            var proxy = Create<IWorkflowInstanceStore, SaveGateInstanceStoreProxy>();
            var typed = (SaveGateInstanceStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._onSave = onSave;
            typed._onFindManyAsync = onFindManyAsync;
            typed._onAfterFindManyAsync = onAfterFindManyAsync;
            typed._onFindManyWithFilter = onFindManyWithFilter;
            typed._serializer = serializer;
            if (committedSnapshots is not null)
                typed._committed = committedSnapshots;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name is nameof(IWorkflowInstanceStore.SaveAsync) or nameof(IWorkflowInstanceStore.UpdateAsync)
                && args is [Elsa.Workflows.Management.Entities.WorkflowInstance inst, ..])
            {
                if (_onSave is not null)
                {
                    try
                    {
                        _onSave(inst);
                    }
                    catch
                    {
                        // Roll back in-memory store state on simulated save failure to match a rolled-back DB transaction.
                        if (_serializer is not null && _committed.TryGetValue(inst.Id, out var snap))
                        {
                            var restored = new Elsa.Workflows.Management.Entities.WorkflowInstance
                            {
                                Id = inst.Id,
                                DefinitionId = inst.DefinitionId,
                                DefinitionVersionId = inst.DefinitionVersionId,
                                Version = inst.Version,
                                ParentWorkflowInstanceId = inst.ParentWorkflowInstanceId,
                                CorrelationId = inst.CorrelationId,
                                Name = inst.Name,
                                IncidentCount = inst.IncidentCount,
                                IsSystem = inst.IsSystem,
                                CreatedAt = inst.CreatedAt,
                                UpdatedAt = snap.UpdatedAt,
                                FinishedAt = snap.FinishedAt,
                                Status = snap.Status,
                                SubStatus = snap.SubStatus,
                                WorkflowState = _serializer.Deserialize(snap.StateJson),
                            };
                            _inner.SaveAsync(restored).AsTask().GetAwaiter().GetResult();
                        }
                        throw;
                    }
                }
                if (_serializer is not null)
                    _committed[inst.Id] = new CommittedSnapshot(_serializer.Serialize(inst.WorkflowState), inst.Status, inst.SubStatus, inst.UpdatedAt, inst.FinishedAt);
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
        if (!services.Any(d => d.ServiceType == typeof(IRunClaimFence)))
            services.AddSingleton<IRunClaimFence>(new InMemoryRunClaimFence());
        var sp = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(sp);
        sp.GetRequiredService<WorkflowSeedReadiness>().MarkReady();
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
                    claimFence: sp.GetService<IRunClaimFence>(),
                    instances: sp.GetService<IWorkflowInstanceStore>());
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
    public async Task ParkedExpiry_WhenChildLoadIsUnavailable_AbortsWholeTreeAndNextSweepCompletes()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var failChildId = new string?[1];
        var failedOnce = 0;
        var logSink = new CapturingLoggerProvider();

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (failChildId[0] is { } cid
                        && string.Equals(filter.Id, cid, StringComparison.Ordinal)
                        && Interlocked.CompareExchange(ref failedOnce, 1, 0) == 0)
                        throw new InvalidOperationException("transient_child_read_secret_detail");
                }));
        });

        var root = await StartAsync(cell, "outer");
        var atChildren = await cell.Bridge(b => b.NextStepAsync(NextReq(root, "start"), default));
        atChildren.Ok.Should().BeTrue($"{atChildren.StatusCode} {atChildren.Error}");
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await SetUpdatedAtAsync(cell, childId, past);

        failChildId[0] = childId;
        logSink.Messages.Clear();
        // Idle age expiry is disabled; client-triggered expiry still guards child load errors cleanly.
        (await ExpireAsync(cell, root.ElsaInstanceId,
            BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours))).Should().BeFalse();
        var firstResp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = atChildren.Value!.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = true,
        }, default));
        firstResp.StatusCode.Should().Be(503, "an unavailable child load must abort expiry for the whole tree");
        failedOnce.Should().Be(1);

        var loadLogs = logSink.Messages.Where(m => m.Category.Contains("BrainCellBridgeService", StringComparison.Ordinal)
                                                   && m.Text.Contains("could not load child instance", StringComparison.Ordinal)).ToList();
        loadLogs.Should().ContainSingle();
        loadLogs[0].Text.Should().Contain("respond").And.Contain(nameof(InvalidOperationException));
        loadLogs[0].Text.Should().NotContain(childId).And.NotContain("transient_child_read_secret_detail");

        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Running);

        failChildId[0] = null;
        var secondResp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = atChildren.Value!.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = true,
        }, default));
        secondResp.Ok.Should().BeTrue($"the following expiry must close both child and parent cleanly: {secondResp.StatusCode} {secondResp.Error}");

        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Finished);
        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task ParkedExpiry_ReadsChildOnceUnderLock_AndParentEndsOnlyAfterEveryChildEnds()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var watchedChildId = new string?[1];
        var lockedChildReads = 0;
        var failExportOnChild = false;
        var childExports = 0;

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("exp-push-outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("deliver", "exp-push-child"),
                S("after_parent"))),
            SampleSubFlows.File("exp-push-child", Flow("",
                """{ "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
                S("after_child")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (watchedChildId[0] is { } cid && string.Equals(filter.Id, cid, StringComparison.Ordinal))
                        Interlocked.Increment(ref lockedChildReads);
                }));
            DecorateWorkflowRuntime(services, inner =>
                FaultingExportRuntimeProxy.Wrap(inner, instanceId =>
                {
                    if (watchedChildId[0] is { } cid
                        && string.Equals(instanceId, cid, StringComparison.Ordinal)
                        && failExportOnChild
                        && Interlocked.Increment(ref childExports) == 2)
                        throw new InvalidOperationException("child_end_export_failed");
                }));
        });

        var startReq = StartRequest("exp-push-outer", Pool);
        startReq.Capabilities.Add("calls_and_fill");
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        var atChildren = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId,
            Caller = Caller(Pool),
            ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken,
            StepSeq = 1,
            StageId = "start",
            Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        atChildren.Ok.Should().BeTrue($"{atChildren.StatusCode} {atChildren.Error}");
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await SetUpdatedAtAsync(cell, childId, past);

        // Idle age expiry is disabled and leaves both parent and child running.
        var idleBefore = BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours);
        (await ExpireAsync(cell, root.ElsaInstanceId, idleBefore)).Should().BeFalse();
        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Running);

        // Simulate a half-ended child marked parent_expired (e.g., from an interrupted expiry/cancel):
        // FinishInterruptedCancelAsync completes the child with RunExpiredCode, OpenActions, and ParentExpiredCode.
        await MutateInstanceAsync(cell, childId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.ParentExpiredCode;
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.FinishInterruptedCancelAsync(childId, default)).Should().BeTrue();
        }

        var recoveredChild = await ReadStateAsync(cell, childId);
        recoveredChild.Status.Should().Be(WorkflowStatus.Finished);
        var childHalt = DesktopStepMailbox.Read(recoveredChild.Properties[DesktopStepMailbox.DirectiveProperty])!;
        childHalt.ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);
        childHalt.OpenActions.Should().Contain("push");
        DesktopEventLedger.ReadEvents(recoveredChild).Should().Contain(e =>
            e.Kind == DesktopRunEventKinds.ParkedExpired && e.ReasonCode == ElsaBrainCellBridgeService.ParentExpiredCode);
    }

    [Test]
    public async Task ParkedExpiry_ChildWithRecordedPushReceipt_FinishesReceiptAndLeavesRunOpen()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var fence = new InMemoryRunClaimFence();
        var failChildReadId = new string?[1];
        var failedFirstChildRead = 0;

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("push-outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("deliver", "push-child"),
                S("after_parent"))),
            SampleSubFlows.File("push-child", Flow("",
                """{ "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
                S("after_child")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IRunClaimFence>(fence);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (failChildReadId[0] is { } cid
                        && string.Equals(filter.Id, cid, StringComparison.Ordinal)
                        && Interlocked.CompareExchange(ref failedFirstChildRead, 1, 0) == 0)
                        throw new InvalidOperationException("transient_first_child_load_error");
                }));
        });

        var startReq = StartRequest("push-outer", Pool);
        startReq.Capabilities.Add("calls_and_fill");
        var rootRes = await cell.Bridge(b => b.StartAsync(startReq, default));
        rootRes.Ok.Should().BeTrue($"{rootRes.StatusCode} {rootRes.Error}");
        var root = rootRes.Value!;

        var nextParent = new InternalCellNextStepRequest
        {
            RunId = startReq.RunId,
            Caller = Caller(Pool),
            ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken,
            StepSeq = 1,
            StageId = "start",
            Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        };
        var atChildren = await cell.Bridge(b => b.NextStepAsync(nextParent, default));
        atChildren.Ok.Should().BeTrue($"{atChildren.StatusCode} {atChildren.Error}");
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        var childState = await ReadStateAsync(cell, childId);
        var childDir = DesktopStepMailbox.Read(childState.Properties[DesktopStepMailbox.DirectiveProperty])!;
        childDir.StageId.Should().Be("push_step");

        // Record a real accepted push receipt in the durable claim fence, interrupted right after claim commit.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated_kill_after_claim");
            await FluentActions.Invoking(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId,
                Caller = Caller(Pool),
                ElsaInstanceId = childId,
                BookmarkToken = childDir.BookmarkId!,
                StepSeq = 1,
                StageId = "push_step",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ActionOutcome = ActionOutcome.Done,
                },
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
            }, default)).Should().ThrowAsync<InvalidOperationException>();
        }

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await SetUpdatedAtAsync(cell, childId, past);

        // Idle age expiry is disabled and leaves both child and root open.
        (await ExpireAsync(cell, root.ElsaInstanceId,
            BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours))).Should().BeFalse();

        // First /continue hits a transient error loading the child: claim stays untouched and run stays open.
        failChildReadId[0] = childId;
        var firstCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        firstCont.Ok.Should().BeTrue($"{firstCont.StatusCode} {firstCont.Error}");
        failedFirstChildRead.Should().Be(1);
        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Running);
        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // Second /continue loads the child cleanly, settles its recorded push receipt, and leaves the run open.
        failChildReadId[0] = null;
        var secondCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        secondCont.Ok.Should().BeTrue($"{secondCont.StatusCode} {secondCont.Error}");

        var afterChild = await ReadStateAsync(cell, childId);
        afterChild.Status.Should().Be(WorkflowStatus.Running);
        DesktopStepMailbox.Read(afterChild.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("after_child");
        DesktopEventLedger.ReadEvents(afterChild).Should().Contain(e =>
            e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done");
        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task Cancel_WidestThreeLevelTree_SucceedsWithinMinimumLockPoolCapacity()
    {
        var bounded = new BoundedPoolDistributedLockProvider(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        const int fanOutWidth = CatalogForEach.MaxFlows; // 8

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("wide-root", Flow("",
                S("list"),
                """{ "stage_id": "fan", "title": "Fan", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "list", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "wide-mid", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("root_done"))),
            SampleSubFlows.File("wide-mid", Flow("",
                S("mid_start"),
                SampleSubFlows.Sub("call_leaf", "wide-leaf"),
                S("mid_done")), contract: SampleSubFlows.NoInputs),
            SampleSubFlows.File("wide-leaf", Flow("", S("leaf_work")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<IDistributedLockProvider>(bounded);
        });

        var req = StartRequest("wide-root", Pool);
        req.Capabilities.Add(BrainCellCapabilities.ForEachFlows);
        var rootRes = await cell.Bridge(b => b.StartAsync(req, default));
        rootRes.Ok.Should().BeTrue($"{rootRes.StatusCode} {rootRes.Error}");
        var atList = rootRes.Value!;
        var atFan = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = req.RunId,
            Caller = Caller(Pool),
            ElsaInstanceId = atList.ElsaInstanceId,
            BookmarkToken = atList.BookmarkToken,
            StepSeq = 1,
            StageId = "list",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = fanOutWidth },
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
        }, default));
        atFan.Ok.Should().BeTrue($"{atFan.StatusCode} {atFan.Error}");
        var midIds = ((InternalCellDecision.SpawnSubWorkflows)atFan.Value!.Decision).Body.Children
            .Select(c => c.ElsaInstanceId).ToList();
        midIds.Should().HaveCount(fanOutWidth);

        var leafIds = new List<string>(fanOutWidth);
        foreach (var midId in midIds)
        {
            var midState = await ReadStateAsync(cell, midId);
            var midDir = DesktopStepMailbox.Read(midState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            var midNext = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = req.RunId,
                Caller = Caller(Pool),
                ElsaInstanceId = midId,
                BookmarkToken = midDir.BookmarkId!,
                StepSeq = 1,
                StageId = "mid_start",
                Receipt = Done(),
            }, default));
            midNext.Ok.Should().BeTrue($"{midNext.StatusCode} {midNext.Error}");
            leafIds.Add(((InternalCellDecision.SpawnSubWorkflows)midNext.Value!.Decision).Body.Children.Single().ElsaInstanceId);
        }

        leafIds.Should().HaveCount(fanOutWidth);
        bounded.ResetPeak();

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = req.RunId,
            Caller = Caller(Pool),
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        // 1 root + 8 children + 8 grandchildren = 17 instances all cancelled within MinLockPoolSize.
        bounded.PeakConcurrentLeases.Should().Be(1 + fanOutWidth * 2);
        bounded.PeakConcurrentLeases.Should().BeLessThanOrEqualTo(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        foreach (var id in new[] { atList.ElsaInstanceId }.Concat(midIds).Concat(leafIds))
            (await ReadStateAsync(cell, id)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task ParkedSweep_KeysetCursorsAdvancePastLimitAndShareQuotaBetweenRunningAndFinishedCancels()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var lockProvider = new SelectiveBlockingLockProvider();

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
        });

        var baseTime = clock.GetUtcNow().AddMinutes(-30);
        // 3 running-marked roots (r1 is lock-blocked, r2 and r3 are healthy).
        var r1 = await StartWithRunIdAsync(cell, "plan", "run-cur-r1");
        var r2 = await StartWithRunIdAsync(cell, "plan", "run-cur-r2");
        var r3 = await StartWithRunIdAsync(cell, "plan", "run-cur-r3");
        // 2 finished half-cancelled roots (f1, f2).
        var f1 = await StartWithRunIdAsync(cell, "plan", "run-cur-f1");
        var f2 = await StartWithRunIdAsync(cell, "plan", "run-cur-f2");

        await MutateInstanceAsync(cell, r1.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            inst.UpdatedAt = baseTime.AddSeconds(1);
        });
        await MutateInstanceAsync(cell, r2.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            inst.UpdatedAt = baseTime.AddSeconds(2);
        });
        await MutateInstanceAsync(cell, r3.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            inst.UpdatedAt = baseTime.AddSeconds(3);
        });
        await MutateInstanceAsync(cell, f1.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            inst.UpdatedAt = baseTime.AddSeconds(1);
        });
        await MutateInstanceAsync(cell, f2.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            inst.UpdatedAt = baseTime.AddSeconds(2);
        });

        // r1 stays busy so it cannot finish on sweep 1.
        lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(r1.ElsaInstanceId));

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            MaxCandidatesPerSweep = 2,
            PageSize = 2,
            InitialOffsetPicker = _ => 0,
        };

        // Sweep 1: 1 running slot tries r1 (busy), 1 finished slot completes f1.
        var closed1 = await svc.SweepOnceAsync(default);
        closed1.Should().Be(1, "finished half-cancellations must get their own share even when running marks are busy");
        DesktopStepMailbox.Read((await ReadStateAsync(cell, f1.ElsaInstanceId)).Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().Be("cancelled");

        // Sweep 2: cursors advance past r1 and f1 even though sweep 1 reached the limit -> completes r2 and f2.
        var closed2 = await svc.SweepOnceAsync(default);
        closed2.Should().Be(2, "keyset cursors must advance past tried candidates even when the sweep limit was hit");
        (await ReadStateAsync(cell, r2.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        DesktopStepMailbox.Read((await ReadStateAsync(cell, f2.ElsaInstanceId)).Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().Be("cancelled");

        // Sweep 3: completes r3.
        var closed3 = await svc.SweepOnceAsync(default);
        closed3.Should().Be(1);
        (await ReadStateAsync(cell, r3.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task ParkedSweep_MalformedStepJsonDoesNotBlockOtherRunsOrCancelRecovery()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var cell = await CreateCellAsync(services => services.AddSingleton<TimeProvider>(clock));

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        var malformed = await StartWithRunIdAsync(cell, "plan", "run-malformed-checks");
        var healthyIdle = await StartWithRunIdAsync(cell, "plan", "run-healthy-idle");
        var markedCancel = await StartWithRunIdAsync(cell, "plan", "run-marked-cancel");

        await MutateInstanceAsync(cell, malformed.ElsaInstanceId, inst =>
        {
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir with
            {
                StepJson = """{ "exact_calls": [ "forge.pr.checks.wait" """,
            });
            inst.UpdatedAt = past.AddMinutes(-5);
        });
        await SetUpdatedAtAsync(cell, healthyIdle.ElsaInstanceId, past);
        await MutateInstanceAsync(cell, markedCancel.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
        });

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);

        var closed = await svc.SweepOnceAsync(default);
        closed.Should().Be(1, "cancel recovery completes while idle runs stay open");
        (await ReadStateAsync(cell, markedCancel.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await ReadStateAsync(cell, healthyIdle.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task ParkedSweep_ErrorDuringIdleSelection_StillCompletesCancelRecovery()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var failIdleQuery = false;

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (failIdleQuery && filter.BeforeLastUpdated is not null)
                        throw new InvalidOperationException("idle_query_unavailable");
                }));
        });

        var markedCancel = await StartWithRunIdAsync(cell, "plan", "run-cancel-indep");
        await MutateInstanceAsync(cell, markedCancel.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
        });

        failIdleQuery = true;
        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);

        var closed = await svc.SweepOnceAsync(default);
        closed.Should().Be(1, "cancel recovery must complete even when idle selection fails");
        (await ReadStateAsync(cell, markedCancel.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task OrphanChild_WithProvenMissingParent_CanBeCancelledUnderParentLockFirst_AndCannotContinue()
    {
        var recorder = new LockOrderRecordingProvider();
        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<IDistributedLockProvider>(recorder);
        });

        var root = await StartAsync(cell, "outer");
        var atChildren = await cell.Bridge(b => b.NextStepAsync(NextReq(root, "start"), default));
        atChildren.Ok.Should().BeTrue($"{atChildren.StatusCode} {atChildren.Error}");
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        // Remove the parent row so the parent is provably missing (0 rows, not an error).
        using (var scope = cell.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .DeleteAsync(new WorkflowInstanceFilter { Id = root.ElsaInstanceId });

        // Continue and next-step must never proceed on a child whose parent is missing.
        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-914", Caller = Caller(Pool), ElsaInstanceId = childId,
        }, default));
        cont.StatusCode.Should().Be(503);
        cont.Error.Should().Be("instance_unavailable");

        var childDir = DesktopStepMailbox.Read((await ReadStateAsync(cell, childId)).Properties[DesktopStepMailbox.DirectiveProperty])!;
        var next = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-914", Caller = Caller(Pool), ElsaInstanceId = childId,
            BookmarkToken = childDir.BookmarkId!, StepSeq = 1, StageId = "look", Receipt = Done(),
        }, default));
        next.StatusCode.Should().Be(503);
        next.Error.Should().Be("instance_unavailable");

        // Cancel must prove the parent missing under the parent's lock first, then lock the child and cancel it.
        recorder.Clear();
        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-914", Caller = Caller(Pool), ElsaInstanceId = childId,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Finished);

        var parentKey = WorkflowInstanceLock.KeyForInstance(root.ElsaInstanceId);
        var childKey = WorkflowInstanceLock.KeyForInstance(childId);
        recorder.ChildAcquiredWhileParentHeld(parentKey, childKey).Should().BeTrue(
            "cancel of an orphan child must hold the missing parent's lock before acquiring the child's lock");

        // Also verify background cancel recovery finishes a marked orphan child under parent lock first.
        var root2 = await StartWithRunIdAsync(cell, "outer", "run-orphan-sweep");
        var atChildren2 = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-orphan-sweep", Caller = Caller(Pool), ElsaInstanceId = root2.ElsaInstanceId,
            BookmarkToken = root2.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default));
        atChildren2.Ok.Should().BeTrue($"{atChildren2.StatusCode} {atChildren2.Error}");
        var childId2 = ((InternalCellDecision.SpawnSubWorkflows)atChildren2.Value!.Decision).Body.Children.Single().ElsaInstanceId;
        await MutateInstanceAsync(cell, childId2, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled");
        using (var scope = cell.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .DeleteAsync(new WorkflowInstanceFilter { Id = root2.ElsaInstanceId });

        recorder.Clear();
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var finished = await bridge.FinishInterruptedCancelAsync(childId2, default);
            finished.Should().BeTrue();
        }
        (await ReadStateAsync(cell, childId2)).Status.Should().Be(WorkflowStatus.Finished);
        recorder.ChildAcquiredWhileParentHeld(
            WorkflowInstanceLock.KeyForInstance(root2.ElsaInstanceId),
            WorkflowInstanceLock.KeyForInstance(childId2)).Should().BeTrue();
    }

    [Test]
    public async Task OrphanChild_WithUnreadableParentError_Returns503AndLogsErrorTypeOnly()
    {
        var failParentId = new string?[1];
        var logSink = new CapturingLoggerProvider();

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (failParentId[0] is { } pid && string.Equals(filter.Id, pid, StringComparison.Ordinal))
                        throw new TimeoutException("secret-parent-detail-never-logged");
                }));
        });

        var root = await StartAsync(cell, "outer");
        var atChildren = await cell.Bridge(b => b.NextStepAsync(NextReq(root, "start"), default));
        atChildren.Ok.Should().BeTrue($"{atChildren.StatusCode} {atChildren.Error}");
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        failParentId[0] = root.ElsaInstanceId;
        logSink.Messages.Clear();

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-914", Caller = Caller(Pool), ElsaInstanceId = childId,
        }, default));
        cancelled.StatusCode.Should().Be(503);
        cancelled.Error.Should().Be("instance_unavailable");
        (await ReadStateAsync(cell, childId)).Status.Should().Be(WorkflowStatus.Running);

        var bridgeLogs = logSink.Messages.Where(m => m.Category.Contains("BrainCellBridgeService", StringComparison.Ordinal)).ToList();
        bridgeLogs.Should().Contain(m => m.Text.Contains(nameof(TimeoutException), StringComparison.Ordinal),
            "unreadable parent must be logged by exception type");
        bridgeLogs.Should().NotContain(m => m.Text.Contains("secret-parent-detail-never-logged", StringComparison.Ordinal)
                                            || m.Text.Contains(root.ElsaInstanceId, StringComparison.Ordinal)
                                            || m.Text.Contains(childId, StringComparison.Ordinal));
    }

    [Test]
    public async Task ListActiveAndOpen_BrainRootWithMissingOrBlankOwner_MarksMoreTrueForEveryCaller()
    {
        await using var cell = await CreateCellAsync();
        var otherCaller = new InternalCaller
        {
            TenantId = "99999999-9999-9999-9999-999999999999",
            SeatId = "seat-other-list",
            SeatTier = SeatTier.Pro,
            Pool = Pool,
        };

        var normal = await StartWithRunIdAsync(cell, "plan", "run-owner-ok");
        foreach (var missingProp in new[]
        {
            ElsaBrainCellBridgeService.PropTenant,
            ElsaBrainCellBridgeService.PropSeat,
            ElsaBrainCellBridgeService.PropPool,
        })
        {
            var broken = await StartWithRunIdAsync(cell, "plan", $"run-missing-{missingProp}");
            await MutateInstanceAsync(cell, broken.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[missingProp] = "";
            });

            var activeMine = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool) }, default));
            activeMine.Ok.Should().BeTrue();
            activeMine.Value!.More.Should().BeTrue($"missing {missingProp} on a Brain root must set more=true on /active for own caller");

            var activeOther = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default));
            activeOther.Ok.Should().BeTrue();
            activeOther.Value!.Runs.Should().BeEmpty();
            activeOther.Value.More.Should().BeTrue($"missing {missingProp} on a Brain root must set more=true on /active for every caller");

            var openMine = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(Pool) }, default));
            openMine.Ok.Should().BeTrue();
            openMine.Value!.More.Should().BeTrue($"missing {missingProp} on a Brain root must set more=true on /open for own caller");

            var openOther = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default));
            openOther.Ok.Should().BeTrue();
            openOther.Value!.Runs.Should().BeEmpty();
            openOther.Value.More.Should().BeTrue($"missing {missingProp} on a Brain root must set more=true on /open for every caller");

            // Restore valid owner before testing the next property.
            await MutateInstanceAsync(cell, broken.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropTenant] = Caller(Pool).TenantId;
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = Caller(Pool).SeatId;
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = Pool.ToWire();
            });
        }

        // A Brain root belonging to a different non-blank pool does not mark this pool's lists incomplete.
        var otherPoolRun = await StartWithRunIdAsync(cell, "plan", "run-other-pool");
        await MutateInstanceAsync(cell, otherPoolRun.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = CellPool.Saas.ToWire();
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "";
        });
        var activeClean = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default));
        activeClean.Ok.Should().BeTrue();
        activeClean.Value!.More.Should().BeFalse("a root belonging to another known pool must not mark this pool's lists incomplete");

        // Restore otherPoolRun so subsequent cases isolate one condition at a time.
        await MutateInstanceAsync(cell, otherPoolRun.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = Pool.ToWire();
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropTenant] = Caller(Pool).TenantId;
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = Caller(Pool).SeatId;
        });

        // Unknown pool string counts as unreadable (not "another pool").
        await MutateInstanceAsync(cell, otherPoolRun.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = "staging";
        });
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an unknown pool value must mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an unknown pool value must mark /open incomplete");

        // Owner field of the wrong type (non-string JSON/CLR value) marks lists incomplete.
        foreach (var (propKey, badVal) in new (string Key, object Val)[]
        {
            (ElsaBrainCellBridgeService.PropTenant, JsonDocument.Parse("123").RootElement.Clone()),
            (ElsaBrainCellBridgeService.PropSeat, JsonDocument.Parse("true").RootElement.Clone()),
            (ElsaBrainCellBridgeService.PropPool, JsonDocument.Parse("{}").RootElement.Clone()),
        })
        {
            await MutateInstanceAsync(cell, otherPoolRun.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = Pool.ToWire();
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropTenant] = Caller(Pool).TenantId;
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = Caller(Pool).SeatId;
                inst.WorkflowState.Properties[propKey] = badVal;
            });
            (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
                .Should().BeTrue($"wrong-typed {propKey} must mark /active incomplete");
            (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
                .Should().BeTrue($"wrong-typed {propKey} must mark /open incomplete");
        }

        // Running Brain root with empty Properties dictionary marks lists incomplete.
        await MutateInstanceAsync(cell, otherPoolRun.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties.Clear();
        });
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running Brain root with empty properties must mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running Brain root with empty properties must mark /open incomplete");

        // WorkflowState with null Properties is counted as unreadable by AddValidatedInstance.
        var byId = new Dictionary<string, Elsa.Workflows.Management.Entities.WorkflowInstance>(StringComparer.Ordinal);
        var unreadable = new List<UnreadableRowInfo>();
        var nullPropsInst = new Elsa.Workflows.Management.Entities.WorkflowInstance
        {
            Id = "inst-null-props",
            WorkflowState = new WorkflowState { Id = "inst-null-props", Properties = null! },
        };
        IRunClaimFence.AddValidatedInstance(nullPropsInst, byId, unreadable);
        byId.Should().BeEmpty();
        unreadable.Should().ContainSingle(u => u.RowId == "inst-null-props");
        _ = normal;
    }

    [TestCase("blank_events")]
    [TestCase("done_summary_entry")]
    [TestCase("corrupt_done_summary")]
    [TestCase("claim_action_recorded")]
    [TestCase("pending_fence_claim")]
    [TestCase("answered_at")]
    [TestCase("step_wait")]
    [TestCase("temp_retry_stage_id")]
    [TestCase("temp_retry_count")]
    [TestCase("temp_retry_deadline_ms")]
    [TestCase("temp_retry_last_receipt")]
    [TestCase("temp_retry_auto_round_stage")]
    [TestCase("temp_retry_step_json")]
    [TestCase("temp_retry_timer_id")]
    [TestCase("temp_retry_claimed_timer_id")]
    [TestCase("lasting_error_reason")]
    [TestCase("step_safe_to_repeat")]
    [TestCase("step_aborted_by_person")]
    [TestCase("wait_automatic_round")]
    [TestCase("wait_person_only")]
    [TestCase("wait_handed_over")]
    [TestCase("account_limit_receipt")]
    [TestCase("answered_by_person")]
    [TestCase("delivery_refused")]
    [TestCase("accepted_open_findings")]
    [TestCase("last_report")]
    [TestCase("unknown_brain_property")]
    [TestCase("execution_log_sequence")]
    [TestCase("activity_execution_context")]
    [TestCase("executing_substatus")]
    [TestCase("suspended_substatus")]
    public async Task Spawn_ExistingChildWithRunEvidence_IsNeverDeleted(string evidenceKind)
    {
        var fence = new InMemoryRunClaimFence();
        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<IRunClaimFence>(fence);
        });

        var startReq = StartRequest("outer", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.TemporaryErrorRetry);
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        // Let the child run to its first step, then fail BeforeFanOutResumeForTesting so the parent stays
        // parked at the sub-flow spawn directive; below we reset that child row back to a post-creation state
        // and stamp only the single marker under test.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new InvalidOperationException("simulated_mid_spawn_crash");
            var crashed = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
                BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
            }, default);
            crashed.Ok.Should().BeFalse();
        }

        string childId;
        using (var scope = cell.Services.CreateScope())
        {
            var all = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter());
            childId = all.Single(i => string.Equals(i.ParentWorkflowInstanceId, root.ElsaInstanceId, StringComparison.Ordinal)).Id;
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId });
        }

        // Reset the child row back to a clean post-creation state (keeping creation-time properties such as
        // PropTemporaryErrorRetryEligible intact), stamp a distinct CreatedAt so we can verify no delete+recreate,
        // and add ONLY the single execution marker under test.
        var sentinelCreatedAt = new DateTimeOffset(2025, 1, 15, 8, 30, 0, TimeSpan.Zero);
        (string Key, string Value)? stampedProp = null;
        await MutateInstanceAsync(cell, childId, inst =>
        {
            var savedContexts = inst.WorkflowState.ActivityExecutionContexts.ToList();
            inst.CreatedAt = sentinelCreatedAt;
            inst.WorkflowState.CreatedAt = sentinelCreatedAt;
            inst.SubStatus = WorkflowSubStatus.Pending;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Pending;
            inst.WorkflowState.ExecutionLogSequence = 0;
            inst.WorkflowState.ActivityExecutionContexts.Clear();
            inst.WorkflowState.Bookmarks.Clear();
            foreach (var k in inst.WorkflowState.Properties.Keys
                .Where(k => !ElsaBrainCellBridgeService.InitialChildProperties.Contains(k)).ToList())
                inst.WorkflowState.Properties.Remove(k);

            void Stamp(string key, string val)
            {
                inst.WorkflowState.Properties[key] = val;
                stampedProp = (key, val);
            }

            switch (evidenceKind)
            {
                case "blank_events":
                    Stamp(DesktopStepMailbox.EventsProperty, "   ");
                    break;
                case "done_summary_entry":
                    Stamp(DesktopStepMailbox.DoneActionsSummaryProperty, """["push"]""");
                    break;
                case "corrupt_done_summary":
                    Stamp(DesktopStepMailbox.DoneActionsSummaryProperty, "{not-json");
                    break;
                case "claim_action_recorded":
                    Stamp("Tamma:BrainCell:ClaimActionRecorded", "bm-1|0");
                    break;
                case "pending_fence_claim":
                    break;
                case "answered_at":
                    Stamp(DesktopStepMailbox.AnsweredAtProperty, "1700000000000");
                    break;
                case "step_wait":
                    Stamp(DesktopStepMailbox.StepWaitProperty, "bm-1|1700000000000");
                    break;
                case "temp_retry_stage_id":
                    Stamp(DesktopStepRetryState.RetryStageIdProperty, "leaf");
                    break;
                case "temp_retry_count":
                    Stamp(DesktopStepRetryState.RetryCountProperty, "1");
                    break;
                case "temp_retry_deadline_ms":
                    Stamp(DesktopStepRetryState.RetryDeadlineMsProperty, "1700000000000");
                    break;
                case "temp_retry_last_receipt":
                    Stamp(DesktopStepRetryState.RetryLastReceiptProperty, "{}");
                    break;
                case "temp_retry_auto_round_stage":
                    Stamp(DesktopStepRetryState.RetryAutoRoundStageProperty, """["leaf"]""");
                    break;
                case "temp_retry_step_json":
                    Stamp(DesktopStepRetryState.RetryStepJsonProperty, "{}");
                    break;
                case "temp_retry_timer_id":
                    Stamp(DesktopStepRetryState.RetryTimerIdProperty, "timer-1");
                    break;
                case "temp_retry_claimed_timer_id":
                    Stamp(DesktopStepRetryState.RetryClaimedTimerIdProperty, "timer-1");
                    break;
                case "lasting_error_reason":
                    Stamp(DesktopStepMailbox.LastingErrorReasonProperty, "temporary_error");
                    break;
                case "step_safe_to_repeat":
                    Stamp(DesktopStepMailbox.StepSafeToRepeatProperty, "true");
                    break;
                case "step_aborted_by_person":
                    Stamp(DesktopStepMailbox.StepAbortedByPersonProperty, "true");
                    break;
                case "wait_automatic_round":
                    Stamp(DesktopStepRetryState.WaitAutomaticRoundProperty, "1");
                    break;
                case "wait_person_only":
                    Stamp(DesktopStepRetryState.WaitPersonOnlyProperty, "true");
                    break;
                case "wait_handed_over":
                    Stamp(DesktopStepRetryState.WaitHandedOverProperty, "true");
                    break;
                case "account_limit_receipt":
                    Stamp("Tamma:BrainCell:AccountLimitReceipt", "{}");
                    break;
                case "answered_by_person":
                    Stamp(ElsaBrainCellBridgeService.PropAnsweredByPerson, "true");
                    break;
                case "delivery_refused":
                    Stamp(ElsaBrainCellBridgeService.PropDeliveryRefused, "push");
                    break;
                case "accepted_open_findings":
                    Stamp(BrainRunEndEvent.AcceptedOpenFindingsProperty, """["review"]""");
                    break;
                case "last_report":
                    Stamp(BrainRunEndEvent.LastReportProperty, """{"summary":"ok"}""");
                    break;
                case "unknown_brain_property":
                    Stamp("Tamma:BrainCell:CustomUnlistedMarker", "marker-value");
                    break;
                case "execution_log_sequence":
                    inst.WorkflowState.ExecutionLogSequence = 1;
                    break;
                case "activity_execution_context":
                    foreach (var ctx in savedContexts)
                        inst.WorkflowState.ActivityExecutionContexts.Add(ctx);
                    break;
                case "executing_substatus":
                    inst.SubStatus = WorkflowSubStatus.Executing;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Executing;
                    break;
                case "suspended_substatus":
                    inst.SubStatus = WorkflowSubStatus.Suspended;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Suspended;
                    break;
            }
        });

        if (evidenceKind == "pending_fence_claim")
        {
            var lease = (await fence.AcquireAsync(childId, createIfMissing: true, default))!;
            await fence.TryClaimBookmarkAsync(
                childId, lease.Generation, "bm-prev", "{}",
                allowUnclaimedRecovery: true,
                deleteBookmarkFallback: _ => Task.FromResult(true),
                default);
        }

        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId,
            Caller = Caller(Pool),
            ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        cont.StatusCode.Should().Be(503);
        cont.Error.Should().Be("instance_unavailable");

        // Existing child row must remain the exact same row (not deleted and recreated) with its marker intact.
        using (var scope = cell.Services.CreateScope())
        {
            var stillThere = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter { Id = childId })).FirstOrDefault();
            stillThere.Should().NotBeNull($"existing child with {evidenceKind} must never be deleted");
            stillThere!.CreatedAt.Should().Be(sentinelCreatedAt,
                $"existing child with {evidenceKind} must keep its original row rather than being deleted and recreated");
            if (stampedProp is { } sp)
            {
                stillThere.WorkflowState.Properties.Should().ContainKey(sp.Key);
                stillThere.WorkflowState.Properties[sp.Key].ToString().Should().Be(sp.Value);
            }
        }
    }

    [Test]
    public async Task Cancel_DoneActions_ReturnsUnionOfSummaryAndVisibleEventLedger()
    {
        await using var cell = await CreateCellAsync();
        var root = await StartWithRunIdAsync(cell, "plan", "run-done-union");

        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            // Summary has "push" only; visible event ledger has "open_pull_request" only.
            inst.WorkflowState.Properties[DesktopStepMailbox.DoneActionsSummaryProperty] = """["push"]""";
            inst.WorkflowState.Properties[DesktopStepMailbox.EventsProperty] = JsonSerializer.Serialize(new[]
            {
                new DesktopRunEvent
                {
                    Seq = 1,
                    AtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Kind = DesktopRunEventKinds.ActionOutcome,
                    StageId = "first",
                    ActionKey = "open_pull_request",
                    ActionOutcome = "done",
                },
            }, BrainCellWire.Options);
        });

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-done-union",
            Caller = Caller(Pool),
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        cancelled.Value!.DoneActions.Should().Equal("open_pull_request", "push");
        cancelled.Value.DoneActionsIncomplete.Should().BeNull();
    }

    [Test]
    public async Task ParkedExpiry_GrandchildCreatedBeforeChildLocks_AbortsExpiryAndEndedAncestorBlocksChild()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("tree-race-root", Flow("",
                S("r1"),
                SampleSubFlows.Sub("sub_mid", "tree-race-mid"),
                S("r2"))),
            SampleSubFlows.File("tree-race-mid", Flow("",
                S("m1"),
                SampleSubFlows.Sub("sub_leaf", "tree-race-leaf"),
                S("m2")), contract: SampleSubFlows.NoInputs),
            SampleSubFlows.File("tree-race-leaf", Flow("", S("leaf_step")), contract: SampleSubFlows.NoInputs),
        }), change: services => services.AddSingleton<TimeProvider>(clock));

        var root = await StartWithRunIdAsync(cell, "tree-race-root", "run-tree-race");
        var atMid = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-tree-race", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "r1", Receipt = Done(),
        }, default));
        atMid.Ok.Should().BeTrue();
        var mid = ((InternalCellDecision.SpawnSubWorkflows)atMid.Value!.Decision).Body.Children.Single();

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await SetUpdatedAtAsync(cell, mid.ElsaInstanceId, past);

        // Idle age expiry is disabled and leaves root and mid running; client-triggered expiry
        // still honors the same child lock guard.
        var expired = await ExpireAsync(cell, root.ElsaInstanceId,
            BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours));
        expired.Should().BeFalse("idle age expiry is disabled");

        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await ReadStateAsync(cell, mid.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // A running child under an already-ended (expired or cancelled) ancestor must never advance.
        foreach (var endedReason in new[] { ElsaBrainCellBridgeService.RunExpiredCode, "cancelled" })
        {
            var r2 = await StartWithRunIdAsync(cell, "tree-race-root", $"run-ended-anc-{endedReason}");
            var spawned2 = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = $"run-ended-anc-{endedReason}", Caller = Caller(Pool), ElsaInstanceId = r2.ElsaInstanceId,
                BookmarkToken = r2.BookmarkToken, StepSeq = 1, StageId = "r1", Receipt = Done(),
            }, default));
            var c2 = ((InternalCellDecision.SpawnSubWorkflows)spawned2.Value!.Decision).Body.Children.Single();

            await MutateInstanceAsync(cell, r2.ElsaInstanceId, inst =>
            {
                inst.Status = WorkflowStatus.Finished;
                inst.SubStatus = WorkflowSubStatus.Cancelled;
                inst.WorkflowState.Status = WorkflowStatus.Finished;
                inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.Halt,
                    StageId = "r1",
                    ReasonCode = endedReason,
                    Message = "ended",
                });
            });

            var nextChild = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = $"run-ended-anc-{endedReason}", Caller = Caller(Pool), ElsaInstanceId = c2.ElsaInstanceId,
                BookmarkToken = c2.BookmarkToken, StepSeq = 1, StageId = "m1", Receipt = Done(),
            }, default));
            nextChild.Ok.Should().BeFalse($"child under already-{endedReason} ancestor must never advance on next-step");
            (await ReadStateAsync(cell, c2.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
            DesktopStepMailbox.Read((await ReadStateAsync(cell, c2.ElsaInstanceId)).Properties[DesktopStepMailbox.DirectiveProperty])!
                .StageId.Should().Be("m1");

            var contChild = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = $"run-ended-anc-{endedReason}", Caller = Caller(Pool), ElsaInstanceId = c2.ElsaInstanceId,
            }, default));
            contChild.Ok.Should().BeFalse($"child under already-{endedReason} ancestor must not continue as active");
        }
    }

    [Test]
    public async Task ParkedExpiry_RootInterruptedAfterCancelAsync_RecoveryKeepsRunExpiredReasonAndOpenActions()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var watchedRootId = new string?[1];
        var failRootExport = false;
        var rootExports = 0;

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("exp-root-outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("deliver", "exp-root-child"),
                S("after_parent"))),
            SampleSubFlows.File("exp-root-child", Flow("",
                """{ "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
                S("after_child")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            DecorateWorkflowRuntime(services, inner =>
                FaultingExportRuntimeProxy.Wrap(inner, instanceId =>
                {
                    if (watchedRootId[0] is { } rid
                        && string.Equals(instanceId, rid, StringComparison.Ordinal)
                        && failRootExport
                        && Interlocked.Increment(ref rootExports) == 2)
                        throw new InvalidOperationException("root_end_export_failed");
                }));
        });

        var startReq = StartRequest("exp-root-outer", Pool);
        startReq.Capabilities.Add("calls_and_fill");
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        var atChildren = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await SetUpdatedAtAsync(cell, childId, past);

        // Simulate a root interrupted mid-expiry after CancelAsync (with PropCancelRequested = "run_expired"
        // and its child already cancelled with ParentExpiredCode): cancel-recovery sweep finishes it cleanly.
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode;
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });
        await MutateInstanceAsync(cell, childId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.ParentExpiredCode;
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await svc.SweepOnceAsync(default)).Should().BeGreaterThanOrEqualTo(1);

        var recoveredRoot = await ReadStateAsync(cell, root.ElsaInstanceId);
        recoveredRoot.Status.Should().Be(WorkflowStatus.Finished);
        var halt = DesktopStepMailbox.Read(recoveredRoot.Properties[DesktopStepMailbox.DirectiveProperty])!;
        halt.ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);
        halt.OpenActions.Should().Contain("push");
        DesktopEventLedger.ReadEvents(recoveredRoot).Should().Contain(e =>
            e.Kind == DesktopRunEventKinds.ParkedExpired && e.ReasonCode == ElsaBrainCellBridgeService.CellDeadlineCode);
    }

    [Test]
    public async Task ParkedExpiry_AndRetention_WithThreeFinishedFanOuts_SucceedWithinMinimumLockPool()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var bounded = new BoundedPoolDistributedLockProvider(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        var fence = new InMemoryRunClaimFence();

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("fan3-root", Flow("",
                S("f1_prep"),
                """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f2_prep"),
                """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f3_prep"),
                """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("park_here"))),
            SampleSubFlows.File("fan3-leaf", Flow("", S("leaf_work")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(bounded);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<DesktopCellRetentionMetrics>();
        });

        var startReq = StartRequest("fan3-root", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.ForEachFlows);
        var cur = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;

        // Complete 3 sequential fan-outs of 8 children each = 24 finished descendants + 1 root = 25 instances (> MinLockPoolSize 24).
        foreach (var (prepStage, fanStage) in new[] { ("f1_prep", "f1"), ("f2_prep", "f2"), ("f3_prep", "f3") })
        {
            var spawnedRes = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = cur.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = 1, StageId = prepStage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 8 },
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
            }, default));
            spawnedRes.Ok.Should().BeTrue($"{spawnedRes.StatusCode} {spawnedRes.Error}");
            var spawned = spawnedRes.Value!;
            var children = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children;
            children.Should().HaveCount(8);

            var childResults = new List<InternalChildResult>();
            foreach (var ch in children)
            {
                var done = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = ch.ElsaInstanceId,
                    BookmarkToken = ch.BookmarkToken, StepSeq = 1, StageId = "leaf_work", Receipt = Done(),
                    Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
                }, default));
                done.Ok.Should().BeTrue();
                done.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
                childResults.Add(new InternalChildResult
                {
                    ElsaInstanceId = ch.ElsaInstanceId,
                    Outcome = ChildOutcome.Completed,
                });
            }

            var afterFan = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = spawned.ElsaInstanceId,
                BookmarkToken = spawned.BookmarkToken, StepSeq = 1, StageId = fanStage,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ExecutedRole = BrainRole.Developer,
                    Items = children.Select(ch => new StepReceiptItem { Id = ch.Target, Status = CatalogTargets.Succeeded }).ToList(),
                },
                Children = childResults,
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
            }, default));
            afterFan.Ok.Should().BeTrue($"{afterFan.StatusCode} {afterFan.Error}");
            cur = afterFan.Value!;
        }

        // Verify 25 instances exist (1 running root + 24 finished children).
        using (var scope = cell.Services.CreateScope())
        {
            var all = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).ToList();
            all.Should().HaveCount(25);
        }

        // Age every instance past the parked-run deadline.
        var parkedPast = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            foreach (var inst in (await store.FindManyAsync(new WorkflowInstanceFilter())).ToList())
            {
                inst.UpdatedAt = parkedPast;
                await store.SaveAsync(inst);
            }
        }

        // Part 1: Idle age expiry is disabled; cancel the root explicitly within the minimum lock pool.
        var expired = await ExpireAsync(cell, cur.ElsaInstanceId,
            BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), BrainCellOptions.DefaultParkedRunHours));
        expired.Should().BeFalse("running runs are never ended by age");
        (await ReadStateAsync(cell, cur.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        var cancelRoot = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = cur.ElsaInstanceId,
        }, default));
        cancelRoot.Ok.Should().BeTrue($"{cancelRoot.StatusCode} {cancelRoot.Error}");
        bounded.PeakConcurrentLeases.Should().BeLessThanOrEqualTo(PostgresAdvisoryDistributedLockProvider.MaxTreeLocks);
        (await ReadStateAsync(cell, cur.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        // Part 2: Advance time past retention cutoffs; retention must delete all 25 instances in bounded lock groups within MinLockPoolSize.
        clock.Advance(TimeSpan.FromDays(60));

        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        var deleted = await retention.SweepOnceAsync(default);
        deleted.Should().Be(25, "retention must delete the entire 25-instance tree in bounded lock groups");
        bounded.PeakConcurrentLeases.Should().BeLessThanOrEqualTo(PostgresAdvisoryDistributedLockProvider.MaxTreeLocks);
        using (var scope = cell.Services.CreateScope())
        {
            var remaining = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).ToList();
            remaining.Should().BeEmpty();
        }
    }

    [Test]
    public async Task ParkedSweep_BlockedPrefix_SameTimestampPageSizeOne_AndRestartAfterFirstSweep()
    {
        // Sub-test 1a: Idle runs are never ended by BrainCellParkedRunService.
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            await using var cell = await CreateCellAsync(services => services.AddSingleton<TimeProvider>(clock));

            var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 5));
            var templateIdle = await StartWithRunIdAsync(cell, "plan", "run-500-idle-healthy");
            await MutateInstanceAsync(cell, templateIdle.ElsaInstanceId, inst => inst.UpdatedAt = past);

            var svc = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance);

            (await svc.SweepOnceAsync(default)).Should().Be(0, "running runs without cancel mark stay open");
            (await ReadStateAsync(cell, templateIdle.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        }

        // Sub-test 1b: 500 blocked CANCEL candidates ahead of 1 healthy cancel candidate (small limits).
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero));
            var lockProvider = new SelectiveBlockingLockProvider();
            await using var cell = await CreateCellAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IDistributedLockProvider>(lockProvider);
            });

            var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 5));
            var templateCancel = await StartWithRunIdAsync(cell, "plan", "run-500-cancel-healthy");
            await MutateInstanceAsync(cell, templateCancel.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                inst.UpdatedAt = past.AddSeconds(600);
            });

            using (var scope = cell.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var srcCancel = (await store.FindManyAsync(new WorkflowInstanceFilter { Id = templateCancel.ElsaInstanceId })).Single();
                var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
                var cancelJson = serializer.Serialize(srcCancel.WorkflowState);

                for (var i = 0; i < 500; i++)
                {
                    var idC = $"tbr-blocked-cancel-{i:D4}";
                    var stC = serializer.Deserialize(cancelJson);
                    stC.Id = idC;
                    await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
                    {
                        Id = idC, DefinitionId = srcCancel.DefinitionId, DefinitionVersionId = srcCancel.DefinitionVersionId,
                        Version = srcCancel.Version, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                        CreatedAt = past.AddSeconds(i), UpdatedAt = past.AddSeconds(i), WorkflowState = stC,
                    });
                    lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(idC));
                }
            }

            var svc = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance)
            {
                MaxCandidatesPerSweep = 10,
                PageSize = 5,
                MaxScannedPerSweep = 10,
                InitialOffsetPicker = _ => 0,
            };

            var closed = 0;
            for (var round = 0; round < 120; round++)
            {
                closed += await svc.SweepOnceAsync(default);
                if (closed >= 1) break;
            }
            closed.Should().BeGreaterThanOrEqualTo(1, "cancel sweep must advance past 500 blocked rows even when quota is used up");
            (await ReadStateAsync(cell, templateCancel.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        }

        // Sub-test 2: Five rows with the EXACT same timestamp and PageSize = 1 (both cancel and idle).
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 6, 2, 12, 0, 0, TimeSpan.Zero));
            await using var cell = await CreateCellAsync(services => services.AddSingleton<TimeProvider>(clock));
            var sameAt = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 3));

            var idleIds = new List<string>();
            var cancelIds = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var rI = await StartWithRunIdAsync(cell, "plan", $"run-same-idle-{i}");
                await SetUpdatedAtAsync(cell, rI.ElsaInstanceId, sameAt);
                idleIds.Add(rI.ElsaInstanceId);

                var rC = await StartWithRunIdAsync(cell, "plan", $"run-same-cancel-{i}");
                await MutateInstanceAsync(cell, rC.ElsaInstanceId, inst =>
                {
                    inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                    inst.UpdatedAt = sameAt;
                });
                cancelIds.Add(rC.ElsaInstanceId);
            }

            var svc = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance)
            {
                MaxCandidatesPerSweep = 2,
                PageSize = 1,
                MaxScannedPerSweep = 1,
                InitialOffsetPicker = _ => 0,
            };

            for (var round = 0; round < 20; round++)
                await svc.SweepOnceAsync(default);

            foreach (var id in cancelIds)
                (await ReadStateAsync(cell, id)).Status.Should().Be(WorkflowStatus.Finished,
                    $"every same-timestamp cancel row ({id}) must be visited with PageSize=1");
            foreach (var id in idleIds)
                (await ReadStateAsync(cell, id)).Status.Should().Be(WorkflowStatus.Running,
                    $"idle row ({id}) must remain open");
        }

        // Sub-test 3: Restart after EACH first sweep with a deterministic series of starting offsets
        // reaches healthy runs behind a blocked prefix.
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 6, 3, 12, 0, 0, TimeSpan.Zero));
            var lockProvider = new SelectiveBlockingLockProvider();
            await using var cell = await CreateCellAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IDistributedLockProvider>(lockProvider);
            });

            var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 3));
            for (var i = 0; i < 10; i++)
            {
                var bi = await StartWithRunIdAsync(cell, "plan", $"run-restart-bi-{i}");
                await SetUpdatedAtAsync(cell, bi.ElsaInstanceId, past.AddSeconds(i));
                lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(bi.ElsaInstanceId));

                var bc = await StartWithRunIdAsync(cell, "plan", $"run-restart-bc-{i}");
                await MutateInstanceAsync(cell, bc.ElsaInstanceId, inst =>
                {
                    inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                    inst.UpdatedAt = past.AddSeconds(i);
                });
                lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(bc.ElsaInstanceId));
            }
            var healthyIdle = await StartWithRunIdAsync(cell, "plan", "run-restart-hi");
            await SetUpdatedAtAsync(cell, healthyIdle.ElsaInstanceId, past.AddSeconds(100));
            var healthyCancel = await StartWithRunIdAsync(cell, "plan", "run-restart-hc");
            await MutateInstanceAsync(cell, healthyCancel.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                inst.UpdatedAt = past.AddSeconds(100);
            });

            var closed = 0;
            foreach (var startOffset in new[] { 0, 10, 20, 21 })
            {
                var fresh = new BrainCellParkedRunService(
                    cell.Services.GetRequiredService<IServiceScopeFactory>(),
                    cell.Services.GetRequiredService<BrainCellOptions>(),
                    clock,
                    NullLogger<BrainCellParkedRunService>.Instance)
                {
                    MaxCandidatesPerSweep = 2,
                    PageSize = 2,
                    MaxScannedPerSweep = 2,
                    InitialOffsetPicker = count => Math.Min(startOffset, count - 1),
                };
                closed += await fresh.SweepOnceAsync(default);
            }

            closed.Should().BeGreaterThanOrEqualTo(1, "restarting after each first sweep with varying starting offsets reaches healthy cancel runs");
            (await ReadStateAsync(cell, healthyCancel.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
            (await ReadStateAsync(cell, healthyIdle.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        }
    }

    [Test]
    public async Task ParkedExpiry_TwoSiblings_UnreadableSecondSiblingWritesNothingToFirst()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var failSiblingId = new string?[1];

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("sib-root", Flow("",
                S("prep"),
                """{ "stage_id": "fan", "title": "Fan", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "prep", "max": 4, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "sib-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("after"))),
            SampleSubFlows.File("sib-leaf", Flow("", S("leaf_work")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (failSiblingId[0] is { } sid && string.Equals(filter.Id, sid, StringComparison.Ordinal))
                        throw new InvalidOperationException("sibling_load_failed");
                }));
        });

        var startReq = StartRequest("sib-root", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.ForEachFlows);
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        var atFan = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 },
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
        }, default));
        var siblings = ((InternalCellDecision.SpawnSubWorkflows)atFan.Value!.Decision).Body.Children
            .OrderBy(c => c.ElsaInstanceId, StringComparer.Ordinal).ToList();
        siblings.Should().HaveCount(2);

        // First sibling (in lock order) has a pending cancel mark; second sibling fails to load.
        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await MutateInstanceAsync(cell, siblings[0].ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            inst.UpdatedAt = past;
        });
        await SetUpdatedAtAsync(cell, siblings[1].ElsaInstanceId, past);

        failSiblingId[0] = siblings[1].ElsaInstanceId;
        var cancelRes = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        cancelRes.StatusCode.Should().Be(503);

        // Nothing must have been written to sibling 0 when sibling 1 could not be read!
        (await ReadStateAsync(cell, siblings[0].ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "all children must be verified readable before writing to any sibling");
        (await ReadStateAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task DoneActions_FullLedgerEviction_PromotesVisibleDoneActionsBeforeCutting()
    {
        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("evict-flow", Flow("",
                """{ "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
                S("after"))),
        }));

        var startReq = StartRequest("evict-flow", Pool);
        startReq.Capabilities.Add("calls_and_fill");
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        var atAfter = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "push_step",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done },
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        atAfter.Ok.Should().BeTrue();

        // Remove summary BEFORE eviction (simulating a pre-summary run with full visible ledger from seq 1),
        // then append enough non-action events to evict the original push event past the 256-event window.
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties.Remove(DesktopStepMailbox.DoneActionsSummaryProperty);
            for (var i = 0; i < DesktopStepMailbox.MaxEventsPerRun + 5; i++)
            {
                DesktopEventLedger.AppendTo(inst.WorkflowState.Properties, new DesktopRunEvent
                {
                    AtMs = 10_000 + i,
                    Kind = DesktopRunEventKinds.Continued,
                    StageId = "after",
                });
            }
        });

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue();
        cancelled.Value!.DoneActions.Should().Contain("push",
            "visible done actions must be promoted to the summary before old events are evicted");
        cancelled.Value.DoneActionsIncomplete.Should().BeNull();
    }

    [Test]
    public async Task ChildLoad_UnreadablePendingStep_LogsOperationAndErrorTypeOnly()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var logSink = new CapturingLoggerProvider();

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
        });

        var root = await StartWithRunIdAsync(cell, "outer", "run-secret-unreadable");
        var atChildren = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-secret-unreadable", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default));
        var childId = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Value!.Decision).Body.Children.Single().ElsaInstanceId;

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, root.ElsaInstanceId, past);
        await MutateInstanceAsync(cell, childId, inst =>
        {
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{broken-json";
            inst.UpdatedAt = past;
        });

        logSink.Messages.Clear();
        var expired = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-secret-unreadable", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = atChildren.Value!.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = true,
        }, default));
        expired.Ok.Should().BeFalse();

        var warnLogs = logSink.Messages.Where(m => m.Category.Contains("BrainCellBridgeService", StringComparison.Ordinal)).ToList();
        warnLogs.Should().Contain(m => m.Text.Contains("respond", StringComparison.Ordinal)
                                       && m.Text.Contains(nameof(JsonException), StringComparison.Ordinal));
        warnLogs.Should().NotContain(m => m.Text.Contains("run-secret-unreadable", StringComparison.Ordinal)
                                          || m.Text.Contains(childId, StringComparison.Ordinal),
            "unreadable step/wait logs must contain operation and error type only, never run or instance id");
    }

    [Test]
    public async Task ListActiveAndOpen_BrainRootWithUnrelatedPropertiesAndRetiredCatalogDef_MarksMoreTrue()
    {
        await using var cell = await CreateCellAsync();
        var otherCaller = new InternalCaller
        {
            TenantId = "99999999-9999-9999-9999-999999999999",
            SeatId = "seat-other-unrelated",
            SeatTier = SeatTier.Pro,
            Pool = Pool,
        };

        // Case 1: Coded Brain root with non-empty unrelated properties and no owner marks lists incomplete.
        var codedRoot = await StartWithRunIdAsync(cell, "plan", "run-unrelated-props");
        await MutateInstanceAsync(cell, codedRoot.ElsaInstanceId, inst =>
        {
            inst.DefinitionId = DesktopCyclePolicy.RootWorkflowId;
            inst.WorkflowState.DefinitionId = DesktopCyclePolicy.RootWorkflowId;
            inst.WorkflowState.Properties.Clear();
            inst.WorkflowState.Properties["Elsa:CustomMarker"] = "value";
        });

        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running coded Brain root with unrelated properties and no owner marks /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running coded Brain root with unrelated properties and no owner marks /open incomplete");

        // Case 2: Retired catalog definition (not in the active flow index, still declaring CatalogSpec in the definition store).
        const string retiredFlowId = "retired-catalog-flow";
        using (var scope = cell.Services.CreateScope())
        {
            var defs = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionStore>();
            await defs.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = "retired-cat-ver-1",
                DefinitionId = retiredFlowId,
                Version = 1,
                IsPublished = false,
                IsLatest = true,
                CustomProperties = new Dictionary<string, object> { [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.CatalogSpec] = "{}" },
            });
        }
        await MutateInstanceAsync(cell, codedRoot.ElsaInstanceId, inst =>
        {
            inst.DefinitionId = retiredFlowId;
            inst.DefinitionVersionId = "retired-cat-ver-1";
            inst.WorkflowState.DefinitionId = retiredFlowId;
            inst.WorkflowState.DefinitionVersionId = "retired-cat-ver-1";
            inst.WorkflowState.Properties.Clear();
            inst.WorkflowState.Properties["Elsa:CustomMarker"] = "value";
        });

        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running retired catalog Brain root with unrelated properties and no owner marks /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a running retired catalog Brain root with unrelated properties and no owner marks /open incomplete");

        // Case 3: Non-Brain workflow (unprefixed instance id) does not mark Brain lists incomplete.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            await store.DeleteAsync(new WorkflowInstanceFilter { Id = codedRoot.ElsaInstanceId });
            const string nonBrainId = "non-brain-instance-1";
            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = nonBrainId,
                DefinitionId = "non-brain-background-workflow",
                DefinitionVersionId = "non-brain-ver-1",
                Version = 1,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = nonBrainId,
                    DefinitionId = "non-brain-background-workflow",
                    DefinitionVersionId = "non-brain-ver-1",
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    Properties = new Dictionary<string, object> { ["Elsa:CustomMarker"] = "value" },
                },
            });
        }

        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeFalse("an unrelated non-Brain workflow must not mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeFalse("an unrelated non-Brain workflow must not mark /open incomplete");
    }

    [Test]
    public async Task Retention_EndedLargeTreeInterruptedBetweenBatches_CompletesOnRepeat_AndActiveLargeTreeIsLeftUntouched()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var bounded = new BoundedPoolDistributedLockProvider(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        var fence = new InMemoryRunClaimFence();
        var logSink = new CapturingLoggerProvider();
        var bulkDeleteCount = 0;
        var failOnBulkDeleteCall = 0;

        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("ret-fan3-root", Flow("",
                S("f1_prep"),
                """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "ret-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f2_prep"),
                """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "ret-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f3_prep"),
                """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "ret-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("park_here"))),
            SampleSubFlows.File("ret-fan3-leaf", Flow("", S("leaf_work")), contract: SampleSubFlows.NoInputs),
        }), change: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(bounded);
            services.AddSingleton<IRunClaimFence>(fence);
            services.AddSingleton<DesktopCellRetentionMetrics>();
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
            DecorateInstanceManager(services, inner =>
                FaultingInstanceManagerProxy.Wrap(inner, () =>
                {
                    var call = Interlocked.Increment(ref bulkDeleteCount);
                    if (failOnBulkDeleteCall > 0 && call == failOnBulkDeleteCall)
                        throw new InvalidOperationException("simulated_kill_between_retention_batches");
                }));
        });

        var startReq = StartRequest("ret-fan3-root", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.ForEachFlows);
        var cur = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;

        foreach (var (prepStage, fanStage) in new[] { ("f1_prep", "f1"), ("f2_prep", "f2"), ("f3_prep", "f3") })
        {
            var spawned = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = cur.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = 1, StageId = prepStage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 8 },
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
            }, default))).Value!;
            var children = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children;
            var childResults = new List<InternalChildResult>();
            foreach (var ch in children)
            {
                (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = ch.ElsaInstanceId,
                    BookmarkToken = ch.BookmarkToken, StepSeq = 1, StageId = "leaf_work", Receipt = Done(),
                    Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
                }, default))).Ok.Should().BeTrue();
                childResults.Add(new InternalChildResult { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed });
            }
            cur = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = spawned.ElsaInstanceId,
                BookmarkToken = spawned.BookmarkToken, StepSeq = 1, StageId = fanStage,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer,
                    Items = children.Select(ch => new StepReceiptItem { Id = ch.Target, Status = CatalogTargets.Succeeded }).ToList(),
                },
                Children = childResults,
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
            }, default))).Value!;
        }

        // Age the active tree (running root + 24 finished leaves = 25 instances > MaxTreeLocks 17) past retention.
        clock.Advance(TimeSpan.FromDays(60));
        logSink.Messages.Clear();

        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            cell.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DesktopCellRetentionService>>());

        // Part 1: Active tree is never deleted by retention (running runs are never ended by age)
        // and retention logs never include instance ids.
        var activeDeleted = await retention.SweepOnceAsync(default);
        activeDeleted.Should().Be(0, "an active tree must never be deleted by retention");
        List<string> allIds;
        using (var scope = cell.Services.CreateScope())
        {
            var all = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).ToList();
            all.Should().HaveCount(25, "every member of an active oversized tree must stay intact");
            allIds = all.Select(i => i.Id).ToList();
        }
        var retentionLogs = logSink.Messages.Where(m => m.Category.Contains("DesktopCellRetentionService", StringComparison.Ordinal)).ToList();
        foreach (var id in allIds)
            retentionLogs.Should().NotContain(m => m.Text.Contains(id, StringComparison.Ordinal),
                "retention logs must never include instance ids");

        // Part 2: End the root so every member is cleanly finished, then interrupt between batch 1 and batch 2.
        var doneRoot = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = 1, StageId = "park_here", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
        }, default));
        doneRoot.Ok.Should().BeTrue();
        clock.Advance(TimeSpan.FromDays(60));

        bulkDeleteCount = 0;
        failOnBulkDeleteCall = 2;
        bounded.ResetPeak();
        await retention.SweepOnceAsync(default);
        bounded.PeakConcurrentLeases.Should().BeLessThanOrEqualTo(PostgresAdvisoryDistributedLockProvider.MaxTreeLocks);

        int afterFirstBatch;
        using (var scope = cell.Services.CreateScope())
        {
            var remaining = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).ToList();
            remaining.Should().Contain(i => i.Id == cur.ElsaInstanceId, "root remains until the final group");
            remaining.Count.Should().BeGreaterThan(0).And.BeLessThan(25, "batch 1 deleted a bounded group of finished leaves");
            afterFirstBatch = remaining.Count;
        }

        // Repeat sweep finishes deleting the remaining instances.
        failOnBulkDeleteCall = 0;
        var remainderDeleted = await retention.SweepOnceAsync(default);
        remainderDeleted.Should().Be(afterFirstBatch);
        using (var scope = cell.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindManyAsync(new WorkflowInstanceFilter())).Should().BeEmpty();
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

        // Finish the run so retention selects it, then advance past idle cutoff (46h) while staying below hard max age (166h).
        (await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-ret-advance", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default))).Ok.Should().BeTrue();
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

    [TestCase("root", "continue")]
    [TestCase("root", "respond_resume")]
    [TestCase("root", "respond_wait")]
    [TestCase("root", "cancel")]
    [TestCase("child", "continue")]
    [TestCase("child", "respond_resume")]
    [TestCase("child", "respond_wait")]
    [TestCase("child", "cancel")]
    [TestCase("child_direct", "continue")]
    [TestCase("child_direct", "respond_resume")]
    [TestCase("child_direct", "respond_wait")]
    [TestCase("child_direct", "cancel")]
    public async Task InterruptedExpiry_DirectCalls_ReturnRunExpiredOnFirstAndSecondCall_AndNextStepReturns409(
        string targetKind, string callKind)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var cell = await BuildCellAsync(Pool, SampleSubFlows.WithEngines(new[]
        {
            SampleSubFlows.File("exp-direct-outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("deliver", "exp-direct-child"),
                S("after_parent"))),
            SampleSubFlows.File("exp-direct-child", Flow("",
                """{ "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
                S("after_child")), contract: SampleSubFlows.NoInputs),
        }), change: services => services.AddSingleton<TimeProvider>(clock));

        var startReq = StartRequest("exp-direct-outer", Pool);
        startReq.Capabilities.Add("calls_and_fill");
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;
        var atChildren = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default))).Value!;
        var child = ((InternalCellDecision.SpawnSubWorkflows)atChildren.Decision).Body.Children.Single();

        // Simulate kill after saving PropCancelRequested = "run_expired"/"parent_expired" and CancelAsync,
        // before saving the terminal bridge directive.
        var targetId = targetKind == "root" ? root.ElsaInstanceId : child.ElsaInstanceId;
        var targetToken = targetKind == "root" ? atChildren.BookmarkToken : child.BookmarkToken;

        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            if (targetKind == "child_direct")
            {
                inst.Status = WorkflowStatus.Finished;
                inst.SubStatus = WorkflowSubStatus.Cancelled;
                inst.WorkflowState.Status = WorkflowStatus.Finished;
                inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.Halt,
                    StageId = "deliver",
                    ReasonCode = ElsaBrainCellBridgeService.RunExpiredCode,
                    Message = "There was no news from the computer for too long, so the run was closed.",
                });
            }
            else
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode;
                if (targetKind == "root")
                {
                    inst.Status = WorkflowStatus.Finished;
                    inst.SubStatus = WorkflowSubStatus.Cancelled;
                    inst.WorkflowState.Status = WorkflowStatus.Finished;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                }
            }
        });
        if (targetKind is "child" or "child_direct")
        {
            await MutateInstanceAsync(cell, child.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.ParentExpiredCode;
                inst.Status = WorkflowStatus.Finished;
                inst.SubStatus = WorkflowSubStatus.Cancelled;
                inst.WorkflowState.Status = WorkflowStatus.Finished;
                inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            });
        }

        async Task<BrainCellResult<InternalCellDirectiveResponse>> InvokeTargetAsync() => callKind switch
        {
            "continue" => await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = targetId,
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
            }, default)),
            "respond_resume" => await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = targetId,
                BookmarkToken = targetToken, ResumeState = ResumeState.Suspended,
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
            }, default)),
            "respond_wait" => await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = targetId,
                BookmarkToken = targetToken, WaitId = "wait-1", Choice = "approve", AnsweredBy = AnsweredBy.User,
                Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
            }, default)),
            "cancel" => await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = targetId,
            }, default)),
            _ => throw new InvalidOperationException(callKind),
        };

        var first = await InvokeTargetAsync();
        first.Ok.Should().BeTrue($"{targetKind}/{callKind} first call: {first.StatusCode} {first.Error}");
        var firstHalt = first.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        firstHalt.Code.Should().Be(HaltCode.RunExpired, $"{targetKind}/{callKind} first call must return run_expired");
        firstHalt.ReasonCode.Should().Be(HaltReason.NoNews);
        firstHalt.OpenActions.Should().Contain("push");

        var second = await InvokeTargetAsync();
        second.Ok.Should().BeTrue($"{targetKind}/{callKind} second call: {second.StatusCode} {second.Error}");
        var secondHalt = second.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        secondHalt.Code.Should().Be(firstHalt.Code);
        secondHalt.Message.Should().Be(firstHalt.Message);
        secondHalt.ReasonCode.Should().Be(firstHalt.ReasonCode);
        secondHalt.OpenActions.Should().Equal(firstHalt.OpenActions);

        // next-step on an interrupted expired run still answers 409 instance_finished.
        var startReq2 = StartRequest("exp-direct-outer", Pool);
        startReq2.Capabilities.Add("calls_and_fill");
        var root2 = (await cell.Bridge(b => b.StartAsync(startReq2, default))).Value!;
        await MutateInstanceAsync(cell, root2.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode;
        });
        var nextRes = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq2.RunId, Caller = Caller(Pool), ElsaInstanceId = root2.ElsaInstanceId,
            BookmarkToken = root2.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, "calls_and_fill" },
        }, default));
        nextRes.StatusCode.Should().Be(409);
        nextRes.Error.Should().Be("instance_finished");
    }

    [Test]
    public async Task ParkedSweep_UpperBoundWrapsDespiteContinuousNewArrivals_AndMidRangeStartWrapsInSameSweep()
    {
        // Part 1: Continuous new rows arriving with newer timestamps do not stop a round from wrapping.
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
            var lockProvider = new SelectiveBlockingLockProvider();
            await using var cell = await CreateCellAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IDistributedLockProvider>(lockProvider);
            });

            var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 6));
            var b0 = await StartWithRunIdAsync(cell, "plan", "run-ub-0");
            var b1 = await StartWithRunIdAsync(cell, "plan", "run-ub-1");
            var b2 = await StartWithRunIdAsync(cell, "plan", "run-ub-2");
            await MutateInstanceAsync(cell, b0.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(10); });
            await MutateInstanceAsync(cell, b1.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(20); });
            await MutateInstanceAsync(cell, b2.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(30); });
            lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b0.ElsaInstanceId));
            lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b1.ElsaInstanceId));
            lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b2.ElsaInstanceId));

            var svc = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance)
            {
                MaxCandidatesPerSweep = 1,
                PageSize = 1,
                MaxScannedPerSweep = 1,
                InitialOffsetPicker = _ => 0,
            };

            // Sweep 1 visits b0 and fixes UpperBound at b2.
            (await svc.SweepOnceAsync(default)).Should().Be(0);

            // Insert an earlier healthy cancel-marked run BEHIND the current cursor (at past + 1s).
            var earlyHealthy = await StartWithRunIdAsync(cell, "plan", "run-ub-early");
            await MutateInstanceAsync(cell, earlyHealthy.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(1); });

            // Keep inserting brand-new blocked rows with newer timestamps before every sweep.
            var closed = 0;
            for (var step = 0; step < 6; step++)
            {
                var newcomer = await StartWithRunIdAsync(cell, "plan", $"run-ub-new-{step}");
                await MutateInstanceAsync(cell, newcomer.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(100 + step); });
                lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(newcomer.ElsaInstanceId));
                closed += await svc.SweepOnceAsync(default);
                if (closed >= 1) break;
            }

            closed.Should().Be(1, "round upper bound must wrap back to the start despite continuous newer arrivals");
            (await ReadStateAsync(cell, earlyHealthy.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        }

        // Part 2: Mid-range start wraps around in the SAME sweep when budget remains, stopping at the start point.
        {
            var clock = new MutableClock(new DateTimeOffset(2026, 7, 2, 12, 0, 0, TimeSpan.Zero));
            var lockProvider = new SelectiveBlockingLockProvider();
            await using var cell = await CreateCellAsync(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IDistributedLockProvider>(lockProvider);
            });

            var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 6));
            var healthyEarly = await StartWithRunIdAsync(cell, "plan", "run-wrap-0");
            await MutateInstanceAsync(cell, healthyEarly.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(0); });
            for (var i = 1; i < 5; i++)
            {
                var blocked = await StartWithRunIdAsync(cell, "plan", $"run-wrap-{i}");
                await MutateInstanceAsync(cell, blocked.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(i * 10); });
                lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(blocked.ElsaInstanceId));
            }

            var svc = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance)
            {
                MaxCandidatesPerSweep = 10,
                PageSize = 2,
                MaxScannedPerSweep = 10,
                InitialOffsetPicker = _ => 3,
            };

            (await svc.SweepOnceAsync(default)).Should().Be(1,
                "a mid-range start with remaining budget must wrap in the same sweep and reach earlier rows");
            (await ReadStateAsync(cell, healthyEarly.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        }
    }

    [Test]
    public async Task FinishedAncestor_BlocksRunningChild_WhileFinishedChildReturnsFinalAnswer()
    {
        await using var cell = await CreateCellAsync();

        // Case 1: Running child under a Finished/Finished ancestor with Complete directive must not advance.
        var root1 = await StartWithRunIdAsync(cell, "outer", "run-fin-anc-1");
        var spawned1 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-fin-anc-1", Caller = Caller(Pool), ElsaInstanceId = root1.ElsaInstanceId,
            BookmarkToken = root1.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var runningChild = ((InternalCellDecision.SpawnSubWorkflows)spawned1.Decision).Body.Children.Single();

        await MutateInstanceAsync(cell, root1.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "after",
            });
        });

        var nextRes = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-fin-anc-1", Caller = Caller(Pool), ElsaInstanceId = runningChild.ElsaInstanceId,
            BookmarkToken = runningChild.BookmarkToken, StepSeq = 1, StageId = runningChild.Step.StageId, Receipt = Done(),
        }, default));
        nextRes.StatusCode.Should().Be(409);
        nextRes.Error.Should().Be("instance_finished");
        (await ReadStateAsync(cell, runningChild.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        var contRunning = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-fin-anc-1", Caller = Caller(Pool), ElsaInstanceId = runningChild.ElsaInstanceId,
        }, default));
        contRunning.StatusCode.Should().Be(409);
        contRunning.Error.Should().Be("instance_finished");

        // Case 2: Already-finished child under a Finished/Finished ancestor still returns its final answer.
        var root2 = await StartWithRunIdAsync(cell, "outer", "run-fin-anc-2");
        var spawned2 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-fin-anc-2", Caller = Caller(Pool), ElsaInstanceId = root2.ElsaInstanceId,
            BookmarkToken = root2.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var child2 = ((InternalCellDecision.SpawnSubWorkflows)spawned2.Decision).Body.Children.Single();
        var child2Done = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-fin-anc-2", Caller = Caller(Pool), ElsaInstanceId = child2.ElsaInstanceId,
            BookmarkToken = child2.BookmarkToken, StepSeq = 1, StageId = child2.Step.StageId, Receipt = Done(),
        }, default));
        child2Done.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await MutateInstanceAsync(cell, root2.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "after",
            });
        });

        var contFinished = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-fin-anc-2", Caller = Caller(Pool), ElsaInstanceId = child2.ElsaInstanceId,
        }, default));
        contFinished.Ok.Should().BeTrue($"finished child under ended ancestor must return its final answer: {contFinished.StatusCode} {contFinished.Error}");
        contFinished.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task ParkedSweep_UnreadableInstanceRow_LogsWarningWithoutInstanceId()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var logSink = new CapturingLoggerProvider();
        string? brokenId = null;

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
            DecorateInstanceStore(services, inner =>
                FaultingInstanceStoreProxy.Wrap(inner, filter =>
                {
                    if (brokenId is not null
                        && (string.Equals(filter.Id, brokenId, StringComparison.Ordinal)
                            || (filter.Ids is { } ids && ids.Contains(brokenId))))
                        throw new InvalidOperationException("unreadable-row-detail");
                }));
        });

        var run = await StartWithRunIdAsync(cell, "plan", "run-sweep-log");
        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 2));
        await SetUpdatedAtAsync(cell, run.ElsaInstanceId, past);
        brokenId = run.ElsaInstanceId;

        logSink.Messages.Clear();
        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<BrainCellParkedRunService>>())
        {
            InitialOffsetPicker = _ => 0,
        };
        await svc.SweepOnceAsync(default);

        var sweepLogs = logSink.Messages.Where(m => m.Category.Contains("BrainCellParkedRunService", StringComparison.Ordinal)).ToList();
        sweepLogs.Should().Contain(m => m.Text.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        sweepLogs.Should().NotContain(m => m.Text.Contains(brokenId, StringComparison.Ordinal),
            "parked-run sweep warning logs must not include instance ids");
    }

    [Test]
    public async Task ListActiveAndOpen_RetiredInitOnlySeededBrainRoot_MarksMoreTrue_AndLoadsOnlyPinnedVersions()
    {
        var recordedFilters = new List<Elsa.Workflows.Management.Filters.WorkflowDefinitionFilter>();
        await using var cell = await CreateCellAsync(services =>
        {
            DecorateDefinitionStore(services, inner =>
                RecordingDefinitionStoreProxy.Wrap(inner, f => recordedFilters.Add(f)));
        });

        var otherCaller = new InternalCaller
        {
            TenantId = "99999999-9999-9999-9999-999999999999",
            SeatId = "seat-other-init-only",
            SeatTier = SeatTier.Pro,
            Pool = Pool,
        };

        const string initOnlyFlowId = "retired-init-only-flow";
        using (var scope = cell.Services.CreateScope())
        {
            var defs = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionStore>();
            // Seed two versions of the retired Init-only flow (no CatalogSpec on the definition row itself,
            // only the durable seed stamps written by WorkflowSeeder).
            await defs.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = "retired-init-ver-1",
                DefinitionId = initOnlyFlowId,
                Version = 1,
                IsPublished = false,
                IsLatest = false,
                CustomProperties = new Dictionary<string, object>
                {
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.SeededRowId] = "retired-init-ver-1",
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.FlowVersion] = "1.0.0",
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.FileSha256] = new string('a', 64),
                },
            });
            await defs.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = "retired-init-ver-2",
                DefinitionId = initOnlyFlowId,
                Version = 2,
                IsPublished = false,
                IsLatest = true,
                CustomProperties = new Dictionary<string, object>
                {
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.SeededRowId] = "retired-init-ver-2",
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.FlowVersion] = "2.0.0",
                    [Tamma.ElsaServer.BrainFlows.BrainFlowKeys.FileSha256] = new string('b', 64),
                },
            });
            // Non-Brain workflow definition without Brain seed stamps.
            await defs.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = "non-brain-def-ver-1",
                DefinitionId = "non-brain-plain-wf",
                Version = 1,
                IsPublished = true,
                IsLatest = true,
                CustomProperties = new Dictionary<string, object> { ["Custom:Key"] = "value" },
            });
        }

        var root = await StartWithRunIdAsync(cell, "plan", "run-init-only-ownerless");
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.DefinitionId = initOnlyFlowId;
            inst.DefinitionVersionId = "retired-init-ver-2";
            inst.WorkflowState.DefinitionId = initOnlyFlowId;
            inst.WorkflowState.DefinitionVersionId = "retired-init-ver-2";
            inst.WorkflowState.Properties.Clear();
            inst.WorkflowState.Properties["Elsa:CustomMarker"] = "value";
        });

        recordedFilters.Clear();
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a retired Init-only seeded Brain root with unrelated properties and no owner marks /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("a retired Init-only seeded Brain root with unrelated properties and no owner marks /open incomplete");

        recordedFilters.Should().BeEmpty(
            "prefix-based owner check identifies Brain roots by the tbr- prefix without scanning workflow definitions");

        // Prefixed root with missing pinned definition version still marks both lists incomplete.
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.DefinitionId = "non-brain-plain-wf";
            inst.DefinitionVersionId = "missing-version-id";
            inst.WorkflowState.DefinitionId = "non-brain-plain-wf";
            inst.WorkflowState.DefinitionVersionId = "missing-version-id";
            inst.WorkflowState.Properties.Clear();
            inst.WorkflowState.Properties["Elsa:CustomMarker"] = "value";
        });

        recordedFilters.Clear();
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an ownerless prefixed root whose pinned definition version is missing must mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an ownerless prefixed root whose pinned definition version is missing must mark /open incomplete");
        recordedFilters.Should().BeEmpty();

        // Prefixed root whose definition version belongs to another definition id still marks both lists incomplete.
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.DefinitionId = "other-workflow-id";
            inst.DefinitionVersionId = "non-brain-def-ver-1";
            inst.WorkflowState.DefinitionId = "other-workflow-id";
            inst.WorkflowState.DefinitionVersionId = "non-brain-def-ver-1";
            inst.WorkflowState.Properties.Clear();
            inst.WorkflowState.Properties["Elsa:CustomMarker"] = "value";
        });

        recordedFilters.Clear();
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an ownerless prefixed root whose pinned version belongs to another definition id must mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeTrue("an ownerless prefixed root whose pinned version belongs to another definition id must mark /open incomplete");
        recordedFilters.Should().BeEmpty();

        // Unrelated non-Brain workflow (unprefixed id) does not set more=true.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            await store.DeleteAsync(new WorkflowInstanceFilter { Id = root.ElsaInstanceId });
            const string plainNonBrainId = "non-brain-plain-inst-1";
            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
            {
                Id = plainNonBrainId,
                DefinitionId = "non-brain-plain-wf",
                DefinitionVersionId = "non-brain-def-ver-1",
                Version = 1,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = plainNonBrainId,
                    DefinitionId = "non-brain-plain-wf",
                    DefinitionVersionId = "non-brain-def-ver-1",
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    Properties = new Dictionary<string, object> { ["Elsa:CustomMarker"] = "value" },
                },
            });
        }

        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeFalse("an unrelated non-Brain workflow must not mark /active incomplete");
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = otherCaller }, default))).Value!.More
            .Should().BeFalse("an unrelated non-Brain workflow must not mark /open incomplete");
    }

    [Test]
    public async Task BackgroundRecovery_MarkedChildUnderEndedAncestor_CompletesChild_AndFaultedAncestorBlocksRunningChild()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var cell = await CreateCellAsync(services => services.AddSingleton<TimeProvider>(clock));

        // Part 1: Marked child under an already-finished ancestor is completed by the background sweep
        // without needing any direct call.
        var root1 = await StartWithRunIdAsync(cell, "outer", "run-bg-marked-child");
        var spawned1 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-bg-marked-child", Caller = Caller(Pool), ElsaInstanceId = root1.ElsaInstanceId,
            BookmarkToken = root1.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var child1 = ((InternalCellDecision.SpawnSubWorkflows)spawned1.Decision).Body.Children.Single();

        await MutateInstanceAsync(cell, root1.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "after",
            });
        });
        await MutateInstanceAsync(cell, child1.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "parent_cancelled";
        });

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            InitialOffsetPicker = _ => 0,
        };
        (await svc.SweepOnceAsync(default)).Should().BeGreaterThanOrEqualTo(1,
            "background cancel recovery must finish a marked child even when its ancestor has already ended");

        var child1After = await ReadStateAsync(cell, child1.ElsaInstanceId);
        child1After.Status.Should().Be(WorkflowStatus.Finished);
        child1After.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        child1After.Properties.Should().NotContainKey(ElsaBrainCellBridgeService.PropCancelRequested);
        DesktopStepMailbox.Read(child1After.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind
            .Should().Be(DesktopDirectiveKinds.Halt);

        // Part 2: A Finished/Faulted ancestor also blocks a running child from advancing.
        var root2 = await StartWithRunIdAsync(cell, "outer", "run-faulted-anc");
        var spawned2 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-faulted-anc", Caller = Caller(Pool), ElsaInstanceId = root2.ElsaInstanceId,
            BookmarkToken = root2.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var child2 = ((InternalCellDecision.SpawnSubWorkflows)spawned2.Decision).Body.Children.Single();

        await MutateInstanceAsync(cell, root2.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Faulted;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Faulted;
            inst.WorkflowState.Incidents.Add(new Elsa.Workflows.Models.ActivityIncident(
                "act-1", "node-1", "Test", "Faulted", null, clock.GetUtcNow()));
        });

        var nextChild2 = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-faulted-anc", Caller = Caller(Pool), ElsaInstanceId = child2.ElsaInstanceId,
            BookmarkToken = child2.BookmarkToken, StepSeq = 1, StageId = child2.Step.StageId, Receipt = Done(),
        }, default));
        nextChild2.StatusCode.Should().Be(409);
        nextChild2.Error.Should().Be("instance_finished");
        (await ReadStateAsync(cell, child2.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        var contChild2 = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-faulted-anc", Caller = Caller(Pool), ElsaInstanceId = child2.ElsaInstanceId,
        }, default));
        contChild2.StatusCode.Should().Be(409);
        contChild2.Error.Should().Be("instance_finished");
    }

    [Test]
    public async Task InterruptedExpiry_CallerWithoutTempRetryCapability_GetsSameFinalAnswerOnFirstAndSecondCall()
    {
        await using var cell = await CreateCellAsync();

        var startReq = StartRequest("plan", Pool);
        startReq.Capabilities.Add(BrainCellCapabilities.TemporaryErrorRetry);
        var root = (await cell.Bridge(b => b.StartAsync(startReq, default))).Value!;

        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode;
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        // Caller omits temporary_error_retry on both identical /continue calls: both must return the final ending.
        var firstContinue = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3 },
        }, default));
        firstContinue.Ok.Should().BeTrue($"first /continue without temp retry cap: {firstContinue.StatusCode} {firstContinue.Error}");
        var firstHalt = firstContinue.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        firstHalt.Code.Should().Be(HaltCode.RunExpired);

        var secondContinue = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3 },
        }, default));
        secondContinue.Ok.Should().BeTrue($"second identical /continue without temp retry cap must also return final ending: {secondContinue.StatusCode} {secondContinue.Error}");
        var secondHalt = secondContinue.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        secondHalt.Code.Should().Be(firstHalt.Code);
        secondHalt.Message.Should().Be(firstHalt.Message);

        // Same consistency on /respond (ResumeState.Suspended) without temporary_error_retry.
        var respondFinished = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = startReq.RunId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, ResumeState = ResumeState.Suspended,
            Capabilities = new List<string> { BrainCellCapabilities.FullV3 },
        }, default));
        respondFinished.Ok.Should().BeTrue($"finished run /respond without temp retry cap must return final ending: {respondFinished.StatusCode} {respondFinished.Error}");
        respondFinished.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code.Should().Be(HaltCode.RunExpired);
    }

    [Test]
    public async Task ListActiveAndOpen_UnreadableAndMissingOwnerLogs_OmitInstanceIds()
    {
        var logSink = new CapturingLoggerProvider();
        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logSink);
        });

        var unreadableRow = await StartWithRunIdAsync(cell, "plan", "run-log-unreadable");
        var missingOwnerRow = await StartWithRunIdAsync(cell, "plan", "run-log-missing-owner");

        // Trigger ReportUnreadableRows (payload Id mismatch) and RecordMissingOwnerRow (blank seat).
        await MutateInstanceAsync(cell, unreadableRow.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Id = "different-state-id";
        });
        await MutateInstanceAsync(cell, missingOwnerRow.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "";
        });

        logSink.Messages.Clear();
        (await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(Pool) }, default))).Value!.More.Should().BeTrue();
        (await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(Pool) }, default))).Value!.More.Should().BeTrue();

        var listLogs = logSink.Messages.Where(m => m.Category.Contains("BrainCellBridgeService", StringComparison.Ordinal)).ToList();
        listLogs.Should().Contain(m => m.Text.Contains("unreadable instance row", StringComparison.Ordinal));
        listLogs.Should().Contain(m => m.Text.Contains("missing owner metadata", StringComparison.Ordinal));
        listLogs.Should().NotContain(m =>
            m.Text.Contains(unreadableRow.ElsaInstanceId, StringComparison.Ordinal)
            || m.Text.Contains(missingOwnerRow.ElsaInstanceId, StringComparison.Ordinal),
            "list unreadable and missing-owner logs must never include instance ids");
    }

    [Test]
    public async Task ParkedSweep_CeilingMatchesByEqualityRegardlessOfIdCollationOrder()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero));
        var lockProvider = new SelectiveBlockingLockProvider();
        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 4));

        // Simulate PostgreSQL locale collation where "a_1" sorts BEFORE "a-2" at the same timestamp,
        // even though in .NET ordinal '_' (95) > '-' (45).
        var customOrderedIds = new List<(string Id, DateTimeOffset UpdatedAt)>();
        var customFence = new CustomOrderedSweepFence(customOrderedIds);

        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            services.AddSingleton<IRunClaimFence>(customFence);
        });

        var template = await StartWithRunIdAsync(cell, "plan", "run-collation-template");
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var src = (await store.FindManyAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId })).Single();
            var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            var stateJson = serializer.Serialize(src.WorkflowState);
            await store.DeleteAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId });

            foreach (var id in new[] { "tbr-a_1", "tbr-a-2" })
            {
                var st = serializer.Deserialize(stateJson);
                st.Id = id;
                st.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
                {
                    Id = id, DefinitionId = src.DefinitionId, DefinitionVersionId = src.DefinitionVersionId,
                    Version = src.Version, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                    CreatedAt = past, UpdatedAt = past, WorkflowState = st,
                });
            }
        }

        // In locale order: "tbr-a_1" comes first (blocked), "tbr-a-2" comes second (healthy, UpperBound).
        lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance("tbr-a_1"));
        customOrderedIds.Add(("tbr-a_1", past));
        customOrderedIds.Add(("tbr-a-2", past));

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            MaxCandidatesPerSweep = 1,
            PageSize = 1,
            MaxScannedPerSweep = 1,
            InitialOffsetPicker = _ => 0,
        };

        // Sweep 1 visits "tbr-a_1" (blocked); must NOT mistake "tbr-a_1" >= "tbr-a-2" as reaching the ceiling.
        (await svc.SweepOnceAsync(default)).Should().Be(0);
        // Sweep 2 advances to "tbr-a-2" and closes it.
        (await svc.SweepOnceAsync(default)).Should().Be(1,
            "ceiling check must not rely on .NET ordinal comparison against database collation order");
        (await ReadStateAsync(cell, "tbr-a-2")).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task FinishedChildUnderRetryEligibleRunningParent_RespondAndContinueReturnFinalAnswer_WhileOpenChildRequiresCapability()
    {
        await using var cell = await CreateCellAsync();

        // Case 1: Finished child under a still-running retry-eligible parent returns its final Complete
        // answer consistently on repeated /respond and /continue calls without temporary_error_retry.
        var startReq1 = StartRequest("outer", Pool);
        startReq1.Capabilities.Add(BrainCellCapabilities.TemporaryErrorRetry);
        var root1 = (await cell.Bridge(b => b.StartAsync(startReq1, default))).Value!;
        var spawned1 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = root1.ElsaInstanceId,
            BookmarkToken = root1.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default))).Value!;
        var child1 = ((InternalCellDecision.SpawnSubWorkflows)spawned1.Decision).Body.Children.Single();

        var child1Done = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = child1.ElsaInstanceId,
            BookmarkToken = child1.BookmarkToken, StepSeq = 1, StageId = child1.Step.StageId, Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        child1Done.Ok.Should().BeTrue();
        child1Done.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await ReadStateAsync(cell, root1.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // Omit temporary_error_retry, refusal_dispute, and refusal_flows so /respond exercises EndRefusalFlowAboveAsync.
        var capsWithoutRetry = new List<string> { BrainCellCapabilities.FullV3 };
        var resp1 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = child1.ElsaInstanceId,
            BookmarkToken = child1.BookmarkToken, ResumeState = ResumeState.Suspended,
            Capabilities = capsWithoutRetry,
        }, default));
        var resp2 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = child1.ElsaInstanceId,
            BookmarkToken = child1.BookmarkToken, ResumeState = ResumeState.Suspended,
            Capabilities = capsWithoutRetry,
        }, default));
        var cont1 = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = child1.ElsaInstanceId,
            Capabilities = capsWithoutRetry,
        }, default));
        var cont2 = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq1.RunId, Caller = Caller(Pool), ElsaInstanceId = child1.ElsaInstanceId,
            Capabilities = capsWithoutRetry,
        }, default));

        foreach (var (label, res) in new[] { ("respond#1", resp1), ("respond#2", resp2), ("continue#1", cont1), ("continue#2", cont2) })
        {
            res.Ok.Should().BeTrue($"{label} on finished child must return final answer: {res.StatusCode} {res.Error}");
            res.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>(label);
        }

        // Case 2: An OPEN child under a retry-eligible running parent still enforces 422 client_update_required.
        var startReq2 = StartRequest("outer", Pool);
        startReq2.Capabilities.Add(BrainCellCapabilities.TemporaryErrorRetry);
        var root2 = (await cell.Bridge(b => b.StartAsync(startReq2, default))).Value!;
        var spawned2 = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = startReq2.RunId, Caller = Caller(Pool), ElsaInstanceId = root2.ElsaInstanceId,
            BookmarkToken = root2.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
            Capabilities = new List<string> { BrainCellCapabilities.FullV3, BrainCellCapabilities.TemporaryErrorRetry },
        }, default))).Value!;
        var openChild = ((InternalCellDecision.SpawnSubWorkflows)spawned2.Decision).Body.Children.Single();

        var openRespond = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = startReq2.RunId, Caller = Caller(Pool), ElsaInstanceId = openChild.ElsaInstanceId,
            BookmarkToken = openChild.BookmarkToken, ResumeState = ResumeState.Suspended,
            Capabilities = capsWithoutRetry,
        }, default));
        openRespond.StatusCode.Should().Be(422);
        openRespond.Error.Should().Be("client_update_required");

        var openContinue = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = startReq2.RunId, Caller = Caller(Pool), ElsaInstanceId = openChild.ElsaInstanceId,
            Capabilities = capsWithoutRetry,
        }, default));
        openContinue.StatusCode.Should().Be(422);
        openContinue.Error.Should().Be("client_update_required");
    }

    [Test]
    public async Task BackgroundSweep_UnmarkedChildUnderEndedAncestor_StaysRunning()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var cell = await CreateCellAsync(services => services.AddSingleton<TimeProvider>(clock));

        var root = await StartWithRunIdAsync(cell, "outer", "run-unmarked-under-ended");
        var spawned = (await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-unmarked-under-ended", Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            BookmarkToken = root.BookmarkToken, StepSeq = 1, StageId = "start", Receipt = Done(),
        }, default))).Value!;
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 3));
        await MutateInstanceAsync(cell, root.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.UpdatedAt = past;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "after",
            });
        });
        await SetUpdatedAtAsync(cell, child.ElsaInstanceId, past);

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            InitialOffsetPicker = _ => 0,
        };
        (await svc.SweepOnceAsync(default)).Should().Be(0,
            "background sweep must not cancel or expire an unmarked child under an ended ancestor");

        var childAfter = await ReadStateAsync(cell, child.ElsaInstanceId);
        childAfter.Status.Should().Be(WorkflowStatus.Running);
        DesktopStepMailbox.Read(childAfter.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind
            .Should().Be(DesktopDirectiveKinds.Execute);
    }

    [TestCase("deleted")]
    [TestCase("updated")]
    public async Task ParkedSweep_WhenCeilingRowChangesMidRound_StillFinishesRoundAndReachesOlderRows(string ceilingChange)
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero));
        var lockProvider = new SelectiveBlockingLockProvider();
        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
        });

        var past = clock.GetUtcNow().AddHours(-(BrainCellOptions.DefaultParkedRunHours + 6));
        var b0 = await StartWithRunIdAsync(cell, "plan", $"run-ceil-{ceilingChange}-0");
        var b1 = await StartWithRunIdAsync(cell, "plan", $"run-ceil-{ceilingChange}-1");
        var b2 = await StartWithRunIdAsync(cell, "plan", $"run-ceil-{ceilingChange}-2");
        await MutateInstanceAsync(cell, b0.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(10); });
        await MutateInstanceAsync(cell, b1.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(20); });
        await MutateInstanceAsync(cell, b2.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(30); });
        lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b0.ElsaInstanceId));
        lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b1.ElsaInstanceId));
        lockProvider.BlockKey(WorkflowInstanceLock.KeyForInstance(b2.ElsaInstanceId));

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            MaxCandidatesPerSweep = 1,
            PageSize = 1,
            MaxScannedPerSweep = 1,
            InitialOffsetPicker = _ => 0,
        };

        // Sweep 1 visits b0 and fixes the round ceiling at b2.
        (await svc.SweepOnceAsync(default)).Should().Be(0);

        // Insert an older healthy row behind the current cursor.
        var earlyHealthy = await StartWithRunIdAsync(cell, "plan", $"run-ceil-{ceilingChange}-early");
        await MutateInstanceAsync(cell, earlyHealthy.ElsaInstanceId, inst => { inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled"; inst.UpdatedAt = past.AddSeconds(1); });

        // Mutate or remove the ceiling row b2 mid-round.
        if (ceilingChange == "deleted")
        {
            using var scope = cell.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .DeleteAsync(new WorkflowInstanceFilter { Id = b2.ElsaInstanceId });
        }
        else
        {
            await SetUpdatedAtAsync(cell, b2.ElsaInstanceId, past.AddSeconds(500));
        }

        // Subsequent sweeps visit b1, detect end of bounded round when b2 is no longer at ceiling,
        // wrap to the start of the next round, and close the older healthy row.
        var closed = 0;
        for (var i = 0; i < 6 && closed == 0; i++)
            closed += await svc.SweepOnceAsync(default);

        closed.Should().Be(1, $"round must still wrap and reach older rows when the ceiling row is {ceilingChange} mid-round");
        (await ReadStateAsync(cell, earlyHealthy.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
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
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => _inner.WaitUntilReadyAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
            => _inner.AcquireAsync(instanceId, createIfMissing, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
            => _inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct)
            => _inner.HasStoredInputAsync(instanceId, ct);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(
            string instanceId, long generation, string bookmarkId, string inputJson,
            bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct,
            string? acceptedAtInputKey = null)
            => _inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
            => _inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct)
            => _inner.ClearMissingInstanceClaimAsync(instanceId, generation, ct);
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
            => _inner.FindPendingClaimIdsAsync(instanceIds, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct)
            => _inner.PruneExpiredTombstonesAsync(olderThan, ct);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct)
            => _inner.GetCurrentTimeAsync(ct);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct)
            => _inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(
            TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => _inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(
            TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => _inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task RecordSweepBackoffAsync(
            string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
            => _inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct);
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct)
            => _inner.ReleaseSweepLeaseAsync(instanceId, leaseUntil, ct);
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct)
            => _inner.SyncDueAtAsync(instanceId, generation, dueAt, ct);
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct)
            => _inner.BackfillDueAtAsync(instanceId, dueAt, ct);
        public Task BackfillAcceptedAtAsync(CancellationToken ct)
            => _inner.BackfillAcceptedAtAsync(ct);
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct)
            => _inner.GetBacklogSnapshotAsync(ct);

        public Task<(bool Supported, (DateTimeOffset UpdatedAt, string Id)? UpperBound, (DateTimeOffset UpdatedAt, string Id)? StartAfter)>
            ReadSweepRoundBoundsAsync(
                WorkflowStatus status, WorkflowSubStatus? subStatus, DateTimeOffset? beforeUpdatedAt,
                Func<int, int>? pickOffset, CancellationToken ct)
        {
            if (status != WorkflowStatus.Running || subStatus is not null || beforeUpdatedAt is not null || orderedRows.Count == 0)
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
            if (status != WorkflowStatus.Running || subStatus is not null || beforeUpdatedAt is not null)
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
