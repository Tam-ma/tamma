using System.Collections.Concurrent;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Scheduling;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Regression tests for issue #914: a cell killed mid-<c>next-step</c> or mid-<c>respond</c>
/// (after the stored bookmark row was removed, before the new workflow state was saved) must not
/// leave the run stuck on <c>409 bookmark_claimed</c>. The first repeated answer must succeed,
/// concurrent answers and timers must still run the work once, repeated answers after save must
/// still be refused with the existing 409 error codes, and <c>continue</c> followed by the answer
/// must recover already-stuck runs.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellResumeAfterKillTests
{
    private const CellPool Pool = CellPool.Desktop;

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private static async Task<TestCell> CreateCellAsync(Action<IServiceCollection>? change = null)
        => await BuildCellAsync(Pool, new[]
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
            SampleSubFlows.File("outer", Flow("",
                S("start"),
                SampleSubFlows.Sub("run", "sample-child"),
                S("after"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"))),
        }, change: change);

    private static async Task<InternalCellDirectiveResponse> StartAsync(TestCell cell, string flow)
    {
        var res = await cell.Bridge(b => b.StartAsync(StartRequest(flow, Pool), default));
        res.Ok.Should().BeTrue($"start '{flow}' failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static InternalCellNextStepRequest NextReq(
        InternalCellDirectiveResponse at, string stage, List<InternalChildResult>? children = null)
        => new()
        {
            RunId = "run-914",
            Caller = Caller(Pool),
            ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken,
            StepSeq = 1,
            StageId = stage,
            Receipt = Done(),
            Children = children,
        };

    private static InternalCellRespondRequest AnswerReq(InternalCellDirectiveResponse at, string choice)
        => new()
        {
            RunId = "run-914",
            Caller = Caller(Pool),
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

        // Simulate SIGKILL after _bookmarks.DeleteAsync and before RunInstanceAsync saved state.
        await DeleteBookmarkRowAsync(cell, first.BookmarkToken);

        var retry = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        retry.Ok.Should().BeTrue($"retry after missing bookmark row failed: {retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Repeating the same step answer after the first succeeded must still be refused as today.
        var secondTry = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        secondTry.Ok.Should().BeFalse();
        secondTry.StatusCode.Should().Be(409);
        secondTry.Error.Should().Be("awaiting_human");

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

        // Simulate SIGKILL after _bookmarks.DeleteAsync on the human wait bookmark.
        await DeleteBookmarkRowAsync(cell, wait.BookmarkToken);

        var retry = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default));
        retry.Ok.Should().BeTrue($"respond retry after missing bookmark row failed: {retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second");

        // Repeating the same human answer after save must still be refused as today.
        var secondTry = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default));
        secondTry.Ok.Should().BeFalse();
        secondTry.StatusCode.Should().Be(409);
        secondTry.Error.Should().Be("not_awaiting_human");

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

        // Simulate SIGKILL after _bookmarks.DeleteAsync on the parent's fan-in bookmark.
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
        repeat.Ok.Should().BeFalse();
        (repeat.StatusCode, repeat.Error).Should().Be((409, "stale_bookmark"));
    }

    [Test]
    public async Task Recovery_prunes_orphan_bookmark_rows_left_by_a_crash_before_state_save()
    {
        await using var cell = await CreateCellAsync();
        var first = await StartAsync(cell, "plan");

        // Simulate Point 3 crash: old bookmark row deleted AND orphan new bookmark row already written
        // to IBookmarkStore before WorkflowInstanceStore.SaveAsync died.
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
        rows.Select(b => b.Id).Should().NotContain("orphan-bm-from-killed-burst",
            "orphan bookmarks left by a crash before WorkflowState save must be cleaned up on recovery");
        rows.Select(b => b.Id).Should().Contain(nextToken);
    }

    // ── (2) Two answers at once: the work happens once ──────────────────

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

    // ── (3) Answer against timer: once ──────────────────────────────────

    [Test]
    public async Task Human_answer_racing_against_DelayFor_timer_executes_only_once_even_after_bookmark_delete()
    {
        var lockProvider = new InProcessDistributedLockProvider();
        await using var cell = await CreateCellAsync(services =>
        {
            services.AddSingleton<IDistributedLockProvider>(lockProvider);
            services.AddSingleFireScheduler();
            WrapRuntimeWithDistributedLock(services);
        });

        var first = await StartAsync(cell, "timed");
        var wait = await cell.NextAsync(first, "first", Done());
        wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Delete the human-wait bookmark row (simulating an earlier killed respond) while the DelayFor
        // timer is still armed (~1s).
        await DeleteBookmarkRowAsync(cell, wait.BookmarkToken);

        // Wait until right around the 1s timer expiry, then send RespondAsync so it races the timer.
        await Task.Delay(950);
        var answerResult = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait, "approve"), default));

        // Give the timer a moment to either finish or notice the wait is already resolved.
        await Task.Delay(400);

        var events = await EventsOfAsync(cell, first.ElsaInstanceId);
        var resolutions = events.Where(e =>
            e.Kind is DesktopRunEventKinds.Resumed or DesktopRunEventKinds.HumanWaitExpired).ToList();
        resolutions.Should().ContainSingle(
            "either the human answer or the DelayFor timer must resolve the wait — never both");

        if (resolutions[0].Kind == DesktopRunEventKinds.Resumed)
        {
            answerResult.Ok.Should().BeTrue();
            answerResult.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                .Which.Step.StageId.Should().Be("last");
        }
        else
        {
            // Timer won (or RespondAsync saw nowMs >= expiresAtMs): either way the run halted as wait_expired.
            var state = await cell.ExportStateAsync(first.ElsaInstanceId);
            state.Status.Should().Be(WorkflowStatus.Finished);
        }

        // The distributed lock must have been taken by both bridge and timer (or timer saw finished state).
        lockProvider.AcquireCount(WorkflowInstanceLock.KeyForInstance(first.ElsaInstanceId))
            .Should().BeGreaterThanOrEqualTo(2);
    }

    // ── (4) Answer repeated after success: refused as today ─────────────

    [Test]
    public async Task Repeated_answers_after_save_keep_exact_existing_409_error_codes()
    {
        await using var cell = await CreateCellAsync();

        // Step -> next step: repeated old step gets 409 stale_bookmark.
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

            // Step -> finished: repeated final step gets 409 instance_finished.
            var done = await stepFlow.NextAsync(s2, "b", Done());
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
            var repeatFinished = await stepFlow.Bridge(b => b.NextStepAsync(NextReq(s2, "b"), default));
            (repeatFinished.Ok, repeatFinished.StatusCode, repeatFinished.Error).Should().Be((false, 409, "instance_finished"));
        }

        // Step -> human wait: repeated step gets 409 awaiting_human.
        var first = await StartAsync(cell, "plan");
        var wait1 = await cell.NextAsync(first, "first", Done());
        var repeatAtWait = await cell.Bridge(b => b.NextStepAsync(NextReq(first, "first"), default));
        (repeatAtWait.Ok, repeatAtWait.StatusCode, repeatAtWait.Error).Should().Be((false, 409, "awaiting_human"));

        // Human wait -> step: repeated human answer gets 409 not_awaiting_human.
        var second = await cell.RespondAsync(wait1, ((InternalCellDecision.AwaitHuman)wait1.Decision).Wait.WaitId, "approve");
        var repeatWaitAtStep = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait1, "approve"), default));
        (repeatWaitAtStep.Ok, repeatWaitAtStep.StatusCode, repeatWaitAtStep.Error).Should().Be((false, 409, "not_awaiting_human"));

        // Human wait -> second human wait: repeated first wait answer gets 409 stale_bookmark.
        var wait2 = await cell.NextAsync(second, "second", Done());
        wait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        var repeatOldWaitAtNewWait = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait1, "approve"), default));
        (repeatOldWaitAtNewWait.Ok, repeatOldWaitAtNewWait.StatusCode, repeatOldWaitAtNewWait.Error)
            .Should().Be((false, 409, "stale_bookmark"));

        // Human wait -> finished (routed catalog flow with ReplayEnding=true): replays 200 Complete as today.
        var last = await cell.RespondAsync(wait2, ((InternalCellDecision.AwaitHuman)wait2.Decision).Wait.WaitId, "approve");
        var ended = await cell.NextAsync(last, "last", Done());
        ended.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var repeatWaitAfterRoutedEnd = await cell.Bridge(b => b.RespondAsync(AnswerReq(wait2, "approve"), default));
        repeatWaitAfterRoutedEnd.Ok.Should().BeTrue();
        repeatWaitAfterRoutedEnd.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Human wait -> finished (non-replayable ending): repeated answer gets 409 instance_finished as today.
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

    // ── Helpers matching Program.cs production lock wiring ──────────────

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
                    sp.GetRequiredService<IDistributedLockProvider>(),
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromSeconds(10),
                    sp.GetService<IWorkflowScheduler>());
            },
            runtimeDesc.Lifetime));
    }

    private sealed class InProcessDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public int AcquireCount(string name) => _counts.GetValueOrDefault(name, 0);

        public IDistributedLock CreateLock(string name)
            => new GateLock(name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), _counts);

        private sealed class GateLock(
            string name, SemaphoreSlim gate, ConcurrentDictionary<string, int> counts) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            {
                var ok = timeout is null || timeout == Timeout.InfiniteTimeSpan
                    ? await WaitForeverAsync(cancellationToken)
                    : await gate.WaitAsync(timeout.Value, cancellationToken);
                if (!ok) throw new TimeoutException($"Timed out waiting for lock '{name}'.");
                counts.AddOrUpdate(name, 1, (_, c) => c + 1);
                return new Handle(gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                if (!await gate.WaitAsync(timeout, cancellationToken)) return null;
                counts.AddOrUpdate(name, 1, (_, c) => c + 1);
                return new Handle(gate);
            }

            private async Task<bool> WaitForeverAsync(CancellationToken ct)
            {
                await gate.WaitAsync(ct);
                return true;
            }

            private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(); }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }
}
