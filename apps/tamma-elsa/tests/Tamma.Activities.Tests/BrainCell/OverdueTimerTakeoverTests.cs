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
    public async Task Valid_timer_behind_more_than_four_batches_of_skipped_and_damaged_rows_is_taken_over()
    {
        var flow = RetryFlow("sample-moving-cursor", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 2,
            claimFence: fence,
            extraFlows: [flow]);

        string validId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
            extraFlows: [flow]))
        {
            var start = (await Bridge(cellA, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-behind-skipped", Caller = Caller, WorkflowId = "sample-moving-cursor",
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

        // Insert >4 full scan pages (36 rows; scanPageSize = maxPerSweep * 4 = 8) of always-skipped & damaged rows
        // sorting lexicographically BEFORE the valid timer.
        for (var i = 0; i < 36; i++)
        {
            var prefixId = $"000-skip-{i:D2}";
            var payload = i % 3 == 0
                ? (object)"not-a-delay-payload" // damaged / non-DelayPayload row
                : new DelayPayload(DateTimeOffset.UtcNow.AddMinutes(-10)); // overdue, pointing at unknown/wrong-pool instance
            disk.Bookmarks.Add(new StoredBookmark
            {
                Id = prefixId,
                Name = "Elsa.Delay",
                Hash = $"hash-{prefixId}",
                WorkflowInstanceId = $"inst-skip-{i:D2}",
                ActivityInstanceId = "act-1",
                Payload = payload,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-11),
            }, b => b.Id);
        }

        await Task.Delay(1200);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();

        var armed = 0;
        for (var round = 0; round < 10 && armed == 0; round++)
            armed += await sweepB.SweepOnceAsync(default);

        armed.Should().Be(1, "moving cursor must advance past >4 batches of always-skipped/damaged rows and reach the valid timer");

        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == validId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "valid timer behind skipped batches to fire", TimeSpan.FromSeconds(5));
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
    public async Task Peer_finishes_pending_stored_claims_at_step_no_deadline_question_and_child_without_client_call()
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
    public async Task Stored_answer_racing_overdue_expiry_wins_once_with_clean_final_state()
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
                    Title = "Stored answer vs expiry", Summary = string.Empty,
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

            // Accept user's "approve" into the durable claim, then interrupt before saving state.
            await InterruptAfterClaimAsync(cellA, b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-answer-vs-expiry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waiting.BookmarkToken, WaitId = wait.WaitId,
                Choice = "approve", AnsweredBy = AnsweredBy.User,
            }, default));

            await StopCellAsync(cellA);
        }

        // Wait past the 1 s deadline so expiry is overdue at the same moment the stored answer is pending.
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

        // The stored answer MUST win once (never expire!), claim cleared, no Elsa.Delay bookmark left.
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
    public async Task Damaged_instance_state_does_not_stall_missing_delay_cursor_or_other_phases()
    {
        var flow = RetryFlow("sample-damaged-row", pauseSeconds: 1);
        var disk = new OverdueWaitRestartTests.Stores();
        var sharedLocks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();

        await using var cellB = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-b",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMilliseconds(50),
            batchSize: 2,
            claimFence: fence,
            extraFlows: [flow]);

        string validId;
        await using (var cellA = await StartCellAsync(
            disk, sharedLocks, cellId: "cell-a",
            sweepInterval: TimeSpan.FromMinutes(30),
            overdueGrace: TimeSpan.FromMinutes(30),
            claimFence: fence,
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

        // Remove the valid run's Elsa.Delay row AND put a suspended row with a default/null-properties WorkflowState ahead of it.
        var delayRow = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == validId && b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayRow.Id);

        disk.Instances.Add(new WorkflowInstance
        {
            Id = "000-default-state-row",
            DefinitionId = "sample-damaged-row",
            DefinitionVersionId = "v1",
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Suspended,
            WorkflowState = null!,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        }, i => i.Id);

        await Task.Delay(1200);
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        var handled = 0;
        for (var i = 0; i < 6 && handled == 0; i++)
            handled += await sweepB.SweepOnceAsync(default);

        handled.Should().BeGreaterThanOrEqualTo(1, "a damaged instance row must not block the cursor from reaching valid rows behind it");
        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == validId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "valid missing-delay run behind damaged instance to fire", TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Hosted_services_do_not_repair_before_ready_and_sweep_runs_first_pass_on_ready()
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

        // Remove the Elsa.Delay row so only repair/sweep can restore it.
        var delayRow = disk.Bookmarks.List().Single(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay");
        disk.Bookmarks.Delete(delayRow.Id);
        await Task.Delay(1200);

        // Start cell B with BOTH BrainCellParkedRunService and BrainCellOverdueTimerService (long 30m interval),
        // NOT ready yet: neither service may restore the delay row before readiness!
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
            "no hosted service may restore timers before the cell is ready");

        // Now seed flows and mark ready -> BrainCellOverdueTimerService runs its first pass right away
        // (without waiting for the 30-minute SweepInterval!).
        await SampleFlowCell.SeedAsync(cellB, SampleFlowCell.Flows.Concat([flow]).ToArray());
        cellB.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            var inst = disk.Instances.List().Single(i => i.Id == instanceId);
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties.GetValueOrDefault(DesktopStepMailbox.DirectiveProperty));
            return Task.FromResult(dir?.Kind == DesktopDirectiveKinds.Execute);
        }, "first sweep pass right after readiness to restore and fire timer without waiting SweepInterval", TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Deferred_pending_answer_blocks_deadline_arming_and_expiry()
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
                    Title = "Deferred answer", Summary = string.Empty,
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

        // Neither the sweep, /continue, nor direct timer execution may restore, arm, or expire the deadline while the accepted answer is deferred.
        var sweepB = cellB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "deferred pending answer must block timer arming");
        using (var scope = cellB.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            (await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = delayBmId }))
                .Should().ThrowAsync<BrainRunDeferredException>())
                .Which.Kind.Should().Be(BrainRunDeferKind.Deferred);
        }
        // Removing the Elsa.Delay row and calling sweep or /continue must NOT restore it while deferred.
        disk.Bookmarks.Delete(delayBmId);
        (await sweepB.SweepOnceAsync(default)).Should().Be(0, "deferred pending answer must block missing-delay restore");
        await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-deferred-ans", Caller = Caller, ElsaInstanceId = instanceId,
        }, default));
        disk.Bookmarks.List().Should().NotContain(b => b.WorkflowInstanceId == instanceId && b.Name == "Elsa.Delay",
            "deferred pending answer must block restoring the deadline via sweep or /continue");
        await Task.Delay(300);

        var after = disk.Instances.List().Single(i => i.Id == instanceId);
        after.Status.Should().Be(WorkflowStatus.Running, "deferred accepted answer must block deadline expiry");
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
    public async Task Parent_expiry_with_child_deferred_stored_approval_stops_without_closing_anything()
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

        // Make the child's stored approval un-settleable (deferred): bookmark missing while input is still stored.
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
        respExp.Ok.Should().BeFalse("parent expiry must stop when a child has a deferred stored approval");
        respExp.StatusCode.Should().Be(503);
        respExp.Error.Should().Be("instance_unavailable");

        // Path 2: background parked-run expiry must also return false and close NOTHING.
        var expired = await Bridge(cell, b => ((ElsaBrainCellBridgeService)b).ExpireParkedRunAsync(
            start.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default));
        expired.Should().BeFalse("parked parent expiry must stop when a child has a deferred stored approval");

        disk.Instances.List().Single(i => i.Id == start.ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);
        disk.Instances.List().Single(i => i.Id == childId).Status.Should().Be(WorkflowStatus.Running);
        fence.HasStoredInput(childId).Should().BeTrue("deferred stored approval must remain intact");
    }

    [Test]
    public async Task Older_Elsa_ResumeWorkflowAsync_and_ExecuteWorkflowAsync_settle_stored_receipt_without_double_locking()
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

        // Case 1: ResumeWorkflowAsync settles stored receipt without double locking.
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
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeFalse("ResumeWorkflowAsync must settle stored receipt");
        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == s1.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two");

        // Case 2: ExecuteWorkflowAsync(ResumableWorkflowMatch) settles stored receipt without double locking.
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
        fence.HasStoredInput(s2.ElsaInstanceId).Should().BeFalse("ExecuteWorkflowAsync must settle stored receipt");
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
        cont.Ok.Should().BeFalse("Continue with a deferred stored receipt must not return the old step");
        cont.StatusCode.Should().Be(503);
        cont.Error.Should().Be("instance_unavailable");

        var replay = await Bridge(cell, b => b.StartAsync(startReq, default));
        replay.Ok.Should().BeFalse("Start replay with a deferred stored receipt must not return the old step");
        replay.StatusCode.Should().Be(503);
        replay.Error.Should().Be("instance_unavailable");

        fence.HasStoredInput(s.ElsaInstanceId).Should().BeTrue("deferred stored receipt must never be cleared");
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
    public async Task Cancel_and_retention_settle_stored_receipt_first_and_abort_when_deferred()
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

        // 1. Cancel with a settleable stored receipt settles it first so the done action appears in DoneActions.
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
            "stored receipt must be settled before cancel records DoneActions");

        // 2. Cancel with a DEFERRED stored receipt returns 503 and leaves the run running.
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

        // 3. Retention with a DEFERRED stored receipt deletes NOTHING even when the run is past retention cutoffs.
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
            "retention must never delete a run whose stored receipt is deferred");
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
            flowState: sp.GetService<BrainFlowStoreState>()), elsaRuntime.Lifetime));
        builder.Services.DecorateBookmarkResumerForBrainCell();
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
        await InterruptAfterClaimAsync(host.Services, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-bq-1", Caller = Caller, ElsaInstanceId = sDeferred.ElsaInstanceId,
            BookmarkToken = sDeferred.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        var defInst = disk.Instances.List().Single(i => i.Id == sDeferred.ElsaInstanceId);
        defInst.WorkflowState.Bookmarks.Clear();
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
            await queue.EnqueueAsync(new NewBookmarkQueueItem
            {
                WorkflowInstanceId = sDeferred.ElsaInstanceId,
                BookmarkId = "bm-deferred",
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

        DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == sValid.ElsaInstanceId)
            .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_two",
            "a deferred item in the bookmark queue must not block the item behind it");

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
            Id = "000-unreadable-backfill", DefinitionId = "sample-backfill", DefinitionVersionId = "v1",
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

    // ── multi-cell test harness ─────────────────────────────────────────

    private static readonly ConditionalWeakTable<OverdueWaitRestartTests.Stores, InMemoryRunClaimFence> DefaultFences = new();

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
        params BrainFlowFile[] extraFlows)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(sharedLocks);
        services.AddSingleton<IRunClaimFence>(claimFence ?? DefaultFences.GetValue(disk, _ => new InMemoryRunClaimFence()));
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
                OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk)));
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => sharedLocks);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleFireScheduler();

        var options = new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = cellId,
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
            flowState: sp.GetService<BrainFlowStoreState>()), elsaRuntime.Lifetime));
        services.DecorateBookmarkResumerForBrainCell();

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
    private sealed class SharedInMemoryDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public IDistributedLock CreateLock(string name) => new SharedLock(_gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), name);

        private sealed class SharedLock(SemaphoreSlim gate, string name) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                if (!gate.Wait(timeout ?? Timeout.InfiniteTimeSpan, ct))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                return new Handle(gate);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                if (!await gate.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                return new Handle(gate);
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => gate.Wait(timeout, ct) ? new Handle(gate) : null;

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await gate.WaitAsync(timeout, ct).ConfigureAwait(false) ? new Handle(gate) : null;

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
