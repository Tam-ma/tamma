using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Multi-cell tests for finishing a start that was interrupted and recording starts durably:
/// interruption between every state change, cleanup then repeat, lost database connection,
/// concurrent identical starts, healthy slow starts, runs that moved on or ended (including
/// accepted stored receipts for a push step), first directives that are a step / question /
/// called flow, missing capability preservation, another seat / tenant / pool isolation,
/// flow-availability changes after admission, seat erasure, and called child runs.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class InterruptedStartTests
{
    private const string Hash1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string Hash2 = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string DeviceTag1 = "devtag-aaa111";
    private const string DeviceTag2 = "devtag-bbb222";

    private static readonly InternalCaller CallerA = new()
    {
        TenantId = "tenant-start-a", SeatId = "seat-start-a", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static readonly InternalCaller CallerOtherSeat = new()
    {
        TenantId = "tenant-start-a", SeatId = "seat-start-other", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static readonly InternalCaller CallerOtherTenant = new()
    {
        TenantId = "tenant-start-b", SeatId = "seat-start-b", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread) => new()
    {
        DeviceId = "dev-start", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static InternalCellStartRequest StartReq(
        string runId,
        InternalCaller? caller = null,
        string workflowId = DesktopCyclePolicy.RootWorkflowId,
        string? startHash = Hash1,
        string? startDevice = DeviceTag1,
        List<string>? capabilities = null,
        List<string>? labels = null,
        string? trigger = null,
        bool? onlyExisting = null) => new()
    {
        RunId = runId,
        Caller = caller ?? CallerA,
        WorkflowId = workflowId,
        Issue = new IssueContext
        {
            Title = "Finish interrupted start",
            Summary = "Check start durability.",
            Labels = labels ?? ["tamma:chore"],
            Language = "csharp",
        },
        ProtocolVersion = "v2",
        RunContext = Context($"th-{runId}"),
        Capabilities = capabilities,
        StartHash = startHash,
        StartDevice = startDevice,
        Trigger = trigger,
        OnlyExisting = onlyExisting,
    };

    private static BrainFlowFile SimpleCatalogFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "inspect", "title": "Inspect", "role": "architect", "kind": "work",
          "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile TwoStepCatalogFlow(string id) => SampleSubFlows.File(id, """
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

    private static BrainFlowFile PushFirstCatalogFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "push", "title": "Push", "role": "developer", "kind": "work",
          "allowed_tools": ["git_write"], "max_retries": 0,
          "routes": { "pass": {"goto": "verify"}, "failed": "escalate" }
        },
        { "stage_id": "verify", "title": "Verify", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile QuestionFirstCatalogFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "confirm", "title": "Confirm", "role": "architect", "kind": "gate",
          "human_approval_action": "sample.confirm"
        },
        { "stage_id": "work", "title": "Work", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile SubFlowChild(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "look", "title": "Look", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: SampleSubFlows.NoInputs);

    private static BrainFlowFile SubFlowFirstParent(string parentId, string childId) => SampleSubFlows.File(parentId, $$"""
    {
      "stages": [
        { "stage_id": "call_child", "title": "Call child", "role": "architect", "kind": "work",
          "sub_flow": { "workflow_id": "{{childId}}", "version": "1.0.0", "inputs": {} },
          "routes": { "completed": {"goto": "after"}, "escalated": "escalate", "halted": "halt" }
        },
        { "stage_id": "after", "title": "After", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    // ── 1. Interruption at every state transition ───────────────────────

    [Test]
    public async Task Interrupted_before_creating_record_then_retried_on_other_cell_creates_one_run()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var hooksA = new StoreHooks { BeforeSave = (_, _) => throw new SimulatedCellKillException("killed before save") };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(StartReq("run-before-save"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        // Record is in state 'creating' with no instance row yet.
        var rec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-before-save", default);
        rec.Should().NotBeNull();
        rec!.State.Should().Be(StartLedgerState.Creating);
        disk.Instances.List().Should().BeEmpty();

        // Peer finishes the interrupted start: moves creating -> created, so repeated = false.
        var retry = await Bridge(cellB, b => b.StartAsync(StartReq("run-before-save"), default));
        retry.Ok.Should().BeTrue($"{retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        retry.Value.Repeated.Should().BeFalse("this call moved creating -> created");
        retry.Value.StartDevice.Should().Be(DeviceTag1);
        disk.Instances.List().Where(i => i.CorrelationId == "run-before-save").Should().ContainSingle();

        // A further repeat sees already-created: repeated = true, same instance.
        var repeat2 = await Bridge(cellB, b => b.StartAsync(StartReq("run-before-save"), default));
        repeat2.Ok.Should().BeTrue();
        repeat2.Value!.Repeated.Should().BeTrue();
        repeat2.Value.StartDevice.Should().Be(DeviceTag1);
        repeat2.Value.ElsaInstanceId.Should().Be(retry.Value.ElsaInstanceId);
    }

    [Test]
    public async Task Interrupted_after_instance_saved_before_created_state_then_retried_on_other_cell_finishes_once()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var hooksA = new StoreHooks
        {
            AfterSave = (_, _) => throw new SimulatedCellKillException("killed after instance saved, before ledger marked created"),
        };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(StartReq("run-between-inst-and-created"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-between-inst-and-created", default))!
            .State.Should().Be(StartLedgerState.Creating);
        var saved = disk.Instances.List().Single(i => i.CorrelationId == "run-between-inst-and-created");

        var retry = await Bridge(cellB, b => b.StartAsync(StartReq("run-between-inst-and-created"), default));
        retry.Ok.Should().BeTrue($"{retry.StatusCode} {retry.Error}");
        retry.Value!.ElsaInstanceId.Should().Be(saved.Id);
        retry.Value.Repeated.Should().BeFalse("this call moved creating -> created");
        retry.Value.StartDevice.Should().Be(DeviceTag1);
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-between-inst-and-created", default))!
            .State.Should().Be(StartLedgerState.Created);
        disk.Instances.List().Where(i => i.CorrelationId == "run-between-inst-and-created").Should().ContainSingle();
    }

    [Test]
    public async Task Half_made_instance_without_directive_is_replaced_under_same_id_on_other_cell()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var hooksA = new StoreHooks
        {
            AfterSave = (_, _) => throw new SimulatedCellKillException("killed before created"),
        };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(StartReq("run-half-row"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        // Strip DirectiveProperty and Bookmarks to represent a saved row with no first directive.
        var inst = disk.Instances.List().Single(i => i.CorrelationId == "run-half-row");
        inst.WorkflowState.Properties.Remove(DesktopStepMailbox.DirectiveProperty);
        inst.WorkflowState.Bookmarks.Clear();
        inst.SubStatus = WorkflowSubStatus.Pending;
        using (var scope = cellB.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(inst);
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().DeleteAsync(new BookmarkFilter { WorkflowInstanceId = inst.Id });
        }

        // Reported as unreadable (never silently hidden) in /active and visible in /open,
        // and untargeted restart does not fault it.
        var active = (await Bridge(cellB, b => b.ActiveAsync(new InternalCellActiveRequest { Caller = CallerA }, default))).Value!;
        (active.More || active.Runs.Any(r => r.RunId == "run-half-row" && r.DecisionUnreadable == true && r.Decision is null))
            .Should().BeTrue("a run without a readable directive must be reported unreadable, never hidden silently");
        (await Bridge(cellB, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = CallerA }, default))).Value!.Runs
            .Should().Contain(r => r.RunId == "run-half-row");
        using (var scope = cellB.CreateScope())
        {
            var cl = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(inst.Id);
            await cl.RunInstanceAsync(new RunWorkflowInstanceRequest());
        }
        disk.Instances.List().Single(i => i.Id == inst.Id).Status.Should().Be(WorkflowStatus.Running);

        // Retry on peer replaces it cleanly under the same id and transitions creating -> created.
        var retry = await Bridge(cellB, b => b.StartAsync(StartReq("run-half-row"), default));
        retry.Ok.Should().BeTrue($"{retry.StatusCode} {retry.Error}");
        retry.Value!.ElsaInstanceId.Should().Be(inst.Id);
        retry.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        retry.Value.Repeated.Should().BeFalse();
        disk.Instances.List().Where(i => i.CorrelationId == "run-half-row").Should().ContainSingle();
    }

    [Test]
    public async Task Interrupted_after_created_state_before_answer_then_cleaned_up_answers_instance_finished()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var killAfterCreated = true;
        ledger.AfterCreated = _ =>
        {
            if (killAfterCreated)
            {
                killAfterCreated = false;
                throw new SimulatedCellKillException("killed after created, before HTTP answer");
            }
        };

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(StartReq("run-cleanup-then-retry"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        var rec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-cleanup-then-retry", default);
        rec!.State.Should().Be(StartLedgerState.Created);

        // Simulate cleanup / retention deleting the workflow instance (even if ledger is still 'created' or already 'ended').
        using (var scope = cellB.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>()
                .BulkDeleteAsync(new WorkflowInstanceFilter { Id = rec.InstanceId });
        }
        disk.Instances.List().Where(i => i.CorrelationId == "run-cleanup-then-retry").Should().BeEmpty();

        // Same START again must answer 409 instance_finished and MUST NOT create a new run.
        var late = await Bridge(cellB, b => b.StartAsync(StartReq("run-cleanup-then-retry"), default));
        (late.StatusCode, late.Error).Should().Be((409, "instance_finished"));
        disk.Instances.List().Where(i => i.CorrelationId == "run-cleanup-then-retry").Should().BeEmpty();
    }

    // ── 2. Lost database connection & concurrent identical starts ────────

    [Test]
    public async Task Lost_lock_connection_during_creation_and_two_cells_starting_at_once_leave_one_run()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        // Part A: lost lock connection after 'creating' written
        var atCreating = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooksA = new StoreHooks
        {
            BeforeSave = (_, ct) =>
            {
                atCreating.TrySetResult(true);
                releaseA.Task.Wait(ct);
            },
        };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        var startA = Task.Run(() => Bridge(cellA, b => b.StartAsync(StartReq("run-lost-db"), default)));
        await atCreating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        locks.SimulateConnectionLossOnCurrentHolders();
        releaseA.TrySetResult(true);

        var resB = await Bridge(cellB, b => b.StartAsync(StartReq("run-lost-db"), default));
        resB.Ok.Should().BeTrue($"{resB.StatusCode} {resB.Error}");
        resB.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        try { await startA.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        disk.Instances.List().Where(i => i.CorrelationId == "run-lost-db").Should().ContainSingle();

        // Part B: two cells receive the exact same START at the exact same moment.
        await using var cellC = await StartCellAsync(disk, locks, fence, ledger, "cell-c");
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () => { await gate.Task; return await Bridge(cellB, b => b.StartAsync(StartReq("run-race-2"), default)); });
        var t2 = Task.Run(async () => { await gate.Task; return await Bridge(cellC, b => b.StartAsync(StartReq("run-race-2"), default)); });
        gate.TrySetResult(true);
        var pair = await Task.WhenAll(t1, t2);
        pair[0].Ok.Should().BeTrue();
        pair[1].Ok.Should().BeTrue();
        pair[0].Value!.ElsaInstanceId.Should().Be(pair[1].Value!.ElsaInstanceId);
        // Exactly one winner moved creating -> created (repeated: false); the other gets repeated: true.
        pair.Select(r => r.Value!.Repeated).Should().BeEquivalentTo(new bool?[] { false, true });
        disk.Instances.List().Where(i => i.CorrelationId == "run-race-2").Should().ContainSingle();
    }

    // ── 3. Healthy slow start is never replaced ─────────────────────────

    [Test]
    public async Task Healthy_slow_start_is_waited_on_under_lock_and_never_replaced()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var enteredSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteCount = 0;

        var hooksA = new StoreHooks
        {
            BeforeSave = (_, _) =>
            {
                enteredSave.TrySetResult(true);
                releaseSlowA.Task.Wait(TimeSpan.FromSeconds(5));
            },
        };
        var hooksB = new StoreHooks { BeforeDelete = () => Interlocked.Increment(ref deleteCount) };

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", hooks: hooksB);

        var taskA = Task.Run(() => Bridge(cellA, b => b.StartAsync(StartReq("run-slow"), default)));
        await enteredSave.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taskB = Task.Run(() => Bridge(cellB, b => b.StartAsync(StartReq("run-slow"), default)));
        await Task.Delay(200);
        taskB.IsCompleted.Should().BeFalse("cell B must wait under the lock while cell A is still creating");

        releaseSlowA.TrySetResult(true);
        var resA = await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        var resB = await taskB.WaitAsync(TimeSpan.FromSeconds(5));

        resA.Ok.Should().BeTrue();
        resB.Ok.Should().BeTrue();
        resA.Value!.Repeated.Should().BeFalse();
        resB.Value!.Repeated.Should().BeTrue();
        resB.Value.ElsaInstanceId.Should().Be(resA.Value.ElsaInstanceId);
        Volatile.Read(ref deleteCount).Should().Be(0);
    }

    // ── 4. Different hash, moved on, HTTP 409 JSON wire shape ───────────

    [Test]
    public async Task Different_hash_returns_mismatch_and_moved_on_returns_run_already_advanced_with_wire_fields()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = TwoStepCatalogFlow("sample-two-step");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);

        var first = (await Bridge(cell, b => b.StartAsync(StartReq("run-adv", workflowId: "sample-two-step"), default))).Value!;
        first.Repeated.Should().BeFalse();
        first.StartDevice.Should().Be(DeviceTag1);

        // Rule 2: different start_hash -> 409 start_request_mismatch
        var mismatch = await Bridge(cell, b => b.StartAsync(StartReq("run-adv", workflowId: "sample-two-step", startHash: Hash2), default));
        (mismatch.StatusCode, mismatch.Error).Should().Be((409, "start_request_mismatch"));

        // Advance from step_one to step_two
        var step2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-adv", Caller = CallerA, ElsaInstanceId = first.ElsaInstanceId,
            BookmarkToken = first.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        }, default))).Value!;
        ((InternalCellDecision.Execute)step2.Decision).Step.StageId.Should().Be("step_two");

        // Rule 6 via HTTP endpoint: 409 {"error":"run_already_advanced","repeated":true,"start_device":"devtag-aaa111"}
        var (status, json) = await HttpStartAsync(cell, StartReq("run-adv", workflowId: "sample-two-step", startDevice: DeviceTag2));
        status.Should().Be(409);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("error").GetString().Should().Be("run_already_advanced");
        doc.RootElement.GetProperty("repeated").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag1, "must return the record's original start_device");
    }

    // ── 5. Accepted stored receipt before save (step & push) + legacy ───

    [Test]
    public async Task Accepted_first_step_receipt_killed_before_save_answers_run_already_advanced_on_peer_and_current_step_without_hash()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var twoStep = TwoStepCatalogFlow("sample-claim-step");
        var pushFlow = PushFirstCatalogFlow("sample-claim-push");

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [twoStep, pushFlow]);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [twoStep, pushFlow]);

        // Case 1: regular first step reported and accepted, killed before state saved -> peer answers run_already_advanced
        var s1 = (await Bridge(cellA, b => b.StartAsync(StartReq("run-claim-1", workflowId: "sample-claim-step"), default))).Value!;
        await KillAfterBookmarkClaimAsync(cellA, new InternalCellNextStepRequest
        {
            RunId = "run-claim-1", Caller = CallerA, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        });

        var afterKill = await Bridge(cellB, b => b.StartAsync(StartReq("run-claim-1", workflowId: "sample-claim-step"), default));
        (afterKill.StatusCode, afterKill.Error, afterKill.Repeated, afterKill.StartDevice)
            .Should().Be((409, "run_already_advanced", true, DeviceTag1));

        // Case 2: push as the first step reported and accepted, killed before state saved -> peer answers run_already_advanced, never push again
        var p1 = (await Bridge(cellA, b => b.StartAsync(StartReq("run-claim-push", workflowId: "sample-claim-push"), default))).Value!;
        ((InternalCellDecision.Execute)p1.Decision).Step.StageId.Should().Be("push");
        await KillAfterBookmarkClaimAsync(cellA, new InternalCellNextStepRequest
        {
            RunId = "run-claim-push", Caller = CallerA, ElsaInstanceId = p1.ElsaInstanceId,
            BookmarkToken = p1.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
        });

        var afterPushKill = await Bridge(cellB, b => b.StartAsync(StartReq("run-claim-push", workflowId: "sample-claim-push"), default));
        (afterPushKill.StatusCode, afterPushKill.Error, afterPushKill.Repeated, afterPushKill.StartDevice)
            .Should().Be((409, "run_already_advanced", true, DeviceTag1));

        // Case 3: without start_hash (legacy gateway): gets the run's CURRENT step (step_two), never the finished step_one
        var l1 = (await Bridge(cellA, b => b.StartAsync(StartReq("run-claim-legacy", workflowId: "sample-claim-step", startHash: null, startDevice: null), default))).Value!;
        await KillAfterBookmarkClaimAsync(cellA, new InternalCellNextStepRequest
        {
            RunId = "run-claim-legacy", Caller = CallerA, ElsaInstanceId = l1.ElsaInstanceId,
            BookmarkToken = l1.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        });

        var legacyRetry = await Bridge(cellB, b => b.StartAsync(StartReq("run-claim-legacy", workflowId: "sample-claim-step", startHash: null, startDevice: null), default));
        legacyRetry.Ok.Should().BeTrue($"{legacyRetry.StatusCode} {legacyRetry.Error}");
        ((InternalCellDecision.Execute)legacyRetry.Value!.Decision).Step.StageId.Should().Be("step_two",
            "legacy gateway replay must finish the stored claim and answer with the current step, never the finished step");

        // Case 4: a stored claim that cannot be finished answers a retryable 503 error, never the old step
        var failHooks = new StoreHooks { BeforeSave = (_, _) => throw new IOException("db unavailable during claim finish") };
        await using var cellC = await StartCellAsync(disk, locks, fence, ledger, "cell-c", hooks: failHooks, extraFlows: [twoStep]);
        var sFail = (await Bridge(cellA, b => b.StartAsync(StartReq("run-claim-fail", workflowId: "sample-claim-step"), default))).Value!;
        await KillAfterBookmarkClaimAsync(cellA, new InternalCellNextStepRequest
        {
            RunId = "run-claim-fail", Caller = CallerA, ElsaInstanceId = sFail.ElsaInstanceId,
            BookmarkToken = sFail.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        });
        var unfinishable = await Bridge(cellC, b => b.StartAsync(StartReq("run-claim-fail", workflowId: "sample-claim-step"), default));
        (unfinishable.StatusCode, unfinishable.Error).Should().Be((503, "instance_unavailable"),
            "a stored claim that cannot be finished must return a retryable error, never the old step");
    }

    // ── 6. First directive is a question for a person or a called flow ──

    [Test]
    public async Task First_directive_question_and_called_flow_replay_with_repeated_until_moved_on()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var qFlow = QuestionFirstCatalogFlow("sample-ask-first");
        var childFlow = SubFlowChild("sample-sf-child");
        var parentFlow = SubFlowFirstParent("sample-sf-first", "sample-sf-child");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [qFlow, childFlow]);
        await SeedDirectFlowAsync(cell, parentFlow);

        // (a) Question for a person as first directive
        var qStart = (await Bridge(cell, b => b.StartAsync(StartReq("run-q-first", workflowId: "sample-ask-first"), default))).Value!;
        var wait = qStart.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject;
        qStart.Repeated.Should().BeFalse();

        var qReplay = (await Bridge(cell, b => b.StartAsync(StartReq("run-q-first", workflowId: "sample-ask-first"), default))).Value!;
        qReplay.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        qReplay.Repeated.Should().BeTrue();
        qReplay.StartDevice.Should().Be(DeviceTag1);

        // Answer the question -> moved on -> 409 run_already_advanced
        (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-q-first", Caller = CallerA, ElsaInstanceId = qStart.ElsaInstanceId,
            BookmarkToken = qStart.BookmarkToken, WaitId = wait.Wait.WaitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User,
        }, default))).Ok.Should().BeTrue();
        var qAfter = await Bridge(cell, b => b.StartAsync(StartReq("run-q-first", workflowId: "sample-ask-first"), default));
        (qAfter.StatusCode, qAfter.Error, qAfter.Repeated, qAfter.StartDevice)
            .Should().Be((409, "run_already_advanced", true, DeviceTag1));

        // (b) Called flow (sub_flow) as first directive
        var sfRes = await Bridge(cell, b => b.StartAsync(StartReq("run-sf-first", workflowId: "sample-sf-first"), default));
        sfRes.Ok.Should().BeTrue($"{sfRes.StatusCode} {sfRes.Error}");
        var sfStart = sfRes.Value!;
        var spawned = sfStart.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
        sfStart.Repeated.Should().BeFalse();

        var sfReplay = (await Bridge(cell, b => b.StartAsync(StartReq("run-sf-first", workflowId: "sample-sf-first"), default))).Value!;
        sfReplay.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
        sfReplay.Repeated.Should().BeTrue();
        sfReplay.StartDevice.Should().Be(DeviceTag1);

        // Advance the child -> run has moved on -> 409 run_already_advanced
        var ch = spawned.Body.Children.Single();
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-sf-first", Caller = CallerA, ElsaInstanceId = ch.ElsaInstanceId,
            BookmarkToken = ch.BookmarkToken, StepSeq = 1, StageId = ch.Step.StageId,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        }, default))).Ok.Should().BeTrue();

        var sfAfter = await Bridge(cell, b => b.StartAsync(StartReq("run-sf-first", workflowId: "sample-sf-first"), default));
        (sfAfter.StatusCode, sfAfter.Error, sfAfter.Repeated, sfAfter.StartDevice)
            .Should().Be((409, "run_already_advanced", true, DeviceTag1));
    }

    // ── 6b. only_existing: true ─────────────────────────────────────────

    [Test]
    public async Task Only_existing_answers_known_starts_finishes_creating_and_rejects_unknown_with_404()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var twoStep = TwoStepCatalogFlow("sample-only-existing");

        var hooksA = new StoreHooks();
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA, extraFlows: [twoStep]);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [twoStep]);

        // (1) Unknown start with only_existing: true -> 404 {"error":"unknown_start"}, writes nothing.
        var (status404, body404) = await HttpStartAsync(
            cellB, StartReq("run-oe-unknown", workflowId: "sample-only-existing", onlyExisting: true));
        status404.Should().Be(404);
        using (var doc = JsonDocument.Parse(body404))
            doc.RootElement.GetProperty("error").GetString().Should().Be("unknown_start");
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-oe-unknown", default)).Should().BeNull();
        disk.Instances.List().Should().BeEmpty();

        // (2) Known start at its first directive -> same 200 answer as without only_existing.
        var started = (await Bridge(cellA, b => b.StartAsync(
            StartReq("run-oe-known", workflowId: "sample-only-existing"), default))).Value!;
        started.Repeated.Should().BeFalse();

        var replayWithout = (await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", workflowId: "sample-only-existing"), default))).Value!;
        var replayWith = (await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", workflowId: "sample-only-existing", onlyExisting: true), default))).Value!;
        replayWith.ElsaInstanceId.Should().Be(replayWithout.ElsaInstanceId);
        replayWith.BookmarkToken.Should().Be(replayWithout.BookmarkToken);
        replayWith.Repeated.Should().BeTrue();
        replayWith.StartDevice.Should().Be(DeviceTag1);

        // (3) Other seat of same tenant -> 409 run_id_conflict (same code as without it).
        var otherSeat = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", caller: CallerOtherSeat, workflowId: "sample-only-existing", onlyExisting: true), default));
        (otherSeat.StatusCode, otherSeat.Error).Should().Be((409, "run_id_conflict"));

        // (3b) Other tenant -> unknown start -> 404 unknown_start, writes nothing.
        var otherTenant = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", caller: CallerOtherTenant, workflowId: "sample-only-existing", onlyExisting: true), default));
        (otherTenant.StatusCode, otherTenant.Error).Should().Be((404, "unknown_start"));
        (await ledger.FindAsync("desktop", CallerOtherTenant.TenantId, "run-oe-known", default)).Should().BeNull();

        // (4) Moved on -> 409 run_already_advanced with repeated: true & start_device.
        (await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-oe-known", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        }, default))).Ok.Should().BeTrue();
        var movedOn = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", workflowId: "sample-only-existing", onlyExisting: true), default));
        (movedOn.StatusCode, movedOn.Error, movedOn.Repeated, movedOn.StartDevice)
            .Should().Be((409, "run_already_advanced", true, DeviceTag1));

        // (5) Ended -> 409 instance_finished.
        (await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-oe-known", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
        }, default))).Ok.Should().BeTrue();
        var ended = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-known", workflowId: "sample-only-existing", onlyExisting: true), default));
        (ended.StatusCode, ended.Error).Should().Be((409, "instance_finished"));

        // (6) 'creating' without a usable run -> finished under the same id even with only_existing: true.
        hooksA.BeforeSave = (_, _) => throw new SimulatedCellKillException("killed before save");
        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(
            StartReq("run-oe-creating", workflowId: "sample-only-existing"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();
        hooksA.BeforeSave = null;

        var creatingRec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-oe-creating", default);
        creatingRec!.State.Should().Be(StartLedgerState.Creating);
        disk.Instances.List().Where(i => i.CorrelationId == "run-oe-creating").Should().BeEmpty();

        var finished = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-oe-creating", workflowId: "sample-only-existing", onlyExisting: true), default));
        finished.Ok.Should().BeTrue($"{finished.StatusCode} {finished.Error}");
        finished.Value!.ElsaInstanceId.Should().Be(creatingRec.InstanceId);
        finished.Value.Repeated.Should().BeFalse();
        finished.Value.StartDevice.Should().Be(DeviceTag1);
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-oe-creating", default))!.State
            .Should().Be(StartLedgerState.Created);
    }

    // ── 7. Another seat learns nothing & missing capability changes nothing ──

    [Test]
    public async Task Another_seat_learns_nothing_and_missing_capability_leaves_record_unchanged()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = SimpleCatalogFlow("sample-cap-check");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);

        var caps = new List<string> { BrainCellCapabilities.TemporaryErrorRetry };
        var start = (await Bridge(cell, b => b.StartAsync(StartReq("run-seat-priv", workflowId: "sample-cap-check", capabilities: caps), default))).Value!;

        // Another seat in the same tenant gets ONLY 409 run_id_conflict (no repeated, no start_device, no hash/state leak).
        var otherSeatSameHash = await Bridge(cell, b => b.StartAsync(StartReq("run-seat-priv", caller: CallerOtherSeat, workflowId: "sample-cap-check", startHash: Hash1), default));
        (otherSeatSameHash.StatusCode, otherSeatSameHash.Error, otherSeatSameHash.Repeated, otherSeatSameHash.StartDevice)
            .Should().Be((409, "run_id_conflict", null, null));

        var otherSeatDiffHash = await Bridge(cell, b => b.StartAsync(StartReq("run-seat-priv", caller: CallerOtherSeat, workflowId: "sample-cap-check", startHash: Hash2), default));
        (otherSeatDiffHash.StatusCode, otherSeatDiffHash.Error, otherSeatDiffHash.Repeated, otherSeatDiffHash.StartDevice)
            .Should().Be((409, "run_id_conflict", null, null));

        // Missing capability returns 422 and changes nothing in the record.
        var recBefore = await ledger.FindAsync("desktop", CallerA.TenantId, "run-seat-priv", default);
        var missingCap = await Bridge(cell, b => b.StartAsync(StartReq("run-seat-priv", workflowId: "sample-cap-check", capabilities: []), default));
        (missingCap.StatusCode, missingCap.Error).Should().Be((422, "client_update_required"));
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-seat-priv", default)).Should().Be(recBefore);

        // Complete the run -> record moves to 'ended'; another seat STILL gets ONLY 409 run_id_conflict (not instance_finished).
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-seat-priv", Caller = CallerA, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "inspect",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = caps,
        }, default))).Ok.Should().BeTrue();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-seat-priv", default))!.State.Should().Be(StartLedgerState.Ended);

        var otherSeatAfterEnd = await Bridge(cell, b => b.StartAsync(StartReq("run-seat-priv", caller: CallerOtherSeat, workflowId: "sample-cap-check"), default));
        (otherSeatAfterEnd.StatusCode, otherSeatAfterEnd.Error).Should().Be((409, "run_id_conflict"));
    }

    // ── 8. Cancel wins over in-progress start & seat erasure keeps ended record ──

    [Test]
    public async Task Cancel_by_run_id_wins_over_concurrent_start_and_seat_erase_clears_seat_and_device()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var enteredSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooksA = new StoreHooks
        {
            BeforeSave = (_, _) => { enteredSave.TrySetResult(true); releaseStart.Task.Wait(TimeSpan.FromSeconds(5)); },
        };

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        var startTask = Task.Run(() => Bridge(cellA, b => b.StartAsync(StartReq("run-cancel-win"), default)));
        await enteredSave.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelTask = Task.Run(() => Bridge(cellB, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-win", Caller = CallerA,
        }, default)));
        await Task.Delay(150);
        releaseStart.TrySetResult(true);

        (await startTask.WaitAsync(TimeSpan.FromSeconds(5))).Ok.Should().BeTrue();
        var cancelRes = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
        cancelRes.Ok.Should().BeTrue($"{cancelRes.StatusCode} {cancelRes.Error}");
        cancelRes.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-cancel-win", default))!.State.Should().Be(StartLedgerState.Ended);
        (await Bridge(cellB, b => b.StartAsync(StartReq("run-cancel-win"), default))).Error.Should().Be("instance_finished");

        // Seat erasure keeps the record as 'ended' with seat and start_device emptied.
        var eraser = new BrainCellSeatEraser(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance);
        (await eraser.EraseAsync(CallerA, default)).Ok.Should().BeTrue();

        var erasedRec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-cancel-win", default);
        erasedRec.Should().NotBeNull("seat erasure never deletes the start record");
        erasedRec!.State.Should().Be(StartLedgerState.Ended);
        erasedRec.SeatId.Should().BeEmpty();
        erasedRec.StartDevice.Should().BeNull();
        (await Bridge(cellB, b => b.StartAsync(StartReq("run-cancel-win"), default))).Error.Should().Be("run_id_conflict");
    }

    [Test]
    public async Task Retention_parked_expiry_and_transient_mark_ended_failure_all_preserve_outcomes_and_records()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a");

        // (a) Parked-run expiry marks start record 'ended' and repeat START returns 409 instance_finished.
        var parkedStart = (await Bridge(cell, b => b.StartAsync(StartReq("run-parked-exp"), default))).Value!;
        var futureTime = new BrainCellCatalogFlowTests.ShiftedClock { Shift = TimeSpan.FromHours(48) };
        var parkedSvc = new BrainCellParkedRunService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            futureTime,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await parkedSvc.SweepOnceAsync(default)).Should().Be(1);
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-parked-exp", default))!.State.Should().Be(StartLedgerState.Ended);
        (await Bridge(cell, b => b.StartAsync(StartReq("run-parked-exp"), default))).Error.Should().Be("instance_finished");

        // (b) Retention marks start record 'ended' before BulkDeleteAsync and never deletes the record.
        var retStart = (await Bridge(cell, b => b.StartAsync(StartReq("run-ret-del"), default))).Value!;
        using var metrics = new DesktopCellRetentionMetrics();
        var retSvc = new DesktopCellRetentionService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            new BrainCellCatalogFlowTests.ShiftedClock { Shift = TimeSpan.FromHours(72) },
            metrics,
            NullLogger<DesktopCellRetentionService>.Instance);
        (await retSvc.SweepOnceAsync(default)).Should().BeGreaterThanOrEqualTo(1);
        disk.Instances.List().Where(i => i.Id == retStart.ElsaInstanceId).Should().BeEmpty();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-del", default))!.State.Should().Be(StartLedgerState.Ended);
        (await Bridge(cell, b => b.StartAsync(StartReq("run-ret-del"), default))).Error.Should().Be("instance_finished");

        // (c) A transient ledger error while marking ended is retried and never blocks cancel.
        var cancelStart = (await Bridge(cell, b => b.StartAsync(StartReq("run-mark-retry"), default))).Value!;
        var failuresLeft = 1;
        ledger.BeforeMarkEnded = _ =>
        {
            if (Interlocked.Decrement(ref failuresLeft) >= 0)
                throw new IOException("transient ledger error");
        };
        var cancel = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-mark-retry", Caller = CallerA, ElsaInstanceId = cancelStart.ElsaInstanceId,
        }, default));
        cancel.Ok.Should().BeTrue();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-mark-retry", default))!.State.Should().Be(StartLedgerState.Ended);
    }

    // ── 9. Flow switched off after admission, legacy random id, children, tenant/pool isolation ──

    [Test]
    public async Task Admitted_creating_start_finishes_even_if_flow_is_switched_off_in_between()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = SimpleCatalogFlow("sample-switch-off");

        var hooksA = new StoreHooks { BeforeSave = (_, _) => throw new SimulatedCellKillException("killed after admission") };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA, extraFlows: [flow]);

        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(StartReq("run-admitted", workflowId: "sample-switch-off"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow], disabledFlows: ["sample-switch-off"]);

        (await Bridge(cellB, b => b.StartAsync(StartReq("run-new-blocked", workflowId: "sample-switch-off"), default)))
            .Error.Should().Be("WORKFLOW.NOT_AVAILABLE");

        var retry = await Bridge(cellB, b => b.StartAsync(StartReq("run-admitted", workflowId: "sample-switch-off"), default));
        retry.Ok.Should().BeTrue($"{retry.StatusCode} {retry.Error}");
        retry.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        retry.Value.Repeated.Should().BeFalse();
    }

    [Test]
    public async Task Legacy_run_without_ledger_record_is_still_found_and_other_tenant_or_pool_is_isolated()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var deskCell = await StartCellAsync(disk, locks, fence, ledger, "desk-a", pool: CellPool.Desktop);
        await using var saasCell = await StartCellAsync(disk, locks, fence, ledger, "saas-a", pool: CellPool.Saas);

        // Pre-existing run with NO ledger record and a random instance id (different from RootInstanceId).
        var randomId = "legacy-rand-" + Guid.NewGuid().ToString("N")[..12];
        randomId.Should().NotBe(ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, CallerA.TenantId, "run-pre-ledger"));
        var seed = (await Bridge(deskCell, b => b.StartAsync(StartReq("run-seed-template", startHash: null, startDevice: null), default))).Value!;
        var templateInst = disk.Instances.List().Single(i => i.Id == seed.ElsaInstanceId);
        var legacyInst = JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(templateInst))!;
        legacyInst.Id = randomId;
        legacyInst.CorrelationId = "run-pre-ledger";
        legacyInst.WorkflowState.Id = randomId;
        legacyInst.WorkflowState.CorrelationId = "run-pre-ledger";
        legacyInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunId] = "run-pre-ledger";
        disk.Instances.Add(legacyInst, i => i.Id);
        foreach (var bm in disk.Bookmarks.List().Where(b => b.WorkflowInstanceId == seed.ElsaInstanceId).ToList())
        {
            disk.Bookmarks.Add(new Elsa.Workflows.Runtime.Entities.StoredBookmark
            {
                Id = bm.Id + "-legacy",
                Name = bm.Name,
                Hash = bm.Hash,
                WorkflowInstanceId = randomId,
                ActivityInstanceId = bm.ActivityInstanceId,
                CorrelationId = "run-pre-ledger",
                Payload = bm.Payload,
                Metadata = bm.Metadata,
                CreatedAt = bm.CreatedAt,
            }, b => b.Id);
        }
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-pre-ledger", default)).Should().BeNull();

        var foundLegacy = await Bridge(deskCell, b => b.StartAsync(StartReq("run-pre-ledger", startHash: null, startDevice: null), default));
        foundLegacy.Ok.Should().BeTrue();
        foundLegacy.Value!.ElsaInstanceId.Should().Be(randomId);

        // Same run_id across another tenant and another pool are completely independent.
        const string sharedId = "shared-run-iso";
        var deskA = (await Bridge(deskCell, b => b.StartAsync(StartReq(sharedId, caller: CallerA), default))).Value!;
        var deskB = (await Bridge(deskCell, b => b.StartAsync(StartReq(sharedId, caller: CallerOtherTenant), default))).Value!;
        var saasCallerA = new InternalCaller { TenantId = CallerA.TenantId, SeatId = CallerA.SeatId, SeatTier = SeatTier.Pro, Pool = CellPool.Saas };
        var saasA = (await Bridge(saasCell, b => b.StartAsync(StartReq(sharedId, caller: saasCallerA), default))).Value!;

        new[] { deskA.ElsaInstanceId, deskB.ElsaInstanceId, saasA.ElsaInstanceId }.Should().OnlyHaveUniqueItems();
        (await Bridge(deskCell, b => b.CancelAsync(new InternalCellCancelRequest { RunId = sharedId, Caller = CallerA }, default))).Ok.Should().BeTrue();

        // Tenant A Desktop is ended; Tenant B Desktop and Tenant A SaaS remain untouched.
        (await Bridge(deskCell, b => b.StartAsync(StartReq(sharedId, caller: CallerA), default))).Error.Should().Be("instance_finished");
        (await Bridge(deskCell, b => b.StartAsync(StartReq(sharedId, caller: CallerOtherTenant), default))).Value!.ElsaInstanceId.Should().Be(deskB.ElsaInstanceId);
        (await Bridge(saasCell, b => b.StartAsync(StartReq(sharedId, caller: saasCallerA), default))).Value!.ElsaInstanceId.Should().Be(saasA.ElsaInstanceId);
    }

    [Test]
    public async Task Called_child_spawn_interrupted_between_children_and_retried_concurrently_creates_each_child_once()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var childSaves = 0;
        var hooksA = new StoreHooks
        {
            AfterSave = (inst, _) =>
            {
                if (!string.IsNullOrEmpty(inst.ParentWorkflowInstanceId) && Interlocked.Increment(ref childSaves) == 1)
                    throw new SimulatedCellKillException("killed after child 1 saved, before child 2");
            },
        };

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        var req = StartReq("run-child-fan", labels: ["fanout:2", "tamma:chore"]);
        var start = (await Bridge(cellA, b => b.StartAsync(req, default))).Value!;

        var failedSpawn = await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-child-fan", Caller = CallerA, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "plan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
        }, default));
        (failedSpawn.StatusCode, failedSpawn.Error).Should().Be((500, "fan_out_failed"));

        // Child 1 exists; child 2 was not created yet; parent is still at SpawnRequest.
        disk.Instances.List().Where(i => i.ParentWorkflowInstanceId == start.ElsaInstanceId).Should().ContainSingle();

        // Two cells concurrently continue the parent -> each child created exactly once.
        await using var cellC = await StartCellAsync(disk, locks, fence, ledger, "cell-c");
        var t1 = Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-child-fan", Caller = CallerA, ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        var t2 = Bridge(cellC, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-child-fan", Caller = CallerA, ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        var res = await Task.WhenAll(t1, t2);
        res[0].Ok.Should().BeTrue($"{res[0].StatusCode} {res[0].Error}");
        res[1].Ok.Should().BeTrue($"{res[1].StatusCode} {res[1].Error}");
        res[0].Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Which.Body.Children.Should().HaveCount(2);
        disk.Instances.List().Where(i => i.ParentWorkflowInstanceId == start.ElsaInstanceId).Should().HaveCount(2);
    }

    // ── Start-ledger edge cases & concurrency guards ────────────────────

    [Test]
    public async Task Start_uses_canonical_start_lock_key()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var res = await Bridge(cell, b => b.StartAsync(StartReq("run-lock-key"), default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");

        locks.AcquiredLockNames.Should().Contain($"tamma:brain-cell:start:{CallerA.TenantId}:run-lock-key");
    }

    [Test]
    public async Task Start_replay_finishes_pending_child_claim_before_classifying()
    {
        var childFlow = TwoStepCatalogFlow("sample-sub-two-step");
        var parentFlow = SubFlowFirstParent("sample-parent-sub-first", "sample-sub-two-step");
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [childFlow]);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [childFlow]);
        await SeedDirectFlowAsync(cellA, parentFlow);
        await SeedDirectFlowAsync(cellB, parentFlow);

        var start = (await Bridge(cellA, b => b.StartAsync(
            StartReq("run-child-claim-first", workflowId: "sample-parent-sub-first"), default))).Value!;
        var child = start.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        // Accept child step 1 receipt into durable claim, then kill cell A before child state is saved.
        await KillAfterBookmarkClaimAsync(cellA, new InternalCellNextStepRequest
        {
            RunId = "run-child-claim-first", Caller = CallerA, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        });
        fence.HasStoredInput(child.ElsaInstanceId).Should().BeTrue();

        // Repeat START on cell B: child's accepted receipt must be finished first -> 409 run_already_advanced.
        var repeat = await Bridge(cellB, b => b.StartAsync(
            StartReq("run-child-claim-first", workflowId: "sample-parent-sub-first"), default));
        (repeat.Ok, repeat.StatusCode, repeat.Error).Should().Be((false, 409, "run_already_advanced"));
        repeat.Repeated.Should().BeTrue();
        repeat.StartDevice.Should().Be(DeviceTag1);

        // Child state must have moved on to step_two and cleared its stored claim.
        fence.HasStoredInput(child.ElsaInstanceId).Should().BeFalse();
        var childInst = disk.Instances.List().Single(i => i.Id == child.ElsaInstanceId);
        DesktopStepMailbox.Read(childInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .StageId.Should().Be("step_two");
    }

    [Test]
    public async Task Start_does_not_return_200_when_creating_to_created_fails_after_seat_erasure()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var pausedAfterCreating = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ledger.AfterCreating = _ =>
        {
            pausedAfterCreating.TrySetResult(true);
            resumeStart.Task.GetAwaiter().GetResult();
        };

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var startTask = Task.Run(() => Bridge(cellA, b => b.StartAsync(StartReq("run-erase-race"), default)));
        await pausedAfterCreating.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Simulate seat erasure marking the creating record ended (with seat_id cleared) before cell A finishes.
        await ledger.EraseSeatRecordsAsync("desktop", CallerA.TenantId, CallerA.SeatId, default);
        resumeStart.TrySetResult(true);

        var res = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        res.Ok.Should().BeFalse("a failed creating -> created transition must never answer 200");
        (res.StatusCode, res.Error).Should().Be((409, "run_id_conflict"));
        res.Repeated.Should().BeNull();
        res.StartDevice.Should().BeNull();
        disk.Instances.List().Where(i => i.CorrelationId == "run-erase-race").Should().BeEmpty(
            "an instance created after the record was marked ended must be removed");
    }

    [Test]
    public async Task Start_retry_re_reads_ledger_after_instance_lock_and_does_not_recreate_retained_run()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var rootId = ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, CallerA.TenantId, "run-reread-lock");
        var instLockKey = WorkflowInstanceLock.KeyForInstance(rootId);

        // Seed a creating record with no instance yet.
        await ledger.TryCreateAsync("desktop", CallerA.TenantId, "run-reread-lock", CallerA.SeatId, Hash1, DeviceTag1, rootId, null, default);

        // While the retry is about to acquire the instance lock (after reading 'creating' under start lock),
        // retention ends the record.
        locks.BeforeAcquire = key =>
        {
            if (key == instLockKey)
                ledger.MarkEndedAsync("desktop", CallerA.TenantId, "run-reread-lock", default).GetAwaiter().GetResult();
        };

        var retry = await Bridge(cellA, b => b.StartAsync(StartReq("run-reread-lock"), default));
        (retry.Ok, retry.StatusCode, retry.Error).Should().Be((false, 409, "instance_finished"));
        retry.Repeated.Should().BeTrue();
        retry.StartDevice.Should().Be(DeviceTag1);
        disk.Instances.List().Where(i => i.Id == rootId).Should().BeEmpty();
    }

    [Test]
    public async Task Created_run_without_directive_is_kept_returns_503_and_shows_as_unreadable_in_lists()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var started = (await Bridge(cell, b => b.StartAsync(StartReq("run-damaged-created"), default))).Value!;

        // Remove the directive from an already-created run (must NOT be replaced).
        var inst = disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId);
        inst.WorkflowState.Properties.Remove(DesktopStepMailbox.DirectiveProperty);

        var replay = await Bridge(cell, b => b.StartAsync(StartReq("run-damaged-created"), default));
        (replay.Ok, replay.StatusCode, replay.Error).Should().Be((false, 503, "instance_unavailable"));
        disk.Instances.List().Should().ContainSingle(i => i.Id == started.ElsaInstanceId,
            "a created run without a readable directive must be kept, never deleted or replaced");

        var active = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = CallerA,
        }, default))).Value!;
        var listed = active.Runs.FirstOrDefault(r => r.RunId == "run-damaged-created");
        (active.More || listed?.DecisionUnreadable == true).Should().BeTrue(
            "a run without a readable directive must never disappear silently from /active");

        var open = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = CallerA,
        }, default))).Value!;
        open.Runs.Should().Contain(r => r.RunId == "run-damaged-created",
            "a run without a readable directive must remain visible in /open");
    }

    [Test]
    public async Task Pre_ledger_random_id_run_is_adopted_on_touch_and_hashed_replay_answers_with_repeated()
    {
        var twoStep = TwoStepCatalogFlow("sample-adopt-two");
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [twoStep]);

        // Create a real pre-ledger run with a random instance id at step_two (advanced), with NO ledger record.
        var seed = (await Bridge(cell, b => b.StartAsync(
            StartReq("run-adopt-seed", workflowId: "sample-adopt-two", startHash: null, startDevice: null), default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-adopt-seed", Caller = CallerA, ElsaInstanceId = seed.ElsaInstanceId,
            BookmarkToken = seed.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        }, default))).Ok.Should().BeTrue();

        var randomId = "legacy-adv-" + Guid.NewGuid().ToString("N")[..12];
        var templateInst = disk.Instances.List().Single(i => i.Id == seed.ElsaInstanceId);
        var legacyInst = JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(templateInst))!;
        legacyInst.Id = randomId;
        legacyInst.CorrelationId = "run-legacy-adv";
        legacyInst.WorkflowState.Id = randomId;
        legacyInst.WorkflowState.CorrelationId = "run-legacy-adv";
        legacyInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunId] = "run-legacy-adv";
        disk.Instances.Add(legacyInst, i => i.Id);
        foreach (var bm in disk.Bookmarks.List().Where(b => b.WorkflowInstanceId == seed.ElsaInstanceId).ToList())
        {
            disk.Bookmarks.Add(new Elsa.Workflows.Runtime.Entities.StoredBookmark
            {
                Id = bm.Id + "-leg",
                Name = bm.Name,
                Hash = bm.Hash,
                WorkflowInstanceId = randomId,
                ActivityInstanceId = bm.ActivityInstanceId,
                CorrelationId = "run-legacy-adv",
                Payload = bm.Payload,
                Metadata = bm.Metadata,
                CreatedAt = bm.CreatedAt,
            }, b => b.Id);
        }

        // Hashed replay of the pre-ledger advanced run must adopt it (null hash = do not fail mismatch)
        // and answer 409 run_already_advanced WITH repeated=true.
        var replay = await Bridge(cell, b => b.StartAsync(
            StartReq("run-legacy-adv", workflowId: "sample-adopt-two", startHash: Hash1, startDevice: DeviceTag1), default));
        (replay.Ok, replay.StatusCode, replay.Error).Should().Be((false, 409, "run_already_advanced"));
        replay.Repeated.Should().BeTrue();

        var adopted = await ledger.FindAsync("desktop", CallerA.TenantId, "run-legacy-adv", default);
        adopted.Should().NotBeNull("pre-ledger run must be adopted into the start ledger");
        adopted!.InstanceId.Should().Be(randomId);
        adopted.StartHash.Should().BeNull();
    }

    [Test]
    public async Task Same_seat_finishing_creating_from_another_device_updates_record_and_context_together()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var hooksA = new StoreHooks
        {
            BeforeSave = (_, _) => throw new SimulatedCellKillException("device A died before instance save"),
        };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b");

        var reqA = StartReq("run-other-dev", startHash: Hash1, startDevice: DeviceTag1) with
        {
            RunContext = new RunContext { DeviceId = "dev-a", ThreadId = "th-dev", Origin = RunOrigin.Chat },
        };
        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(reqA, default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        var creating = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-other-dev", default))!;
        creating.State.Should().Be(StartLedgerState.Creating);
        creating.StartDevice.Should().Be(DeviceTag1);

        var reqB = StartReq("run-other-dev", startHash: Hash1, startDevice: DeviceTag2) with
        {
            RunContext = new RunContext { DeviceId = "dev-b", ThreadId = "th-dev", Origin = RunOrigin.Chat },
        };
        var resB = await Bridge(cellB, b => b.StartAsync(reqB, default));
        resB.Ok.Should().BeTrue($"{resB.StatusCode} {resB.Error}");
        resB.Value!.Repeated.Should().BeFalse();
        resB.Value.StartDevice.Should().Be(DeviceTag2, "finishing a creating record from device B must record device B");

        var created = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-other-dev", default))!;
        created.State.Should().Be(StartLedgerState.Created);
        created.StartDevice.Should().Be(DeviceTag2);

        var inst = disk.Instances.List().Single(i => i.Id == resB.Value.ElsaInstanceId);
        var ctx = RunContextRules.Read(inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunContext]);
        ctx!.DeviceId.Should().Be("dev-b");
    }

    [Test]
    public async Task Admitted_catalog_version_removed_from_active_set_re_admits_with_all_checks()
    {
        var flowV1 = SampleSubFlows.File("sample-re-admit", """
        {
          "stages": [
            { "stage_id": "inspect", "title": "Inspect v1", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, version: "1.0.0", contract: null);
        var flowV2 = SampleSubFlows.File("sample-re-admit", """
        {
          "stages": [
            { "stage_id": "inspect_v2", "title": "Inspect v2", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """, version: "2.0.0", contract: null);

        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        var hooksA = new StoreHooks { BeforeSave = (_, _) => throw new SimulatedCellKillException("killed after creating") };
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", hooks: hooksA, extraFlows: [flowV1]);
        await FluentActions.Awaiting(() => Bridge(cellA, b => b.StartAsync(
            StartReq("run-readmit", workflowId: "sample-re-admit"), default)))
            .Should().ThrowAsync<SimulatedCellKillException>();

        var recBefore = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-readmit", default))!;
        recBefore.State.Should().Be(StartLedgerState.Creating);
        var v1DefId = recBefore.DefinitionVersionId;
        v1DefId.Should().NotBeNullOrEmpty();

        // Cell B only has v2.0.0 in the active flow set (v1.0.0 is gone from active set) AND the flow is switched off:
        // must re-admit via normal admission and refuse WORKFLOW.NOT_AVAILABLE rather than running v1 without flowFile.
        await using var cellBDisabled = await StartCellAsync(
            disk, locks, fence, ledger, "cell-b-off", extraFlows: [flowV2], disabledFlows: ["sample-re-admit"]);
        var refused = await Bridge(cellBDisabled, b => b.StartAsync(
            StartReq("run-readmit", workflowId: "sample-re-admit"), default));
        (refused.Ok, refused.StatusCode, refused.Error).Should().Be((false, 409, "WORKFLOW.NOT_AVAILABLE"));

        // Cell C has v2.0.0 active and enabled: re-admits v2.0.0 cleanly and writes the new DefinitionVersionId to the ledger.
        await using var cellC = await StartCellAsync(disk, locks, fence, ledger, "cell-c", extraFlows: [flowV2]);
        var ok = await Bridge(cellC, b => b.StartAsync(
            StartReq("run-readmit", workflowId: "sample-re-admit"), default));
        ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
        ok.Value!.Repeated.Should().BeFalse();
        ok.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("inspect_v2");

        var recAfter = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-readmit", default))!;
        recAfter.State.Should().Be(StartLedgerState.Created);
        recAfter.DefinitionVersionId.Should().NotBe(v1DefId);
    }

    [Test]
    public async Task Retention_does_not_delete_when_ledger_end_mark_fails_and_marks_creating_ended()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var started = (await Bridge(cell, b => b.StartAsync(StartReq("run-ret-fail-mark"), default))).Value!;

        // Age the instance past retention cutoff.
        var inst = disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId);
        inst.Status = WorkflowStatus.Finished;
        inst.SubStatus = WorkflowSubStatus.Finished;
        inst.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-60);
        inst.FinishedAt = DateTimeOffset.UtcNow.AddDays(-60);

        // Failing ledger end-mark MUST prevent deletion so the run stays for the next sweep.
        ledger.BeforeMarkEnded = _ => throw new InvalidOperationException("transient ledger failure");
        var retention = new DesktopCellRetentionService(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            TimeProvider.System,
            new DesktopCellRetentionMetrics(),
            NullLogger<DesktopCellRetentionService>.Instance);
        await retention.SweepOnceAsync(default);

        disk.Instances.List().Should().ContainSingle(i => i.Id == started.ElsaInstanceId,
            "retention must not delete an instance if the durable ended mark failed");

        // Also verify retention marks an expired 'creating' record ended before deleting.
        ledger.BeforeMarkEnded = null;
        var creatingId = ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, CallerA.TenantId, "run-ret-creating");
        await ledger.TryCreateAsync("desktop", CallerA.TenantId, "run-ret-creating", CallerA.SeatId, Hash1, DeviceTag1, creatingId, null, default);
        var clone = JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(inst))!;
        clone.Id = creatingId;
        clone.CorrelationId = "run-ret-creating";
        clone.WorkflowState.Id = creatingId;
        clone.WorkflowState.CorrelationId = "run-ret-creating";
        clone.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunId] = "run-ret-creating";
        clone.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-60);
        clone.FinishedAt = DateTimeOffset.UtcNow.AddDays(-60);
        disk.Instances.Add(clone, i => i.Id);

        await retention.SweepOnceAsync(default);
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-creating", default))!
            .State.Should().Be(StartLedgerState.Ended, "retention must mark creating records ended too");
        disk.Instances.List().Where(i => i.Id == creatingId).Should().BeEmpty();
    }

    [Test]
    public async Task Seat_erasure_and_start_exclude_each_other_including_creating_records_without_instance()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var seatLock = new InMemoryBrainCellSeatLock();

        var pausedAfterCreating = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ledger.AfterCreating = _ =>
        {
            pausedAfterCreating.TrySetResult(true);
            resumeStart.Task.GetAwaiter().GetResult();
        };

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", seatLock: seatLock);
        var startTask = Task.Run(() => Bridge(cell, b => b.StartAsync(StartReq("run-seat-excl"), default)));
        await pausedAfterCreating.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While START holds the shared seat lock (record is 'creating', no instance saved yet),
        // seat erasure with a short lock timeout must see 503 seat_busy and wait/retry rather than racing.
        var eraser = new BrainCellSeatEraser(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance)
        {
            LockTimeout = TimeSpan.FromMilliseconds(150),
        };
        var busyErase = await eraser.EraseAsync(CallerA, default);
        (busyErase.Ok, busyErase.StatusCode, busyErase.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

        // Release START -> completes cleanly; then erasure runs cleanly and clears seat_id on the record.
        resumeStart.TrySetResult(true);
        var started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        started.Ok.Should().BeTrue();

        var doneErase = await eraser.EraseAsync(CallerA, default);
        doneErase.Ok.Should().BeTrue();
        var rec = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-seat-excl", default))!;
        rec.State.Should().Be(StartLedgerState.Ended);
        rec.SeatId.Should().BeEmpty();
    }

    [Test]
    public async Task Workflow_seeder_does_not_initialize_start_ledger_when_brain_cell_disabled()
    {
        var throwingLedger = new ThrowingStartLedger();
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
        });
        await using var sp = services.BuildServiceProvider();
        var seeder = new WorkflowSeeder(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            brainCell: new BrainCellOptions { Enabled = false },
            startLedger: throwingLedger);

        await FluentActions.Awaiting(() => seeder.SeedAllAsync(ct: default)).Should().NotThrowAsync();
        throwingLedger.EnsureCalls.Should().Be(0);
    }

    [Test]
    public async Task Hashed_start_replay_metadata_and_erased_seat_conflict_through_http()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a");
        var started = (await Bridge(cell, b => b.StartAsync(StartReq("run-http-meta"), default))).Value!;
        started.Repeated.Should().BeFalse();

        // (a) Mismatched hash from same seat -> 409 start_request_mismatch WITH repeated=true & start_device.
        var (mismatchStatus, mismatchText) = await HttpStartAsync(cell, StartReq("run-http-meta", startHash: Hash2));
        mismatchStatus.Should().Be(409);
        using (var doc = JsonDocument.Parse(mismatchText))
        {
            doc.RootElement.GetProperty("error").GetString().Should().Be("start_request_mismatch");
            doc.RootElement.GetProperty("repeated").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag1);
        }

        // (b) Finished/cancelled run from same seat -> 409 instance_finished WITH repeated=true & start_device.
        (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-http-meta", Caller = CallerA }, default)))
            .Ok.Should().BeTrue();
        var (finStatus, finText) = await HttpStartAsync(cell, StartReq("run-http-meta", startHash: Hash1));
        finStatus.Should().Be(409);
        using (var doc = JsonDocument.Parse(finText))
        {
            doc.RootElement.GetProperty("error").GetString().Should().Be("instance_finished");
            doc.RootElement.GetProperty("repeated").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag1);
        }

        // (c) After seat erasure: BOTH same hash AND different hash return 409 run_id_conflict with NO replay metadata.
        var eraser = new BrainCellSeatEraser(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance);
        (await eraser.EraseAsync(CallerA, default)).Ok.Should().BeTrue();

        foreach (var h in new[] { Hash1, Hash2 })
        {
            var (status, text) = await HttpStartAsync(cell, StartReq("run-http-meta", startHash: h));
            status.Should().Be(409);
            using var doc = JsonDocument.Parse(text);
            doc.RootElement.GetProperty("error").GetString().Should().Be("run_id_conflict");
            doc.RootElement.TryGetProperty("repeated", out _).Should().BeFalse();
            doc.RootElement.TryGetProperty("start_device", out _).Should().BeFalse();
        }
    }

    private sealed class ThrowingStartLedger : IWorkflowStartLedger
    {
        public int EnsureCalls;
        public bool IsReady => false;
        public string? FailureReason => "disabled";
        public Task EnsureSchemaAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref EnsureCalls);
            throw new InvalidOperationException("Start ledger must not initialize when Brain cell is disabled.");
        }
        public Task<StartLedgerRecord?> FindAsync(string pool, string tenantId, string runId, CancellationToken ct) => throw new NotImplementedException();
        public Task<(StartLedgerRecord Record, bool Inserted)> TryCreateAsync(string pool, string tenantId, string runId, string seatId, string? startHash, string? startDevice, string instanceId, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> TryUpdateCreatingAsync(string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> TryMarkCreatedAsync(string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct, string? startDevice = null, string? definitionVersionId = null) => throw new NotImplementedException();
        public Task<StartLedgerRecord> TryAdoptAsync(string pool, string tenantId, string runId, string seatId, string instanceId, string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task AdoptOrMarkEndedAsync(string pool, string tenantId, string runId, string seatId, string instanceId, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task AdoptOrEraseSeatRecordAsync(string pool, string tenantId, string runId, string instanceId, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct) => throw new NotImplementedException();
        public Task EraseSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new NotImplementedException();
        public Task EraseSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct) => throw new NotImplementedException();
    }

    // ── Multi-cell test harness ─────────────────────────────────────────

    private sealed class SimulatedCellKillException(string message) : Exception(message);

    public sealed class StoreHooks
    {
        public Action<WorkflowInstance, CancellationToken>? BeforeSave { get; set; }
        public Action<WorkflowInstance, CancellationToken>? AfterSave { get; set; }
        public Action? BeforeDelete { get; set; }
    }

    public class HookedStore : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private StoreHooks _hooks = null!;

        public static IWorkflowInstanceStore Wrap(IWorkflowInstanceStore inner, StoreHooks hooks)
        {
            var proxy = Create<IWorkflowInstanceStore, HookedStore>();
            var self = (HookedStore)(object)proxy;
            self._inner = inner;
            self._hooks = hooks;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is nameof(IWorkflowInstanceStore.SaveAsync)
                or nameof(IWorkflowInstanceStore.AddAsync)
                or nameof(IWorkflowInstanceStore.UpdateAsync))
            {
                return PersistWithHooksAsync(method, (WorkflowInstance)args![0]!, (CancellationToken)args[1]!);
            }
            if (method.Name == nameof(IWorkflowInstanceStore.DeleteAsync))
                _hooks.BeforeDelete?.Invoke();
            return method.Invoke(_inner, args);
        }

        private async ValueTask PersistWithHooksAsync(MethodInfo method, WorkflowInstance inst, CancellationToken ct)
        {
            _hooks.BeforeSave?.Invoke(inst, ct);
            await ((ValueTask)method.Invoke(_inner, [inst, ct])!).ConfigureAwait(false);
            _hooks.AfterSave?.Invoke(inst, ct);
        }
    }

    private static async Task KillAfterBookmarkClaimAsync(ServiceProvider cell, InternalCellNextStepRequest req)
    {
        using var scope = cell.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.AfterBookmarkClaimForTesting = () => throw new SimulatedCellKillException("killed after bookmark claim, before state saved");
        await FluentActions.Awaiting(() => bridge.NextStepAsync(req, default))
            .Should().ThrowAsync<SimulatedCellKillException>();
    }

    private static async Task<(int Status, string Body)> HttpStartAsync(ServiceProvider cell, InternalCellStartRequest req)
    {
        using var scope = cell.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var bodyBytes = Encoding.UTF8.GetBytes(BrainCellWire.Serialize(req));
        http.Items[BrainCellAuthFilter.BodyItem] = bodyBytes;
        http.Items[BrainCellAuthFilter.TenantItem] = req.Caller.TenantId;
        var responseStream = new MemoryStream();
        http.Response.Body = responseStream;

        var result = await BrainCellEndpoints.Start(
            http,
            scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(),
            scope.ServiceProvider.GetRequiredService<BrainCellOptions>(),
            default);
        await result.ExecuteAsync(http);
        responseStream.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(responseStream).ReadToEndAsync());
    }

    private static async Task SeedDirectFlowAsync(ServiceProvider cell, BrainFlowFile file)
    {
        using var scope = cell.CreateScope();
        var sp = scope.ServiceProvider;
        var flowState = sp.GetRequiredService<BrainFlowStoreState>();
        var active = flowState.Active!;
        var withEngine = SampleSubFlows.WithEngines(active.Files.Append(file)).Last();
        var serializer = sp.GetRequiredService<IActivitySerializer>();
        var publisher = sp.GetRequiredService<IWorkflowDefinitionPublisher>();
        var workflow = BrainFlowLoader.Load(withEngine, sp);
        var draft = await publisher.NewAsync(workflow.Root);
        draft.DefinitionId = workflow.Identity.DefinitionId;
        draft.Name = workflow.WorkflowMetadata.Name ?? draft.DefinitionId;
        draft.Variables = workflow.Variables;
        draft.Inputs = workflow.Inputs;
        draft.Outputs = workflow.Outputs;
        draft.Outcomes = workflow.Outcomes;
        draft.Options = workflow.Options;
        draft.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
        draft.StringData = serializer.Serialize(workflow.Root);
        draft.CustomProperties = new Dictionary<string, object>(draft.CustomProperties);
        foreach (var (key, value) in BrainFlowCatalog.StampsFor(withEngine))
            draft.CustomProperties[key] = value;
        draft.CustomProperties[BrainFlowKeys.SeededRowId] = draft.Id;
        draft.CustomProperties[WorkflowSeeder.SeedHashPropertyKey] = WorkflowSeeder.ComputeSha256(draft.StringData);
        (await publisher.PublishAsync(draft)).Succeeded.Should().BeTrue();
        var flowIds = new HashSet<string>(active.Index.FlowIds, StringComparer.Ordinal) { withEngine.FlowId };
        var versions = active.Index.Versions.Append(new BrainFlowIndexEntry(
            withEngine.FlowId, withEngine.Version, withEngine.Path, withEngine.Sha256,
            withEngine.Json.Length, new Dictionary<string, string?> { ["engine"] = $">={withEngine.RequiresEngine}" })).ToList();
        flowState.Activate(active with
        {
            Index = active.Index with { FlowIds = flowIds, Versions = versions },
            Files = active.Files.Append(withEngine).ToList(),
        });
    }

    private static async Task<ServiceProvider> StartCellAsync(
        OverdueWaitRestartTests.Stores disk,
        IDistributedLockProvider sharedLocks,
        IRunClaimFence claimFence,
        IWorkflowStartLedger startLedger,
        string cellId,
        CellPool pool = CellPool.Desktop,
        StoreHooks? hooks = null,
        BrainFlowFile[]? extraFlows = null,
        string[]? disabledFlows = null,
        IBrainCellSeatLock? seatLock = null)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(sharedLocks);
        services.AddSingleton(claimFence);
        services.AddSingleton(startLedger);
        if (seatLock is not null) services.AddSingleton(seatLock);
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseWorkflowInstances(f => f.WorkflowInstanceStore = sp =>
            {
                var baseStore = OverdueWaitRestartTests.DatabaseLikeStore.Over(sp, disk);
                return hooks is null ? baseStore : HookedStore.Wrap(baseStore, hooks);
            }));
            elsa.UseWorkflowRuntime(r => r.DistributedLockProvider = _ => sharedLocks);
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleFireScheduler();

        var elsaRuntime = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(elsaRuntime);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsaRuntime.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsaRuntime.ImplementationType!)),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            lockTimeout: TimeSpan.FromSeconds(10),
            workflowScheduler: sp.GetRequiredService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50),
            claimFence: sp.GetRequiredService<IRunClaimFence>(),
            startLedger: sp.GetRequiredService<IWorkflowStartLedger>()), elsaRuntime.Lifetime));

        var options = new BrainCellOptions
        {
            Enabled = true, Pool = pool, CellId = cellId,
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        };
        services.AddSingleton(options);
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        var cell = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(cell);
        var allFlows = SampleFlowCell.Flows.Concat(extraFlows ?? Array.Empty<BrainFlowFile>()).ToArray();
        await SampleFlowCell.SeedAsync(cell, allFlows);
        if (disabledFlows is { Length: > 0 })
        {
            var flowState = cell.GetRequiredService<BrainFlowStoreState>();
            flowState.Activate(flowState.Active! with
            {
                Index = flowState.Active.Index with
                {
                    Disabled = new HashSet<string>(disabledFlows, StringComparer.Ordinal),
                },
            });
        }
        return cell;
    }

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> run)
    {
        using var scope = cell.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private sealed class SharedInMemoryDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<Handle> _activeHandles = new();
        public ConcurrentQueue<string> AcquiredLockNames { get; } = new();
        public Action<string>? BeforeAcquire { get; set; }

        public IDistributedLock CreateLock(string name)
            => new SharedLock(_gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)), name, this);

        public void SimulateConnectionLossOnCurrentHolders()
        {
            while (_activeHandles.TryTake(out var h))
                h.SimulateLost();
        }

        private sealed class SharedLock(SemaphoreSlim gate, string name, SharedInMemoryDistributedLockProvider owner) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!gate.Wait(timeout ?? Timeout.InfiniteTimeSpan, ct))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                return h;
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!await gate.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false))
                    throw new TimeoutException($"Timed out waiting for lock {name}.");
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                return h;
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!gate.Wait(timeout, ct)) return null;
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                return h;
            }

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false)) return null;
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                return h;
            }
        }

        private sealed class Handle(SemaphoreSlim gate) : IDistributedSynchronizationHandle
        {
            private readonly CancellationTokenSource _lost = new();
            private int _released;
            public CancellationToken HandleLostToken => _lost.Token;

            public void SimulateLost()
            {
                try { _lost.Cancel(); } catch { }
                Release();
            }

            private void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    gate.Release();
            }

            public void Dispose() { Release(); _lost.Dispose(); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
