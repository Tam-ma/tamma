using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Matches;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Elsa.Workflows.Runtime.Parameters;
using Elsa.Workflows.Runtime.Params;
using Elsa.Workflows.Runtime.Requests;
using FluentAssertions;
using Medallion.Threading;
using Moq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Scheduling;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Multi-cell tests for <see cref="BrainCellOverdueTimerService"/>, <see cref="BrainCellTakeover"/>,
/// <see cref="DistributedLockingWorkflowRuntime"/>, and <see cref="SingleFireScheduler"/> across
/// peers sharing a pool store.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class OverdueTimerTakeoverTests
{
    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-takeover", SeatId = "seat-takeover", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread) => new()
    {
        DeviceId = "dev-takeover", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static List<string> RetryCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static BrainFlowFile RetryFlow(string id, int pauseSeconds) => SampleSubFlows.File(id, $$"""
    {
      "retry_backoff_seconds": [{{pauseSeconds}}],
      "stages": [
        { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
          "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    [Test]
    public async Task Peer_resumes_overdue_retry_pause_once()
    {
        var flow = RetryFlow("sample-takeover-retry", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Start peer cell B before cell A creates the run (cell B is never restarted).
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(150),
            overdueGrace: TimeSpan.FromMilliseconds(100),
            extraFlows: [flow]);

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-peer-retry", Caller = Caller, WorkflowId = "sample-takeover-retry",
                Issue = new IssueContext { Title = "Peer retry" }, ProtocolVersion = "v2",
                RunContext = Context("th-peer-retry"), Capabilities = RetryCaps,
            }, default))).Value!;

            var paused = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-peer-retry", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;

            // Stop cell A before the 1 s timer fires while the Elsa.Delay row stays stored.
            await StopCellAsync(cellA);
        }

        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Without restarting anything, peer cell B picks up the overdue retry pause once.
        InternalCellDirectiveResponse? ready = null;
        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-peer-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                ready = cont;
                return true;
            }
            return false;
        }, "peer cell B to take over and fire the overdue retry pause", TimeSpan.FromSeconds(5));

        ready.Should().NotBeNull();
        await Task.Delay(350);

        var events = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-peer-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1,
            "an overdue retry timer taken over by a peer cell must fire exactly once");
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
    }

    [Test]
    public async Task Peer_expires_overdue_person_wait_once()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Start peer cell B first (never restarted).
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(150),
            overdueGrace: TimeSpan.FromMilliseconds(100));

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30)))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-peer-human", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Peer person deadline",
                    Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"],
                    Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;

            var waiting = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-peer-human", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!;
            waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
            instanceId = start.ElsaInstanceId;

            // Stop cell A before the 1 s deadline expires.
            await StopCellAsync(cellA);
        }

        disk.Bookmarks.List().Should().Contain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Cell B takes over the overdue person deadline and expires it exactly once.
        await ElsaRuntimeHarness.WaitForFinishedAsync(cellB, instanceId, TimeSpan.FromSeconds(5));
        await Task.Delay(350);

        var events = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-peer-human", Caller = Caller, ElsaInstanceId = instanceId,
        }, default))).Value!.Events;
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1,
            "an overdue person deadline taken over by a peer cell must expire exactly once");
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId);
    }

    [Test]
    public async Task Both_cells_sweeping_same_overdue_timers_concurrently_fire_each_exactly_once()
    {
        var flow = RetryFlow("sample-takeover-both", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // Two healthy peers with long background intervals and batchSize=1 so each claims one distinct overdue
        // item concurrently via SKIP LOCKED leases and both fire cleanly without duplicating work.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 1,
            extraFlows: [flow]);
        await using var cellC = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-c",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 1,
            extraFlows: [flow]);

        string retryInst, humanInst;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [flow]))
        {
            var rStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-both-retry", Caller = Caller, WorkflowId = "sample-takeover-both",
                Issue = new IssueContext { Title = "Both retry" }, ProtocolVersion = "v2",
                RunContext = Context("th-both-retry"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = rStart.ElsaInstanceId,
                BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            retryInst = rStart.ElsaInstanceId;

            var hStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-both-human", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Both human", Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-both-human", Caller = Caller, ElsaInstanceId = hStart.ElsaInstanceId,
                BookmarkToken = hStart.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
            humanInst = hStart.ElsaInstanceId;

            await StopCellAsync(cellA);
        }

        // Wait past the 1 s pause/deadline + 50 ms grace so both timers are overdue.
        await Task.Delay(1200);

        // Verify BEFORE takeover that both waits are still stored and unconsumed.
        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == retryInst && b.Name == "Elsa.Delay");
        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == humanInst && b.Name == "Elsa.Delay");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == retryInst).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == humanInst).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.AwaitHuman);

        // Real barrier proving both peers' sweeps run concurrently on the two overdue items.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var sweepC = cellC.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var arrived = 0;
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var bothAtBarrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> barrierHook = async id =>
        {
            if (seen.TryAdd(id, 0) && Interlocked.Increment(ref arrived) == 2)
                bothAtBarrier.TrySetResult(true);
            await bothAtBarrier.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        sweepB.BeforeLockForTesting = barrierHook;
        sweepC.BeforeLockForTesting = barrierHook;

        var counts = await Task.WhenAll(sweepB.SweepOnceAsync(default), sweepC.SweepOnceAsync(default));
        bothAtBarrier.Task.IsCompletedSuccessfully.Should().BeTrue("both peers must concurrently process the two overdue items");
        counts.Sum().Should().Be(2, "each overdue timer must be taken over and fired exactly once across both peers");

        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = retryInst, Capabilities = RetryCaps,
            }, default))).Value!;
            return cont.Decision is InternalCellDecision.Execute;
        }, "retry timer to fire after concurrent sweeps", TimeSpan.FromSeconds(5));
        await ElsaRuntimeHarness.WaitForFinishedAsync(cellB, humanInst, TimeSpan.FromSeconds(5));
        await Task.Delay(350);

        // Verify final state, bookmarks, and event counts.
        var finalRetry = disk.Instances.List().Single(i => i.Id == retryInst);
        finalRetry.Status.Should().Be(WorkflowStatus.Running);
        finalRetry.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        DesktopStepMailbox.Read(finalRetry.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Execute);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == retryInst && b.Name == "Elsa.Delay");

        var finalHuman = disk.Instances.List().Single(i => i.Id == humanInst);
        finalHuman.Status.Should().Be(WorkflowStatus.Finished);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == humanInst);

        var retryEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-both-retry", Caller = Caller, ElsaInstanceId = retryInst, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        retryEvents.Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);

        var humanEvents = (await Bridge(cellB, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-both-human", Caller = Caller, ElsaInstanceId = humanInst,
        }, default))).Value!.Events;
        humanEvents.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
    }

    [Test]
    public async Task Takeover_sweep_skips_non_overdue_timers_and_drains_all_due_items()
    {
        var shortFlow = RetryFlow("sample-takeover-short", pauseSeconds: 1);
        var longFlow = RetryFlow("sample-takeover-long", pauseSeconds: 60);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 1,
            extraFlows: [shortFlow, longFlow]);

        string short1, short2, longInst;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            extraFlows: [shortFlow, longFlow]))
        {
            async Task<string> ParkAsync(string runId, string wf)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runId, Caller = Caller, WorkflowId = wf,
                    Issue = new IssueContext { Title = runId }, ProtocolVersion = "v2",
                    RunContext = Context(runId), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                return s.ElsaInstanceId;
            }

            short1 = await ParkAsync("run-short-1", "sample-takeover-short");
            await Task.Delay(30);
            short2 = await ParkAsync("run-short-2", "sample-takeover-short");
            longInst = await ParkAsync("run-long-1", "sample-takeover-long");
            await StopCellAsync(cellA);
        }

        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();

        // Before the 1 s pause is overdue: sweep must fire nothing.
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "non-overdue timers must never be fired early");

        // Wait past 1 s + 50 ms grace: short1 and short2 are overdue, longInst (60 s) is NOT.
        await Task.Delay(1200);

        // Continuous indexed drain with batchSize=1 drains BOTH overdue timers in one pass while leaving longInst untouched.
        (await sweepB.SweepOnceAsync(default)).Should().Be(2);
        foreach (var (runId, instId) in new[] { ("run-short-1", short1), ("run-short-2", short2) })
        {
            await ElsaRuntimeHarness.UntilAsync(async () =>
                (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = instId, Capabilities = RetryCaps,
                }, default))).Value!.Decision is InternalCellDecision.Execute,
                $"overdue timer {runId} to fire", TimeSpan.FromSeconds(5));
        }

        // Next sweep finds nothing overdue (longInst still has ~58 s remaining).
        (await sweepB.SweepOnceAsync(default)).Should().Be(0);
        (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-long-1", Caller = Caller, ElsaInstanceId = longInst, Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
    }

    // ── Takeover edge-case & pending-claim tests ────────────────────────

    private static BrainFlowFile TwoStepFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "step_one", "title": "Step one", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "step_two"}, "failed": "escalate" }
        },
        { "stage_id": "step_two", "title": "Step two", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile NoDeadlineGateFlow(string id) => SampleSubFlows.File(
        id,
        BrainCellRoutesTests.Flow("",
            BrainCellRoutesTests.Gate("ask", """ "timeout": "none" """),
            BrainCellRoutesTests.S("after")),
        contract: null);

    private static BrainFlowFile SubFlowParent(string id, string childId) => SampleSubFlows.File(id, $$"""
    {
      "stages": [
        { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "run_child"}, "failed": "escalate" }
        },
        { "stage_id": "run_child", "title": "Run child", "role": "architect", "kind": "work",
          "sub_flow": { "workflow_id": "{{childId}}", "version": "1.0.0", "inputs": {} },
          "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile SubFlowChild(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "child_one", "title": "Child one", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "child_two"}, "failed": "escalate" }
        },
        { "stage_id": "child_two", "title": "Child two", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: SampleSubFlows.NoInputs);

    [Test]
    public async Task Peer_reconciles_suspended_wait_without_delay_row_without_continue()
    {
        var flow = RetryFlow("sample-missing-delay-row", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        // Peer cell B is already running (never restarted, nobody calls /continue).
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(120),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-missing-row", Caller = Caller, WorkflowId = "sample-missing-delay-row",
                Issue = new IssueContext { Title = "Missing delay row" }, ProtocolVersion = "v2",
                RunContext = Context("th-missing-row"), Capabilities = RetryCaps,
            }, default))).Value!;

            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-missing-row", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;

            await StopCellAsync(cellA);
        }

        // Remove the Elsa.Delay row from the bookmark store while WorkflowState still carries it.
        var delayRow = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayRow.Id);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Wait without calling /continue and without restarting cell B; check persisted WorkflowState directly.
        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == instanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "running peer cell B to restore missing Elsa.Delay row and fire timer without /continue", TimeSpan.FromSeconds(5));

        var finalInst = disk.Instances.List().Single(i => i.Id == instanceId);
        finalInst.Status.Should().Be(WorkflowStatus.Running);
        finalInst.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
        DesktopEventLedger.ReadEvents(finalInst.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
    }

    [Test]
    public async Task Startup_timer_defers_until_ready_without_sweep_and_fires_on_ready()
    {
        var flow = RetryFlow("sample-not-ready", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-not-ready", Caller = Caller, WorkflowId = "sample-not-ready",
                Issue = new IssueContext { Title = "Not ready yet" }, ProtocolVersion = "v2",
                RunContext = Context("th-not-ready"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-not-ready", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Wait until the 1 s timer is overdue before starting cell B.
        await Task.Delay(1200);

        // Start cell B WITHOUT BrainCellOverdueTimerService (so the sweep cannot cover for the scheduler)
        // and WITHOUT seeding flows or marking WorkflowSeedReadiness ready yet.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            seedFlows: false,
            registerSweep: false,
            extraFlows: [flow]);

        await Task.Delay(400);

        // Elsa's startup-armed timer must not mutate the run before readiness.
        var beforeReady = disk.Instances.List().Single(i => i.Id == instanceId);
        DesktopStepMailbox.Read(beforeReady.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty))!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait, "startup timer must wait until the cell is ready");
        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");

        // Now seed flows and mark ready -> deferred scheduler job runs cleanly once (still no sweep registered).
        await SampleFlowCell.SeedAsync(cellB, SampleFlowCell.Flows.Concat([flow]).ToArray());
        cellB.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == instanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "deferred startup timer to fire once the cell becomes ready without a sweep", TimeSpan.FromSeconds(5));

        DesktopEventLedger.ReadEvents(disk.Instances.List().Single(i => i.Id == instanceId).WorkflowState)
            .Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
    }

    [Test]
    public async Task Two_cells_starting_concurrently_fire_overdue_timer_once()
    {
        var flow = RetryFlow("sample-both-down", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-both-down", Caller = Caller, WorkflowId = "sample-both-down",
                Issue = new IssueContext { Title = "Both down" }, ProtocolVersion = "v2",
                RunContext = Context("th-both-down"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-both-down", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Wait until the timer is overdue while ZERO cells are running.
        await Task.Delay(1200);

        // Start two cells simultaneously after both were down.
        var t1 = StartCellAsync(disk, sharedLocks, cellId: "cell-b", sweepInterval: TimeSpan.FromMilliseconds(150), overdueGrace: TimeSpan.FromMilliseconds(50), claimFence: fence, extraFlows: [flow]);
        var t2 = StartCellAsync(disk, sharedLocks, cellId: "cell-c", sweepInterval: TimeSpan.FromMilliseconds(150), overdueGrace: TimeSpan.FromMilliseconds(50), claimFence: fence, extraFlows: [flow]);
        await using var cellB = await t1;
        await using var cellC = await t2;

        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == instanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "timer due while both cells were down to fire after restart", TimeSpan.FromSeconds(5));

        var finalInst = disk.Instances.List().Single(i => i.Id == instanceId);
        DesktopEventLedger.ReadEvents(finalInst.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
    }

    [Test]
    public async Task Sweep_reaches_valid_deadline_behind_skipped_and_failing_claims()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var flow = RetryFlow("sample-behind-skipped", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            batchSize: 2,
            claimFence: fence,
            clock: clock,
            extraFlows: [flow]);

        string validId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: clock,
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-behind-skipped", Caller = Caller, WorkflowId = "sample-behind-skipped",
                Issue = new IssueContext { Title = "Behind skipped batches" }, ProtocolVersion = "v2",
                RunContext = Context("th-behind-skipped"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-behind-skipped", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            validId = start.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Insert 36 due claim rows (missing/unreadable instances) with earlier due_at timestamps
        // ahead of the valid run so the indexed sweep must skip/back off all of them.
        var earlierDue = clock.GetUtcNow().AddMinutes(-10);
        for (var i = 0; i < 36; i++)
        {
            var skipId = $"000-skip-{i:D2}";
            if (i % 2 == 0)
            {
                disk.Instances.Add(new WorkflowInstance
                {
                    Id = skipId,
                    DefinitionId = "sample-behind-skipped",
                    DefinitionVersionId = "v1",
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    WorkflowState = null!,
                    CreatedAt = earlierDue,
                    UpdatedAt = earlierDue,
                }, w => w.Id);
            }
            await fence.BackfillDueAtAsync(skipId, earlierDue.AddSeconds(i), default);
        }

        // Advance the manual clock past the valid run's pause + grace (no real Task.Delay needed).
        var validDue = fence.DueAtOf(validId)!.Value;
        clock.Set(validDue.AddSeconds(5));
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var handled = await sweepB.SweepOnceAsync(default);

        handled.Should().Be(1, "sweep must advance past skipped/failing due claims and process the valid deadline from workflow state");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == validId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
    }

    [Test]
    public async Task Unsuitable_run_keeps_claim_generation_bookmarks_and_state_untouched_by_sweep_and_direct_timer()
    {
        var flow = RetryFlow("sample-unsuitable", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        // Cell B is Desktop pool at current BrainEngine.ApiVersion.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        string wrongPoolId, newerEngineId;
        string wrongPoolBmId, newerEngineBmId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            async Task<(string InstId, string DelayBmId)> ParkAsync(string runId)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runId, Caller = Caller, WorkflowId = "sample-unsuitable",
                    Issue = new IssueContext { Title = runId }, ProtocolVersion = "v2",
                    RunContext = Context(runId), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                var bm = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == s.ElsaInstanceId && b.Name == "Elsa.Delay");
                return (s.ElsaInstanceId, bm.Id);
            }

            (wrongPoolId, wrongPoolBmId) = await ParkAsync("run-wrong-pool");
            (newerEngineId, newerEngineBmId) = await ParkAsync("run-newer-engine");
            await StopCellAsync(cellA);
        }

        // Re-tag one instance to SaaS pool and the other to a newer engine version.
        var wpInst = disk.Instances.List().Single(i => i.Id == wrongPoolId);
        wpInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = CellPool.Saas.ToWire();
        var neInst = disk.Instances.List().Single(i => i.Id == newerEngineId);
        neInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = (BrainEngine.ApiVersion + 10).ToString();

        var genWpBefore = (await fence.AcquireAsync(wrongPoolId, createIfMissing: true, default))!.Generation;
        var genNeBefore = (await fence.AcquireAsync(newerEngineId, createIfMissing: true, default))!.Generation;

        await Task.Delay(1200);

        // (1) Takeover sweep must NOT bump claim generation, touch bookmarks, or change state.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(0);

        // (2) Direct timer resume (as Elsa's own startup job runs via DistributedLockingWorkflowRuntime)
        // must ALSO check eligibility BEFORE acquiring the durable claim and throw BrainRunDeferredException(Ineligible).
        using (var scope = cellB.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var cWp = await rt.CreateClientAsync(wrongPoolId);
            (await FluentActions.Awaiting(() => cWp.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = wrongPoolBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Ineligible);
            var cNe = await rt.CreateClientAsync(newerEngineId);
            (await FluentActions.Awaiting(() => cNe.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = newerEngineBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Ineligible);
        }

        (await fence.IsCurrentAsync(wrongPoolId, genWpBefore, default)).Should().BeTrue(
            "wrong-pool run must keep its claim generation untouched");
        (await fence.IsCurrentAsync(newerEngineId, genNeBefore, default)).Should().BeTrue(
            "newer-engine run must keep its claim generation untouched");
        disk.Bookmarks.List().Should().ContainSingle(b => b.Id == wrongPoolBmId);
        disk.Bookmarks.List().Should().ContainSingle(b => b.Id == newerEngineBmId);
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == wrongPoolId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == newerEngineId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);
    }

    [Test]
    public async Task Unreadable_run_and_mismatched_bookmark_rows_are_left_untouched_by_takeover()
    {
        var flow = RetryFlow("sample-unreadable", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        string unreadableId, mismatchId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            async Task<string> ParkAsync(string runId)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runId, Caller = Caller, WorkflowId = "sample-unreadable",
                    Issue = new IssueContext { Title = runId }, ProtocolVersion = "v2",
                    RunContext = Context(runId), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                return s.ElsaInstanceId;
            }

            unreadableId = await ParkAsync("run-unreadable");
            mismatchId = await ParkAsync("run-mismatch");
            await StopCellAsync(cellA);
        }

        // Corrupt DirectiveProperty on unreadableId so UnreadablePending triggers.
        disk.Instances.List().Single(i => i.Id == unreadableId).WorkflowState
            .Properties[DesktopStepMailbox.DirectiveProperty] = "{\"Kind\": [";
        var genUnreadableBefore = (await fence.AcquireAsync(unreadableId, createIfMissing: true, default))!.Generation;

        // Add an extra mismatched Elsa.Delay row on mismatchId whose id is NOT in WorkflowState.Bookmarks.
        const string mismatchedBmId = "bm-transient-mismatch-keep";
        disk.Bookmarks.Add(new StoredBookmark
        {
            Id = mismatchedBmId,
            Name = "Elsa.Delay",
            Hash = "hash-mismatch",
            WorkflowInstanceId = mismatchId,
            ActivityInstanceId = "act-other",
            Payload = new DelayPayload(DateTimeOffset.UtcNow.AddMinutes(-5)),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-6),
        }, b => b.Id);

        await Task.Delay(1200);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        await sweepB.SweepOnceAsync(default);

        // Direct timer resume (e.g. startup-armed job) must also reject the unreadable run before claiming.
        var unreadableDelayBmId = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == unreadableId && b.Name == "Elsa.Delay").Id;
        using (var scope = cellB.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await rt.CreateClientAsync(unreadableId);
            (await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = unreadableDelayBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Ineligible);
        }

        // Also check corrupt AwaitHuman metadata (CatalogAnswerRules.Property) is rejected identically by the unified readability check.
        var corruptOptInst = disk.Instances.List().Single(i => i.Id == unreadableId);
        corruptOptInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = JsonSerializer.Serialize(new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman,
            StageId = "plan",
            WaitId = "w-corrupt",
            WaitReasonCode = "needs_approval",
            BookmarkId = "bm-human",
        });
        corruptOptInst.WorkflowState.Properties[CatalogAnswerRules.Property] = "{not-valid-rules-json";
        using (var scope = cellB.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await rt.CreateClientAsync(unreadableId);
            (await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = unreadableDelayBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Ineligible);
        }

        // Unreadable run must keep its claim generation and bookmarks untouched.
        (await fence.IsCurrentAsync(unreadableId, genUnreadableBefore, default)).Should().BeTrue(
            "unreadable run must be left untouched without bumping its claim generation");
        disk.Bookmarks.List().Should().ContainSingle(b => b.WorkflowInstanceId == unreadableId && b.Name == "Elsa.Delay");

        // Mismatched bookmark row must NOT be deleted by the sweep.
        disk.Bookmarks.List().Should().ContainSingle(b => b.Id == mismatchedBmId,
            "the sweep must not delete mismatched bookmark rows");
    }

    [Test]
    public async Task Peer_finishes_pending_receipts_at_step_no_deadline_question_and_child_without_client_call()
    {
        var twoStep = TwoStepFlow("sample-claim-step");
        var gate = NoDeadlineGateFlow("sample-claim-gate");
        var childFlow = SubFlowChild("sample-claim-child");
        var parentFlow = SubFlowParent("sample-claim-parent", "sample-claim-child");

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [twoStep, gate, childFlow, parentFlow]);

        string stepInstId, gateInstId, childInstId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [twoStep, gate, childFlow, parentFlow]))
        {
            // (a) Pending claim at a client step (no timer)
            var s1 = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-claim-step", Caller = Caller, WorkflowId = "sample-claim-step",
                Issue = new IssueContext { Title = "Pending step claim" }, ProtocolVersion = "v2",
                RunContext = Context("th-claim-step"),
            }, default))).Value!;
            stepInstId = s1.ElsaInstanceId;
            await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-claim-step", Caller = Caller, ElsaInstanceId = stepInstId,
                BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "step_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default));

            // (b) Pending claim at a question without a deadline (no timer)
            var g1 = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-claim-gate", Caller = Caller, WorkflowId = "sample-claim-gate",
                Issue = new IssueContext { Title = "Pending gate claim" }, ProtocolVersion = "v2",
                RunContext = Context("th-claim-gate"),
            }, default))).Value!;
            gateInstId = g1.ElsaInstanceId;
            var waitId = g1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
            var firstChoice = g1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.Options![0].Id;
            await InterruptAfterClaimAsync(cellA, b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-claim-gate", Caller = Caller, ElsaInstanceId = gateInstId,
                BookmarkToken = g1.BookmarkToken, WaitId = waitId, Choice = firstChoice, AnsweredBy = AnsweredBy.User,
            }, default));

            // (c) Pending claim in a child (no timer)
            var p1 = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-claim-parent", Caller = Caller, WorkflowId = "sample-claim-parent",
                Issue = new IssueContext { Title = "Pending child claim" }, ProtocolVersion = "v2",
                RunContext = Context("th-claim-parent"),
            }, default))).Value!;
            var spawned = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-claim-parent", Caller = Caller, ElsaInstanceId = p1.ElsaInstanceId,
                BookmarkToken = p1.BookmarkToken, StepSeq = 1, StageId = "prep",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
            var child = spawned.Body.Children.Single();
            childInstId = child.ElsaInstanceId;
            await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-claim-parent", Caller = Caller, ElsaInstanceId = childInstId,
                BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "child_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default));

            await StopCellAsync(cellA);
        }

        // Wait past the 50 ms grace; NO client call at all -> cell B's takeover sweep must finish all three.
        await Task.Delay(120);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        await sweepB.SweepOnceAsync(default);

        // Verify directly on persisted WorkflowState (zero client calls!) that all three advanced cleanly.
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == stepInstId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .StageId.Should().Be("step_two", "pending claim at client step must finish without a client call");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == gateInstId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .StageId.Should().Be("after", "pending claim at no-deadline question must finish without a client call");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == childInstId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .StageId.Should().Be("child_two", "pending claim in child must finish without a client call");

        fence.HasStoredInput(stepInstId).Should().BeFalse();
        fence.HasStoredInput(gateInstId).Should().BeFalse();
        fence.HasStoredInput(childInstId).Should().BeFalse();
    }

    [Test]
    public async Task Late_callback_from_old_cell_after_peer_won_does_nothing_a_second_time()
    {
        var flow = RetryFlow("sample-late-cb", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        await using var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]);

        var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-late-cb", Caller = Caller, WorkflowId = "sample-late-cb",
            Issue = new IssueContext { Title = "Late callback" }, ProtocolVersion = "v2",
            RunContext = Context("th-late-cb"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-cb", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var delayBmId = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == start.ElsaInstanceId && b.Name == "Elsa.Delay").Id;
        // Stop cell A's scheduler so its original timer does not fire yet, keeping cell A alive to fire late.
        if (cellA.GetService<IScheduler>() is IDisposable dispA) dispA.Dispose();

        await Task.Delay(1200);

        // Cell B wins takeover and fires the retry timer.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);
        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty]);
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "cell B to win takeover", TimeSpan.FromSeconds(5));

        var execBookmarkAfterB = DesktopStepMailbox.Read(
            disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.BookmarkId;

        // Now cell A wakes up late and runs its old ResumeWorkflowTask callback for the already-fired delayBmId.
        using (var scopeA = cellA.CreateScope())
        {
            var rtA = scopeA.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var clientA = await rtA.CreateClientAsync(start.ElsaInstanceId);
            await clientA.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId });
        }

        // Nothing happened a second time: same execute bookmark, still 1 RetryReady event, 0 Elsa.Delay rows.
        var afterLate = disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId);
        DesktopStepMailbox.Read(afterLate.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .BookmarkId.Should().Be(execBookmarkAfterB);
        DesktopEventLedger.ReadEvents(afterLate.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == start.ElsaInstanceId && b.Name == "Elsa.Delay");
    }

    [Test]
    public async Task Accepted_receipt_precedes_deadline_once()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence);

        string instanceId, delayBmId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-answer-vs-expiry", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Pending receipt vs deadline", Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;

            var waiting = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-answer-vs-expiry", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!;
            var wait = waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            instanceId = start.ElsaInstanceId;
            delayBmId = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay").Id;

            // Pause after receipt acceptance.
            await InterruptAfterClaimAsync(cellA, b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-answer-vs-expiry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waiting.BookmarkToken, WaitId = wait.WaitId,
                Choice = "approve", AnsweredBy = AnsweredBy.User,
            }, default));

            await StopCellAsync(cellA);
        }

        // Wait past the 1 s deadline so expiry is overdue at the same moment the pending receipt is due.
        await Task.Delay(1200);

        // Real barrier proving both the sweep and the overdue timer callback arrive together before acquiring the lock.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var arrived = 0;
        var bothReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        sweepB.BeforeLockForTesting = async id =>
        {
            if (id != instanceId) return;
            if (Interlocked.Increment(ref arrived) == 2) bothReady.TrySetResult(true);
            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };

        var tSweep = sweepB.SweepOnceAsync(default);
        var tTimer = Task.Run(async () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) bothReady.TrySetResult(true);
            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var scope = cellB.CreateScope();
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId });
        });
        await Task.WhenAll(tSweep, tTimer);
        bothReady.Task.IsCompletedSuccessfully.Should().BeTrue("sweep and timer callback must compete at the barrier");

        // The pending receipt MUST win once (never expire!), claim cleared, no Elsa.Delay bookmark left.
        var finalInst = disk.Instances.List().Single(i => i.Id == instanceId);
        finalInst.Status.Should().Be(WorkflowStatus.Running, "approved plan must advance, not expire");
        finalInst.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        DesktopStepMailbox.Read(finalInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Execute);
        var events = DesktopEventLedger.ReadEvents(finalInst.WorkflowState);
        events.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(1);
        events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(0);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
        fence.HasStoredInput(instanceId).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_processes_readable_due_runs_independently()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var flow = RetryFlow("sample-damaged-row", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            batchSize: 2,
            claimFence: fence,
            clock: clock,
            extraFlows: [flow]);

        string validId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: clock,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-after-damaged", Caller = Caller, WorkflowId = "sample-damaged-row",
                Issue = new IssueContext { Title = "After damaged" }, ProtocolVersion = "v2",
                RunContext = Context("th-after-damaged"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-after-damaged", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            validId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Remove the valid run's Elsa.Delay row AND insert a damaged row with a due claim ahead of it.
        var delayRow = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == validId && b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayRow.Id);

        var damagedDue = clock.GetUtcNow().AddMinutes(-5);
        disk.Instances.Add(new WorkflowInstance
        {
            Id = "000-default-state-row",
            DefinitionId = "sample-damaged-row",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!,
            CreatedAt = damagedDue,
            UpdatedAt = damagedDue,
        }, i => i.Id);
        await fence.BackfillDueAtAsync("000-default-state-row", damagedDue, default);

        var validDue = fence.DueAtOf(validId)!.Value;
        clock.Set(validDue.AddSeconds(5));
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var handled = await sweepB.SweepOnceAsync(default);

        handled.Should().BeGreaterThanOrEqualTo(1, "a damaged due claim must not prevent the sweep from processing readable due runs behind it");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == validId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
    }

    [Test]
    public async Task Hosted_services_wait_for_readiness_and_sweep_processes_deadline_from_workflow_state()
    {
        var flow = RetryFlow("sample-hosted-ready", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-hosted-ready", Caller = Caller, WorkflowId = "sample-hosted-ready",
                Issue = new IssueContext { Title = "Hosted readiness" }, ProtocolVersion = "v2",
                RunContext = Context("th-hosted-ready"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-hosted-ready", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Remove the Elsa.Delay row so the sweep processes the deadline from workflow state.
        var delayRow = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayRow.Id);
        await Task.Delay(1200);

        // Start cell B with BOTH BrainCellParkedRunService and BrainCellOverdueTimerService (long 30m interval),
        // NOT ready yet: neither service may process the deadline before readiness!
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            seedFlows: false,
            registerParkedService: true,
            extraFlows: [flow]);

        await Task.Delay(400);
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay",
            "no hosted service may process deadlines before the cell is ready");

        // Now seed flows and mark ready -> BrainCellOverdueTimerService runs its first pass right away
        // (without waiting for the 30-minute SweepInterval!).
        await SampleFlowCell.SeedAsync(cellB, SampleFlowCell.Flows.Concat([flow]).ToArray());
        cellB.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == instanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "first sweep pass right after readiness to process the deadline from workflow state without waiting SweepInterval", TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Deferred_receipt_defers_deadline_processing()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence);

        string instanceId, delayBmId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-deferred-ans", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext
                {
                    Title = "Deferred receipt", Summary = string.Empty,
                    Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                },
                ProtocolVersion = "v2",
            }, default))).Value!;
            var waiting = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-deferred-ans", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!;
            var wait = waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            instanceId = start.ElsaInstanceId;
            delayBmId = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay").Id;

            await InterruptAfterClaimAsync(cellA, b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-deferred-ans", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waiting.BookmarkToken, WaitId = wait.WaitId,
                Choice = "approve", AnsweredBy = AnsweredBy.User,
            }, default));
            await StopCellAsync(cellA);
        }

        // Remove the human bookmark's ActivityExecutionContext so ResumeGuard.IsResumable returns false (deferred).
        var inst = disk.Instances.List().Single(i => i.Id == instanceId);
        var humanBm = inst.WorkflowState.Bookmarks.Single(b => b.Name != "Elsa.Delay");
        foreach (var ctx in inst.WorkflowState.ActivityExecutionContexts.Where(c => c.Id == humanBm.ActivityInstanceId).ToList())
            inst.WorkflowState.ActivityExecutionContexts.Remove(ctx);

        await Task.Delay(1200);

        // Neither the sweep, /continue, nor direct timer execution may process or expire the deadline while the pending receipt is deferred.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "deferred pending receipt must defer deadline processing");
        using (var scope = cellB.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            (await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Deferred);
        }
        disk.Bookmarks.Delete(delayBmId);
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "deferred pending receipt must defer deadline processing");
        await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-deferred-ans", Caller = Caller, ElsaInstanceId = instanceId,
        }, default));
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay",
            "deferred pending receipt must defer deadline processing via sweep or /continue");
        await Task.Delay(300);

        var after = disk.Instances.List().Single(i => i.Id == instanceId);
        after.Status.Should().Be(WorkflowStatus.Running, "deferred pending receipt must defer deadline expiry");
        DesktopEventLedger.ReadEvents(after.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(0);
        fence.HasStoredInput(instanceId).Should().BeTrue();
    }

    [Test]
    public async Task After_sweep_finishes_last_child_parent_continue_reports_child_and_advances()
    {
        var childFlow = SampleSubFlows.File("sample-single-child", """
        {
          "stages": [
            { "stage_id": "only_step", "title": "Only step", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var parentFlow = SubFlowParent("sample-parent-cont", "sample-single-child");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [childFlow, parentFlow]);

        string parentId, childId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [childFlow, parentFlow]))
        {
            var p1 = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-child-finish-cont", Caller = Caller, WorkflowId = "sample-parent-cont",
                Issue = new IssueContext { Title = "Child finish continue" }, ProtocolVersion = "v2",
                RunContext = Context("th-child-cont"),
            }, default))).Value!;
            parentId = p1.ElsaInstanceId;
            var spawned = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-child-finish-cont", Caller = Caller, ElsaInstanceId = parentId,
                BookmarkToken = p1.BookmarkToken, StepSeq = 1, StageId = "prep",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
            var child = spawned.Body.Children.Single();
            childId = child.ElsaInstanceId;

            // Accept child's final step receipt into claim, then interrupt before state save.
            await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-child-finish-cont", Caller = Caller, ElsaInstanceId = childId,
                BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "only_step",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default));
            await StopCellAsync(cellA);
        }

        await Task.Delay(120);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);

        // Child is finished; parent waits for client /continue and then completes cleanly.
        disk.Instances.List().Single(i => i.Id == childId).Status.Should().Be(WorkflowStatus.Finished);
        var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-child-finish-cont", Caller = Caller, ElsaInstanceId = parentId,
        }, default))).Value!;
        var awaitChildren = cont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
        awaitChildren.Body.Children.Should().BeEmpty();
        var done = (await Bridge(cellB, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-child-finish-cont", Caller = Caller, ElsaInstanceId = parentId,
            BookmarkToken = cont.BookmarkToken, StepSeq = 2, StageId = "run_child",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = [new InternalChildResult { ElsaInstanceId = childId, Outcome = ChildOutcome.Completed }],
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Non_brain_scheduled_job_runs_while_brain_not_ready_and_scheduler_links_shutdown()
    {
        var flow = RetryFlow("sample-sched-only", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string brainInstId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-sched-only", Caller = Caller, WorkflowId = "sample-sched-only",
                Issue = new IssueContext { Title = "Scheduler readiness" }, ProtocolVersion = "v2",
                RunContext = Context("th-sched-only"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-sched-only", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            brainInstId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        var genBefore = (await fence.AcquireAsync(brainInstId, createIfMissing: true, default))!.Generation;
        await Task.Delay(1200);

        // Start cell B WITHOUT BrainCellOverdueTimerService (so sweep cannot cover for scheduler) and NOT ready yet.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            seedFlows: false,
            registerSweep: false,
            extraFlows: [flow]);

        var scheduler = cellB.GetRequiredService<IScheduler>();

        // (1) Non-Brain scheduled job MUST run immediately even while Brain cell is not ready!
        var nonBrainRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await scheduler.ScheduleAsync(
            "non-brain-job",
            new DelegateTask(_ => { nonBrainRan.TrySetResult(true); return ValueTask.CompletedTask; }),
            new Elsa.Scheduling.Schedules.SpecificInstantSchedule(DateTimeOffset.UtcNow),
            CancellationToken.None);
        (await nonBrainRan.Task.WaitAsync(TimeSpan.FromSeconds(2))).Should().BeTrue(
            "non-Brain scheduled work must not wait for Brain readiness");

        // (2) Brain startup timer must leave run and claim generation untouched while unready.
        await Task.Delay(300);
        (await fence.IsCurrentAsync(brainInstId, genBefore, default)).Should().BeTrue(
            "unready Brain cell must not bump claim generation on startup timer");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == brainInstId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);

        // (3) Running task receives shutdown CancellationToken when scheduler is disposed.
        var startedRunning = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawShutdownCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await scheduler.ScheduleAsync(
            "shutdown-linked-job",
            new DelegateTask(async ctx =>
            {
                startedRunning.TrySetResult(true);
                try { await Task.Delay(TimeSpan.FromSeconds(30), ctx.CancellationToken); }
                catch (OperationCanceledException) { sawShutdownCancel.TrySetResult(true); }
            }),
            new Elsa.Scheduling.Schedules.SpecificInstantSchedule(DateTimeOffset.UtcNow),
            CancellationToken.None);
        await startedRunning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        ((IDisposable)scheduler).Dispose();
        (await sawShutdownCancel.Task.WaitAsync(TimeSpan.FromSeconds(2))).Should().BeTrue(
            "running scheduler tasks must be linked to host shutdown");
    }

    [Test]
    public async Task Untargeted_brain_resume_checks_eligibility_and_throws_deferred_error_while_non_brain_runs()
    {
        var flow = RetryFlow("sample-untargeted", pauseSeconds: 60);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]);

        string wrongPoolId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-untargeted-wp", Caller = Caller, WorkflowId = "sample-untargeted",
                Issue = new IssueContext { Title = "Untargeted wrong pool" }, ProtocolVersion = "v2",
                RunContext = Context("th-untargeted"), Capabilities = RetryCaps,
            }, default))).Value!;
            wrongPoolId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Tag as SaaS pool -> Desktop cell B must refuse untargeted RunInstanceAsync (BookmarkId == null) BEFORE claiming.
        disk.Instances.List().Single(i => i.Id == wrongPoolId).WorkflowState
            .Properties[ElsaBrainCellBridgeService.PropPool] = CellPool.Saas.ToWire();
        var genBefore = (await fence.AcquireAsync(wrongPoolId, createIfMissing: true, default))!.Generation;

        using (var scope = cellB.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await rt.CreateClientAsync(wrongPoolId);
            (await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest()))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Ineligible);
        }

        (await fence.IsCurrentAsync(wrongPoolId, genBefore, default)).Should().BeTrue(
            "untargeted Brain resume on unsuitable run must not bump claim generation");
    }

    [Test]
    public async Task Sweep_pending_claim_finisher_keeps_unmatched_bookmark_rows()
    {
        var twoStep = TwoStepFlow("sample-keep-unmatched");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [twoStep]);

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [twoStep]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-keep-unmatched", Caller = Caller, WorkflowId = "sample-keep-unmatched",
                Issue = new IssueContext { Title = "Keep unmatched" }, ProtocolVersion = "v2",
                RunContext = Context("th-keep-unmatched"),
            }, default))).Value!;
            instId = s.ElsaInstanceId;
            await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-keep-unmatched", Caller = Caller, ElsaInstanceId = instId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "step_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            }, default));
            await StopCellAsync(cellA);
        }

        const string unmatchedId = "bm-unmatched-keep-during-claim";
        disk.Bookmarks.Add(new StoredBookmark
        {
            Id = unmatchedId,
            Name = "Elsa.Delay",
            Hash = "hash-unmatched",
            WorkflowInstanceId = instId,
            ActivityInstanceId = "act-unmatched",
            Payload = new DelayPayload(DateTimeOffset.UtcNow.AddMinutes(30)),
            CreatedAt = DateTimeOffset.UtcNow,
        }, b => b.Id);

        await Task.Delay(120);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);

        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == instId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .StageId.Should().Be("step_two");
        disk.Bookmarks.List().Should().ContainSingle(b => b.Id == unmatchedId,
            "the sweep's claim finisher must delete only the consumed bookmark, never unmatched rows");
    }

    [Test]
    public async Task Parent_expiry_with_deferred_child_receipt_leaves_run_open()
    {
        var childFlow = SampleSubFlows.File("sample-exp-child",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.S("look"),
                BrainCellRoutesTests.Gate("ask"),
                BrainCellRoutesTests.S("after")),
            contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-exp-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-exp-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [childFlow, parentFlow]);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-exp-defer", Caller = Caller, WorkflowId = "sample-exp-parent",
            Issue = new IssueContext { Title = "Parent expiry with deferred child" }, ProtocolVersion = "v2",
            RunContext = Context("th-parent-exp-defer"), Capabilities = RetryCaps,
        }, default))).Value!;
        var afterPrep = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-exp-defer", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var spawned = afterPrep.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;

        var child = spawned.Body.Children.Single();
        var childId = child.ElsaInstanceId;
        var childWait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-exp-defer", Caller = Caller, ElsaInstanceId = childId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "look",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = childWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        await InterruptAfterClaimAsync(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-parent-exp-defer", Caller = Caller, ElsaInstanceId = childId,
            BookmarkToken = childWait.BookmarkToken, WaitId = wait.WaitId,
            Choice = wait.Options![0].Id, AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(childId).Should().BeTrue();

        // Make the deferred child receipt un-resumable: bookmark missing while receipt data is still present.
        var childInst = disk.Instances.List().Single(i => i.Id == childId);
        childInst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(childInst, i => i.Id);

        // Path 1: client-triggered parent expiry via RespondAsync(Suspended, Expired = true) must return 503 and close NOTHING.
        var respExp = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-parent-exp-defer", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = afterPrep.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = true,
            Capabilities = RetryCaps,
        }, default));
        respExp.Ok.Should().BeFalse("parent expiry must stop when there is a deferred child receipt");
        respExp.StatusCode.Should().Be(503);
        respExp.Error.Should().Be("instance_unavailable");

        // Path 2: parked-run expiry is disabled and must also return false and close NOTHING.
        var expired = await Bridge(cell, b => ((ElsaBrainCellBridgeService)b).ExpireParkedRunAsync(
            start.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default));
        expired.Should().BeFalse("parked parent expiry must stop when there is a deferred child receipt");

        disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);
        disk.Instances.List().Single(i => i.Id == childId).Status.Should().Be(WorkflowStatus.Running);
        fence.HasStoredInput(childId).Should().BeTrue("deferred child receipt must remain intact");
    }

    [Test]
    public async Task Older_Elsa_ResumeWorkflowAsync_and_ExecuteWorkflowAsync_settle_pending_receipt_without_double_locking()
    {
        var flow = TwoStepFlow("sample-legacy-resume");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        // Case 1: ResumeWorkflowAsync settles pending receipt without double locking.
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-legacy-1", Caller = Caller, WorkflowId = "sample-legacy-resume",
            Issue = new IssueContext { Title = "Legacy 1" }, ProtocolVersion = "v2",
            RunContext = Context("th-legacy-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeTrue();

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            await rt.ResumeWorkflowAsync(s1.ElsaInstanceId, new ResumeWorkflowRuntimeParams { BookmarkId = "nonexistent-bm" });
        }
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeFalse("ResumeWorkflowAsync must settle pending receipt");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == s1.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two");

        // Case 2: ExecuteWorkflowAsync(ResumableWorkflowMatch) settles pending receipt without double locking.
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-legacy-2", Caller = Caller, WorkflowId = "sample-legacy-resume",
            Issue = new IssueContext { Title = "Legacy 2" }, ProtocolVersion = "v2",
            RunContext = Context("th-legacy-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(s2.ElsaInstanceId).Should().BeTrue();

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var match = new ResumableWorkflowMatch(s2.ElsaInstanceId, null, "corr-legacy-2", "nonexistent-bm");
            await rt.ExecuteWorkflowAsync(match, new ExecuteWorkflowParams());
        }
        fence.HasStoredInput(s2.ElsaInstanceId).Should().BeFalse("ExecuteWorkflowAsync must settle pending receipt");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two");
    }

    [Test]
    public async Task Continue_and_start_replay_with_deferred_receipt_return_503_and_missing_claimed_bookmark_is_deferred()
    {
        var flow = TwoStepFlow("sample-defer-503");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        var startReq = new InternalCellStartRequest
        {
            RunId = "run-defer-503", Caller = Caller, WorkflowId = "sample-defer-503",
            Issue = new IssueContext { Title = "Deferred 503" }, ProtocolVersion = "v2",
            RunContext = Context("th-defer-503"), Capabilities = RetryCaps,
        };
        var s = (await Bridge(cell, b => b.StartAsync(startReq, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-defer-503", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
            BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));

        var inst = disk.Instances.List().Single(i => i.Id == s.ElsaInstanceId);
        inst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(inst, i => i.Id);

        var cont = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-defer-503", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId, Capabilities = RetryCaps,
        }, default));
        cont.Ok.Should().BeFalse("Continue with a deferred pending receipt must not return the old step");
        cont.StatusCode.Should().Be(503);
        cont.Error.Should().Be("instance_unavailable");

        var replay = await Bridge(cell, b => b.StartAsync(startReq, default));
        replay.Ok.Should().BeFalse("Start replay with a deferred pending receipt must not return the old step");
        replay.StatusCode.Should().Be(503);
        replay.Error.Should().Be("instance_unavailable");

        fence.HasStoredInput(s.ElsaInstanceId).Should().BeTrue("deferred pending receipt must never be cleared");
    }

    [Test]
    public async Task Damaged_run_slow_read_and_db_timeout_cancellation_do_not_stop_sweep_from_firing_other_runs()
    {
        var flow = RetryFlow("sample-fault-isolation", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string goodId = string.Empty, timeoutId = string.Empty, slowId = string.Empty;
        var faultLocks = new FaultInjectingLockProvider(sharedLocks,
            onLockKey: (key, ct) =>
            {
                if (!string.IsNullOrEmpty(timeoutId) && key == WorkflowInstanceLock.KeyForInstance(timeoutId))
                    throw new OperationCanceledException("simulated DB command timeout");
                if (!string.IsNullOrEmpty(slowId) && key == WorkflowInstanceLock.KeyForInstance(slowId))
                    return Task.Delay(TimeSpan.FromSeconds(10), ct);
                return Task.CompletedTask;
            });

        // Start peer cell B BEFORE cell A creates runs so cell B never auto-arms cell A's local timers on startup.
        await using var cellB = await StartCellAsync(
            disk, faultLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 8,
            registerSweep: false,
            perRunTimeout: TimeSpan.FromMilliseconds(350),
            claimFence: fence,
            extraFlows: [flow]);

        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            async Task<string> ParkAsync(string runId)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = runId, Caller = Caller, WorkflowId = "sample-fault-isolation",
                    Issue = new IssueContext { Title = runId }, ProtocolVersion = "v2",
                    RunContext = Context(runId), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                return s.ElsaInstanceId;
            }

            timeoutId = await ParkAsync("run-iso-timeout");
            slowId = await ParkAsync("run-iso-slow");
            goodId = await ParkAsync("run-iso-good");
            await StopCellAsync(cellA);
        }

        var damagedId = "000-iso-damaged";
        disk.Instances.Add(new WorkflowInstance
        {
            Id = damagedId, DefinitionId = "sample-fault-isolation", DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        }, i => i.Id);
        await fence.AcquireAsync(damagedId, createIfMissing: true, default);
        await fence.SyncDueAtAsync(damagedId, 1, DateTimeOffset.UtcNow.AddMinutes(-2), default);

        await Task.Delay(1200);
        var sweepB = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            cellB.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            cellB.GetRequiredService<BrainFlowStoreState>(),
            cellB.GetRequiredService<BrainCellTakeoverMetrics>())
        {
            SweepInterval = TimeSpan.FromMinutes(30),
            OverdueGrace = TimeSpan.FromMilliseconds(50),
            BatchSize = 8,
            PerRunTimeout = TimeSpan.FromMilliseconds(350),
        };
        var handled = await sweepB.SweepOnceAsync(default);
        handled.Should().BeGreaterThanOrEqualTo(1, "valid run must fire despite damaged row, DB timeout cancellation, and slow read");

        var goodInst = disk.Instances.List().Single(i => i.Id == goodId);
        DesktopStepMailbox.Read(goodInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Execute);
        fence.TriesOf(timeoutId).Should().BeGreaterThan(0, "DB-timeout run backs off without stopping sweep");
        fence.TriesOf(slowId).Should().BeGreaterThan(0, "slow run hits per-run timeout and backs off without stopping sweep");
    }

    [Test]
    public async Task Older_engine_or_unready_cell_leaves_claim_untouched_so_able_cell_finishes_receipt()
    {
        var flow = TwoStepFlow("sample-engine-untouched");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-untouched", Caller = Caller, WorkflowId = "sample-engine-untouched",
                Issue = new IssueContext { Title = "Untouched claim" }, ProtocolVersion = "v2",
                RunContext = Context("th-untouched"), Capabilities = RetryCaps,
            }, default))).Value!;
            instId = s.ElsaInstanceId;
            await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-untouched", Caller = Caller, ElsaInstanceId = instId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "step_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));
            await StopCellAsync(cellA);
        }

        var genBefore = fence.GenerationOf(instId);
        var updatedBefore = fence.UpdatedAtOf(instId);
        var acceptedBefore = fence.AcceptedAtOf(instId);
        var nextTryBefore = fence.NextTryAtOf(instId);

        await using (var unreadyCell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-unready",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            seedFlows: false,
            extraFlows: [flow]))
        {
            var sweepUnready = unreadyCell.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
            for (var i = 0; i < 3; i++)
            {
                (await sweepUnready.SweepOnceAsync(default)).Should().Be(0);
                var cont = await Bridge(unreadyCell, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-untouched", Caller = Caller, ElsaInstanceId = instId, Capabilities = RetryCaps,
                }, default));
                cont.Ok.Should().BeFalse();
                cont.StatusCode.Should().Be(503);
            }
        }

        var instRow = disk.Instances.List().Single(i => i.Id == instId);
        instRow.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = (BrainEngine.ApiVersion + 5).ToString();
        disk.Instances.Save(instRow, i => i.Id);

        await using (var olderEngineCell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-old-engine",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]))
        {
            await Task.Delay(80);
            var sweepOld = olderEngineCell.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
            (await sweepOld.SweepOnceAsync(default)).Should().Be(0);
            var cont = await Bridge(olderEngineCell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-untouched", Caller = Caller, ElsaInstanceId = instId, Capabilities = RetryCaps,
            }, default));
            cont.Ok.Should().BeFalse();
            cont.StatusCode.Should().Be(409);
            cont.Error.Should().Be("needs_newer_cell");
            await StopCellAsync(olderEngineCell);
        }

        fence.GenerationOf(instId).Should().Be(genBefore, "refused calls must not bump claim generation");
        fence.UpdatedAtOf(instId).Should().Be(updatedBefore, "refused calls must not touch updated_at");
        fence.AcceptedAtOf(instId).Should().Be(acceptedBefore, "refused calls must not touch accepted_at");
        fence.NextTryAtOf(instId).Should().Be(nextTryBefore, "refused calls must not leave backoff on next_try_at");

        instRow = disk.Instances.List().Single(i => i.Id == instId);
        instRow.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = BrainEngine.ApiVersion.ToString();
        disk.Instances.Save(instRow, i => i.Id);

        await using var ableCell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-able",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);
        var sweepAble = ableCell.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepAble.SweepOnceAsync(default)).Should().Be(1);
        fence.HasStoredInput(instId).Should().BeFalse();
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == instId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two");
    }

    [Test]
    public async Task Cancel_and_retention_settle_pending_receipt_first_and_abort_when_deferred()
    {
        var mergeFlow = SampleSubFlows.File("sample-cancel-merges",
            BrainCellRoutesTests.Flow("", BrainCellCallTests.Git("merge", "merge_pull_request"), BrainCellRoutesTests.S("last")),
            contract: null);
        var flow = TwoStepFlow("sample-cancel-ret");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var prCaps = RetryCaps.Append("pr_delivery").ToList();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [mergeFlow, flow]);

        // 1. Cancel with a settleable pending receipt settles it first so the done action appears in DoneActions.
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-settle", Caller = Caller, WorkflowId = "sample-cancel-merges",
            Issue = new IssueContext { Title = "Cancel settle" }, ProtocolVersion = "v2",
            RunContext = Context("th-cancel-settle"), Capabilities = prCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-settle", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "merge",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ActionOutcome = ActionOutcome.Done,
            },
            Capabilities = prCaps,
        }, default));
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeTrue();

        var cancelRes = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-settle", Caller = Caller,
        }, default));
        cancelRes.Ok.Should().BeTrue();
        cancelRes.Value!.DoneActions.Should().Equal(new[] { "merge_pull_request" },
            "pending receipt must be settled before cancel records DoneActions");
        var settledInst = disk.Instances.List().Single(i => i.Id == s1.ElsaInstanceId);
        var settledDir = DesktopStepMailbox.Read(settledInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty]);
        settledDir!.StageId.Should().Be("last",
            "settling the merge receipt must advance the workflow to stage 'last' before cancellation");
        var settledEvents = DesktopEventLedger.ReadEvents(settledInst.WorkflowState);
        settledEvents.Should().Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.StageId == "last",
            "the terminal cancellation event must reflect the post-settlement stage 'last'");

        // 2. Cancel with a DEFERRED pending receipt returns 503 and leaves the run running.
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-defer", Caller = Caller, WorkflowId = "sample-cancel-ret",
            Issue = new IssueContext { Title = "Cancel defer" }, ProtocolVersion = "v2",
            RunContext = Context("th-cancel-defer"), Capabilities = RetryCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-defer", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var inst2 = disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId);
        inst2.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(inst2, i => i.Id);

        var deferCancel = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-defer", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
        }, default));
        deferCancel.Ok.Should().BeFalse();
        deferCancel.StatusCode.Should().Be(503);
        disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);

        // 3. Retention with a DEFERRED pending receipt deletes NOTHING even when the run is past retention cutoffs.
        inst2 = disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId);
        inst2.CreatedAt = DateTimeOffset.UtcNow.AddDays(-30);
        inst2.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-30);
        disk.Instances.Save(inst2, i => i.Id);

        var retention = new DesktopCellRetentionService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            TimeProvider.System,
            new DesktopCellRetentionMetrics(),
            NullLogger<DesktopCellRetentionService>.Instance);
        await retention.SweepOnceAsync(default);

        disk.Instances.List().Should().Contain(i => i.Id == s2.ElsaInstanceId,
            "retention must never delete a run whose pending receipt is deferred");
        fence.HasStoredInput(s2.ElsaInstanceId).Should().BeTrue();
    }

    [Test]
    public async Task Damaged_or_foreign_bookmark_row_with_same_id_still_fires_deadline_and_leaves_foreign_row_untouched()
    {
        var flow = RetryFlow("sample-foreign-bm", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-foreign-bm", Caller = Caller, WorkflowId = "sample-foreign-bm",
                Issue = new IssueContext { Title = "Foreign bookmark" }, ProtocolVersion = "v2",
                RunContext = Context("th-foreign-bm"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-foreign-bm", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        var delayBm = disk.Instances.List().Single(i => i.Id == instId)
            .WorkflowState.Bookmarks.Single(b => b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayBm.Id);
        disk.Bookmarks.Add(new StoredBookmark
        {
            Id = delayBm.Id,
            Name = "Elsa.Delay",
            Hash = "foreign-hash",
            WorkflowInstanceId = "foreign-other-instance",
            ActivityInstanceId = "foreign-activity",
            Payload = "damaged-not-a-delay-payload",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        }, b => b.Id);

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [flow]);

        await Task.Delay(1200);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);

        var finalInst = disk.Instances.List().Single(i => i.Id == instId);
        DesktopStepMailbox.Read(finalInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Execute, "deadline must fire directly from WorkflowState.Bookmarks");

        var foreignAfter = disk.Bookmarks.List().SingleOrDefault(b => b.Id == delayBm.Id);
        foreignAfter.Should().NotBeNull("firing our own deadline must never delete a foreign bookmark row with the same id");
        foreignAfter!.WorkflowInstanceId.Should().Be("foreign-other-instance");
        foreignAfter.Payload.Should().Be("damaged-not-a-delay-payload");
    }

    [Test]
    public async Task Retry_whose_time_limit_elapsed_during_outage_gets_one_more_try_on_takeover()
    {
        var flow = SampleSubFlows.File("sample-late-retry", """
        {
          "retry_backoff_seconds": [1, 1],
          "retry_time_limit_seconds": 2,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        // Start peer cell B BEFORE cell A creates the run so only the takeover sweep drives the late retry.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            registerSweep: false,
            claimFence: fence,
            extraFlows: [flow]);

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-late-retry", Caller = Caller, WorkflowId = "sample-late-retry",
                Issue = new IssueContext { Title = "Late retry" }, ProtocolVersion = "v2",
                RunContext = Context("th-late-retry"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-late-retry", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        await Task.Delay(2400);

        var sweepB = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            cellB.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            cellB.GetRequiredService<BrainFlowStoreState>(),
            cellB.GetRequiredService<BrainCellTakeoverMetrics>())
        {
            SweepInterval = TimeSpan.FromMinutes(30),
            OverdueGrace = TimeSpan.FromMilliseconds(50),
        };
        (await sweepB.SweepOnceAsync(default)).Should().Be(1);

        var afterWake = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-late-retry", Caller = Caller, ElsaInstanceId = instId, Capabilities = RetryCaps,
        }, default))).Value!;
        afterWake.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "a retry already admitted before an outage still gets that one try when the cell wakes late");

        var afterFail = (await Bridge(cellB, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-retry", Caller = Caller, ElsaInstanceId = instId,
            BookmarkToken = afterWake.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        afterFail.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    [Test]
    public async Task Real_IHost_stop_cancels_running_timer_cleanly_and_bookmark_queue_skips_deferred_item()
    {
        var flow = TwoStepFlow("sample-host-queue");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        builder.Services.AddSingleton<WorkflowSeedReadiness>();
        builder.Services.AddSingleton<IDistributedLockProvider>(sharedLocks);
        builder.Services.AddSingleton<IRunClaimFence>(fence);
        builder.Services.AddSingleton(disk.Definitions);
        builder.Services.AddSingleton(disk.Instances);
        builder.Services.AddSingleton(disk.Bookmarks);
        builder.Services.AddSingleton<ISeatErasureStore>(new InMemorySeatErasureStore(TimeProvider.System));
        builder.Services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
                OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk)));
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => sharedLocks);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        builder.Services.AddSingleFireScheduler();
        builder.Services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "cell-host",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        var elsaRuntime = builder.Services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        builder.Services.Remove(elsaRuntime);
        builder.Services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsaRuntime.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsaRuntime.ImplementationType!)),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            lockTimeout: TimeSpan.FromSeconds(10),
            workflowScheduler: sp.GetRequiredService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50),
            claimFence: sp.GetService<IRunClaimFence>(),
            brainCellOptions: sp.GetRequiredService<BrainCellOptions>(),
            readiness: sp.GetRequiredService<WorkflowSeedReadiness>(),
            flowState: sp.GetService<BrainFlowStoreState>(),
            instances: sp.GetService<IWorkflowInstanceStore>(),
            seatErasureStore: sp.GetService<ISeatErasureStore>(),
            time: sp.GetService<TimeProvider>()), elsaRuntime.Lifetime));
        builder.Services.AddErasedRunSkippingWorkflowResumer();
        builder.Services.AddSampleFlows();
        builder.Services.AddSingleton<BrainCellInstanceLocks>();
        builder.Services.AddSingleton<BrainCellTakeoverMetrics>();
        builder.Services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        builder.Services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            sp.GetRequiredService<WorkflowSeedReadiness>(),
            sp.GetRequiredService<BrainFlowStoreState>(),
            sp.GetRequiredService<BrainCellTakeoverMetrics>())
        {
            SweepInterval = TimeSpan.FromMilliseconds(100),
            OverdueGrace = TimeSpan.FromMilliseconds(50),
        });

        using var host = builder.Build();
        await host.StartAsync();
        await SampleFlowCell.SeedAsync(host.Services, SampleFlowCell.Flows.Concat([flow]).ToArray());
        host.Services.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        var sDeferred = (await Bridge(host.Services, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-bq-1", Caller = Caller, WorkflowId = "sample-host-queue",
            Issue = new IssueContext { Title = "BQ 1" }, ProtocolVersion = "v2",
            RunContext = Context("th-bq-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        var deferredBm = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == sDeferred.ElsaInstanceId);
        await InterruptAfterClaimAsync(host.Services, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-bq-1", Caller = Caller, ElsaInstanceId = sDeferred.ElsaInstanceId,
            BookmarkToken = sDeferred.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        // Keep the bookmark row in IBookmarkStore so BookmarkQueueProcessor actually matches and dispatches it.
        disk.Bookmarks.Add(deferredBm, b => b.Id);
        var defInst = disk.Instances.List().Single(i => i.Id == sDeferred.ElsaInstanceId);
        var savedDefCtxs = defInst.WorkflowState.ActivityExecutionContexts.ToList();
        defInst.WorkflowState.ActivityExecutionContexts.Clear();
        disk.Instances.Save(defInst, i => i.Id);

        var sValid = (await Bridge(host.Services, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-bq-2", Caller = Caller, WorkflowId = "sample-host-queue",
            Issue = new IssueContext { Title = "BQ 2" }, ProtocolVersion = "v2",
            RunContext = Context("th-bq-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var validBm = disk.Instances.List().Single(i => i.Id == sValid.ElsaInstanceId).WorkflowState.Bookmarks.Single();

        using (var scope = host.Services.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<IBookmarkQueue>();
            // Enqueue Brain bookmarks into Elsa's bookmark queue: the decorated resumer skips Brain runs without throwing.
            await queue.EnqueueAsync(new NewBookmarkQueueItem
            {
                WorkflowInstanceId = sDeferred.ElsaInstanceId,
                BookmarkId = deferredBm.Id,
            });
            await queue.EnqueueAsync(new NewBookmarkQueueItem
            {
                WorkflowInstanceId = sValid.ElsaInstanceId,
                BookmarkId = validBm.Id,
                Options = new ResumeBookmarkOptions
                {
                    Input = new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputReceipt] = JsonSerializer.Serialize(new StepReceipt
                        {
                            Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect,
                        }),
                    },
                },
            });
            var processor = scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>();
            await processor.ProcessAsync(default);
        }

        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == sDeferred.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_one",
            "Elsa bookmark queue must never resume Brain runs");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == sValid.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_one",
            "Elsa bookmark queue must never resume Brain runs");

        // Schedule a real timer that stays running until cancelled, then stop the real IHost while it is in flight.
        var timerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = host.Services.GetRequiredService<IScheduler>();
        await scheduler.ScheduleAsync(
            "inflight-stop-test",
            new DelegateTask(async ctx =>
            {
                timerEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
                }
                catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
                {
                    timerCancelled.TrySetResult();
                    throw;
                }
            }),
            new Elsa.Scheduling.Schedules.SpecificInstantSchedule(DateTimeOffset.UtcNow),
            CancellationToken.None);

        await timerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StopAsync(stopCts.Token);
        timerCancelled.Task.IsCompletedSuccessfully.Should().BeTrue(
            "real IHost.StopAsync must cancel and await any running timer before teardown");
    }

    [Test]
    public async Task Startup_backfill_populates_missing_due_at_and_accepted_at_and_metrics_throttle_warnings()
    {
        var flow = RetryFlow("sample-backfill", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-backfill", Caller = Caller, WorkflowId = "sample-backfill",
                Issue = new IssueContext { Title = "Backfill" }, ProtocolVersion = "v2",
                RunContext = Context("th-backfill"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-backfill", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        await fence.SyncDueAtAsync(instId, fence.GenerationOf(instId), null, default);
        fence.DueAtOf(instId).Should().BeNull();
        disk.Instances.Add(new WorkflowInstance
        {
            Id = "tbr-00000000000000000000000000000098", DefinitionId = "sample-backfill", DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        }, i => i.Id);

        var metrics = new BrainCellTakeoverMetrics();
        var warningLogger = new CapturingWarningLogger();
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            metrics: metrics,
            extraFlows: [flow]);

        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var backfilled = await sweepB.BackfillAsync(default);
        backfilled.Should().BeGreaterThanOrEqualTo(1);
        fence.DueAtOf(instId).Should().NotBeNull("startup backfill must fill due_at from suspended runs");
        metrics.BackfillUnreadable.Should().BeGreaterThanOrEqualTo(1);

        var now = DateTimeOffset.UtcNow;
        metrics.TryWarnOncePerHour(warningLogger, instId, "deferred", now).Should().BeTrue();
        metrics.TryWarnOncePerHour(warningLogger, instId, "deferred", now.AddMinutes(30)).Should().BeFalse();
        metrics.TryWarnOncePerHour(warningLogger, instId, "deferred", now.AddHours(1).AddSeconds(1)).Should().BeTrue();
        warningLogger.Messages.Should().HaveCount(2);
        warningLogger.Messages.Should().OnlyContain(m => m.Contains(instId) && m.Contains("deferred"));
    }

    [Test]
    public async Task First_step_timed_question_on_root_and_child_records_claim_and_due_at_immediately()
    {
        var timedGateRoot = SampleSubFlows.File("sample-first-root-gate",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 1 """),
                BrainCellRoutesTests.S("after")),
            contract: null);
        var childStep = SampleSubFlows.File("sample-first-child-step", """
        {
          "stages": [
            { "stage_id": "c1", "title": "Child step", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-first-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-first-child-step", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [timedGateRoot, childStep, parentFlow]);

        // Root with a timed question as its very first stage: claim row and due_at must exist immediately.
        var rootStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-first-root", Caller = Caller, WorkflowId = "sample-first-root-gate",
            Issue = new IssueContext { Title = "Root timed first stage" }, ProtocolVersion = "v2",
            RunContext = Context("th-first-root"), Capabilities = RetryCaps,
        }, default))).Value!;
        rootStart.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        fence.GenerationOf(rootStart.ElsaInstanceId).Should().BeGreaterThan(0,
            "new root must acquire its own claim before its first save");
        fence.DueAtOf(rootStart.ElsaInstanceId).Should().NotBeNull(
            "root first-step deadline must be synced to due_at immediately");

        // Child created via SpawnSubFlowAsync: claim row must exist immediately on spawn.
        var parentStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-first-parent", Caller = Caller, WorkflowId = "sample-first-parent",
            Issue = new IssueContext { Title = "Child spawn claim" }, ProtocolVersion = "v2",
            RunContext = Context("th-first-parent"), Capabilities = RetryCaps,
        }, default))).Value!;
        var spawned = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-first-parent", Caller = Caller, ElsaInstanceId = parentStart.ElsaInstanceId,
            BookmarkToken = parentStart.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
        var childId = spawned.Body.ChildStates!.Single().ChildRunId;

        fence.GenerationOf(childId).Should().BeGreaterThan(0,
            "new child must acquire its own claim before its first save");

        // Child whose pinned definition starts directly with a timed question: due_at must exist immediately on spawn.
        var parent2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-first-parent-gate", Caller = Caller, WorkflowId = "sample-first-parent",
            Issue = new IssueContext { Title = "Child timed first stage" }, ProtocolVersion = "v2",
            RunContext = Context("th-first-parent-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var gateDef = disk.Definitions.List().First(d => d.DefinitionId == "sample-first-root-gate");
        var p2Inst = disk.Instances.List().Single(i => i.Id == parent2.ElsaInstanceId);
        var subflowsProp = p2Inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSubflows]!.ToString()!;
        var oldChildDef = disk.Definitions.List().First(d => d.DefinitionId == "sample-first-child-step");
        p2Inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSubflows] = subflowsProp.Replace(oldChildDef.Id, gateDef.Id);
        disk.Instances.Save(p2Inst, i => i.Id);

        var spawnedGate = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-first-parent-gate", Caller = Caller, ElsaInstanceId = parent2.ElsaInstanceId,
            BookmarkToken = parent2.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
        var timedChildId = spawnedGate.Body.ChildStates!.Single().ChildRunId;

        fence.GenerationOf(timedChildId).Should().BeGreaterThan(0,
            "child starting with timed question must acquire its own claim before its first save");
        fence.DueAtOf(timedChildId).Should().NotBeNull(
            "child first-step deadline must be synced to due_at immediately");
    }

    [Test]
    public async Task Parent_continue_start_replay_and_active_settle_or_hide_pending_child_receipts()
    {
        var childFlow = SampleSubFlows.File("sample-child-settle", """
        {
          "stages": [
            { "stage_id": "c1", "title": "Child 1", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "c2"}, "failed": "escalate" } },
            { "stage_id": "c2", "title": "Child 2", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-parent-settle", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-child-settle", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [childFlow, parentFlow]);

        // Case 1: child has an accepted, resumable receipt before any sweep runs.
        var p1Start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-settle", Caller = Caller, WorkflowId = "sample-parent-settle",
            Issue = new IssueContext { Title = "Parent settle" }, ProtocolVersion = "v2",
            RunContext = Context("th-parent-settle-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        var p1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-settle", Caller = Caller, ElsaInstanceId = p1Start.ElsaInstanceId,
            BookmarkToken = p1Start.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var c1 = p1.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-settle", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1.BookmarkToken, StepSeq = 1, StageId = "c1",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(c1.ElsaInstanceId).Should().BeTrue();

        // /active must keep the live run in the list, while omitting the accepted child's decision.
        var activeBefore = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, Capabilities = RetryCaps,
        }, default))).Value!;
        var activeParent = activeBefore.Runs.Single(r => r.ElsaInstanceId == p1.ElsaInstanceId);
        activeParent.Children!.Single(ch => ch.ElsaInstanceId == c1.ElsaInstanceId).Decision.Should().BeNull(
            "/active must not hand out a step whose receipt is already accepted");

        // Parent ContinueAsync must settle the child first and return c2, never c1.
        var cont = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-parent-settle", Caller = Caller, ElsaInstanceId = p1.ElsaInstanceId, Capabilities = RetryCaps,
        }, default));
        cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
        cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Single().Step.StageId.Should().Be("c2",
                "continue on parent must settle child receipt before returning child steps");

        // Case 2: child has an accepted receipt that cannot be resumed yet (deferred).
        var p2Start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-defer", Caller = Caller, WorkflowId = "sample-parent-settle",
            Issue = new IssueContext { Title = "Parent defer" }, ProtocolVersion = "v2",
            RunContext = Context("th-parent-settle-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var p2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-defer", Caller = Caller, ElsaInstanceId = p2Start.ElsaInstanceId,
            BookmarkToken = p2Start.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var c2 = p2.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-defer", Caller = Caller, ElsaInstanceId = c2.ElsaInstanceId,
            BookmarkToken = c2.BookmarkToken, StepSeq = 1, StageId = "c1",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var c2Inst = disk.Instances.List().Single(i => i.Id == c2.ElsaInstanceId);
        c2Inst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(c2Inst, i => i.Id);

        var contDefer = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-parent-defer", Caller = Caller, ElsaInstanceId = p2.ElsaInstanceId, Capabilities = RetryCaps,
        }, default));
        contDefer.Ok.Should().BeFalse();
        contDefer.StatusCode.Should().Be(503);

        var replayDefer = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-defer", Caller = Caller, WorkflowId = "sample-parent-settle",
            Issue = new IssueContext { Title = "Parent defer" }, ProtocolVersion = "v2",
            RunContext = Context("th-parent-settle-2"), Capabilities = RetryCaps,
        }, default));
        replayDefer.Ok.Should().BeFalse();
        replayDefer.StatusCode.Should().Be(503);

        var activeDefer = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, Capabilities = RetryCaps,
        }, default))).Value!;
        var activeP2 = activeDefer.Runs.Single(r => r.ElsaInstanceId == p2.ElsaInstanceId);
        activeP2.Children!.Single(ch => ch.ElsaInstanceId == c2.ElsaInstanceId).Decision.Should().BeNull(
            "/active must keep the run while omitting the deferred child's decision");
    }

    [Test]
    public async Task Age_cleanup_services_never_end_or_delete_unfinished_runs_past_24_46_and_166_hours()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var stepFlow = TwoStepFlow("sample-age-step");
        var retryChild = SampleSubFlows.File("sample-age-retry-child", """
        {
          "retry_backoff_seconds": [60],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var retryParent = SampleSubFlows.File("sample-age-retry-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-age-retry-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);
        var timedGate = SampleSubFlows.File("sample-age-gate",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 3600 """),
                BrainCellRoutesTests.S("after")),
            contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            clock: clock,
            extraFlows: [stepFlow, retryChild, retryParent, timedGate]);

        // 1. Run with a pending receipt
        var sPending = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-age-pending", Caller = Caller, WorkflowId = "sample-age-step",
            Issue = new IssueContext { Title = "Pending" }, ProtocolVersion = "v2",
            RunContext = Context("th-age-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-age-pending", Caller = Caller, ElsaInstanceId = sPending.ElsaInstanceId,
            BookmarkToken = sPending.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));

        // 2. Run at a timed question
        var sGate = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-age-gate", Caller = Caller, WorkflowId = "sample-age-gate",
            Issue = new IssueContext { Title = "Timed gate" }, ProtocolVersion = "v2",
            RunContext = Context("th-age-2"), Capabilities = RetryCaps,
        }, default))).Value!;

        // 3. Parent with a child in retry pause
        var sParentStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-age-parent", Caller = Caller, WorkflowId = "sample-age-retry-parent",
            Issue = new IssueContext { Title = "Retry child" }, ProtocolVersion = "v2",
            RunContext = Context("th-age-3"), Capabilities = RetryCaps,
        }, default))).Value!;
        var sParent = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-age-parent", Caller = Caller, ElsaInstanceId = sParentStart.ElsaInstanceId,
            BookmarkToken = sParentStart.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var rChild = sParent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-age-parent", Caller = Caller, ElsaInstanceId = rChild.ElsaInstanceId,
            BookmarkToken = rChild.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // 4. Finished run (should be deleted once past retention window)
        var sDone = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-age-done", Caller = Caller, WorkflowId = "sample-age-step",
            Issue = new IssueContext { Title = "Done" }, ProtocolVersion = "v2",
            RunContext = Context("th-age-4"), Capabilities = RetryCaps,
        }, default))).Value!;
        var sDone2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-age-done", Caller = Caller, ElsaInstanceId = sDone.ElsaInstanceId,
            BookmarkToken = sDone.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-age-done", Caller = Caller, ElsaInstanceId = sDone.ElsaInstanceId,
            BookmarkToken = sDone2.BookmarkToken, StepSeq = 2, StageId = "step_two",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var liveIds = new[] { sPending.ElsaInstanceId, sGate.ElsaInstanceId, sParent.ElsaInstanceId, rChild.ElsaInstanceId };
        using var retMetrics = new DesktopCellRetentionMetrics();
        var parkedSvc = new BrainCellParkedRunService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        var retentionSvc = new DesktopCellRetentionService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            clock,
            retMetrics,
            NullLogger<DesktopCellRetentionService>.Instance);

        foreach (var hours in new[] { 25, 48, 170 })
        {
            clock.Set(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero).AddHours(hours));
            foreach (var inst in disk.Instances.List())
            {
                inst.CreatedAt = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
                inst.UpdatedAt = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
                disk.Instances.Save(inst, i => i.Id);
            }

            (await parkedSvc.SweepOnceAsync(default)).Should().Be(0, $"parked sweep at +{hours}h must not close live runs");
            await retentionSvc.SweepOnceAsync(default);

            foreach (var id in liveIds)
            {
                var inst = disk.Instances.List().SingleOrDefault(i => i.Id == id);
                inst.Should().NotBeNull($"unfinished run {id} must survive cleanup past {hours}h");
                inst!.Status.Should().Be(WorkflowStatus.Running, $"unfinished run {id} must stay running past {hours}h");
            }
        }

        // The finished run WAS deleted once past retention window.
        disk.Instances.List().Should().NotContain(i => i.Id == sDone.ElsaInstanceId,
            "finished runs past retention window are still cleaned up");
    }

    [Test]
    public async Task Refused_calls_leave_state_and_claim_untouched_and_deferred_sibling_prevents_partial_cancel()
    {
        var childFlow = SampleSubFlows.File("sample-refuse-child", """
        {
          "stages": [
            { "stage_id": "c1", "title": "C1", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-refuse-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0, "count_targets": true,
              "routes": { "pass": {"goto": "fan"}, "failed": "escalate" } },
            { "stage_id": "fan", "title": "Fan", "role": "architect", "kind": "work",
              "for_each": { "from_stage": "prep", "max": 8, "mode": "parallel" },
              "sub_flow": { "workflow_id": "sample-refuse-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);
        var stepFlow = TwoStepFlow("sample-refuse-step");

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [childFlow, parentFlow, stepFlow]);

        // 1. Refused InterveneAsync (wrong seat) must not touch claim generation or timestamps.
        var stepRun = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-refuse-intervene", Caller = Caller, WorkflowId = "sample-refuse-step",
            Issue = new IssueContext { Title = "Intervene" }, ProtocolVersion = "v2",
            RunContext = Context("th-refuse-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        await fence.AcquireAsync(stepRun.ElsaInstanceId, createIfMissing: true, default);
        var genBefore = fence.GenerationOf(stepRun.ElsaInstanceId);
        var updBefore = fence.UpdatedAtOf(stepRun.ElsaInstanceId);
        var wrongSeat = new InternalCaller { TenantId = Caller.TenantId, SeatId = "seat-other", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        var interveneRes = await Bridge(cell, b => b.InterveneAsync(new InternalCellInterveneRequest
        {
            RunId = "run-refuse-intervene", Caller = wrongSeat, ElsaInstanceId = stepRun.ElsaInstanceId,
            BookmarkToken = stepRun.BookmarkToken, Kind = InterventionKind.Steer, Instruction = "stop",
        }, default));
        interveneRes.Ok.Should().BeFalse();
        fence.GenerationOf(stepRun.ElsaInstanceId).Should().Be(genBefore, "refused intervene must not bump claim generation");
        fence.UpdatedAtOf(stepRun.ElsaInstanceId).Should().Be(updBefore, "refused intervene must not touch updated_at");

        // 2. Unreadable run with pending receipt: cancel must refuse BEFORE taking a claim.
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-refuse-intervene", Caller = Caller, ElsaInstanceId = stepRun.ElsaInstanceId,
            BookmarkToken = stepRun.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var corruptInst = disk.Instances.List().Single(i => i.Id == stepRun.ElsaInstanceId);
        corruptInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{broken";
        disk.Instances.Save(corruptInst, i => i.Id);
        var genUnreadable = fence.GenerationOf(stepRun.ElsaInstanceId);
        var updUnreadable = fence.UpdatedAtOf(stepRun.ElsaInstanceId);
        var cancelUnreadable = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-refuse-intervene", Caller = Caller, ElsaInstanceId = stepRun.ElsaInstanceId,
        }, default));
        cancelUnreadable.Ok.Should().BeFalse();
        cancelUnreadable.StatusCode.Should().Be(503);
        fence.GenerationOf(stepRun.ElsaInstanceId).Should().Be(genUnreadable, "refused cancel on unreadable pending run must not bump generation");
        fence.UpdatedAtOf(stepRun.ElsaInstanceId).Should().Be(updUnreadable, "refused cancel on unreadable pending run must not touch updated_at");

        // 3. Two sibling children where the SECOND sibling has a deferred receipt: cancel must fail 503 and cancel NEITHER sibling nor parent.
        var fanCaps = new List<string>(RetryCaps) { BrainCellCapabilities.ForEachFlows };
        var fanInit = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-refuse-siblings", Caller = Caller, WorkflowId = "sample-refuse-parent",
            Issue = new IssueContext { Title = "Siblings" }, ProtocolVersion = "v2",
            RunContext = Context("th-refuse-2"), Capabilities = fanCaps,
        }, default))).Value!;
        var fanStart = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-refuse-siblings", Caller = Caller, ElsaInstanceId = fanInit.ElsaInstanceId,
            BookmarkToken = fanInit.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect, Targets = 2 },
            Capabilities = fanCaps,
        }, default))).Value!;
        var siblings = fanStart.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children
            .OrderBy(c => c.ElsaInstanceId, StringComparer.Ordinal).ToList();
        siblings.Should().HaveCount(2);
        var secondSibling = siblings[1];
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-refuse-siblings", Caller = Caller, ElsaInstanceId = secondSibling.ElsaInstanceId,
            BookmarkToken = secondSibling.BookmarkToken, StepSeq = 1, StageId = "c1",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var sib2Inst = disk.Instances.List().Single(i => i.Id == secondSibling.ElsaInstanceId);
        sib2Inst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(sib2Inst, i => i.Id);

        var cancelSiblings = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-refuse-siblings", Caller = Caller, ElsaInstanceId = fanStart.ElsaInstanceId,
        }, default));
        cancelSiblings.Ok.Should().BeFalse();
        cancelSiblings.StatusCode.Should().Be(503);
        disk.Instances.List().Single(i => i.Id == siblings[0].ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running,
            "first sibling must NOT be cancelled when second sibling is deferred");
        disk.Instances.List().Single(i => i.Id == siblings[1].ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);
        disk.Instances.List().Single(i => i.Id == fanStart.ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);

        // 4. Start replay with fewer capabilities (lost refusal_dispute) on a run with a deferred receipt -> 503, not unhandled exception.
        var replayCaps = new List<string>(RetryCaps) { BrainCellCapabilities.RefusalDispute };
        var disputeRun = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-refuse-lostcap", Caller = Caller, WorkflowId = "sample-refuse-step",
            Issue = new IssueContext { Title = "Lost cap" }, ProtocolVersion = "v2",
            RunContext = Context("th-refuse-3"), Capabilities = replayCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-refuse-lostcap", Caller = Caller, ElsaInstanceId = disputeRun.ElsaInstanceId,
            BookmarkToken = disputeRun.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = replayCaps,
        }, default));
        var dInst = disk.Instances.List().Single(i => i.Id == disputeRun.ElsaInstanceId);
        dInst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(dInst, i => i.Id);
        var replayLost = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-refuse-lostcap", Caller = Caller, WorkflowId = "sample-refuse-step",
            Issue = new IssueContext { Title = "Lost cap" }, ProtocolVersion = "v2",
            RunContext = Context("th-refuse-3"), Capabilities = RetryCaps,
        }, default));
        replayLost.Ok.Should().BeFalse();
        replayLost.StatusCode.Should().Be(503);
    }

    [Test]
    public async Task Import_and_child_replacement_defer_without_mutating_deferred_run()
    {
        var stepFlow = TwoStepFlow("sample-import-step");
        var childFlow = SampleSubFlows.File("sample-import-child", """
        {
          "stages": [
            { "stage_id": "c1", "title": "C1", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-import-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-import-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [stepFlow, childFlow, parentFlow]);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-import-defer", Caller = Caller, WorkflowId = "sample-import-step",
            Issue = new IssueContext { Title = "Import defer" }, ProtocolVersion = "v2",
            RunContext = Context("th-import-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-import-defer", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var inst = disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId);
        inst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(inst, i => i.Id);
        var updBeforeImport = inst.UpdatedAt;

        var replacement = new Elsa.Workflows.State.WorkflowState
        {
            Id = start.ElsaInstanceId,
            DefinitionId = inst.DefinitionId,
            DefinitionVersionId = inst.DefinitionVersionId,
            Status = WorkflowStatus.Finished,
            SubStatus = WorkflowSubStatus.Finished,
        };

        using var scope = cell.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        await FluentActions.Awaiting(() => runtime.ImportWorkflowStateAsync(replacement))
            .Should().ThrowAsync<InvalidOperationException>("ImportWorkflowStateAsync must refuse Brain-prefixed state at the shared save boundary");
        var client = await runtime.CreateClientAsync(start.ElsaInstanceId);
        await FluentActions.Awaiting(() => client.ImportStateAsync(replacement))
            .Should().ThrowAsync<InvalidOperationException>("ImportStateAsync must refuse Brain-prefixed state at the shared save boundary");

        var instAfter = disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId);
        instAfter.Status.Should().Be(WorkflowStatus.Running);
        instAfter.UpdatedAt.Should().Be(updBeforeImport);
        fence.HasStoredInput(start.ElsaInstanceId).Should().BeTrue();

        // Part 2: replacing a half-made child with a deferred pending receipt must return 503 and NOT delete/replace it.
        var pStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-child-replace", Caller = Caller, WorkflowId = "sample-import-parent",
            Issue = new IssueContext { Title = "Child replace" }, ProtocolVersion = "v2",
            RunContext = Context("th-import-2"), Capabilities = RetryCaps,
        }, default))).Value!;

        using (var spScope = cell.CreateScope())
        {
            var br = (ElsaBrainCellBridgeService)spScope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            br.BeforeFanOutResumeForTesting = () => throw new InvalidOperationException("cut before parent resumes");
            var res = await br.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-child-replace", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
                BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "prep",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default);
            res.Ok.Should().BeFalse();
        }

        var childInst = disk.Instances.List().Single(i => i.ParentWorkflowInstanceId == pStart.ElsaInstanceId);
        var cAcq = (await fence.AcquireAsync(childInst.Id, createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(childInst.Id, cAcq.Generation, "bm-missing", "{\"k\":\"v\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        childInst.WorkflowState.Properties.Remove(DesktopStepMailbox.DirectiveProperty);
        childInst.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(childInst, i => i.Id);
        var childCreatedAt = childInst.CreatedAt;

        var contReplace = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-child-replace", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            Capabilities = RetryCaps,
        }, default));
        contReplace.Ok.Should().BeFalse();
        contReplace.StatusCode.Should().Be(503);
        var childAfter = disk.Instances.List().SingleOrDefault(i => i.Id == childInst.Id);
        childAfter.Should().NotBeNull("deferred half-made child must NOT be deleted or replaced");
        childAfter!.CreatedAt.Should().Be(childCreatedAt);
        fence.HasStoredInput(childInst.Id).Should().BeTrue();
    }

    [Test]
    public async Task Settlement_proof_rejects_finished_with_bookmark_and_counts_null_bookmark_receipts()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var fence = new InMemoryRunClaimFence(clock);

        // 1. Receipt with missing bookmark id must be counted in backlog metrics and selected by receipt claim batch.
        var acq = (await fence.AcquireAsync("inst-null-bm", createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync("inst-null-bm", acq.Generation, string.Empty, "{\"k\":\"v\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);

        var snap = await fence.GetBacklogSnapshotAsync(default);
        snap.UnsettledReceipts.Should().Be(1, "a receipt with a missing bookmark id must be visible in backlog metrics");
        snap.OldestReceiptAt.Should().NotBeNull();

        clock.Advance(TimeSpan.FromSeconds(5));
        var batch = await fence.ClaimBatchDueReceiptsAsync(
            TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), 10, null, default);
        batch.Select(x => x.InstanceId).Should().Contain("inst-null-bm",
            "a receipt with a missing bookmark id must be selected so it gets warned about");

        // 2. Finished state that STILL holds the claimed bookmark -> Deferred, NOT Done/None.
        var finId = "inst-finished-with-bm";
        var finAcq = (await fence.AcquireAsync(finId, createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(finId, finAcq.Generation, "bm-kept", "{\"k\":\"v\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        var finState = new Elsa.Workflows.State.WorkflowState
        {
            Id = finId,
            Status = WorkflowStatus.Finished,
            SubStatus = WorkflowSubStatus.Finished,
        };
        finState.Bookmarks.Add(new Elsa.Workflows.Models.Bookmark
        {
            Id = "bm-kept", Name = "test", Hash = "h", ActivityInstanceId = "a1",
        });
        using (WorkflowRunClaimContext.Push(new RunClaimLease(finId, finAcq.Generation, CancellationToken.None, fence, "bm-kept", "{\"k\":\"v\"}")))
        {
            var fakeClient = new Moq.Mock<IWorkflowClient>();
            var finRes = await StoredReceiptSettler.SettleIfPendingAsync(fakeClient.Object, finState, null, default);
            finRes.Status.Should().Be(StoredReceiptStatus.Deferred,
                "finished status alone is never proof when the claimed bookmark is still present");
        }
        fence.HasStoredInput(finId).Should().BeTrue();

        // 3. Unchanged state after resume -> Deferred.
        var unchId = "inst-unchanged";
        var unchAcq = (await fence.AcquireAsync(unchId, createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(unchId, unchAcq.Generation, "bm-still-here", "{\"k\":\"v\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        var unchState = new Elsa.Workflows.State.WorkflowState
        {
            Id = unchId, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
        };
        unchState.Bookmarks.Add(new Elsa.Workflows.Models.Bookmark
        {
            Id = "bm-still-here", Name = "test", Hash = "h", ActivityInstanceId = "a1",
        });
        unchState.ActivityExecutionContexts.Add(new Elsa.Workflows.State.ActivityExecutionContextState
        {
            Id = "a1", ScheduledActivityNodeId = "n1", Status = ActivityStatus.Running,
        });
        using (WorkflowRunClaimContext.Push(new RunClaimLease(unchId, unchAcq.Generation, CancellationToken.None, fence, "bm-still-here", "{\"k\":\"v\"}")))
        {
            var mockClient = new Moq.Mock<IWorkflowClient>();
            mockClient.Setup(c => c.RunInstanceAsync(Moq.It.IsAny<RunWorkflowInstanceRequest>(), Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RunWorkflowInstanceResponse { WorkflowInstanceId = unchId, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended });
            mockClient.Setup(c => c.ExportStateAsync(Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(unchState);
            var unchRes = await StoredReceiptSettler.SettleIfPendingAsync(mockClient.Object, unchState, null, default);
            unchRes.Status.Should().Be(StoredReceiptStatus.Deferred,
                "unchanged state that still holds the bookmark must defer");
        }

        // 4. Bookmark gone from saved state, but claim receipt NOT cleared -> Deferred.
        var stickyFence = new StickyReceiptFence(fence);
        var goneId = "inst-bm-gone-claim-kept";
        var goneAcq = (await fence.AcquireAsync(goneId, createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(goneId, goneAcq.Generation, "bm-gone", "{\"k\":\"v\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
        var beforeGone = new Elsa.Workflows.State.WorkflowState
        {
            Id = goneId, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
        };
        beforeGone.Bookmarks.Add(new Elsa.Workflows.Models.Bookmark
        {
            Id = "bm-gone", Name = "test", Hash = "h", ActivityInstanceId = "a1",
        });
        beforeGone.ActivityExecutionContexts.Add(new Elsa.Workflows.State.ActivityExecutionContextState
        {
            Id = "a1", ScheduledActivityNodeId = "n1", Status = ActivityStatus.Running,
        });
        var afterGone = new Elsa.Workflows.State.WorkflowState
        {
            Id = goneId, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
        };
        using (WorkflowRunClaimContext.Push(new RunClaimLease(goneId, goneAcq.Generation, CancellationToken.None, stickyFence, "bm-gone", "{\"k\":\"v\"}")))
        {
            var mockClient = new Moq.Mock<IWorkflowClient>();
            mockClient.Setup(c => c.RunInstanceAsync(Moq.It.IsAny<RunWorkflowInstanceRequest>(), Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RunWorkflowInstanceResponse { WorkflowInstanceId = goneId, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended });
            mockClient.Setup(c => c.ExportStateAsync(Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(afterGone);
            var goneRes = await StoredReceiptSettler.SettleIfPendingAsync(mockClient.Object, beforeGone, null, default);
            goneRes.Status.Should().Be(StoredReceiptStatus.Deferred,
                "bookmark absent from state while claim receipt is still present must defer");
        }
    }

    [Test]
    public async Task Ready_cell_without_loaded_flow_index_takes_over_pinned_open_run_automatically()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var flow = RetryFlow("sample-pinned-open", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        // Start cell B BEFORE cell A creates the run (registerSweep: false) so cell B's startup
        // scheduler never fires it before we clear BrainFlowStoreState.Active and run SweepOnceAsync.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence,
            clock: clock,
            registerSweep: false,
            extraFlows: [flow]);

        string instId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: clock,
            registerSweep: false,
            extraFlows: [flow]))
        {
            var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-pinned-open", Caller = Caller, WorkflowId = "sample-pinned-open",
                Issue = new IssueContext { Title = "Pinned open run" }, ProtocolVersion = "v2",
                RunContext = Context("th-pinned-open"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-pinned-open", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instId = s.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Clear flow store index while startup seeding IS ready (WorkflowSeedReadiness.IsReady == true):
        // the surviving cell can continue this pinned run by hand AND must take it over automatically.
        cellB.GetRequiredService<BrainFlowStoreState>().Activate(null!);

        clock.Set(fence.DueAtOf(instId)!.Value.AddSeconds(5));
        var sweepB = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.FromSeconds(1),
        };
        (await sweepB.SweepOnceAsync(default)).Should().Be(1,
            "a seeded cell without a loaded flow store index must still take over pinned open runs");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == instId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
    }

    [Test]
    public async Task Real_bookmark_queue_never_resumes_brain_runs_via_direct_or_shared_stimulus()
    {
        var flow = TwoStepFlow("sample-queue-step");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [flow]);

        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-queue-1", Caller = Caller, WorkflowId = "sample-queue-step",
            Issue = new IssueContext { Title = "Queue run 1" }, ProtocolVersion = "v2",
            RunContext = Context("th-queue-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        var bm1 = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == s1.ElsaInstanceId);

        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-queue-2", Caller = Caller, WorkflowId = "sample-queue-step",
            Issue = new IssueContext { Title = "Queue run 2" }, ProtocolVersion = "v2",
            RunContext = Context("th-queue-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var bm2 = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == s2.ElsaInstanceId);
        bm1.Hash = "shared-brain-hash";
        bm2.Hash = "shared-brain-hash";
        disk.Bookmarks.Save(bm1, b => b.Id);
        disk.Bookmarks.Save(bm2, b => b.Id);

        using (var scope = cell.CreateScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<IBookmarkQueue>();
            await queue.EnqueueAsync(new NewBookmarkQueueItem
            {
                WorkflowInstanceId = s1.ElsaInstanceId,
                BookmarkId = bm1.Id,
                Options = new ResumeBookmarkOptions
                {
                    Input = new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputReceipt] = JsonSerializer.Serialize(new StepReceipt
                        {
                            Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect,
                        }),
                    },
                },
            });
            await queue.EnqueueAsync(new NewBookmarkQueueItem
            {
                ActivityTypeName = bm2.Name,
                StimulusHash = "shared-brain-hash",
                Options = new ResumeBookmarkOptions
                {
                    Input = new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputReceipt] = JsonSerializer.Serialize(new StepReceipt
                        {
                            Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect,
                        }),
                    },
                },
            });
            await scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>().ProcessAsync(default);
        }

        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == s1.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_one",
            "Brain runs are resumed only by the bridge, scheduler, and takeover sweep, never by Elsa's bookmark queue");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_one",
            "shared stimuli in Elsa's bookmark queue must never resume Brain runs");

        // Bridge next-step still advances the run normally.
        var adv = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-queue-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        adv.Ok.Should().BeTrue();
        adv.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("step_two");
    }

    [Test]
    public async Task Two_cells_with_opposite_clock_offsets_use_shared_db_clock_without_early_expiry()
    {
        var dbClock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var cellAClock = new MutableClock(dbClock.GetUtcNow().AddMinutes(10));  // +10 min fast
        var cellBClock = new MutableClock(dbClock.GetUtcNow().AddMinutes(-10)); // -10 min slow
        var flow = RetryFlow("sample-clock-offset", pauseSeconds: 120);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(dbClock);

        await using var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(5),
            claimFence: fence,
            registerSweep: false,
            clock: cellAClock,
            extraFlows: [flow]);

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(5),
            claimFence: fence,
            registerSweep: false,
            clock: cellBClock,
            extraFlows: [flow]);

        var start = (await Bridge(cellB, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-clock-offset", Caller = Caller, WorkflowId = "sample-clock-offset",
            Issue = new IssueContext { Title = "Clock offset" }, ProtocolVersion = "v2",
            RunContext = Context("th-clock-offset"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cellB, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-clock-offset", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // Force due_at to DB clock + 120s (still 2 minutes in the future according to DB clock,
        // even though cell A's local clock is +10 minutes ahead!).
        var dueAt = dbClock.GetUtcNow().AddSeconds(120);
        var inst = disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId);
        var oldDelayBm = inst.WorkflowState.Bookmarks.Single(b => b.Name == "Elsa.Delay");
        inst.WorkflowState.Bookmarks.Remove(oldDelayBm);
        inst.WorkflowState.Bookmarks.Add(oldDelayBm with { Payload = new DelayPayload(dueAt) });
        disk.Instances.Save(inst, i => i.Id);
        await fence.SyncDueAtAsync(start.ElsaInstanceId, fence.GenerationOf(start.ElsaInstanceId), dueAt, default);

        // 1. Fast cell A (+10 min ahead) sweeps: MUST NOT fire early because DB clock is still 120s before due_at.
        var sweepA = new BrainCellOverdueTimerService(
            cellA.GetRequiredService<IServiceScopeFactory>(),
            cellA.GetRequiredService<BrainCellOptions>(),
            cellAClock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellA.GetRequiredService<WorkflowSeedReadiness>(),
            cellA.GetRequiredService<BrainFlowStoreState>(),
            cellA.GetRequiredService<BrainCellTakeoverMetrics>())
        {
            OverdueGrace = TimeSpan.FromSeconds(5),
        };
        (await sweepA.SweepOnceAsync(default)).Should().Be(0,
            "fast cell (+10m) must use DB clock and never fire a deadline 120s in the future");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind.Should().Be(DesktopDirectiveKinds.RetryWait);

        // 2. Advance DB clock past dueAt + grace -> claim lease once -> no early lease reuse,
        // and a stale worker cannot overwrite a newer lease's retry time.
        dbClock.Set(dueAt.AddSeconds(10));
        var firstClaim = await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 1, null, default);
        firstClaim.Should().ContainSingle(x => x.InstanceId == start.ElsaInstanceId);
        var lease1 = firstClaim[0].LeaseUntil;

        dbClock.Advance(TimeSpan.FromSeconds(30));
        (await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 1, null, default))
            .Should().BeEmpty("lease must not be reused before DB clock passes leaseUntil");

        dbClock.Set(lease1.AddSeconds(1));
        var secondClaim = await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 1, null, default);
        secondClaim.Should().ContainSingle(x => x.InstanceId == start.ElsaInstanceId);
        var lease2 = secondClaim[0].LeaseUntil;
        lease2.Should().BeAfter(lease1);

        await fence.RecordSweepBackoffAsync(start.ElsaInstanceId, lease1, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10), default);
        fence.NextTryAtOf(start.ElsaInstanceId).Should().Be(lease2, "stale worker must not overwrite a newer lease");
        fence.TriesOf(start.ElsaInstanceId).Should().Be(0);
    }

    [Test]
    public async Task Backfill_retries_after_page_two_error_isolates_malformed_row_and_checks_locked_state()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var flow = RetryFlow("sample-backfill-retry", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        var ids = new List<string>();
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: clock,
            registerSweep: false,
            extraFlows: [flow]))
        {
            for (var n = 0; n < 3; n++)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-backfill-{n}", Caller = Caller, WorkflowId = "sample-backfill-retry",
                    Issue = new IssueContext { Title = $"Backfill {n}" }, ProtocolVersion = "v2",
                    RunContext = Context($"th-backfill-{n}"), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-backfill-{n}", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                ids.Add(s.ElsaInstanceId);
                await fence.SyncDueAtAsync(s.ElsaInstanceId, fence.GenerationOf(s.ElsaInstanceId), null, default);
            }
            await StopCellAsync(cellA);
        }
        // Sort ids to match BackfillAsync's Id-ascending order so ids[0] is always the 4th row (page 1)
        // and ids[1], ids[2] are always on page 2.
        ids.Sort(StringComparer.Ordinal);

        const string malformedId = "tbr-00000000000000000000000000000001";
        const string badTsId = "tbr-00000000000000000000000000000002";
        const string badReceiptId = "tbr-00000000000000000000000000000003";

        disk.Instances.Add(new WorkflowInstance
        {
            Id = malformedId, DefinitionId = "sample-backfill-retry", DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!, CreatedAt = clock.GetUtcNow().AddMinutes(-5), UpdatedAt = clock.GetUtcNow().AddMinutes(-5),
        }, i => i.Id);

        // Row on page 1 with an invalid stored timestamp (out-of-range Unix ms) so EarliestDueAt throws.
        var badTsState = new Elsa.Workflows.State.WorkflowState
        {
            Id = badTsId,
            DefinitionId = "sample-backfill-retry",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            Properties = new Dictionary<string, object>
            {
                [ElsaBrainCellBridgeService.PropTenant] = Caller.TenantId,
                [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                [DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.AwaitHuman,
                    StageId = "ask",
                    BookmarkId = "bm-bad-ts",
                    ExpiresAtMs = long.MaxValue,
                }),
            },
            Bookmarks =
            [
                new Elsa.Workflows.Models.Bookmark("bm-bad-ts", WorkflowDelayDeadline.DelayBookmarkName, "hash-bad-ts", null, "act-1", "act-inst-1", null, clock.GetUtcNow()),
            ],
        };
        disk.Instances.Add(new WorkflowInstance
        {
            Id = badTsId, DefinitionId = "sample-backfill-retry", DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = badTsState, CreatedAt = clock.GetUtcNow().AddMinutes(-5), UpdatedAt = clock.GetUtcNow().AddMinutes(-5),
        }, i => i.Id);

        // Row on page 1 with a malformed pending receipt in the claim table so EnterRunAsync throws under the lock.
        var badReceiptInst = disk.Instances.List().Single(i => i.Id == ids[0]);
        var badReceiptClone = JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(badReceiptInst))!;
        badReceiptClone.Id = badReceiptId;
        badReceiptClone.WorkflowState.Id = badReceiptId;
        disk.Instances.Add(badReceiptClone, i => i.Id);
        var badReceiptAcq = (await fence.AcquireAsync(badReceiptId, createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(
            badReceiptId,
            badReceiptAcq.Generation,
            badReceiptClone.WorkflowState.Bookmarks.First().Id,
            "{not-valid-json",
            allowUnclaimedRecovery: true,
            deleteBookmarkFallback: null,
            default);

        // Keep ids[0]'s Elsa.Delay bookmark present during the page load, then remove it right BEFORE
        // backfill acquires the lock so this test fails if the live-state read under the lock is removed.
        var consumedBetweenReadAndLock = 0;
        var metrics = new BrainCellTakeoverMetrics();
        var failPageTwoOnce = 1;
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence,
            clock: clock,
            metrics: metrics,
            registerSweep: false,
            extraFlows: [flow]);

        var failingScopeFactory = new FailPageTwoScopeFactory(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            () => Interlocked.Exchange(ref failPageTwoOnce, 0) == 1,
            onBatchLoaded: loadedIds =>
            {
                if (loadedIds.Contains(ids[0]) && Interlocked.Exchange(ref consumedBetweenReadAndLock, 1) == 0)
                {
                    var live = disk.Instances.List().Single(i => i.Id == ids[0]);
                    var delayBm = live.WorkflowState.Bookmarks.FirstOrDefault(b => b.Name == "Elsa.Delay");
                    if (delayBm is not null)
                    {
                        live.WorkflowState.Bookmarks.Remove(delayBm);
                        disk.Instances.Save(live, i => i.Id);
                    }
                }
            });
        var svc = new BrainCellOverdueTimerService(
            failingScopeFactory,
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            metrics: metrics)
        {
            BackfillPageSize = 4,
        };

        await FluentActions.Awaiting(() => svc.BackfillAsync(default)).Should().ThrowAsync<IOException>();
        svc.BackfillComplete.Should().BeFalse();
        metrics.BackfillUnreadable.Should().BeGreaterThanOrEqualTo(3,
            "null state, invalid timestamp, and malformed pending receipt on page 1 must all be isolated and counted");
        consumedBetweenReadAndLock.Should().Be(1,
            "ids[0] must have had its delay bookmark removed AFTER the batch read and BEFORE the lock read");
        fence.DueAtOf(ids[0]).Should().BeNull(
            "the live-state check under the lock must see the consumed delay and never write the stale pre-lock deadline");

        var filled = await svc.BackfillAsync(default);
        svc.BackfillComplete.Should().BeTrue();
        filled.Should().BeGreaterThanOrEqualTo(2);
        fence.DueAtOf(ids[0]).Should().BeNull("consumed deadline must never be restored by backfill");
        fence.DueAtOf(ids[1]).Should().NotBeNull("run on page 2 must be backfilled once DB returns");
        fence.DueAtOf(ids[2]).Should().NotBeNull("run on page 2 must be backfilled once DB returns");
    }

    [Test]
    public async Task Slow_first_item_does_not_delay_other_due_items_and_sweep_respects_cancellation()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var flow = RetryFlow("sample-slow-item", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        // Start cell B before cell A creates runs so only sweepB drives the due items.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence,
            clock: clock,
            registerSweep: false,
            extraFlows: [flow]);

        var ids = new List<string>();
        DateTimeOffset maxDue = DateTimeOffset.MinValue;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: clock,
            registerSweep: false,
            extraFlows: [flow]))
        {
            for (var n = 0; n < 5; n++)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-slow-{n}", Caller = Caller, WorkflowId = "sample-slow-item",
                    Issue = new IssueContext { Title = $"Slow {n}" }, ProtocolVersion = "v2",
                    RunContext = Context($"th-slow-{n}"), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-slow-{n}", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                ids.Add(s.ElsaInstanceId);
                var due = fence.DueAtOf(s.ElsaInstanceId)!.Value;
                if (due > maxDue) maxDue = due;
                await fence.SyncDueAtAsync(s.ElsaInstanceId, fence.GenerationOf(s.ElsaInstanceId),
                    due.AddMilliseconds(n * 10), default);
            }
            await StopCellAsync(cellA);
        }

        clock.Set(maxDue.AddSeconds(30));

        var slowId = ids[0];
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = 0;

        var sweepB = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.FromSeconds(1),
            MaxConcurrency = 3,
            BeforeLockForTesting = async id =>
            {
                if (id == slowId)
                {
                    slowStarted.TrySetResult();
                    await releaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                else
                {
                    Interlocked.Increment(ref fastCompleted);
                }
            },
        };

        var sweepTask = sweepB.SweepOnceAsync(default);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await ElsaRuntimeHarness.UntilAsync(() =>
            ids.Skip(1).All(id => DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == id)
                .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind == DesktopDirectiveKinds.Execute),
            "other due items to finish while slow first item is still running", TimeSpan.FromSeconds(5));

        releaseSlow.TrySetResult();
        (await sweepTask).Should().Be(5);
        fastCompleted.Should().Be(4);

        // Part 2: cancelling the sweep stops promptly and releases the in-flight item's sweep lease.
        var cancelRun = (await Bridge(cellB, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-slow-cancel", Caller = Caller, WorkflowId = "sample-slow-item",
            Issue = new IssueContext { Title = "Cancel sweep" }, ProtocolVersion = "v2",
            RunContext = Context("th-slow-cancel"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cellB, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-slow-cancel", Caller = Caller, ElsaInstanceId = cancelRun.ElsaInstanceId,
            BookmarkToken = cancelRun.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
        clock.Set(fence.DueAtOf(cancelRun.ElsaInstanceId)!.Value.AddSeconds(30));

        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweepCancel = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.FromSeconds(1),
            MaxConcurrency = 2,
            BeforeLockForTesting = async id =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
            },
        };
        var cancelTask = sweepCancel.SweepOnceAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await FluentActions.Awaiting(() => cancelTask).Should().ThrowAsync<OperationCanceledException>();
        fence.NextTryAtOf(cancelRun.ElsaInstanceId).Should().BeNull(
            "cancelling the sweep must release the item's sweep lease so a peer can pick it up");
    }

    [Test]
    public async Task Import_with_older_state_while_pending_receipt_exists_conflicts_and_keeps_settled_state()
    {
        var flow = TwoStepFlow("sample-import-conflict");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            registerSweep: false,
            extraFlows: [flow]);

        // Run 1: test IWorkflowRuntime.ImportWorkflowStateAsync
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-import-1", Caller = Caller, WorkflowId = "sample-import-conflict",
            Issue = new IssueContext { Title = "Import conflict runtime" }, ProtocolVersion = "v2",
            RunContext = Context("th-import-1"), Capabilities = RetryCaps,
        }, default))).Value!;

        Elsa.Workflows.State.WorkflowState oldState1;
        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            oldState1 = (await rt.ExportWorkflowStateAsync(s1.ElsaInstanceId))!;
        }
        var oldBm1 = s1.BookmarkToken!;

        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-import-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = oldBm1, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            await FluentActions.Awaiting(() => rt.ImportWorkflowStateAsync(oldState1))
                .Should().ThrowAsync<InvalidOperationException>(
                    "external import of a Brain-prefixed run must be refused immediately");
        }

        // Pending receipt remains intact after the refused external import and settles cleanly via Continue.
        var c1 = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-import-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            Capabilities = RetryCaps,
        }, default));
        c1.Ok.Should().BeTrue();

        var live1 = disk.Instances.List().Single(i => i.Id == s1.ElsaInstanceId).WorkflowState;
        DesktopStepMailbox.Read(live1.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two",
            "the settled receipt effect must stay after a refused stale import");
        live1.Bookmarks.Select(b => b.Id).Should().NotContain(oldBm1, "old bookmark must not return");

        // Run 2: test IWorkflowClient.ImportStateAsync
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-import-2", Caller = Caller, WorkflowId = "sample-import-conflict",
            Issue = new IssueContext { Title = "Import conflict client" }, ProtocolVersion = "v2",
            RunContext = Context("th-import-2"), Capabilities = RetryCaps,
        }, default))).Value!;

        Elsa.Workflows.State.WorkflowState oldState2;
        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var cl = await rt.CreateClientAsync(s2.ElsaInstanceId);
            oldState2 = await cl.ExportStateAsync();
        }
        var oldBm2 = s2.BookmarkToken!;

        await InterruptAfterClaimAsync(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-import-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = oldBm2, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var cl = await rt.CreateClientAsync(s2.ElsaInstanceId);
            await FluentActions.Awaiting(() => cl.ImportStateAsync(oldState2))
                .Should().ThrowAsync<InvalidOperationException>(
                    "client ImportStateAsync on a Brain-prefixed run must be refused immediately");
        }

        var c2 = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-import-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            Capabilities = RetryCaps,
        }, default));
        c2.Ok.Should().BeTrue();

        var live2 = disk.Instances.List().Single(i => i.Id == s2.ElsaInstanceId).WorkflowState;
        DesktopStepMailbox.Read(live2.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two");
        live2.Bookmarks.Select(b => b.Id).Should().NotContain(oldBm2);
    }

    [Test]
    public async Task Non_brain_filter_with_multiple_matches_loads_once_under_filter_lock_and_resumes_by_bookmark_id()
    {
        var bm1 = new StoredBookmark { Id = "adl-bm-1", WorkflowInstanceId = "adl-inst-1", Name = "AdlSignal", Hash = "adl-hash" };
        var bm2 = new StoredBookmark { Id = "adl-bm-2", WorkflowInstanceId = "adl-inst-2", Name = "AdlSignal", Hash = "adl-hash" };

        var resumed = new List<(string InstanceId, string? BookmarkId)>();
        var runtime = new Mock<IWorkflowRuntime>();
        runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var client = new Mock<IWorkflowClient>();
                client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RunWorkflowInstanceRequest req, CancellationToken _) =>
                    {
                        resumed.Add((id ?? "", req.BookmarkId));
                        return new RunWorkflowInstanceResponse { WorkflowInstanceId = id ?? "", Status = WorkflowStatus.Running };
                    });
                return client.Object;
            });

        var bookmarks = new Mock<IBookmarkStore>();
        bookmarks.Setup(b => b.FindManyAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { bm1, bm2 });

        var instances = new Mock<IWorkflowInstanceStore>(MockBehavior.Strict);
        var hasher = new Mock<IStimulusHasher>();
        var locks = new SharedInMemoryDistributedLockProvider();
        var lockOptions = Microsoft.Extensions.Options.Options.Create(
            new Elsa.Common.DistributedHosting.DistributedLockingOptions { LockAcquisitionTimeout = TimeSpan.FromSeconds(5) });

        var resumer = new ErasedRunSkippingWorkflowResumer(
            runtime.Object, bookmarks.Object, hasher.Object, locks, lockOptions);

        var broadFilter = new BookmarkFilter { Name = "AdlSignal", Hash = "adl-hash" };
        var opts = new ResumeBookmarkOptions { Input = new Dictionary<string, object> { ["k"] = "v" } };

        var actual = (await resumer.ResumeAsync(broadFilter, opts)).ToList();
        actual.Should().HaveCount(2);
        resumed.Should().Equal(("adl-inst-1", "adl-bm-1"), ("adl-inst-2", "adl-bm-2"));
        bookmarks.Verify(b => b.FindManyAsync(broadFilter, It.IsAny<CancellationToken>()), Times.Once,
            "the resumer must load matching bookmarks once under Elsa's filter lock");
        instances.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Fast_clock_cell_restart_does_not_fire_brain_delay_early_and_fires_at_db_time()
    {
        var dbClock = new OffsetClock(TimeSpan.Zero);
        var fastClock = new OffsetClock(TimeSpan.FromMinutes(10));
        var retryFlow = RetryFlow("sample-fast-clock-delay", pauseSeconds: 4);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(dbClock);

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: dbClock,
            registerSweep: false,
            extraFlows: [retryFlow]))
        {
            var started = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-fast-delay", Caller = Caller, WorkflowId = "sample-fast-clock-delay",
                Issue = new IssueContext { Title = "Fast clock delay" }, ProtocolVersion = "v2",
                RunContext = Context("th-fast-delay"), Capabilities = RetryCaps,
            }, default))).Value!;
            var paused = (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fast-delay", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
                BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = started.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Restart on cell B whose local clock is 10 minutes FAST while the DB clock is real UTC.
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: fastClock,
            registerSweep: false,
            extraFlows: [retryFlow]);

        // Wait past the 1s startup NotReady retry delay so the fast-clock scheduler definitely attempts to fire,
        // while still ~2.5s BEFORE the 4s DB deadline.
        await Task.Delay(1500);

        var stillWaiting = disk.Instances.List().Single(i => i.Id == instanceId);
        stillWaiting.Status.Should().Be(WorkflowStatus.Running,
            "a cell whose local clock is 10 minutes fast must NOT fire a Brain delay early");
        DesktopStepMailbox.Read(stillWaiting.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);

        // Once the real DB clock passes the 4s deadline, the re-armed delay fires on time.
        await ElsaRuntimeHarness.UntilAsync(() =>
            DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == instanceId)
                .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind == DesktopDirectiveKinds.Execute,
            "re-armed delay to fire once the DB clock passes the deadline",
            TimeSpan.FromSeconds(8));
    }

    [Test]
    public async Task Fast_clock_cell_accepts_answer_before_db_deadline_using_db_clock()
    {
        var t0 = DateTimeOffset.UtcNow;
        var dbClock = new MutableClock(t0);
        var fastClock = new MutableClock(t0.AddMinutes(10));
        var timedFlow = SampleSubFlows.File("sample-fast-clock-answer",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 60 """),
                BrainCellRoutesTests.S("after")),
            contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(dbClock);

        InternalCellDirectiveResponse started;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: dbClock,
            registerSweep: false,
            extraFlows: [timedFlow]))
        {
            started = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-fast-answer", Caller = Caller, WorkflowId = "sample-fast-clock-answer",
                Issue = new IssueContext { Title = "Fast clock answer" }, ProtocolVersion = "v2",
                RunContext = Context("th-fast-answer"), Capabilities = RetryCaps,
            }, default))).Value!;
            started.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
            await StopCellAsync(cellA);
        }

        // Advance DB time to 55s (5s BEFORE the 60s deadline), while cell B's local clock is 10m55s past start.
        dbClock.Advance(TimeSpan.FromSeconds(55));
        fastClock.Advance(TimeSpan.FromSeconds(55));

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            clock: fastClock,
            registerSweep: false,
            extraFlows: [timedFlow]);

        var wait = (InternalCellDecision.AwaitHuman)started.Decision;
        var answer = await Bridge(cellB, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-fast-answer", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));

        answer.Ok.Should().BeTrue();
        answer.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "an answer submitted before the DB deadline must be accepted even on a cell with a +10m fast clock")
            .Which.Step.StageId.Should().Be("after");
    }

    [Test]
    public async Task Steady_receipt_stream_does_not_starve_due_deadline_and_refreshes_metrics_mid_drain()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var stepFlow = TwoStepFlow("sample-turn-step");
        var retryFlow = RetryFlow("sample-turn-deadline", pauseSeconds: 5);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var innerFence = new InMemoryRunClaimFence(clock);
        var metricsRefreshesDuringDrain = 0;
        var drainActive = false;
        innerFence.OnGetBacklogSnapshotForTesting = () =>
        {
            if (Volatile.Read(ref drainActive))
                Interlocked.Increment(ref metricsRefreshesDuringDrain);
        };

        var receiptIds = new List<string>();
        string deadlineId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: innerFence,
            clock: clock,
            registerSweep: false,
            extraFlows: [stepFlow, retryFlow]))
        {
            // Create 6 runs with unsettled pending receipts.
            for (var i = 0; i < 6; i++)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-stream-r-{i}", Caller = Caller, WorkflowId = "sample-turn-step",
                    Issue = new IssueContext { Title = $"Receipt {i}" }, ProtocolVersion = "v2",
                    RunContext = Context($"th-stream-r-{i}"), Capabilities = RetryCaps,
                }, default))).Value!;
                await InterruptAfterClaimAsync(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-stream-r-{i}", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "step_one",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default));
                receiptIds.Add(s.ElsaInstanceId);
            }

            // Create 1 run with a due deadline.
            var sd = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-stream-d", Caller = Caller, WorkflowId = "sample-turn-deadline",
                Issue = new IssueContext { Title = "Due deadline" }, ProtocolVersion = "v2",
                RunContext = Context("th-stream-d"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-stream-d", Caller = Caller, ElsaInstanceId = sd.ElsaInstanceId,
                BookmarkToken = sd.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            deadlineId = sd.ElsaInstanceId;
            var due = WorkflowDelayDeadline.EarliestDueAt(disk.Instances.List().Single(i => i.Id == deadlineId).WorkflowState);
            await innerFence.SyncDueAtAsync(deadlineId, innerFence.GenerationOf(deadlineId), due, default);
            await StopCellAsync(cellA);
        }

        var metrics = new BrainCellTakeoverMetrics();
        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: innerFence,
            clock: clock,
            metrics: metrics,
            registerSweep: false,
            extraFlows: [stepFlow, retryFlow]);

        // Advance the shared clock AFTER cell B starts so cell B's startup bookmark scheduler
        // does not fire deadlineId ahead of the takeover sweep under test.
        clock.Set(innerFence.DueAtOf(deadlineId)!.Value.AddSeconds(30));

        var order = new List<string>();
        var sweep = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            metrics: metrics)
        {
            OverdueGrace = TimeSpan.FromSeconds(1),
            MaxConcurrency = 1,
            BeforeLockForTesting = id =>
            {
                order.Add(id);
                // Simulate a long drain exceeding the periodic metrics refresh window.
                if (order.Count == 2)
                    clock.Advance(TimeSpan.FromSeconds(20));
                return Task.CompletedTask;
            },
        };

        Volatile.Write(ref drainActive, true);
        var handled = await sweep.SweepOnceAsync(default);
        Volatile.Write(ref drainActive, false);

        handled.Should().Be(7);
        var deadlineIndex = order.IndexOf(deadlineId);
        deadlineIndex.Should().BeInRange(0, 2,
            "receipts and deadlines must take turns so a steady receipt stream cannot starve a due deadline");
        metricsRefreshesDuringDrain.Should().BeGreaterThanOrEqualTo(2,
            "backlog metrics must refresh during a long drain, not only once after all items finish");
    }

    [Test]
    public async Task Start_fails_with_503_and_creates_nothing_when_claim_or_pre_commit_save_fails_and_orphan_claim_is_harmless()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var flow = SampleSubFlows.File("sample-claim-start",
            BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("step_one")),
            contract: null);
        var sharedLocks = new SharedInMemoryDistributedLockProvider();

        // 1. Claim refused (AcquireAsync returns null) -> 503 instance_unavailable, zero instances created.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var innerFence = new InMemoryRunClaimFence(clock);
            var refusingFence = new FaultAcquireFence(innerFence, (_, _) => Task.FromResult<RunClaimAcquisition?>(null));
            await using var cell = await StartCellAsync(
                disk, sharedLocks, cellId: "cell-refuse",
                sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
                claimFence: refusingFence, clock: clock, registerSweep: false, extraFlows: [flow]);

            var res = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-claim-refused", Caller = Caller, WorkflowId = "sample-claim-start",
                Issue = new IssueContext { Title = "Refused" }, ProtocolVersion = "v2",
                RunContext = Context("th-claim-refused"), Capabilities = RetryCaps,
            }, default));

            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(503);
            res.Error.Should().Be("instance_unavailable");
            disk.Instances.List().Should().BeEmpty("no instance may be created when claim acquisition returns null");
        }

        // 2. Claim write fails (AcquireAsync throws) -> 503 instance_unavailable, zero instances created.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var innerFence = new InMemoryRunClaimFence(clock);
            var throwingFence = new FaultAcquireFence(innerFence, (_, _) => throw new IOException("claim write failed"));
            await using var cell = await StartCellAsync(
                disk, sharedLocks, cellId: "cell-write-fail",
                sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
                claimFence: throwingFence, clock: clock, registerSweep: false, extraFlows: [flow]);

            var res = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-claim-throw", Caller = Caller, WorkflowId = "sample-claim-start",
                Issue = new IssueContext { Title = "Write fail" }, ProtocolVersion = "v2",
                RunContext = Context("th-claim-throw"), Capabilities = RetryCaps,
            }, default));

            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(503);
            res.Error.Should().Be("instance_unavailable");
            disk.Instances.List().Should().BeEmpty("no instance may be created when claim write fails");
        }

        // 3. Transaction/save fails -> 503 instance_unavailable, zero instances created.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var innerFence = new InMemoryRunClaimFence(clock);
            await using var cell = await StartCellAsync(
                disk, sharedLocks, cellId: "cell-tx-fail",
                sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
                claimFence: innerFence, clock: clock, registerSweep: false,
                failInstanceSave: true, extraFlows: [flow]);

            var res = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-tx-fail", Caller = Caller, WorkflowId = "sample-claim-start",
                Issue = new IssueContext { Title = "Tx fail" }, ProtocolVersion = "v2",
                RunContext = Context("th-tx-fail"), Capabilities = RetryCaps,
            }, default));

            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(503);
            res.Error.Should().Be("instance_unavailable");
            disk.Instances.List().Should().BeEmpty("failed save must leave no instance behind");
        }

        // 4. Orphan claim row left behind without a workflow instance (kill between claim and save):
        // does no harm to metrics, sweep, or backfill, and is cleaned up by tombstone pruning.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var fence = new InMemoryRunClaimFence(clock, (id, _) => Task.FromResult(disk.Instances.List().Any(i => i.Id == id)));
            await fence.AcquireAsync("orphan-claim-inst", createIfMissing: true, default);
            fence.GenerationOf("orphan-claim-inst").Should().Be(1);

            await using var cell = await StartCellAsync(
                disk, sharedLocks, cellId: "cell-orphan",
                sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromSeconds(1),
                claimFence: fence, clock: clock, registerSweep: false, extraFlows: [flow]);

            var snap = await fence.GetBacklogSnapshotAsync(default);
            snap.UnsettledReceipts.Should().Be(0);
            snap.OverdueDeadlines.Should().Be(0);

            var svc = new BrainCellOverdueTimerService(
                cell.GetRequiredService<IServiceScopeFactory>(),
                cell.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellOverdueTimerService>.Instance,
                cell.GetRequiredService<WorkflowSeedReadiness>())
            {
                OverdueGrace = TimeSpan.FromSeconds(1),
            };
            (await svc.BackfillAsync(default)).Should().Be(0);
            (await svc.SweepOnceAsync(default)).Should().Be(0);

            clock.Advance(TimeSpan.FromHours(25));
            var pruned = await fence.PruneExpiredTombstonesAsync(clock.GetUtcNow().AddHours(-24), default);
            pruned.Should().Be(1, "orphan claim row without a workflow instance must be pruned cleanly");
            fence.GenerationOf("orphan-claim-inst").Should().Be(0);
        }
    }

    [Test]
    public async Task Resumer_skips_brain_bookmarks_by_prefix_and_passes_non_brain_without_loading_instances()
    {
        var brainStepBm = new StoredBookmark
        {
            Id = "brain-bm-1", WorkflowInstanceId = "tbr-00000000000000000000000000000901",
            Name = WaitForDesktopStepActivity.StepBookmarkName, Hash = "h-brain",
        };
        var brainDelayBm = new StoredBookmark
        {
            Id = "brain-delay-1", WorkflowInstanceId = "tbr-00000000000000000000000000000902",
            Name = WorkflowDelayDeadline.DelayBookmarkName,
            Hash = "h-delay",
        };
        var adlBm = new StoredBookmark
        {
            Id = "adl-bm-1", WorkflowInstanceId = "adl-inst-1",
            Name = "AdlSignal", Hash = "h-mixed",
        };
        var brainActBm = new StoredBookmark
        {
            Id = "brain-act-bm", WorkflowInstanceId = "tbr-00000000000000000000000000000903",
            Name = "AnyActivity", ActivityInstanceId = "act-mixed-1",
        };
        var adlActBm = new StoredBookmark
        {
            Id = "adl-act-bm", WorkflowInstanceId = "adl-inst-2",
            Name = "AnyActivity", ActivityInstanceId = "act-mixed-1",
        };

        var resumed = new List<(string InstanceId, string? BookmarkId)>();
        var runtime = new Mock<IWorkflowRuntime>();
        runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var client = new Mock<IWorkflowClient>();
                client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RunWorkflowInstanceRequest req, CancellationToken _) =>
                    {
                        resumed.Add((id ?? "", req.BookmarkId));
                        return new RunWorkflowInstanceResponse { WorkflowInstanceId = id ?? "", Status = WorkflowStatus.Running };
                    });
                return client.Object;
            });

        var bookmarks = new Mock<IBookmarkStore>();
        var instances = new Mock<IWorkflowInstanceStore>(MockBehavior.Strict);
        var hasher = new Mock<IStimulusHasher>();
        var locks = new SharedInMemoryDistributedLockProvider();
        var lockOptions = Microsoft.Extensions.Options.Options.Create(
            new Elsa.Common.DistributedHosting.DistributedLockingOptions { LockAcquisitionTimeout = TimeSpan.FromSeconds(5) });

        var resumer = new ErasedRunSkippingWorkflowResumer(
            runtime.Object, bookmarks.Object, hasher.Object, locks, lockOptions);

        // 1. Brain-only filter (prefix only, no bookmark metadata) -> returns empty, never calls runtime, never loads instances.
        bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Hash == "h-brain"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { brainStepBm, brainDelayBm });
        var brainOnly = (await resumer.ResumeAsync(new BookmarkFilter { Hash = "h-brain" })).ToList();
        brainOnly.Should().BeEmpty("Elsa resumer/queue must never resume Brain runs");
        resumed.Should().BeEmpty();

        // 2. Mixed filter (1 Brain + 1 non-Brain) -> single lookup, resumes only the non-Brain match by bookmark id.
        bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Hash == "h-mixed"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { brainStepBm, adlBm });
        var mixed = (await resumer.ResumeAsync(new BookmarkFilter { Hash = "h-mixed" })).ToList();
        mixed.Should().ContainSingle(r => r.WorkflowInstanceId == "adl-inst-1");
        resumed.Should().Equal(("adl-inst-1", "adl-bm-1"));
        bookmarks.Verify(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Hash == "h-mixed"), It.IsAny<CancellationToken>()), Times.Once);

        // 3. Activity-instance-only ResumeBookmarkRequest -> takes the same path: single lookup, skips Brain, resumes non-Brain by bookmark id.
        resumed.Clear();
        bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.ActivityInstanceId == "act-mixed-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { brainActBm, adlActBm });
        var actOnly = (await resumer.ResumeAsync(new ResumeBookmarkRequest { ActivityInstanceId = "act-mixed-1" })).ToList();
        actOnly.Should().ContainSingle(r => r.WorkflowInstanceId == "adl-inst-2");
        resumed.Should().Equal(("adl-inst-2", "adl-act-bm"));
        bookmarks.Verify(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.ActivityInstanceId == "act-mixed-1"), It.IsAny<CancellationToken>()), Times.Once);

        instances.VerifyNoOtherCalls();
    }

    [Test]
    public async Task External_import_refuses_idle_brain_run_and_allows_changed_non_brain_run()
    {
        var flow = TwoStepFlow("sample-external-import");
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, registerSweep: false, extraFlows: [flow]);

        // 1. Idle, completely unchanged Brain run: external import through wrapped runtime/client MUST be refused.
        var started = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-idle-import", Caller = Caller, WorkflowId = "sample-external-import",
            Issue = new IssueContext { Title = "Idle brain import" }, ProtocolVersion = "v2",
            RunContext = Context("th-idle-import"), Capabilities = RetryCaps,
        }, default))).Value!;

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var exported = (await rt.ExportWorkflowStateAsync(started.ElsaInstanceId))!;
            await FluentActions.Awaiting(() => rt.ImportWorkflowStateAsync(exported))
                .Should().ThrowAsync<InvalidOperationException>(
                    "external ImportWorkflowStateAsync on a Brain run must be refused even when idle and unchanged");

            var client = await rt.CreateClientAsync(started.ElsaInstanceId);
            await FluentActions.Awaiting(() => client.ImportStateAsync(exported))
                .Should().ThrowAsync<InvalidOperationException>(
                    "external ImportStateAsync on a Brain run must be refused even when idle and unchanged");
        }

        // 2. Non-Brain (ADL) run whose bookmarks, status, and properties changed after export:
        // external import through wrapped runtime/client MUST succeed untouched.
        var adlId = "adl-run-external-import";
        var initialAdl = new WorkflowInstance
        {
            Id = adlId,
            DefinitionId = "adl-non-brain-flow",
            DefinitionVersionId = "adl-v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = new Elsa.Workflows.State.WorkflowState
            {
                Id = adlId,
                DefinitionId = "adl-non-brain-flow",
                DefinitionVersionId = "adl-v1",
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                Bookmarks = [new Elsa.Workflows.Models.Bookmark { Id = "adl-bm-old", Name = "AdlGate" }],
            },
        };
        disk.Instances.Save(initialAdl, i => i.Id);

        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var exported = (await rt.ExportWorkflowStateAsync(adlId))!;

            // Mutate saved non-Brain state (different bookmarks, newer UpdatedAt, finished status).
            var live = disk.Instances.List().Single(i => i.Id == adlId);
            live.Status = WorkflowStatus.Finished;
            live.SubStatus = WorkflowSubStatus.Finished;
            live.WorkflowState.Status = WorkflowStatus.Finished;
            live.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            live.WorkflowState.UpdatedAt = DateTimeOffset.UtcNow;
            live.WorkflowState.Bookmarks.Clear();
            live.WorkflowState.Properties["changed"] = "yes";
            disk.Instances.Save(live, i => i.Id);

            exported.Properties["imported_by_rt"] = "ok";
            await rt.ImportWorkflowStateAsync(exported);
            disk.Instances.List().Single(i => i.Id == adlId).WorkflowState.Properties["imported_by_rt"]
                .Should().Be("ok", "non-Brain runs must pass straight through to Elsa import");

            var client = await rt.CreateClientAsync(adlId);
            exported.Properties["imported_by_client"] = "ok";
            await client.ImportStateAsync(exported);
            disk.Instances.List().Single(i => i.Id == adlId).WorkflowState.Properties["imported_by_client"]
                .Should().Be("ok", "non-Brain client ImportStateAsync must pass straight through to Elsa");
        }
    }

    [TestCase(10)]
    [TestCase(-10)]
    public async Task Creating_cell_with_skewed_clock_creates_human_wait_and_retry_deadlines_on_db_clock(int offsetMinutes)
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var dbClock = new MutableClock(t0);
        var skewedClock = new MutableClock(t0.AddMinutes(offsetMinutes));
        var timedWaitFlow = SampleSubFlows.File("sample-skewed-wait",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 60 """),
                BrainCellRoutesTests.S("after")),
            contract: null);
        var retryFlow = RetryFlow("sample-skewed-retry", pauseSeconds: 30);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(dbClock);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: $"cell-skew-{offsetMinutes}",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: skewedClock, registerSweep: false,
            extraFlows: [timedWaitFlow, retryFlow]);

        // 1. Timed human wait created by the skewed cell must use DB clock for ExpiresAtMs, DelayPayload, and due_at.
        var waitStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = $"run-skew-wait-{offsetMinutes}", Caller = Caller, WorkflowId = "sample-skewed-wait",
            Issue = new IssueContext { Title = "Skewed wait" }, ProtocolVersion = "v2",
            RunContext = Context($"th-skew-wait-{offsetMinutes}"), Capabilities = RetryCaps,
        }, default))).Value!;

        var expectedWaitExpiry = t0.AddSeconds(60);
        var waitDecision = waitStart.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject;
        DateTimeOffset.FromUnixTimeMilliseconds(waitDecision.Wait.ExpiresAtMs)
            .Should().BeCloseTo(expectedWaitExpiry, TimeSpan.FromSeconds(2),
                "human wait ExpiresAtMs must be created from the shared DB clock, not the cell's local clock");

        var waitInst = disk.Instances.List().Single(i => i.Id == waitStart.ElsaInstanceId);
        var waitDelayDue = WorkflowDelayDeadline.EarliestDueAt(waitInst.WorkflowState);
        waitDelayDue.Should().NotBeNull();
        waitDelayDue!.Value.Should().BeCloseTo(expectedWaitExpiry, TimeSpan.FromSeconds(2),
            "human wait Elsa.Delay ResumeAt must use the DB clock");
        fence.DueAtOf(waitStart.ElsaInstanceId)!.Value.Should().BeCloseTo(expectedWaitExpiry, TimeSpan.FromSeconds(2));

        // 2. Temporary-error retry pause created by the skewed cell must use DB clock for RetryAtMs, DelayPayload, and admission.
        var retryStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = $"run-skew-retry-{offsetMinutes}", Caller = Caller, WorkflowId = "sample-skewed-retry",
            Issue = new IssueContext { Title = "Skewed retry" }, ProtocolVersion = "v2",
            RunContext = Context($"th-skew-retry-{offsetMinutes}"), Capabilities = RetryCaps,
        }, default))).Value!;

        var retryPause = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-skew-retry-{offsetMinutes}", Caller = Caller, ElsaInstanceId = retryStart.ElsaInstanceId,
            BookmarkToken = retryStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var expectedRetryAt = t0.AddSeconds(30);
        var retryDecision = retryPause.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>(
            "retry admission must use DB clock so a fast local clock never prematurely exhausts the window").Subject;
        DateTimeOffset.FromUnixTimeMilliseconds(retryDecision.Retry.RetryAtMs)
            .Should().BeCloseTo(expectedRetryAt, TimeSpan.FromSeconds(2),
                "retry RetryAtMs must use the shared DB clock");

        var retryInst = disk.Instances.List().Single(i => i.Id == retryStart.ElsaInstanceId);
        WorkflowDelayDeadline.EarliestDueAt(retryInst.WorkflowState)!.Value
            .Should().BeCloseTo(expectedRetryAt, TimeSpan.FromSeconds(2),
                "retry Elsa.Delay ResumeAt must use the shared DB clock");
        fence.DueAtOf(retryStart.ElsaInstanceId)!.Value
            .Should().BeCloseTo(expectedRetryAt, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Backfill_skips_busy_lock_to_retry_later_while_propagating_storage_outages_inside_batch()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var flow = RetryFlow("sample-backfill-busy", pauseSeconds: 60);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        var ids = new List<string>();
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false, extraFlows: [flow]))
        {
            for (var i = 0; i < 3; i++)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-bf-busy-{i}", Caller = Caller, WorkflowId = "sample-backfill-busy",
                    Issue = new IssueContext { Title = $"Busy {i}" }, ProtocolVersion = "v2",
                    RunContext = Context($"th-bf-busy-{i}"), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-bf-busy-{i}", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                ids.Add(s.ElsaInstanceId);
            }
            await StopCellAsync(cellA);
        }
        ids.Sort(StringComparer.Ordinal);
        foreach (var id in ids)
            await fence.SyncDueAtAsync(id, fence.GenerationOf(id), null, default);

        // Part 1: Busy lock on ids[0] (page 1) -> TimeoutException on lock acquisition.
        // Backfill must NOT throw, must NOT count ids[0] as unreadable, MUST fill ids[1] (page 1) and ids[2] (page 2),
        // and MUST leave BackfillComplete == false so the next pass fills ids[0] once unlocked.
        var failLockForBusyId = true;
        var busyLockProvider = new FaultInjectingLockProvider(sharedLocks, (key, _) =>
        {
            if (failLockForBusyId && key == WorkflowInstanceLock.KeyForInstance(ids[0]))
                throw new TimeoutException("simulated busy run lock");
            return Task.CompletedTask;
        });

        var metrics = new BrainCellTakeoverMetrics();
        await using var cellB = await StartCellAsync(
            disk, busyLockProvider, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, metrics: metrics, registerSweep: false, extraFlows: [flow]);

        var svc = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            metrics: metrics)
        {
            BackfillPageSize = 2,
        };

        var filledPass1 = await svc.BackfillAsync(default);
        filledPass1.Should().Be(2, "page 1 non-busy row and page 2 row must both be filled");
        metrics.BackfillUnreadable.Should().Be(0, "a busy lock must not be counted as an unreadable row");
        fence.DueAtOf(ids[0]).Should().BeNull("busy row was skipped cleanly");
        fence.DueAtOf(ids[1]).Should().NotBeNull("other row on page 1 was backfilled");
        fence.DueAtOf(ids[2]).Should().NotBeNull("row on page 2 was backfilled");
        svc.BackfillComplete.Should().BeFalse("backfill must stay incomplete while any busy row was skipped");

        failLockForBusyId = false;
        var filledPass2 = await svc.BackfillAsync(default);
        filledPass2.Should().BeGreaterThanOrEqualTo(1);
        fence.DueAtOf(ids[0]).Should().NotBeNull("previously busy row must be backfilled on the next pass");
        svc.BackfillComplete.Should().BeTrue("backfill completes once no row is skipped");

        // Part 2a: Storage read TimeoutException thrown inside FindManyAsync MUST propagate (distinct from busy lock).
        foreach (var id in ids)
            await fence.SyncDueAtAsync(id, fence.GenerationOf(id), null, default);
        var failFindManyFactory = new FaultScopeFactory(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            onFindManyIds: () => throw new TimeoutException("simulated FindManyAsync read timeout"));
        var svcOutageRead = new BrainCellOverdueTimerService(
            failFindManyFactory,
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            BackfillPageSize = 2,
        };
        await FluentActions.Awaiting(() => svcOutageRead.BackfillAsync(default))
            .Should().ThrowAsync<TimeoutException>("storage read TimeoutException inside FindManyAsync must propagate");
        svcOutageRead.BackfillComplete.Should().BeFalse();

        // Part 2b: Storage write TimeoutException thrown inside SyncDueAtAsync MUST propagate (distinct from busy lock).
        var failSyncFence = new FaultClaimFence(fence, onSyncDueAt: () => throw new TimeoutException("simulated SyncDueAtAsync write timeout"));
        var failSyncFactory = new FaultScopeFactory(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            overrideFence: failSyncFence);
        var svcOutageWrite = new BrainCellOverdueTimerService(
            failSyncFactory,
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            BackfillPageSize = 2,
        };
        await FluentActions.Awaiting(() => svcOutageWrite.BackfillAsync(default))
            .Should().ThrowAsync<TimeoutException>("storage write TimeoutException inside EnterRunAsync/SyncDueAtAsync must propagate");
        svcOutageWrite.BackfillComplete.Should().BeFalse();
    }

    [Test]
    public async Task Acceptance_time_stamps_atomically_on_claim_reuses_stored_time_on_replay_and_claim_errors_return_503()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var dbClock = new MutableClock(t0);
        var fastLocalClock = new MutableClock(t0.AddMinutes(10));
        var timedFlow = SampleSubFlows.File("sample-atomic-accept",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 60 """),
                BrainCellRoutesTests.S("after")),
            contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var baseFence = new InMemoryRunClaimFence(dbClock);
        Func<CancellationToken, Task>? beforeClaim = null;
        var fence = new FaultClaimFence(baseFence, onTryClaim: ct => beforeClaim?.Invoke(ct) ?? Task.CompletedTask);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-atomic",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: fastLocalClock, registerSweep: false, extraFlows: [timedFlow]);

        // Part 1: Accept answer after time advances while entering the claim transaction (t0+50s, 10s before deadline),
        // interrupt after claim, then advance DB time past deadline (t0+120s) and replay -> must reuse t0+50s and succeed!
        var started = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-atomic-1", Caller = Caller, WorkflowId = "sample-atomic-accept",
            Issue = new IssueContext { Title = "Atomic accept" }, ProtocolVersion = "v2",
            RunContext = Context("th-atomic-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = (InternalCellDecision.AwaitHuman)started.Decision;

        // Advance DB clock from t0+20s to t0+50s inside TryClaimBookmarkAsync to verify the timestamp is taken
        // inside the claim transaction rather than before it.
        dbClock.Set(t0.AddSeconds(20));
        beforeClaim = _ =>
        {
            dbClock.Set(t0.AddSeconds(50));
            return Task.CompletedTask;
        };
        await InterruptAfterClaimAsync(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-atomic-1", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        beforeClaim = null;

        // Verify the claim row itself carries the DB-clock acceptance time from inside the claim transaction.
        baseFence.AcceptedAtOf(started.ElsaInstanceId).Should().Be(t0.AddSeconds(50));

        // Advance DB clock well past the 60s deadline, then replay the exact same answer.
        dbClock.Set(t0.AddSeconds(120));
        var replayed = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-atomic-1", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));

        replayed.Ok.Should().BeTrue();
        replayed.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "replay must reuse the acceptance time stored atomically inside the original claim transaction")
            .Which.Step.StageId.Should().Be("after");

        // Part 2: Storage failure during claim/clock read -> 503 instance_unavailable (not unhandled exception).
        var started2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-atomic-2", Caller = Caller, WorkflowId = "sample-atomic-accept",
            Issue = new IssueContext { Title = "Claim fail" }, ProtocolVersion = "v2",
            RunContext = Context("th-atomic-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var wait2 = (InternalCellDecision.AwaitHuman)started2.Decision;

        beforeClaim = _ => throw new IOException("simulated DB clock/claim outage");
        var failed = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-atomic-2", Caller = Caller, ElsaInstanceId = started2.ElsaInstanceId,
            BookmarkToken = started2.BookmarkToken, WaitId = wait2.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        beforeClaim = null;

        failed.Ok.Should().BeFalse();
        failed.StatusCode.Should().Be(503);
        failed.Error.Should().Be("instance_unavailable");

        // Part 3: Slow claim/clock read hits bounded timeout -> 503 instance_unavailable promptly.
        beforeClaim = async ct => await Task.Delay(TimeSpan.FromSeconds(10), ct);
        using var scope = cell.CreateScope();
        var br = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        br.ClaimOperationTimeoutForTesting = TimeSpan.FromMilliseconds(150);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await br.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-atomic-2", Caller = Caller, ElsaInstanceId = started2.ElsaInstanceId,
            BookmarkToken = started2.BookmarkToken, WaitId = wait2.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default);
        beforeClaim = null;

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "slow claim/clock read must be bounded");
        timedOut.Ok.Should().BeFalse();
        timedOut.StatusCode.Should().Be(503);
        timedOut.Error.Should().Be("instance_unavailable");
    }

    [Test]
    public async Task Saas_pool_overdue_timer_service_prunes_expired_orphan_claims_without_desktop_retention()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock, (id, _) => Task.FromResult(disk.Instances.List().Any(i => i.Id == id)));

        // Create an orphan claim row (no matching WorkflowInstance) and a live claim row (has WorkflowInstance).
        await fence.AcquireAsync("saas-orphan-claim", createIfMissing: true, default);
        disk.Instances.Save(new WorkflowInstance
        {
            Id = "saas-live-inst",
            DefinitionId = "saas-flow",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = "saas-live-inst" },
        }, i => i.Id);
        await fence.AcquireAsync("saas-live-inst", createIfMissing: true, default);

        // Advance DB clock past default tombstone retention (7 days).
        clock.Advance(PostgresRunClaimFence.DefaultTombstoneRetention + TimeSpan.FromHours(1));

        await using var saasCell = await StartCellAsync(
            disk, sharedLocks, cellId: "saas-cell-1",
            sweepInterval: TimeSpan.FromMilliseconds(50), overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence, clock: clock, registerSweep: false, pool: CellPool.Saas);

        // Confirm no DesktopCellRetentionService is registered in this SaaS cell.
        saasCell.GetServices<IHostedService>().OfType<DesktopCellRetentionService>().Should().BeEmpty();

        using var svc = new BrainCellOverdueTimerService(
            saasCell.GetRequiredService<IServiceScopeFactory>(),
            saasCell.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            saasCell.GetRequiredService<WorkflowSeedReadiness>())
        {
            SweepInterval = TimeSpan.FromMilliseconds(50),
            OverdueGrace = TimeSpan.FromSeconds(1),
            TombstonePruneInterval = TimeSpan.FromMilliseconds(10),
        };

        await svc.StartAsync(default);
        try
        {
            await ElsaRuntimeHarness.UntilAsync(
                () => !fence.Contains("saas-orphan-claim"),
                "SaaS pool overdue timer service to prune expired orphan claim rows",
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }

        fence.Contains("saas-orphan-claim").Should().BeFalse("expired orphan claim must be pruned in SaaS pool");
        fence.Contains("saas-live-inst").Should().BeTrue("claim row for a live workflow instance must stay");
    }

    [Test]
    public async Task Start_returns_503_and_creates_nothing_when_start_lock_is_lost_between_claim_and_creation()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var flow = SampleSubFlows.File("sample-lost-start-lock",
            BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("step_one")),
            contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var baseFence = new InMemoryRunClaimFence(clock);
        var lostLockCts = new CancellationTokenSource();
        var claimAcquired = false;
        var fence = new FaultClaimFence(baseFence, onAfterAcquire: (_, createIfMissing) =>
        {
            if (createIfMissing)
            {
                claimAcquired = true;
                // Lose the start lock strictly AFTER AcquireAsync succeeds and BEFORE CreateAndRunInstanceAsync runs.
                lostLockCts.Cancel();
            }
        });
        var losingLocks = new HandleLosingLockProvider(lostLockCts.Token);

        await using var cell = await StartCellAsync(
            disk, losingLocks, cellId: "cell-lost-lock",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false, extraFlows: [flow]);

        var res = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-lost-start-lock", Caller = Caller, WorkflowId = "sample-lost-start-lock",
            Issue = new IssueContext { Title = "Lost start lock" }, ProtocolVersion = "v2",
            RunContext = Context("th-lost-start-lock"), Capabilities = RetryCaps,
        }, default));

        claimAcquired.Should().BeTrue("the start lock must be lost strictly between acquiring the claim and creating the instance");
        res.Ok.Should().BeFalse();
        res.StatusCode.Should().Be(503);
        res.Error.Should().Be("instance_unavailable");
        disk.Instances.List().Should().BeEmpty("losing the start lock between claim acquisition and creation must create zero instances");
    }

    [Test]
    public async Task Database_failure_or_timeout_at_first_step_human_answer_and_retry_wake_never_faults_run()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var dbClock = new MutableClock(t0);
        var skewedLocalClock = new MutableClock(t0.AddMinutes(10));
        var timedFlow = SampleSubFlows.File("sample-db-fail-wait",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 60 """),
                BrainCellRoutesTests.S("after")),
            contract: null);
        var retryFlow = RetryFlow("sample-db-fail-retry", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var baseFence = new InMemoryRunClaimFence(dbClock);
        Func<string, bool, CancellationToken, Task>? beforeAcquire = null;
        var getCurrentTimeCalls = 0;
        var fence = new FaultClaimFence(
            baseFence,
            onBeforeAcquire: (id, create, ct) => beforeAcquire?.Invoke(id, create, ct) ?? Task.CompletedTask,
            onGetCurrentTime: () =>
            {
                Interlocked.Increment(ref getCurrentTimeCalls);
                throw new InvalidOperationException("activities must use the run scope's anchored DB clock without calling GetCurrentTimeAsync");
            });

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-db-fail",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: skewedLocalClock, registerSweep: false,
            extraFlows: [timedFlow, retryFlow]);

        // 1. First step: DB failure and DB timeout during claim acquisition -> 503, zero instances created; repeat succeeds.
        beforeAcquire = (_, _, _) => throw new IOException("simulated DB failure on start");
        var failStart = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-dbfail-1", Caller = Caller, WorkflowId = "sample-db-fail-wait",
            Issue = new IssueContext { Title = "DB fail start" }, ProtocolVersion = "v2",
            RunContext = Context("th-dbfail-1"), Capabilities = RetryCaps,
        }, default));
        (failStart.Ok, failStart.StatusCode, failStart.Error).Should().Be((false, 503, "instance_unavailable"));
        disk.Instances.List().Should().BeEmpty();

        beforeAcquire = async (_, _, ct) => await Task.Delay(TimeSpan.FromSeconds(10), ct);
        using (var scope = cell.CreateScope())
        {
            var br = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            br.ClaimOperationTimeoutForTesting = TimeSpan.FromMilliseconds(150);
            var slowStart = await br.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-dbfail-1", Caller = Caller, WorkflowId = "sample-db-fail-wait",
                Issue = new IssueContext { Title = "DB slow start" }, ProtocolVersion = "v2",
                RunContext = Context("th-dbfail-1"), Capabilities = RetryCaps,
            }, default);
            (slowStart.Ok, slowStart.StatusCode, slowStart.Error).Should().Be((false, 503, "instance_unavailable"));
        }
        disk.Instances.List().Should().BeEmpty();

        beforeAcquire = null;
        var started = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-dbfail-1", Caller = Caller, WorkflowId = "sample-db-fail-wait",
            Issue = new IssueContext { Title = "DB ok start" }, ProtocolVersion = "v2",
            RunContext = Context("th-dbfail-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = started.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject;
        DateTimeOffset.FromUnixTimeMilliseconds(wait.Wait.ExpiresAtMs)
            .Should().BeCloseTo(t0.AddSeconds(60), TimeSpan.FromSeconds(2),
                "first step must derive its deadline from the claim acquisition's DB clock without calling GetCurrentTimeAsync");

        // 2. Human answer: DB failure and DB timeout -> 503, run NOT faulted; repeat succeeds and answer counts once.
        beforeAcquire = (_, _, _) => throw new IOException("simulated DB failure on answer");
        var failAnswer = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-dbfail-1", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        (failAnswer.Ok, failAnswer.StatusCode, failAnswer.Error).Should().Be((false, 503, "instance_unavailable"));
        disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId).SubStatus
            .Should().Be(WorkflowSubStatus.Suspended, "failed DB claim on answer must never fault the workflow");

        beforeAcquire = async (_, _, ct) => await Task.Delay(TimeSpan.FromSeconds(10), ct);
        using (var scope = cell.CreateScope())
        {
            var br = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            br.ClaimOperationTimeoutForTesting = TimeSpan.FromMilliseconds(150);
            var slowAnswer = await br.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-dbfail-1", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
                BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
                Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
            }, default);
            (slowAnswer.Ok, slowAnswer.StatusCode, slowAnswer.Error).Should().Be((false, 503, "instance_unavailable"));
        }
        disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId).SubStatus
            .Should().Be(WorkflowSubStatus.Suspended, "slow DB claim on answer must never fault the workflow");

        beforeAcquire = null;
        var okAnswer = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-dbfail-1", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        okAnswer.Ok.Should().BeTrue();
        okAnswer.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("after");
        DesktopEventLedger.ReadEvents(disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId).WorkflowState)
            .Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(1, "the human answer must count exactly once");

        // 3. Retry wake: DB failure during AcquireAsync -> run NOT faulted; repeat wakes cleanly.
        var rStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-dbfail-retry", Caller = Caller, WorkflowId = "sample-db-fail-retry",
            Issue = new IssueContext { Title = "DB fail retry" }, ProtocolVersion = "v2",
            RunContext = Context("th-dbfail-retry"), Capabilities = RetryCaps,
        }, default))).Value!;
        var rWait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-dbfail-retry", Caller = Caller, ElsaInstanceId = rStart.ElsaInstanceId,
            BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        rWait.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
        var delayBmId = disk.Instances.List().Single(i => i.Id == rStart.ElsaInstanceId)
            .WorkflowState.Bookmarks.Single(b => b.Name == WorkflowDelayDeadline.DelayBookmarkName).Id;

        dbClock.Advance(TimeSpan.FromSeconds(15));
        beforeAcquire = (_, _, _) => throw new IOException("simulated DB failure on retry wake");
        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var cl = await rt.CreateClientAsync(rStart.ElsaInstanceId);
            await FluentActions.Awaiting(() => cl.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId }))
                .Should().ThrowAsync<IOException>("DB failure before activity execution propagates to scheduler for retry");
        }
        var afterWakeFail = disk.Instances.List().Single(i => i.Id == rStart.ElsaInstanceId);
        afterWakeFail.SubStatus.Should().Be(WorkflowSubStatus.Suspended, "failed DB claim on retry wake must never fault the workflow");
        DesktopStepMailbox.Read(afterWakeFail.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.RetryWait);

        beforeAcquire = null;
        using (var scope = cell.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var cl = await rt.CreateClientAsync(rStart.ElsaInstanceId);
            await cl.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId });
        }
        var afterWakeOk = disk.Instances.List().Single(i => i.Id == rStart.ElsaInstanceId);
        DesktopStepMailbox.Read(afterWakeOk.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Execute);
        DesktopEventLedger.ReadEvents(afterWakeOk.WorkflowState)
            .Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
        Volatile.Read(ref getCurrentTimeCalls).Should().Be(0,
            "activities must never issue standalone GetCurrentTimeAsync calls");
    }

    [Test]
    public async Task Fan_out_claim_storage_failure_returns_503_and_claim_timeout_uses_single_option()
    {
        // Single setting defaults to 5s and honors TAMMA_BRAIN_CELL_CLAIM_TIMEOUT_SECONDS.
        var defaultOpts = BrainCellOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CELL_POOL"] = "desktop",
            ["CELL_ID"] = "cell-opt",
            ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
        }).Build());
        defaultOpts.ClaimOperationTimeoutSeconds.Should().Be(5);
        defaultOpts.ClaimOperationTimeout.Should().Be(TimeSpan.FromSeconds(5));

        var customOpts = BrainCellOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CELL_POOL"] = "desktop",
            ["CELL_ID"] = "cell-opt",
            ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            ["TAMMA_BRAIN_CELL_CLAIM_TIMEOUT_SECONDS"] = "9",
        }).Build());
        customOpts.ClaimOperationTimeoutSeconds.Should().Be(9);
        customOpts.ClaimOperationTimeout.Should().Be(TimeSpan.FromSeconds(9));

        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var childFlow = SampleSubFlows.File("sample-fanout-child",
            BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("child_one")),
            contract: SampleSubFlows.NoInputs);
        var parentFlow = SampleSubFlows.File("sample-fanout-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "spawn"}, "failed": "escalate" } },
            { "stage_id": "spawn", "title": "Spawn", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-fanout-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var baseFence = new InMemoryRunClaimFence(clock);
        var failParentSpawnClaim = false;
        string? parentInstanceId = null;
        var fence = new FaultClaimFence(baseFence, onTryClaim: _ =>
        {
            if (failParentSpawnClaim)
                throw new IOException("simulated storage failure during fan-out bookmark claim");
            return Task.CompletedTask;
        });

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-fanout",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false,
            extraFlows: [childFlow, parentFlow]);

        // 1. Sub-flow fan-out (SpawnSubFlowAsync): storage failure on parent spawn bookmark claim -> 503, not 500 fan_out_failed.
        var fanOutHookHits = 0;
        var pStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-fanout-subflow", Caller = Caller, WorkflowId = "sample-fanout-parent",
            Issue = new IssueContext { Title = "Subflow fanout" }, ProtocolVersion = "v2",
            RunContext = Context("th-fanout-1"), Capabilities = RetryCaps,
        }, default))).Value!;
        parentInstanceId = pStart.ElsaInstanceId;

        using (var scope = cell.CreateScope())
        {
            var br = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            br.BeforeFanOutResumeForTesting = () => { fanOutHookHits++; failParentSpawnClaim = true; return Task.CompletedTask; };
            var res = await br.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-subflow", Caller = Caller, ElsaInstanceId = parentInstanceId,
                BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "prep",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default);
            failParentSpawnClaim = false;
            fanOutHookHits.Should().Be(1, "sub-flow spawn must reach the parent bookmark claim");
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, "instance_unavailable"),
                "storage claim failure in SpawnSubFlowAsync must map to 503, not 500 fan_out_failed");
        }

        // 2. Coded fan-out (SpawnAsync in desktop-issue-cycle): storage failure on parent spawn bookmark claim -> 503.
        var cStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-fanout-coded", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "Coded fanout", Summary = string.Empty, Labels = new() { "fanout:2" }, Language = "csharp" },
            ProtocolVersion = "v2",
        }, default))).Value!;

        using (var scope = cell.CreateScope())
        {
            var br = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            br.BeforeFanOutResumeForTesting = () => { fanOutHookHits++; failParentSpawnClaim = true; return Task.CompletedTask; };
            var res = await br.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-fanout-coded", Caller = Caller, ElsaInstanceId = cStart.ElsaInstanceId,
                BookmarkToken = cStart.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                },
            }, default);
            failParentSpawnClaim = false;
            fanOutHookHits.Should().Be(2, "coded fan-out must reach the parent bookmark claim after spawning children");
            disk.Instances.List().Count(i => i.ParentWorkflowInstanceId == cStart.ElsaInstanceId).Should().Be(2,
                "fanout:2 must spawn two children before resuming the parent");
            (res.Ok, res.StatusCode, res.Error).Should().Be((false, 503, "instance_unavailable"),
                "storage claim failure in SpawnAsync must map to 503, not 500 fan_out_failed");
        }
    }

    [Test]
    public async Task Missing_instance_claim_with_accepted_input_is_cleared_without_renewing_age_and_pruned()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(t0);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock, (id, _) => Task.FromResult(disk.Instances.List().Any(i => i.Id == id)));

        // Create a claim row with an accepted input whose workflow instance is already missing.
        var acq = (await fence.AcquireAsync("missing-inst-with-input", createIfMissing: true, default))!;
        await fence.TryClaimBookmarkAsync(
            "missing-inst-with-input", acq.Generation, "bm-missing",
            "{\"brainCellHumanChoice\":\"approve\"}",
            allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default,
            acceptedAtInputKey: DesktopStepMailbox.InputHumanAcceptedAtMs);
        var originalUpdatedAt = fence.UpdatedAtOf("missing-inst-with-input")!.Value;
        fence.HasStoredInput("missing-inst-with-input").Should().BeTrue();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-missing-claim",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence, clock: clock, registerSweep: false);

        // Advance clock by 2 days -> sweep finds the missing-instance receipt claim and clears it without renewing updated_at.
        clock.Advance(TimeSpan.FromDays(2));
        var svc = new BrainCellOverdueTimerService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cell.GetRequiredService<WorkflowSeedReadiness>())
        {
            OverdueGrace = TimeSpan.FromSeconds(1),
        };

        await svc.SweepOnceAsync(default);
        fence.HasStoredInput("missing-inst-with-input").Should().BeFalse("missing-instance receipt claim must be cleared");
        fence.UpdatedAtOf("missing-inst-with-input").Should().Be(originalUpdatedAt,
            "missing-instance claim must not renew updated_at so it can age out into pruning");

        // Receipt sweep never claims it again.
        (await fence.ClaimBatchDueReceiptsAsync(TimeSpan.Zero, TimeSpan.FromSeconds(60), 10, null, default))
            .Should().BeEmpty();

        // Advance past retention from ORIGINAL updated_at (total 7d+1h from t0, only 5d+1h after sweep) -> pruned cleanly!
        clock.Set(t0 + PostgresRunClaimFence.DefaultTombstoneRetention + TimeSpan.FromHours(1));
        var pruned = await svc.PruneExpiredClaimsAsync(default);
        pruned.Should().Be(1);
        fence.Contains("missing-inst-with-input").Should().BeFalse();
    }

    [Test]
    public async Task Periodic_backfill_and_pruning_run_during_continuous_due_work_and_revisit_malformed_rows()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(t0);
        var flow = RetryFlow("sample-periodic-maint", pauseSeconds: 60);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock, (id, _) => Task.FromResult(disk.Instances.List().Any(i => i.Id == id)));

        // Expired orphan claim row ready to be pruned once pruning runs.
        await fence.AcquireAsync("maint-orphan-claim", createIfMissing: true, default);

        // Malformed row with null WorkflowState initially.
        const string maintMalformedId = "tbr-00000000000000000000000000000099";
        disk.Instances.Add(new WorkflowInstance
        {
            Id = maintMalformedId,
            DefinitionId = "sample-periodic-maint",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!,
            CreatedAt = t0,
            UpdatedAt = t0,
        }, i => i.Id);

        // Advance past tombstone retention so maint-orphan-claim is eligible for pruning.
        clock.Set(t0 + PostgresRunClaimFence.DefaultTombstoneRetention + TimeSpan.FromHours(1));

        // Start peer cell B before cell A creates the runs so cell B holds no in-memory scheduler
        // timers for cell A's runs and only BrainCellOverdueTimerService drives the overdue drain.
        string? backfillTargetId = null;
        var blockBackfillTarget = true;
        var lockProvider = new FaultInjectingLockProvider(sharedLocks, (key, _) =>
        {
            if (blockBackfillTarget && backfillTargetId is not null && key == WorkflowInstanceLock.KeyForInstance(backfillTargetId))
                throw new TimeoutException("busy during startup backfill");
            return Task.CompletedTask;
        });

        var metrics = new BrainCellTakeoverMetrics();
        await using var cellB = await StartCellAsync(
            disk, lockProvider, cellId: "cell-maint-b",
            sweepInterval: TimeSpan.FromHours(1), overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence, clock: clock, metrics: metrics, registerSweep: false, extraFlows: [flow]);

        var dueRunIds = new List<string>();
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-maint-a",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false, extraFlows: [flow]))
        {
            // Run whose due_at will be cleared so backfill must record it.
            var bfStart = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-maint-bf", Caller = Caller, WorkflowId = "sample-periodic-maint",
                Issue = new IssueContext { Title = "Backfill target" }, ProtocolVersion = "v2",
                RunContext = Context("th-maint-bf"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-maint-bf", Caller = Caller, ElsaInstanceId = bfStart.ElsaInstanceId,
                BookmarkToken = bfStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            backfillTargetId = bfStart.ElsaInstanceId;

            // Three due runs that keep the sweep loop busy while maintenance intervals elapse.
            for (var i = 0; i < 3; i++)
            {
                var s = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-maint-due-{i}", Caller = Caller, WorkflowId = "sample-periodic-maint",
                    Issue = new IssueContext { Title = $"Due {i}" }, ProtocolVersion = "v2",
                    RunContext = Context($"th-maint-due-{i}"), Capabilities = RetryCaps,
                }, default))).Value!;
                (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-maint-due-{i}", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                dueRunIds.Add(s.ElsaInstanceId);
            }
            await StopCellAsync(cellA);
        }

        // Clear backfillTargetId's due_at so backfill has work to do, and make the 3 due runs overdue.
        await fence.SyncDueAtAsync(backfillTargetId!, fence.GenerationOf(backfillTargetId!), null, default);
        // Set backfillTargetId's deadline far in the future so only the 3 due runs fire during the drain.
        var bfInst = disk.Instances.List().Single(i => i.Id == backfillTargetId);
        var futureDue = clock.GetUtcNow().AddHours(10);
        var oldBm = bfInst.WorkflowState.Bookmarks.Single(b => b.Name == WorkflowDelayDeadline.DelayBookmarkName);
        bfInst.WorkflowState.Bookmarks.Remove(oldBm);
        bfInst.WorkflowState.Bookmarks.Add(oldBm with { Payload = new DelayPayload(futureDue) });
        disk.Instances.Save(bfInst, i => i.Id);

        clock.Advance(TimeSpan.FromSeconds(90));

        var seenInDrain = 0;
        var orphanPrunedDuringDrain = false;
        var backfillFilledDuringDrain = false;
        using var svc = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>(),
            metrics: metrics)
        {
            SweepInterval = TimeSpan.FromHours(1),
            OverdueGrace = TimeSpan.FromSeconds(1),
            MaxConcurrency = 1,
            BackfillInterval = TimeSpan.FromSeconds(10),
            TombstonePruneInterval = TimeSpan.FromSeconds(10),
            MaintenanceCheckInterval = TimeSpan.FromSeconds(5),
            BeforeLockForTesting = _ =>
            {
                var n = Interlocked.Increment(ref seenInDrain);
                if (n == 1)
                {
                    // After startup backfill saw the busy row, unlock it and advance clock while drain is STILL running!
                    blockBackfillTarget = false;
                    clock.Advance(TimeSpan.FromSeconds(20));
                }
                else if (n == 3)
                {
                    orphanPrunedDuringDrain = !fence.Contains("maint-orphan-claim");
                    backfillFilledDuringDrain = fence.DueAtOf(backfillTargetId!) is not null;
                }
                return Task.CompletedTask;
            },
        };

        // Start hosted service: tick 1 runs startup backfill (sees malformed row + busy target),
        // then enters SweepOnceCoreAsync which drains all 3 due runs continuously.
        await svc.StartAsync(default);
        try
        {
            await ElsaRuntimeHarness.UntilAsync(
                () => Volatile.Read(ref seenInDrain) >= 3 && !fence.Contains("maint-orphan-claim") && fence.DueAtOf(backfillTargetId!) is not null,
                "periodic backfill and pruning to execute during continuous due-work drain",
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }

        orphanPrunedDuringDrain.Should().BeTrue("pruning must get a turn while due work keeps arriving");
        backfillFilledDuringDrain.Should().BeTrue("backfill must get a turn while due work keeps arriving");
        metrics.BackfillUnreadable.Should().Be(1, "the malformed row must be counted accurately");

        // Now fix the malformed row into a valid suspended Brain run with a deadline and run periodic backfill again:
        // it must be seen again and backfilled rather than silently left out.
        var fixedState = JsonSerializer.Deserialize<Elsa.Workflows.State.WorkflowState>(
            JsonSerializer.Serialize(bfInst.WorkflowState))!;
        fixedState.Id = maintMalformedId;
        var malformedInst = disk.Instances.List().Single(i => i.Id == maintMalformedId);
        malformedInst.WorkflowState = fixedState;
        disk.Instances.Save(malformedInst, i => i.Id);

        await svc.BackfillAsync(default);
        fence.DueAtOf(maintMalformedId).Should().NotBeNull(
            "a previously malformed row must be revisited on subsequent backfill passes once valid");
        metrics.BackfillUnreadable.Should().Be(0, "unreadable count updates when the malformed row is resolved");
    }

    private sealed class HandleLosingLockProvider(CancellationToken lostToken) : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new Lock(name, lostToken);

        private sealed class Lock(string name, CancellationToken lostToken) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default) => new Handle(lostToken);
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default) => ValueTask.FromResult<IDistributedSynchronizationHandle>(new Handle(lostToken));
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default) => new Handle(lostToken);
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default) => ValueTask.FromResult<IDistributedSynchronizationHandle?>(new Handle(lostToken));
        }

        private sealed class Handle(CancellationToken lostToken) : IDistributedSynchronizationHandle
        {
            public CancellationToken HandleLostToken => lostToken;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FaultClaimFence(
        IRunClaimFence inner,
        Func<CancellationToken, Task>? onTryClaim = null,
        Action? onSyncDueAt = null,
        Func<string, bool, CancellationToken, Task>? onBeforeAcquire = null,
        Action<string, bool>? onAfterAcquire = null,
        Action? onGetCurrentTime = null) : IRunClaimFence
    {
        public bool IsReady => inner.IsReady;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public async Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
        {
            if (onBeforeAcquire is not null) await onBeforeAcquire(instanceId, createIfMissing, ct).ConfigureAwait(false);
            var acq = await inner.AcquireAsync(instanceId, createIfMissing, ct).ConfigureAwait(false);
            onAfterAcquire?.Invoke(instanceId, createIfMissing);
            return acq;
        }
        public async Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null)
        {
            if (onTryClaim is not null) await onTryClaim(ct).ConfigureAwait(false);
            return await inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey).ConfigureAwait(false);
        }
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => inner.ClearMissingInstanceClaimAsync(instanceId, generation, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => inner.HasStoredInputAsync(instanceId, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => inner.PruneExpiredTombstonesAsync(olderThan, ct);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct)
        {
            onGetCurrentTime?.Invoke();
            return inner.GetCurrentTimeAsync(ct);
        }
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
            => inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct);
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct) => inner.ReleaseSweepLeaseAsync(instanceId, leaseUntil, ct);
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct)
        {
            onSyncDueAt?.Invoke();
            return inner.SyncDueAtAsync(instanceId, generation, dueAt, ct);
        }
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => inner.BackfillDueAtAsync(instanceId, dueAt, ct);
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => inner.BackfillAcceptedAtAsync(ct);
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => inner.GetBacklogSnapshotAsync(ct);
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.FindPendingClaimIdsAsync(instanceIds, ct);
    }

    private sealed class FaultScopeFactory(
        IServiceScopeFactory inner,
        Action? onFindManyIds = null,
        IRunClaimFence? overrideFence = null) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), onFindManyIds, overrideFence);

        private sealed class Scope(IServiceScope innerScope, Action? onFindManyIds, IRunClaimFence? overrideFence) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(innerScope.ServiceProvider, onFindManyIds, overrideFence);
            public void Dispose() => innerScope.Dispose();
        }

        private sealed class Provider(IServiceProvider innerSp, Action? onFindManyIds, IRunClaimFence? overrideFence) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (overrideFence is not null && serviceType == typeof(IRunClaimFence))
                    return overrideFence;
                var svc = innerSp.GetService(serviceType);
                if (onFindManyIds is not null && serviceType == typeof(IWorkflowInstanceStore) && svc is IWorkflowInstanceStore store)
                    return new ThrowingFindManyStore(store, onFindManyIds);
                return svc;
            }
        }

        private sealed class ThrowingFindManyStore(IWorkflowInstanceStore innerStore, Action onFindManyIds) : IWorkflowInstanceStore
        {
            public ValueTask<WorkflowInstance?> FindAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.FindAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, pageArgs, order, cancellationToken);
            public ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default)
            {
                if (filter.Ids is { Count: > 0 }) onFindManyIds();
                return innerStore.FindManyAsync(filter, cancellationToken);
            }
            public ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, order, cancellationToken);
            public ValueTask<long> CountAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.CountAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, pageArgs, order, cancellationToken);
            public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, cancellationToken);
            public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, order, cancellationToken);
            public ValueTask<IEnumerable<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, pageArgs, order, cancellationToken);
            public ValueTask SaveAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.SaveAsync(instance, cancellationToken);
            public ValueTask AddAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.AddAsync(instance, cancellationToken);
            public ValueTask UpdateAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.UpdateAsync(instance, cancellationToken);
            public ValueTask SaveManyAsync(IEnumerable<WorkflowInstance> instances, CancellationToken cancellationToken = default) => innerStore.SaveManyAsync(instances, cancellationToken);
            public ValueTask<long> DeleteAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.DeleteAsync(filter, cancellationToken);
            public Task UpdateUpdatedTimestampAsync(string workflowInstanceId, DateTimeOffset value, CancellationToken cancellationToken = default) => innerStore.UpdateUpdatedTimestampAsync(workflowInstanceId, value, cancellationToken);
        }
    }

    private sealed class FaultAcquireFence(
        IRunClaimFence inner,
        Func<string, bool, Task<RunClaimAcquisition?>> onAcquire) : IRunClaimFence
    {
        public bool IsReady => inner.IsReady;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => onAcquire(instanceId, createIfMissing);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null)
            => inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => inner.ClearBookmarkClaimAsync(instanceId, generation, ct);
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => inner.ClearMissingInstanceClaimAsync(instanceId, generation, ct);
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => inner.HasStoredInputAsync(instanceId, ct);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => inner.PruneExpiredTombstonesAsync(olderThan, ct);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => inner.GetCurrentTimeAsync(ct);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
            => inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct);
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct) => inner.ReleaseSweepLeaseAsync(instanceId, leaseUntil, ct);
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => inner.SyncDueAtAsync(instanceId, generation, dueAt, ct);
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => inner.BackfillDueAtAsync(instanceId, dueAt, ct);
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => inner.BackfillAcceptedAtAsync(ct);
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => inner.GetBacklogSnapshotAsync(ct);
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.FindPendingClaimIdsAsync(instanceIds, ct);
    }

    private sealed class FailingSaveWorkflowInstanceStore(IWorkflowInstanceStore inner) : IWorkflowInstanceStore
    {
        public ValueTask<WorkflowInstance?> FindAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.FindAsync(filter, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, pageArgs, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, pageArgs, order, cancellationToken);
        public ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, cancellationToken);
        public ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, order, cancellationToken);
        public ValueTask<long> CountAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.CountAsync(filter, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => inner.SummarizeManyAsync(filter, pageArgs, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => inner.SummarizeManyAsync(filter, pageArgs, order, cancellationToken);
        public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.SummarizeManyAsync(filter, cancellationToken);
        public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => inner.SummarizeManyAsync(filter, order, cancellationToken);
        public ValueTask<IEnumerable<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.FindManyIdsAsync(filter, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => inner.FindManyIdsAsync(filter, pageArgs, cancellationToken);
        public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => inner.FindManyIdsAsync(filter, pageArgs, order, cancellationToken);
        public ValueTask SaveAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => throw new IOException("simulated save transaction failure");
        public ValueTask AddAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => throw new IOException("simulated add transaction failure");
        public ValueTask UpdateAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => throw new IOException("simulated update transaction failure");
        public ValueTask SaveManyAsync(IEnumerable<WorkflowInstance> instances, CancellationToken cancellationToken = default) => throw new IOException("simulated batch save transaction failure");
        public ValueTask<long> DeleteAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => inner.DeleteAsync(filter, cancellationToken);
        public Task UpdateUpdatedTimestampAsync(string workflowInstanceId, DateTimeOffset value, CancellationToken cancellationToken = default) => inner.UpdateUpdatedTimestampAsync(workflowInstanceId, value, cancellationToken);
    }

    private sealed class StickyReceiptFence(IRunClaimFence inner) : IRunClaimFence
    {
        public bool IsReady => inner.IsReady;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct) => inner.AcquireAsync(instanceId, createIfMissing, ct);
        public Task<BookmarkClaimResult> TryClaimBookmarkAsync(string instanceId, long generation, string bookmarkId, string inputJson, bool allowUnclaimedRecovery, Func<CancellationToken, Task<bool>>? deleteBookmarkFallback, CancellationToken ct, string? acceptedAtInputKey = null)
            => inner.TryClaimBookmarkAsync(instanceId, generation, bookmarkId, inputJson, allowUnclaimedRecovery, deleteBookmarkFallback, ct, acceptedAtInputKey);
        public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct) => inner.IsCurrentAsync(instanceId, generation, ct);
        public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct) => Task.FromResult(true);
        public Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct) => inner.PruneExpiredTombstonesAsync(olderThan, ct);
        public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct) => inner.GetCurrentTimeAsync(ct);
        public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct) => inner.DeleteBookmarkRowDirectAsync(instanceId, bookmarkId, generation, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueReceiptsAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(TimeSpan grace, TimeSpan leaseDuration, int limit, IReadOnlyCollection<string>? excludeIds, CancellationToken ct)
            => inner.ClaimBatchDueDeadlinesAsync(grace, leaseDuration, limit, excludeIds, ct);
        public Task RecordSweepBackoffAsync(string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
            => inner.RecordSweepBackoffAsync(instanceId, expectedLeaseUntil, baseDelay, maxDelay, ct);
        public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct) => inner.ReleaseSweepLeaseAsync(instanceId, leaseUntil, ct);
        public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct) => inner.SyncDueAtAsync(instanceId, generation, dueAt, ct);
        public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct) => inner.BackfillDueAtAsync(instanceId, dueAt, ct);
        public Task BackfillAcceptedAtAsync(CancellationToken ct) => inner.BackfillAcceptedAtAsync(ct);
        public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct) => inner.GetBacklogSnapshotAsync(ct);
        public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.FindPendingClaimIdsAsync(instanceIds, ct);
    }

    private sealed class FailPageTwoScopeFactory(
        IServiceScopeFactory inner,
        Func<bool> shouldFail,
        Action<IReadOnlyList<string>>? onBatchLoaded = null) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), shouldFail, onBatchLoaded);

        private sealed class Scope(IServiceScope innerScope, Func<bool> shouldFail, Action<IReadOnlyList<string>>? onBatchLoaded) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(innerScope.ServiceProvider, shouldFail, onBatchLoaded);
            public void Dispose() => innerScope.Dispose();
        }

        private sealed class Provider(IServiceProvider innerSp, Func<bool> shouldFail, Action<IReadOnlyList<string>>? onBatchLoaded) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                var svc = innerSp.GetService(serviceType);
                if (serviceType == typeof(IWorkflowInstanceStore) && svc is IWorkflowInstanceStore store)
                    return new FailPageTwoStore(store, shouldFail, onBatchLoaded);
                return svc;
            }
        }

        private sealed class FailPageTwoStore(IWorkflowInstanceStore innerStore, Func<bool> shouldFail, Action<IReadOnlyList<string>>? onBatchLoaded) : IWorkflowInstanceStore
        {
            public ValueTask<WorkflowInstance?> FindAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.FindAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, pageArgs, order, cancellationToken);
            public async ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default)
            {
                var items = (await innerStore.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
                // Snapshot each returned instance before invoking onBatchLoaded so mutations to the backing store
                // simulate concurrent writes occurring between the page read and the locked live-state check.
                var snapshots = items.Select(i => i.WorkflowState is null
                    ? i
                    : JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(i))!).ToList();
                if (onBatchLoaded is not null && filter.Ids is { Count: > 0 } loadedIds)
                    onBatchLoaded(loadedIds.ToList());
                return snapshots;
            }
            public ValueTask<IEnumerable<WorkflowInstance>> FindManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyAsync(filter, order, cancellationToken);
            public ValueTask<long> CountAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.CountAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default)
            {
                if (pageArgs.Offset is > 0 && shouldFail())
                    throw new IOException("simulated database outage on page 2");
                return innerStore.SummarizeManyAsync(filter, pageArgs, order, cancellationToken);
            }
            public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, cancellationToken);
            public ValueTask<IEnumerable<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizeManyAsync<TOrderBy>(WorkflowInstanceFilter filter, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.SummarizeManyAsync(filter, order, cancellationToken);
            public ValueTask<IEnumerable<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, pageArgs, cancellationToken);
            public ValueTask<Elsa.Common.Models.Page<string>> FindManyIdsAsync<TOrderBy>(WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs, WorkflowInstanceOrder<TOrderBy> order, CancellationToken cancellationToken = default) => innerStore.FindManyIdsAsync(filter, pageArgs, order, cancellationToken);
            public ValueTask SaveAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.SaveAsync(instance, cancellationToken);
            public ValueTask AddAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.AddAsync(instance, cancellationToken);
            public ValueTask UpdateAsync(WorkflowInstance instance, CancellationToken cancellationToken = default) => innerStore.UpdateAsync(instance, cancellationToken);
            public ValueTask SaveManyAsync(IEnumerable<WorkflowInstance> instances, CancellationToken cancellationToken = default) => innerStore.SaveManyAsync(instances, cancellationToken);
            public ValueTask<long> DeleteAsync(WorkflowInstanceFilter filter, CancellationToken cancellationToken = default) => innerStore.DeleteAsync(filter, cancellationToken);
            public Task UpdateUpdatedTimestampAsync(string workflowInstanceId, DateTimeOffset value, CancellationToken cancellationToken = default) => innerStore.UpdateUpdatedTimestampAsync(workflowInstanceId, value, cancellationToken);
        }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset value) => _now = value;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class OffsetClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
    }

    private sealed class DelegateTask(Func<TaskExecutionContext, ValueTask> execute) : ITask
    {
        public ValueTask ExecuteAsync(TaskExecutionContext context) => execute(context);
    }

    private sealed class CapturingWarningLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }

    private sealed class FaultInjectingLockProvider(
        IDistributedLockProvider inner,
        Func<string, CancellationToken, Task> onLockKey) : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new FaultLock(inner.CreateLock(name), name, onLockKey);

        private sealed class FaultLock(IDistributedLock innerLock, string name, Func<string, CancellationToken, Task> onLockKey) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                await onLockKey(name, ct).ConfigureAwait(false);
                return await innerLock.AcquireAsync(timeout, ct).ConfigureAwait(false);
            }
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                await onLockKey(name, ct).ConfigureAwait(false);
                return await innerLock.TryAcquireAsync(timeout, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task InterruptAfterClaimAsync(IServiceProvider cell, Func<ElsaBrainCellBridgeService, Task> call)
    {
        using var scope = cell.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("interrupted after claim");
        await FluentActions.Awaiting(() => call(bridge)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task Prefix_detection_governs_resumer_runtime_and_deadlines_without_delay_bookmark_metadata()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var retryFlow = RetryFlow("sample-prefix-meta", pauseSeconds: 10);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-prefix",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false, extraFlows: [retryFlow]);

        // 1. Real Brain retry delay bookmark carries no metadata marker; instance id carries the tbr- prefix.
        var started = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-prefix-meta", Caller = Caller, WorkflowId = "sample-prefix-meta",
            Issue = new IssueContext { Title = "Prefix meta" }, ProtocolVersion = "v2",
            RunContext = Context("th-prefix-meta"), Capabilities = RetryCaps,
        }, default))).Value!;
        SeatErasureKeys.IsBrainInstanceId(started.ElsaInstanceId).Should().BeTrue();
        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-prefix-meta", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var liveInst = disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId);
        var delayBm = liveInst.WorkflowState.Bookmarks.Single(b => b.Name == WorkflowDelayDeadline.DelayBookmarkName);
        delayBm.Metadata.Should().BeNullOrEmpty("Brain delay bookmarks must not carry a separate metadata marker");

        // 2. Unprefixed workflow state carrying Brain-style properties is treated as a non-Brain workflow by runtime eligibility and deadline extraction.
        var unprefixedNonBrain = new Elsa.Workflows.State.WorkflowState
        {
            Id = "non-brain-plain-1",
            DefinitionId = "sample-prefix-meta",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            Properties = new Dictionary<string, object>
            {
                [ElsaBrainCellBridgeService.PropTenant] = "other-tenant",
                [ElsaBrainCellBridgeService.PropPool] = CellPool.Saas.ToWire(),
                [DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.AwaitHuman,
                    StageId = "ask",
                    BookmarkId = "bm-plain",
                    ExpiresAtMs = clock.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds(),
                }),
            },
            Bookmarks =
            [
                new Elsa.Workflows.Models.Bookmark("bm-plain", WorkflowDelayDeadline.DelayBookmarkName, "h", null, "a1", "ai1", null, clock.GetUtcNow()),
            ],
        };
        var opts = cell.GetRequiredService<BrainCellOptions>();
        DistributedLockingWorkflowRuntime.CheckBrainRunEligibility(unprefixedNonBrain, opts, readiness: null)
            .Should().BeNull("an unprefixed run is non-Brain regardless of Brain-style properties");
        WorkflowDelayDeadline.EarliestDueAt(unprefixedNonBrain)
            .Should().BeNull("deadline extraction applies only to tbr- prefixed Brain runs");

        // 3. Single resumer handles filter-with-id, filter-without-id, and ActivityHandle-only requests in one bookmark lookup.
        var resumed = new List<(string InstanceId, string? BookmarkId)>();
        var runtimeMock = new Mock<IWorkflowRuntime>();
        runtimeMock.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var c = new Mock<IWorkflowClient>();
                c.Setup(x => x.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RunWorkflowInstanceRequest req, CancellationToken _) =>
                    {
                        resumed.Add((id ?? "", req.BookmarkId));
                        return new RunWorkflowInstanceResponse { WorkflowInstanceId = id ?? "", Status = WorkflowStatus.Running };
                    });
                return c.Object;
            });
        var bmStore = new Mock<IBookmarkStore>();
        bmStore.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.ActivityInstanceId == "act-handle-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new StoredBookmark { Id = "bm-b", WorkflowInstanceId = started.ElsaInstanceId, Name = "X", ActivityInstanceId = "act-handle-1" },
                new StoredBookmark { Id = "bm-a", WorkflowInstanceId = "adl-handle-1", Name = "X", ActivityInstanceId = "act-handle-1" },
            });
        var lockOptions = Microsoft.Extensions.Options.Options.Create(
            new Elsa.Common.DistributedHosting.DistributedLockingOptions { LockAcquisitionTimeout = TimeSpan.FromSeconds(5) });
        var resumer = new ErasedRunSkippingWorkflowResumer(
            runtimeMock.Object, bmStore.Object, Mock.Of<IStimulusHasher>(), sharedLocks, lockOptions);

        (await resumer.ResumeAsync(new BookmarkFilter { WorkflowInstanceId = started.ElsaInstanceId })).Should().BeEmpty();
        bmStore.Verify(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.WorkflowInstanceId == started.ElsaInstanceId), It.IsAny<CancellationToken>()), Times.Never);

#pragma warning disable CS0618
        var handleRes = (await resumer.ResumeAsync(new ResumeBookmarkRequest
        {
            ActivityHandle = Elsa.Workflows.Models.ActivityHandle.FromActivityInstanceId("act-handle-1"),
        })).ToList();
#pragma warning restore CS0618
        handleRes.Should().ContainSingle(r => r.WorkflowInstanceId == "adl-handle-1");
        resumed.Should().Equal(("adl-handle-1", "bm-a"));
        bmStore.Verify(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.ActivityInstanceId == "act-handle-1"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Shared_external_import_boundary_refuses_prefixed_ids_and_client_state_mismatches()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-import-guard",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, registerSweep: false);

        using var scope = cell.CreateScope();
        var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();

        // 1. Prefixed state id with empty properties on nonexistent instance -> refused on both runtime and client.
        const string nonexistentBrainId = "tbr-00000000000000000000000000000991";
        var bareBrainState = new Elsa.Workflows.State.WorkflowState
        {
            Id = nonexistentBrainId,
            DefinitionId = "any-def",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
        };
        await FluentActions.Awaiting(() => rt.ImportWorkflowStateAsync(bareBrainState))
            .Should().ThrowAsync<InvalidOperationException>("prefixed state id must be refused even without Brain properties");
        var brainClient = await rt.CreateClientAsync(nonexistentBrainId);
        await FluentActions.Awaiting(() => brainClient.ImportStateAsync(bareBrainState))
            .Should().ThrowAsync<InvalidOperationException>("client ImportStateAsync must refuse prefixed state id");
        disk.Instances.List().Should().NotContain(i => i.Id == nonexistentBrainId);

        // 2. Prefixed client id with non-prefixed state id -> refused.
        var ordinaryState = new Elsa.Workflows.State.WorkflowState
        {
            Id = "adl-ordinary-1",
            DefinitionId = "adl-def",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
        };
        await FluentActions.Awaiting(() => brainClient.ImportStateAsync(ordinaryState))
            .Should().ThrowAsync<InvalidOperationException>("prefixed client id with non-prefixed state id must be refused");

        // 3. Non-prefixed client id with prefixed state id -> refused.
        var adlClient = await rt.CreateClientAsync("adl-ordinary-1");
        await FluentActions.Awaiting(() => adlClient.ImportStateAsync(bareBrainState))
            .Should().ThrowAsync<InvalidOperationException>("non-prefixed client id with prefixed state id must be refused");

        // 4. Mismatched non-Brain client id vs state id -> refused.
        var otherAdlState = new Elsa.Workflows.State.WorkflowState
        {
            Id = "adl-ordinary-2",
            DefinitionId = "adl-def",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
        };
        await FluentActions.Awaiting(() => adlClient.ImportStateAsync(otherAdlState))
            .Should().ThrowAsync<InvalidOperationException>("mismatched client id and state id must be refused");
        disk.Instances.List().Should().NotContain(i => i.Id == "adl-ordinary-1" || i.Id == "adl-ordinary-2");

        // 5. Matching non-Brain client id and state id -> succeeds.
        disk.Instances.Save(new WorkflowInstance
        {
            Id = "adl-ordinary-1", DefinitionId = "adl-def", DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = ordinaryState,
        }, i => i.Id);
        ordinaryState.Properties["saved"] = "yes";
        await adlClient.ImportStateAsync(ordinaryState);
        disk.Instances.List().Single(i => i.Id == "adl-ordinary-1").WorkflowState.Properties["saved"].Should().Be("yes");
    }

    [Test]
    public async Task Missing_instance_timer_stops_quietly_when_erased_and_caps_retries_when_unconfirmed()
    {
        const string erasedBrainId = "tbr-00000000000000000000000000000951";
        const string missingBrainId = "tbr-00000000000000000000000000000952";
        const string missingOrdinaryId = "ordinary-missing-953";

        var seatStore = new InMemorySeatErasureStore(TimeProvider.System);
        await seatStore.ReserveOwnerAsync(erasedBrainId, erasedBrainId, CellPool.Desktop.ToWire(), "t-miss", "s-miss", TimeSpan.FromSeconds(5), default);
        await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "t-miss", "s-miss", TimeSpan.FromSeconds(5), default);

        var attempts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var innerRuntime = new Mock<IWorkflowRuntime>();
        innerRuntime
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var c = new Mock<IWorkflowClient>();
                c.SetupGet(x => x.WorkflowInstanceId).Returns(id ?? "");
                c.Setup(x => x.ExportStateAsync(It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        attempts.AddOrUpdate(id ?? "", 1, (_, n) => n + 1);
                        return Task.FromException<Elsa.Workflows.State.WorkflowState>(
                            new Elsa.Workflows.Runtime.Exceptions.WorkflowInstanceNotFoundException("missing", id ?? ""));
                    });
                return c.Object;
            });

        var wrappedRuntime = new DistributedLockingWorkflowRuntime(
            innerRuntime.Object,
            distributedLocks: null,
            localLocks: new BrainCellInstanceLocks(),
            lockTimeout: TimeSpan.FromSeconds(5),
            seatErasureStore: seatStore);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton<IWorkflowRuntime>(wrappedRuntime);
        await using var sp = services.BuildServiceProvider();

        var logMessages = new ConcurrentQueue<string>();
        var loggerMock = new Mock<ILogger<SingleFireScheduler>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        loggerMock.Setup(l => l.Log(
            It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(inv =>
            {
                var state = inv.Arguments[2];
                var ex = inv.Arguments[3] as Exception;
                var formatter = (Delegate)inv.Arguments[4];
                if (formatter.DynamicInvoke(state, ex) is string msg)
                    logMessages.Enqueue(msg);
            }));

        using var scheduler = new SingleFireScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            loggerMock.Object)
        {
            RetryDelay = TimeSpan.FromMilliseconds(15),
            MaxMissingInstanceRetries = 2,
        };
        await scheduler.StartAsync(default);
        try
        {
            var fireAt = DateTimeOffset.UtcNow;
            await scheduler.ScheduleAsync("job-erased",
                new Elsa.Scheduling.Tasks.ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
                {
                    WorkflowInstanceId = erasedBrainId,
                    BookmarkId = "bm-erased",
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(fireAt));

            await scheduler.ScheduleAsync("job-missing-brain",
                new Elsa.Scheduling.Tasks.ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
                {
                    WorkflowInstanceId = missingBrainId,
                    BookmarkId = "bm-missing-brain",
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(fireAt));

            await scheduler.ScheduleAsync("job-missing-ordinary",
                new Elsa.Scheduling.Tasks.ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
                {
                    WorkflowInstanceId = missingOrdinaryId,
                    BookmarkId = "bm-missing-ordinary",
                }),
                new Elsa.Scheduling.Schedules.SpecificInstantSchedule(fireAt));

            await ElsaRuntimeHarness.UntilAsync(
                () => attempts.GetValueOrDefault(erasedBrainId) >= 1
                    && attempts.GetValueOrDefault(missingBrainId) >= 3
                    && attempts.GetValueOrDefault(missingOrdinaryId) >= 5,
                "missing-instance timers to run, Brain timer to reach its cap, and ordinary timer to keep retrying",
                TimeSpan.FromSeconds(5));

            // Wait past another retry window to prove erased and capped Brain timers stop while ordinary keeps retrying.
            await Task.Delay(200);

            attempts.GetValueOrDefault(erasedBrainId).Should().Be(1,
                "confirmed erased Brain instance must stop quietly on the first tick with zero retries");
            attempts.GetValueOrDefault(missingBrainId).Should().Be(3,
                "unconfirmed missing Brain instance must retry up to MaxMissingInstanceRetries and then stop");
            attempts.GetValueOrDefault(missingOrdinaryId).Should().BeGreaterOrEqualTo(5,
                "missing ordinary (non-Brain) instance must keep retrying without the Brain retry cap");
            logMessages.Should().Contain("Scheduled task stopped: its run no longer exists.");
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Overdue_timer_service_waits_for_startup_schema_readiness_before_first_sweep_and_backfill()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var retryFlow = RetryFlow("sample-schema-gate", pauseSeconds: 2);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);
        var seatStore = new InMemorySeatErasureStore(clock);

        string instanceId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, clock: clock, registerSweep: false, seatErasureStore: seatStore, extraFlows: [retryFlow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-schema-gate", Caller = Caller, WorkflowId = "sample-schema-gate",
                Issue = new IssueContext { Title = "Schema gate" }, ProtocolVersion = "v2",
                RunContext = Context("th-schema-gate"), Capabilities = RetryCaps,
            }, default))).Value!;
            (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-schema-gate", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
            instanceId = start.ElsaInstanceId;
            await StopCellAsync(cellA);
        }

        // Advance past pause + grace, and hold schema readiness closed on cell B.
        clock.Advance(TimeSpan.FromSeconds(10));
        var gatedSeatStore = new InMemorySeatErasureStore(clock) { IsReady = false };
        foreach (var kv in seatStore.OwnersForTesting)
        {
            gatedSeatStore.IsReady = true;
            await gatedSeatStore.ReserveOwnerAsync(kv.Key, kv.Value.RootId, kv.Value.Pool, kv.Value.TenantId, kv.Value.SeatId, TimeSpan.FromSeconds(5), default);
        }
        gatedSeatStore.IsReady = false;

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMilliseconds(50), overdueGrace: TimeSpan.FromSeconds(1),
            claimFence: fence, clock: clock, registerSweep: false, seatErasureStore: gatedSeatStore, extraFlows: [retryFlow]);

        using var svc = new BrainCellOverdueTimerService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            TimeProvider.System,
            NullLogger<BrainCellOverdueTimerService>.Instance,
            cellB.GetRequiredService<WorkflowSeedReadiness>())
        {
            SweepInterval = TimeSpan.FromMilliseconds(50),
            OverdueGrace = TimeSpan.FromSeconds(1),
        };

        // Direct calls while schema is unready do nothing.
        (await svc.BackfillAsync(default)).Should().Be(0);
        (await svc.SweepOnceAsync(default)).Should().Be(0);

        await svc.StartAsync(default);
        try
        {
            await Task.Delay(150);
            svc.BackfillComplete.Should().BeFalse("background loop must wait for StartupSchemaReadiness before first backfill/sweep");
            var beforeDir = DesktopStepMailbox.Read(
                disk.Instances.List().Single(i => i.Id == instanceId).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            beforeDir.Kind.Should().Be(DesktopDirectiveKinds.RetryWait);

            // Opening StartupSchemaReadiness immediately unblocks backfill + sweep.
            gatedSeatStore.IsReady = true;
            await ElsaRuntimeHarness.UntilAsync(() =>
            {
                var st = disk.Instances.List().Single(i => i.Id == instanceId).WorkflowState;
                var dir = DesktopStepMailbox.Read(st.Properties[DesktopStepMailbox.DirectiveProperty]);
                return svc.BackfillComplete && dir?.Kind == DesktopDirectiveKinds.Execute;
            }, "overdue timer service to backfill and fire once schema readiness opens", TimeSpan.FromSeconds(5));
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Owner_reservation_runs_on_root_fanout_and_subflow_creation_paths()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var seatStore = new InMemorySeatErasureStore(TimeProvider.System);

        var subChild = SampleSubFlows.File("sample-own-sub-child", """
        {
          "stages": [
            { "stage_id": "c1", "title": "C1", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var subParent = SampleSubFlows.File("sample-own-sub-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "run_sub"}, "failed": "escalate" } },
            { "stage_id": "run_sub", "title": "Run sub", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-own-sub-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-owners",
            sweepInterval: TimeSpan.FromMinutes(30), overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence, registerSweep: false, seatErasureStore: seatStore, extraFlows: [subChild, subParent]);

        // 1. Sub-flow parent (root) + spawned sub-flow child both reserve owner rows.
        var pStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-own-sub", Caller = Caller, WorkflowId = "sample-own-sub-parent",
            Issue = new IssueContext { Title = "Own sub" }, ProtocolVersion = "v2",
            RunContext = Context("th-own-sub"), Capabilities = RetryCaps,
        }, default))).Value!;
        seatStore.OwnersForTesting.Should().ContainKey(pStart.ElsaInstanceId);

        var pSpawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-own-sub", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var subChildId = disk.Instances.List().Single(i => i.ParentWorkflowInstanceId == pStart.ElsaInstanceId).Id;
        subChildId.Should().NotBe(pStart.ElsaInstanceId);
        seatStore.OwnersForTesting.Should().ContainKey(subChildId);
        seatStore.OwnersForTesting[subChildId].RootId.Should().Be(pStart.ElsaInstanceId);

        // 2. Fan-out root + spawned child instances all reserve owner rows.
        var fStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-own-fan", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "Own fanout", Summary = string.Empty, Labels = new() { "fanout:2" }, Language = "csharp" },
            ProtocolVersion = "v2",
            RunContext = Context("th-own-fan"), Capabilities = RetryCaps,
        }, default))).Value!;
        seatStore.OwnersForTesting.Should().ContainKey(fStart.ElsaInstanceId);

        var fNext = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-own-fan", Caller = Caller, ElsaInstanceId = fStart.ElsaInstanceId,
            BookmarkToken = fStart.BookmarkToken, StepSeq = 1, StageId = "plan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        fNext.Should().NotBeNull();
        var fanChildren = disk.Instances.List().Where(i => i.ParentWorkflowInstanceId == fStart.ElsaInstanceId).ToList();
        fanChildren.Count.Should().Be(2);
        foreach (var child in fanChildren)
        {
            seatStore.OwnersForTesting.Should().ContainKey(child.Id, "every fan-out child must reserve an owner row");
            seatStore.OwnersForTesting[child.Id].RootId.Should().Be(fStart.ElsaInstanceId);
        }
    }

    // ── multi-cell test harness ─────────────────────────────────────────

    private static readonly ConditionalWeakTable<OverdueWaitRestartTests.Stores, InMemoryRunClaimFence> DefaultFences = new();
    private static readonly ConditionalWeakTable<OverdueWaitRestartTests.Stores, InMemorySeatErasureStore> DefaultSeatStores = new();

    private static async Task<ServiceProvider> StartCellAsync(
        OverdueWaitRestartTests.Stores disk,
        IDistributedLockProvider sharedLocks,
        string cellId,
        TimeSpan sweepInterval,
        TimeSpan overdueGrace,
        int batchSize = BrainCellTakeover.DefaultBatchSize,
        IRunClaimFence? claimFence = null,
        bool seedFlows = true,
        bool registerSweep = true,
        bool registerParkedService = false,
        TimeSpan? perRunTimeout = null,
        BrainCellTakeoverMetrics? metrics = null,
        TimeProvider? clock = null,
        bool failInstanceSave = false,
        CellPool pool = CellPool.Desktop,
        ISeatErasureStore? seatErasureStore = null,
        params BrainFlowFile[] extraFlows)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(sharedLocks);
        services.AddSingleton<IRunClaimFence>(claimFence ?? DefaultFences.GetValue(disk, _ => new InMemoryRunClaimFence()));
        services.AddSingleton<ISeatErasureStore>(seatErasureStore ?? DefaultSeatStores.GetValue(disk, _ => new InMemorySeatErasureStore(clock ?? TimeProvider.System)));
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
            {
                IWorkflowInstanceStore baseStore = OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk);
                return failInstanceSave ? new FailingSaveWorkflowInstanceStore(baseStore) : baseStore;
            }));
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => sharedLocks);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleFireScheduler();

        var options = new BrainCellOptions
        {
            Enabled = true, Pool = pool, CellId = cellId,
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        };
        services.AddSingleton(options);

        var elsaRuntime = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(elsaRuntime);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsaRuntime.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsaRuntime.ImplementationType!)),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            lockTimeout: TimeSpan.FromSeconds(10),
            workflowScheduler: sp.GetRequiredService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50),
            claimFence: sp.GetService<IRunClaimFence>(),
            brainCellOptions: sp.GetRequiredService<BrainCellOptions>(),
            readiness: sp.GetRequiredService<WorkflowSeedReadiness>(),
            flowState: sp.GetService<BrainFlowStoreState>(),
            instances: sp.GetService<IWorkflowInstanceStore>(),
            seatErasureStore: sp.GetService<ISeatErasureStore>(),
            time: sp.GetService<TimeProvider>()), elsaRuntime.Lifetime));
        services.AddErasedRunSkippingWorkflowResumer();

        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton(metrics ?? new BrainCellTakeoverMetrics());
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        if (registerParkedService)
        {
            services.AddSingleton<IHostedService>(sp => new BrainCellParkedRunService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                NullLogger<BrainCellParkedRunService>.Instance));
        }
        if (registerSweep)
        {
            services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                NullLogger<BrainCellOverdueTimerService>.Instance,
                sp.GetRequiredService<WorkflowSeedReadiness>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellTakeoverMetrics>())
            {
                SweepInterval = sweepInterval,
                OverdueGrace = overdueGrace,
                BatchSize = batchSize,
                PerRunTimeout = perRunTimeout ?? BrainCellTakeover.DefaultPerRunTimeout,
            });
        }

        var cell = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(cell);
        if (seedFlows)
        {
            var allFlows = SampleFlowCell.Flows.Concat(extraFlows).ToArray();
            await SampleFlowCell.SeedAsync(cell, allFlows);
            cell.GetRequiredService<WorkflowSeedReadiness>().MarkReady();
        }
        return cell;
    }

    private static async Task StopCellAsync(ServiceProvider cell)
    {
        foreach (var hosted in cell.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
        if (cell.GetService<IScheduler>() is IDisposable disp)
            disp.Dispose();
    }

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> run)
    {
        using var scope = cell.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    /// <summary>Shared in-process distributed lock provider simulating a pool-wide Postgres advisory lock across cells.</summary>
    [Test]
    public async Task Unprefixed_legacy_brain_runs_block_readiness_log_count_only_and_leave_rows_untouched()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var rootId = Guid.NewGuid().ToString("N")[..16];
        var fanOutChildId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{rootId}:bm-fan:fanout:0")))[..32].ToLowerInvariant();
        var subFlowChildId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{rootId}:bm-sub")))[..32].ToLowerInvariant();
        const string ordinaryId = "ordinary-non-brain-1";

        WorkflowInstance MakeLegacyBrain(string id, string defId, string? parentId)
        {
            var props = new Dictionary<string, object>
            {
                [ElsaBrainCellBridgeService.PropTenant] = "tenant-legacy-secret",
                [ElsaBrainCellBridgeService.PropSeat] = "seat-legacy-secret",
                [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
            };
            if (parentId is not null)
                props[ElsaBrainCellBridgeService.PropParentInstance] = parentId;
            return new WorkflowInstance
            {
                Id = id,
                DefinitionId = defId,
                DefinitionVersionId = defId + ":1",
                Version = 1,
                ParentWorkflowInstanceId = parentId,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
                WorkflowState = new Elsa.Workflows.State.WorkflowState
                {
                    Id = id,
                    DefinitionId = defId,
                    DefinitionVersionId = defId + ":1",
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    Properties = props,
                },
            };
        }

        disk.Instances.Save(MakeLegacyBrain(rootId, DesktopCyclePolicy.RootWorkflowId, null), i => i.Id);
        disk.Instances.Save(MakeLegacyBrain(fanOutChildId, DesktopCyclePolicy.ChildWorkflowId, rootId), i => i.Id);
        disk.Instances.Save(MakeLegacyBrain(subFlowChildId, "sample-legacy-sub", rootId), i => i.Id);
        disk.Instances.Save(new WorkflowInstance
        {
            Id = ordinaryId,
            DefinitionId = "plain-non-brain-wf",
            DefinitionVersionId = "plain-non-brain-wf:1",
            Version = 1,
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            WorkflowState = new Elsa.Workflows.State.WorkflowState
            {
                Id = ordinaryId,
                DefinitionId = "plain-non-brain-wf",
                DefinitionVersionId = "plain-non-brain-wf:1",
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
            },
        }, i => i.Id);

        var logEntries = new ConcurrentBag<(LogLevel Level, string Message)>();
        var logger = new CaptureLogger<WorkflowSeeder>(logEntries);
        var readiness = new WorkflowSeedReadiness();
        var options = new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "legacy-check-cell",
            Key = new byte[32],
            PackVersion = "tamma-elsa@test",
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddSingleton(options);
        services.AddSingleton(readiness);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
                OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk)));
            elsa.UseWorkflowRuntime();
        });
        await using var sp = services.BuildServiceProvider();

        var seeder = new WorkflowSeeder(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IConfiguration>(),
            logger,
            options,
            readiness);

        await seeder.RunSeedLoopAsync(maxAttempts: 5, retryDelay: TimeSpan.FromMilliseconds(5), CancellationToken.None);

        readiness.IsReady.Should().BeFalse("cell must not become ready when unprefixed Brain runs exist");
        readiness.HasFailed.Should().BeTrue();
        readiness.FailureReason.Should().Be(WorkflowSeeder.UnprefixedBrainRunsReason);

        var healthCheck = await new BrainInstanceIdHealthCheck(readiness)
            .CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        healthCheck.Status.Should().Be(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy);

        var errorLogs = logEntries.Where(e => e.Level == LogLevel.Error).ToList();
        errorLogs.Should().ContainSingle("startup must log exactly one error and stop retrying");
        errorLogs[0].Message.Should().Contain("3");
        errorLogs[0].Message.Should().NotContain(rootId);
        errorLogs[0].Message.Should().NotContain(fanOutChildId);
        errorLogs[0].Message.Should().NotContain(subFlowChildId);
        errorLogs[0].Message.Should().NotContain("tenant-legacy-secret");
        errorLogs[0].Message.Should().NotContain("seat-legacy-secret");

        // All 4 rows remain intact and unmodified.
        var afterIds = disk.Instances.List().Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        afterIds.Should().BeEquivalentTo(new[] { rootId, fanOutChildId, subFlowChildId, ordinaryId });
    }

    [Test]
    public async Task Cancel_settles_accepted_human_answer_and_reloads_deep_tree_before_cancelling()
    {
        var gateFlow = SampleSubFlows.File("sample-cancel-human-gate",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.S("prep"),
                BrainCellRoutesTests.Gate("ask"),
                BrainCellRoutesTests.S("work")),
            contract: null);
        var subChildFlow = SampleSubFlows.File("sample-cancel-deep-leaf",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.S("leaf_prep"),
                BrainCellRoutesTests.Gate("leaf_ask"),
                BrainCellRoutesTests.S("leaf_work")),
            contract: SampleSubFlows.NoInputs);
        var subMidFlow = SampleSubFlows.File("sample-cancel-deep-mid", """
        {
          "stages": [
            { "stage_id": "mid_prep", "title": "Mid prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "mid_call"}, "failed": "escalate" } },
            { "stage_id": "mid_call", "title": "Mid call", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-cancel-deep-leaf", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: SampleSubFlows.NoInputs);
        var subRootFlow = SampleSubFlows.File("sample-cancel-deep-root", """
        {
          "stages": [
            { "stage_id": "root_prep", "title": "Root prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": {"goto": "root_call"}, "failed": "escalate" } },
            { "stage_id": "root_call", "title": "Root call", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-cancel-deep-mid", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" } }
          ]
        }
        """, contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-human-cancel",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [gateFlow, subChildFlow, subMidFlow, subRootFlow]);

        // Case A: Human answer accepted on root (interrupted after claim) settles into stage 'work' before cancel.
        var sA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-human-a", Caller = Caller, WorkflowId = "sample-cancel-human-gate",
            Issue = new IssueContext { Title = "Human settle then cancel" }, ProtocolVersion = "v3",
            RunContext = Context("th-human-a"), Capabilities = RetryCaps,
        }, default))).Value!;
        var askA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-human-a", Caller = Caller, ElsaInstanceId = sA.ElsaInstanceId,
            BookmarkToken = sA.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var waitA = askA.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        await InterruptAfterClaimAsync(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cancel-human-a", Caller = Caller, ElsaInstanceId = askA.ElsaInstanceId,
            BookmarkToken = askA.BookmarkToken, WaitId = waitA.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(askA.ElsaInstanceId).Should().BeTrue();

        var cancelA = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-human-a", Caller = Caller,
        }, default));
        cancelA.Ok.Should().BeTrue($"{cancelA.StatusCode} {cancelA.Error}");
        var instA = disk.Instances.List().Single(i => i.Id == askA.ElsaInstanceId);
        instA.Status.Should().Be(WorkflowStatus.Finished);
        var eventsA = DesktopEventLedger.ReadEvents(instA.WorkflowState);
        eventsA.Should().Contain(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == "approve",
            "accepted human answer must actually settle before cancellation");
        eventsA.Should().Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.StageId == "work",
            "cancellation must happen at post-approval stage 'work', not pre-settlement stage 'ask'");

        // Case B: Deferred human answer (missing bookmark) causes cancel to return 503 with NO cancel mark written.
        var sB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-human-b", Caller = Caller, WorkflowId = "sample-cancel-human-gate",
            Issue = new IssueContext { Title = "Deferred human answer" }, ProtocolVersion = "v3",
            RunContext = Context("th-human-b"), Capabilities = RetryCaps,
        }, default))).Value!;
        var askB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-human-b", Caller = Caller, ElsaInstanceId = sB.ElsaInstanceId,
            BookmarkToken = sB.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var waitB = askB.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        await InterruptAfterClaimAsync(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cancel-human-b", Caller = Caller, ElsaInstanceId = askB.ElsaInstanceId,
            BookmarkToken = askB.BookmarkToken, WaitId = waitB.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        var instB = disk.Instances.List().Single(i => i.Id == askB.ElsaInstanceId);
        instB.WorkflowState.Bookmarks.Clear();
        disk.Instances.Save(instB, i => i.Id);

        var cancelB = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-human-b", Caller = Caller,
        }, default));
        cancelB.Ok.Should().BeFalse();
        cancelB.StatusCode.Should().Be(503);
        var afterB = disk.Instances.List().Single(i => i.Id == askB.ElsaInstanceId);
        afterB.Status.Should().Be(WorkflowStatus.Running);
        ElsaBrainCellBridgeService.IsCancelRequested(afterB.WorkflowState)
            .Should().BeFalse("no cancel mark may be written when settlement is deferred");

        // Case C: 3-level tree (root -> mid -> leaf) with accepted human answer at depth 3 settles depth 3 first,
        // reloads the tree, and still cancels every remaining live subtask at every depth.
        var rStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-deep", Caller = Caller, WorkflowId = "sample-cancel-deep-root",
            Issue = new IssueContext { Title = "Deep tree cancel" }, ProtocolVersion = "v3",
            RunContext = Context("th-deep"), Capabilities = RetryCaps,
        }, default))).Value!;
        var rAtSub = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-deep", Caller = Caller, ElsaInstanceId = rStart.ElsaInstanceId,
            BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "root_prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var midStart = rAtSub.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var midAtSub = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-deep", Caller = Caller, ElsaInstanceId = midStart.ElsaInstanceId,
            BookmarkToken = midStart.BookmarkToken, StepSeq = 1, StageId = "mid_prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var leafSpawn = midAtSub.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var leafAtWait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-deep", Caller = Caller, ElsaInstanceId = leafSpawn.ElsaInstanceId,
            BookmarkToken = leafSpawn.BookmarkToken, StepSeq = 1, StageId = "leaf_prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var leafWait = leafAtWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        await InterruptAfterClaimAsync(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cancel-deep", Caller = Caller, ElsaInstanceId = leafAtWait.ElsaInstanceId,
            BookmarkToken = leafAtWait.BookmarkToken, WaitId = leafWait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default));
        fence.HasStoredInput(leafAtWait.ElsaInstanceId).Should().BeTrue();

        var cancelDeep = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-deep", Caller = Caller,
        }, default));
        cancelDeep.Ok.Should().BeTrue($"{cancelDeep.StatusCode} {cancelDeep.Error}");

        var rootRow = disk.Instances.List().Single(i => i.Id == rStart.ElsaInstanceId);
        var midRow = disk.Instances.List().Single(i => i.Id == midStart.ElsaInstanceId);
        var leafRow = disk.Instances.List().Single(i => i.Id == leafAtWait.ElsaInstanceId);
        rootRow.Status.Should().Be(WorkflowStatus.Finished);
        midRow.Status.Should().Be(WorkflowStatus.Finished);
        leafRow.Status.Should().Be(WorkflowStatus.Finished);
        var leafEvents = DesktopEventLedger.ReadEvents(leafRow.WorkflowState);
        leafEvents.Should().Contain(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == "approve",
            "depth-3 accepted human answer must settle before cancelling the tree");
        leafEvents.Should().Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.StageId == "leaf_work",
            "depth-3 leaf must transition to 'leaf_work' before being cancelled with its ancestors");
    }

    [Test]
    public async Task Refused_preliminary_automatic_direction_leaves_claim_generation_and_timestamps_unchanged()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var gateFlow = SampleSubFlows.File("sample-refuse-no-mutate",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.S("prep"),
                BrainCellRoutesTests.Gate("ask"),
                BrainCellRoutesTests.S("done_step")),
            contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence(clock);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-refuse-check",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            clock: clock,
            claimFence: fence,
            extraFlows: [gateFlow]);

        var s = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-refuse-claim", Caller = Caller, WorkflowId = "sample-refuse-no-mutate",
            Issue = new IssueContext { Title = "Refuse check" }, ProtocolVersion = "v3",
            RunContext = Context("th-refuse"), Capabilities = RetryCaps,
        }, default))).Value!;
        var ask = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-refuse-claim", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
            BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = ask.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var genBefore = fence.GenerationOf(ask.ElsaInstanceId);
        var updatedBefore = fence.UpdatedAtOf(ask.ElsaInstanceId);
        genBefore.Should().BeGreaterThan(0);

        clock.Advance(TimeSpan.FromMinutes(5));

        // 1. Malformed automatic direction hitting the preliminary validation branch (capabilities without RefusalDispute/RefusalFlows).
        var refusedMalformed = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-refuse-claim",
            Caller = Caller,
            ElsaInstanceId = ask.ElsaInstanceId,
            BookmarkToken = ask.BookmarkToken,
            WaitId = wait.WaitId,
            Choice = "approve",
            AnsweredBy = AnsweredBy.Auto,
            Answer = "direction document not-a-valid-hash",
            Capabilities = new List<string> { BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        refusedMalformed.Ok.Should().BeFalse();
        refusedMalformed.StatusCode.Should().Be(400);
        fence.GenerationOf(ask.ElsaInstanceId).Should().Be(genBefore,
            "a refused preliminary response must not increment claim generation");
        fence.UpdatedAtOf(ask.ElsaInstanceId).Should().Be(updatedBefore,
            "a refused preliminary response must not refresh claim updated_at");

        // 2. Wrong caller through the exact same preliminary branch also mutates nothing.
        var wrongCaller = new InternalCaller { TenantId = "other-tenant", SeatId = "other-seat", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        var refusedOwner = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-refuse-claim",
            Caller = wrongCaller,
            ElsaInstanceId = ask.ElsaInstanceId,
            BookmarkToken = ask.BookmarkToken,
            WaitId = wait.WaitId,
            Choice = "approve",
            AnsweredBy = AnsweredBy.Auto,
            Answer = "direction document not-a-valid-hash",
            Capabilities = new List<string> { BrainCellCapabilities.TemporaryErrorRetry },
        }, default));
        refusedOwner.Ok.Should().BeFalse();
        refusedOwner.StatusCode.Should().Be(404);
        fence.GenerationOf(ask.ElsaInstanceId).Should().Be(genBefore,
            "an ownership refusal in the preliminary check must not increment claim generation");
        fence.UpdatedAtOf(ask.ElsaInstanceId).Should().Be(updatedBefore,
            "an ownership refusal in the preliminary check must not refresh claim updated_at");
    }

    [Test]
    public async Task Resumer_skips_missing_ordinary_instance_and_resumes_remaining_matches_in_batch()
    {
        const string missingOrdinaryId = "ordinary-missing-1";
        const string liveOrdinaryId = "ordinary-live-2";
        var resumed = new List<(string InstanceId, string? BookmarkId)>();

        var runtimeMock = new Mock<IWorkflowRuntime>();
        runtimeMock.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? id, CancellationToken _) =>
            {
                var c = new Mock<IWorkflowClient>();
                c.Setup(x => x.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((RunWorkflowInstanceRequest req, CancellationToken _) =>
                    {
                        if (id == missingOrdinaryId)
                            throw new MissingWorkflowInstanceStateException(missingOrdinaryId);
                        resumed.Add((id ?? "", req.BookmarkId));
                        return new RunWorkflowInstanceResponse { WorkflowInstanceId = id ?? "", Status = WorkflowStatus.Running };
                    });
                return c.Object;
            });

        var bookmarkStore = new Mock<IBookmarkStore>();
        bookmarkStore.Setup(b => b.FindManyAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new StoredBookmark { Id = "bm-missing", Name = "Signal", Hash = "h", WorkflowInstanceId = missingOrdinaryId, ActivityTypeName = "Signal" },
                new StoredBookmark { Id = "bm-live", Name = "Signal", Hash = "h", WorkflowInstanceId = liveOrdinaryId, ActivityTypeName = "Signal" },
            });

        var resumer = new ErasedRunSkippingWorkflowResumer(
            runtimeMock.Object,
            bookmarkStore.Object,
            Mock.Of<IStimulusHasher>(),
            new SharedInMemoryDistributedLockProvider(),
            Microsoft.Extensions.Options.Options.Create(new Elsa.Common.DistributedHosting.DistributedLockingOptions()));

        var responses = (await resumer.ResumeAsync(new BookmarkFilter { Name = "Signal" })).ToList();
        responses.Should().ContainSingle(r => r.WorkflowInstanceId == liveOrdinaryId,
            "one missing ordinary instance in a batch must not prevent remaining live matches from running");
        resumed.Should().Equal((liveOrdinaryId, "bm-live"));
    }

    [Test]
    public async Task Shared_pending_input_predicate_matches_across_settler_snapshots_and_open_listing()
    {
        var gateFlow = SampleSubFlows.File("sample-pending-pred",
            BrainCellRoutesTests.Flow("",
                BrainCellRoutesTests.S("prep"),
                BrainCellRoutesTests.Gate("ask"),
                BrainCellRoutesTests.S("done_step")),
            contract: null);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-pred",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            claimFence: fence,
            extraFlows: [gateFlow]);

        var s = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-pending-pred", Caller = Caller, WorkflowId = "sample-pending-pred",
            Issue = new IssueContext { Title = "Pending predicate" }, ProtocolVersion = "v3",
            RunContext = Context("th-pred"), Capabilities = RetryCaps,
        }, default))).Value!;
        var ask = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-pending-pred", Caller = Caller, ElsaInstanceId = s.ElsaInstanceId,
            BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ask.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Asymmetric pending claim: input JSON present while bookmark id is null.
        fence.SetRawPendingForTesting(ask.ElsaInstanceId, bookmarkId: null, inputJson: "{\"choice\":\"approve\"}", acceptedAt: DateTimeOffset.UtcNow.AddSeconds(-5));

        fence.HasStoredInput(ask.ElsaInstanceId).Should().BeTrue();
        (await fence.HasStoredInputAsync(ask.ElsaInstanceId, default)).Should().BeTrue();
        (await fence.FindPendingClaimIdsAsync(new[] { ask.ElsaInstanceId }, default)).Should().Contain(ask.ElsaInstanceId);

        using (var scope = cell.CreateScope())
        {
            var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var runningSnap = await fence.ReadRunningSnapshotAsync(instStore, null, null, default);
            runningSnap.PendingClaimIds.Should().Contain(ask.ElsaInstanceId,
                "running snapshot must use the same pending-input predicate as StoredReceiptSettler");
            var byIdSnap = await fence.ReadInstancesSnapshotByIdsAsync(new[] { ask.ElsaInstanceId }, instStore, null, null, default);
            byIdSnap.PendingClaimIds.Should().Contain(ask.ElsaInstanceId,
                "by-id snapshot must use the same pending-input predicate as StoredReceiptSettler");
        }

        // /open must hide the question details (mark opaque) rather than presenting an answered question as open.
        var openRes = await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = Caller,
        }, default));
        openRes.Ok.Should().BeTrue($"{openRes.StatusCode} {openRes.Error}");
        var item = openRes.Value!.Runs.Should().ContainSingle(r => r.RunId == "run-pending-pred").Subject;
        item.WaitId.Should().BeNull("a run with pending input (even with null bookmark id) must be opaque in /open");
        item.WaitKind.Should().BeNull("a run with pending input (even with null bookmark id) must hide wait details in /open");
    }

    [Test]
    public async Task Shared_lock_pool_admission_prevents_wide_tree_deadlock_and_preserves_live_request_reserve()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var retryFlow = RetryFlow("sample-pool-retry", pauseSeconds: 300);
        var liveFlow = TwoStepFlow("sample-pool-live");
        var disk = new OverdueWaitRestartTests.Stores();
        // Enforce a strict pool cap of MinLockPoolSize (24): admission capacity = 17, reserve = 7 for live requests.
        var sharedLocks = new SharedInMemoryDistributedLockProvider(maxPoolSize: PostgresAdvisoryDistributedLockProvider.MinLockPoolSize);
        var fence = new InMemoryRunClaimFence(clock);

        await using var cell = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-pool-admit",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            clock: clock,
            claimFence: fence,
            extraFlows: [retryFlow, liveFlow]);

        // 1. Create 4 multi-child fan-out trees to cancel simultaneously.
        var treeRunIds = new List<string>();
        for (var t = 0; t < 4; t++)
        {
            var runId = $"run-wide-tree-{t}";
            var st = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                Issue = new IssueContext { Title = $"Wide tree {t}", Summary = string.Empty, Labels = new() { "fanout:4" }, Language = "csharp" },
                ProtocolVersion = "v2", RunContext = Context($"th-tree-{t}"), Capabilities = RetryCaps,
            }, default))).Value!;
            var sp = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = st.ElsaInstanceId,
                BookmarkToken = st.BookmarkToken, StepSeq = 1, StageId = "plan",
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                },
                Capabilities = RetryCaps,
            }, default))).Value!;
            sp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().HaveCount(4);
            treeRunIds.Add(runId);
        }

        // 2. Create 6 overdue retry runs for background sweep workers.
        for (var r = 0; r < 6; r++)
        {
            var runId = $"run-sweep-admit-{r}";
            var st = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = Caller, WorkflowId = "sample-pool-retry",
                Issue = new IssueContext { Title = $"Sweep {r}" }, ProtocolVersion = "v3",
                RunContext = Context($"th-sw-{r}"), Capabilities = RetryCaps,
            }, default))).Value!;
            var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = st.ElsaInstanceId,
                BookmarkToken = st.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
        }
        clock.Advance(TimeSpan.FromSeconds(305));

        // 3. Create 5 live runs to advance concurrently alongside wide trees and sweep workers.
        var liveStarts = new List<(string RunId, InternalCellDirectiveResponse Dir)>();
        for (var l = 0; l < 5; l++)
        {
            var runId = $"run-live-admit-{l}";
            var st = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = runId, Caller = Caller, WorkflowId = "sample-pool-live",
                Issue = new IssueContext { Title = $"Live {l}" }, ProtocolVersion = "v3",
                RunContext = Context($"th-lv-{l}"), Capabilities = RetryCaps,
            }, default))).Value!;
            liveStarts.Add((runId, st));
        }

        var sweep = cell.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();

        // Run all 4 wide tree cancellations, 8 sweep workers, and 5 live requests simultaneously.
        var cancelTasks = treeRunIds.Select(id => Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = id, Caller = Caller,
        }, default))).ToArray();
        var sweepTask = sweep.SweepOnceAsync(default);
        var liveTasks = liveStarts.Select(x => Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = x.RunId, Caller = Caller, ElsaInstanceId = x.Dir.ElsaInstanceId,
            BookmarkToken = x.Dir.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).ToArray();

        await Task.WhenAll(cancelTasks.Cast<Task>().Concat(liveTasks).Append(sweepTask));

        foreach (var c in cancelTasks) (await c).Ok.Should().BeTrue("every wide tree cancel must succeed without deadlock");
        foreach (var l in liveTasks) (await l).Ok.Should().BeTrue("live single-instance requests must never starve");
        (await sweepTask).Should().Be(6, "all 6 overdue retry timers must fire alongside wide trees and live requests");
        sharedLocks.PeakHeldConnections.Should().BeLessOrEqualTo(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize,
            "total concurrent locks must never exceed the configured pool size");
        sharedLocks.LockAdmission.Used.Should().Be(0, "all admission slots must be released after completion");
    }

    private sealed class CaptureLogger<T>(ConcurrentBag<(LogLevel Level, string Message)> entries) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class SharedInMemoryDistributedLockProvider : IDistributedLockProvider, ILockPoolAdmissionProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim? _poolCap;
        private int _currentHeld;
        private int _peakHeld;

        public SharedInMemoryDistributedLockProvider(int? maxPoolSize = null)
        {
            var effectiveSize = maxPoolSize ?? PostgresAdvisoryDistributedLockProvider.DefaultMaxLockPoolSize;
            if (maxPoolSize is > 0)
                _poolCap = new SemaphoreSlim(maxPoolSize.Value, maxPoolSize.Value);
            LockAdmission = new LockPoolAdmission(Math.Max(
                PostgresAdvisoryDistributedLockProvider.MaxTreeLocks,
                effectiveSize - 7));
        }

        public LockPoolAdmission LockAdmission { get; }
        public int PeakHeldConnections => Volatile.Read(ref _peakHeld);

        private void RecordAcquire()
        {
            var cur = Interlocked.Increment(ref _currentHeld);
            int prev;
            while (cur > (prev = Volatile.Read(ref _peakHeld)))
                Interlocked.CompareExchange(ref _peakHeld, cur, prev);
        }

        private void RecordRelease() => Interlocked.Decrement(ref _currentHeld);

        public IDistributedLock CreateLock(string name)
            => new SharedLock(_gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), name, _poolCap, RecordAcquire, RecordRelease);

        private sealed class SharedLock(
            SemaphoreSlim gate, string name, SemaphoreSlim? poolCap, Action onAcquire, Action onRelease) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                var wait = timeout ?? Timeout.InfiniteTimeSpan;
                if (poolCap is not null && !poolCap.Wait(wait, ct))
                    throw new TimeoutException($"Lock pool exhausted waiting for {name}.");
                if (!gate.Wait(wait, ct))
                {
                    poolCap?.Release();
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                }
                onAcquire();
                return new Handle(gate, poolCap, onRelease);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                var wait = timeout ?? Timeout.InfiniteTimeSpan;
                if (poolCap is not null && !await poolCap.WaitAsync(wait, ct).ConfigureAwait(false))
                    throw new TimeoutException($"Lock pool exhausted waiting for {name}.");
                if (!await gate.WaitAsync(wait, ct).ConfigureAwait(false))
                {
                    poolCap?.Release();
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                }
                onAcquire();
                return new Handle(gate, poolCap, onRelease);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
            {
                if (poolCap is not null && !poolCap.Wait(timeout, ct)) return null;
                if (!gate.Wait(timeout, ct))
                {
                    poolCap?.Release();
                    return null;
                }
                onAcquire();
                return new Handle(gate, poolCap, onRelease);
            }

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                if (poolCap is not null && !await poolCap.WaitAsync(timeout, ct).ConfigureAwait(false)) return null;
                if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
                {
                    poolCap?.Release();
                    return null;
                }
                onAcquire();
                return new Handle(gate, poolCap, onRelease);
            }

            private sealed class Handle(SemaphoreSlim gate, SemaphoreSlim? poolCap, Action onRelease) : IDistributedSynchronizationHandle
            {
                private int _released;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        onRelease();
                        gate.Release();
                        poolCap?.Release();
                    }
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }
}
