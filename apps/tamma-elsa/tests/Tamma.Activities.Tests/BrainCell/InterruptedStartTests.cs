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

        // Rule 6 via HTTP endpoint (same device): 409 {"error":"run_already_advanced","repeated":true,"start_device":"devtag-aaa111"}
        var (status, json) = await HttpStartAsync(cell, StartReq("run-adv", workflowId: "sample-two-step", startDevice: DeviceTag1));
        status.Should().Be(409);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("error").GetString().Should().Be("run_already_advanced");
        doc.RootElement.GetProperty("repeated").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag1, "must return the record's original start_device");

        // Another device on a live run -> 409 {"error":"run_owned_by_other_device","run_id":"run-adv"} with no directive.
        var (otherDevStatus, otherDevJson) = await HttpStartOnceAsync(cell, StartReq("run-adv", workflowId: "sample-two-step", startDevice: DeviceTag2));
        otherDevStatus.Should().Be(409);
        using var otherDoc = JsonDocument.Parse(otherDevJson);
        otherDoc.RootElement.GetProperty("error").GetString().Should().Be("run_owned_by_other_device");
        otherDoc.RootElement.GetProperty("run_id").GetString().Should().Be("run-adv");
        otherDoc.RootElement.TryGetProperty("decision", out _).Should().BeFalse();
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

        // Seat erasure deletes the seat's start records so no row with this tenant and seat stays behind.
        var eraser = new BrainCellSeatEraser(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance);
        (await eraser.EraseAsync(CallerA, default)).Ok.Should().BeTrue();

        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-cancel-win", default)).Should().BeNull(
            "seat erasure must delete the seat's start records");
        ledger.Snapshot().Where(r => r.TenantId == CallerA.TenantId && r.SeatId == CallerA.SeatId).Should().BeEmpty();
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

        // Simulate seat erasure deleting the creating record (with an active erase mark) before cell A finishes.
        var eraseMark = new InMemorySeatEraseMark();
        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", seatEraseMark: eraseMark);
        var startTask = Task.Run(() => Bridge(cellA, b => b.StartAsync(StartReq("run-erase-race"), default)));
        await pausedAfterCreating.Task.WaitAsync(TimeSpan.FromSeconds(5));

        eraseMark.Mark("desktop", CallerA.TenantId, CallerA.SeatId);
        await ledger.DeleteSeatRecordsAsync("desktop", CallerA.TenantId, CallerA.SeatId, default);
        resumeStart.TrySetResult(true);

        var res = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        res.Ok.Should().BeFalse("a failed creating -> created transition must never answer 200");
        (res.StatusCode, res.Error).Should().Be((400, ElsaBrainCellBridgeService.SeatErasedError));
        res.Repeated.Should().BeNull();
        res.StartDevice.Should().BeNull();
        disk.Instances.List().Where(i => i.CorrelationId == "run-erase-race").Should().BeEmpty(
            "an instance created after the seat was erased must be removed");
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
        await ledger.TryCreateAsync("desktop", CallerA.TenantId, "run-reread-lock", CallerA.SeatId, Hash1, DeviceTag1, rootId, null, null, "v2", default);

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
        await ledger.TryCreateAsync("desktop", CallerA.TenantId, "run-ret-creating", CallerA.SeatId, Hash1, DeviceTag1, creatingId, null, null, "v2", default);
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

        // Release START -> completes cleanly; then erasure runs cleanly and deletes the seat's record.
        resumeStart.TrySetResult(true);
        var started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        started.Ok.Should().BeTrue();

        var doneErase = await eraser.EraseAsync(CallerA, default);
        doneErase.Ok.Should().BeTrue();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-seat-excl", default)).Should().BeNull(
            "seat erasure must delete the seat's start record");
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

        // (c) After seat erasure with an active erase mark: record is deleted and START is refused with 400 invalid_caller.
        var eraseMark = new InMemorySeatEraseMark();
        await using var cellWithMark = await StartCellAsync(disk, locks, fence, ledger, "cell-mark", seatEraseMark: eraseMark);
        var eraser = new BrainCellSeatEraser(
            cellWithMark.GetRequiredService<IServiceScopeFactory>(),
            cellWithMark.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance);
        eraseMark.Mark("desktop", CallerA.TenantId, CallerA.SeatId);
        (await eraser.EraseAsync(CallerA, default)).Ok.Should().BeTrue();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-http-meta", default)).Should().BeNull();

        foreach (var h in new[] { Hash1, Hash2 })
        {
            var (status, text) = await HttpStartOnceAsync(cellWithMark, StartReq("run-http-meta", startHash: h));
            status.Should().Be(400);
            using var doc = JsonDocument.Parse(text);
            doc.RootElement.GetProperty("error").GetString().Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
        }
    }

    // ── 10. Start-once route, device ownership, monotonic owner_since, continue by run_id, erasure & retention ──

    [Test]
    public async Task Start_once_route_requires_hash_and_device_returns_exact_404_bodies_and_plain_start_stays_legacy()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = SimpleCatalogFlow("sample-once-route");

        await using var deskCell = await StartCellAsync(disk, locks, fence, ledger, "desk-a", pool: CellPool.Desktop, extraFlows: [flow]);
        await using var saasCell = await StartCellAsync(disk, locks, fence, ledger, "saas-a", pool: CellPool.Saas);

        // Missing start_hash or start_device on /workflows/start-once -> 400 and nothing created.
        var (noHashStatus, noHashBody) = await HttpStartOnceAsync(
            deskCell, StartReq("run-no-hash", workflowId: "sample-once-route", startHash: null, startDevice: DeviceTag1));
        noHashStatus.Should().Be(400);
        JsonDocument.Parse(noHashBody).RootElement.GetProperty("error").GetString().Should().Be("invalid_start_hash");

        var (noDevStatus, noDevBody) = await HttpStartOnceAsync(
            deskCell, StartReq("run-no-dev", workflowId: "sample-once-route", startHash: Hash1, startDevice: null));
        noDevStatus.Should().Be(400);
        JsonDocument.Parse(noDevBody).RootElement.GetProperty("error").GetString().Should().Be("invalid_start_device");
        disk.Instances.List().Should().BeEmpty();

        // Unknown workflow on /workflows/start-once -> 404 {"error":"workflow_not_found"} on both pools.
        var (unkDeskStatus, unkDeskBody) = await HttpStartOnceAsync(
            deskCell, StartReq("run-unk-wf", workflowId: "does-not-exist-flow"));
        unkDeskStatus.Should().Be(404);
        JsonDocument.Parse(unkDeskBody).RootElement.GetProperty("error").GetString().Should().Be("workflow_not_found");

        var saasCaller = new InternalCaller { TenantId = CallerA.TenantId, SeatId = CallerA.SeatId, SeatTier = SeatTier.Pro, Pool = CellPool.Saas };
        var (unkSaasStatus, unkSaasBody) = await HttpStartOnceAsync(
            saasCell, StartReq("run-unk-saas", caller: saasCaller, workflowId: "does-not-exist-flow"));
        unkSaasStatus.Should().Be(404);
        JsonDocument.Parse(unkSaasBody).RootElement.GetProperty("error").GetString().Should().Be("workflow_not_found");

        // only_existing unknown on /workflows/start-once -> 404 {"error":"unknown_start"}, writes nothing.
        var (oeStatus, oeBody) = await HttpStartOnceAsync(
            deskCell, StartReq("run-oe-none", workflowId: "sample-once-route", onlyExisting: true));
        oeStatus.Should().Be(404);
        JsonDocument.Parse(oeBody).RootElement.GetProperty("error").GetString().Should().Be("unknown_start");
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-oe-none", default)).Should().BeNull();

        // Plain /workflows/start without start_hash & start_device stays legacy while writing the start record.
        var (plainStatus, plainBody) = await HttpStartAsync(
            deskCell, StartReq("run-plain-legacy", workflowId: "sample-once-route", startHash: null, startDevice: null));
        plainStatus.Should().Be(200);
        using (var doc = JsonDocument.Parse(plainBody))
        {
            doc.RootElement.TryGetProperty("repeated", out _).Should().BeFalse();
            doc.RootElement.TryGetProperty("owner_since", out _).Should().BeFalse();
        }
        var rec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-plain-legacy", default);
        rec.Should().NotBeNull();
        rec!.State.Should().Be(StartLedgerState.Created);
        rec.OwnerSince.Should().Be(0);

        // /workflows/start-once returns repeated, capabilities, protocol_version, owner_since = 0.
        var caps = new List<string> { BrainCellCapabilities.TemporaryErrorRetry, BrainCellCapabilities.MarkedAnswers };
        var (onceStatus, onceBody) = await HttpStartOnceAsync(
            deskCell, StartReq("run-once-ok", workflowId: "sample-once-route", capabilities: caps));
        onceStatus.Should().Be(200);
        using (var doc = JsonDocument.Parse(onceBody))
        {
            doc.RootElement.GetProperty("repeated").GetBoolean().Should().BeFalse();
            doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag1);
            doc.RootElement.GetProperty("protocol_version").GetString().Should().Be("v2");
            doc.RootElement.GetProperty("owner_since").GetInt64().Should().Be(0);
            doc.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).Should()
                .BeEquivalentTo(caps);
        }
    }

    [Test]
    public async Task Continue_takeover_updates_device_and_two_repeated_start_once_calls_get_run_owned_by_other_device()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = TwoStepCatalogFlow("sample-takeover");

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow]);

        var started = (await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-takeover", workflowId: "sample-takeover", startDevice: DeviceTag1), default))).Value!;
        started.Repeated.Should().BeFalse();
        started.OwnerSince.Should().Be(0);
        started.StartDevice.Should().Be(DeviceTag1);

        // Device B takes over via ContinueAsync on cell B.
        var cont = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-takeover", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
            StartDevice = DeviceTag2,
        }, default))).Value!;
        cont.StartDevice.Should().Be(DeviceTag2);
        cont.OwnerSince.Should().BeGreaterThan(0);

        // Two repeated START-once calls from device A (one on cell A, one through HTTP on cell B)
        // both get 409 {"error":"run_owned_by_other_device","run_id":"run-takeover"} with no directive.
        var rep1 = await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-takeover", workflowId: "sample-takeover", startDevice: DeviceTag1), default));
        (rep1.Ok, rep1.StatusCode, rep1.Error, rep1.RunId).Should().Be((false, 409, "run_owned_by_other_device", "run-takeover"));
        rep1.Value.Should().BeNull();

        var (httpStatus, httpJson) = await HttpStartOnceAsync(
            cellB, StartReq("run-takeover", workflowId: "sample-takeover", startDevice: DeviceTag1));
        httpStatus.Should().Be(409);
        using (var doc = JsonDocument.Parse(httpJson))
        {
            doc.RootElement.GetProperty("error").GetString().Should().Be("run_owned_by_other_device");
            doc.RootElement.GetProperty("run_id").GetString().Should().Be("run-takeover");
            doc.RootElement.TryGetProperty("decision", out _).Should().BeFalse();
            doc.RootElement.TryGetProperty("bookmark_token", out _).Should().BeFalse();
        }

        // Device B repeating START-once still gets 200 with repeated: true and the raised owner_since.
        var repB = (await Bridge(cellB, b => b.StartOnceAsync(
            StartReq("run-takeover", workflowId: "sample-takeover", startDevice: DeviceTag2), default))).Value!;
        repB.Repeated.Should().BeTrue();
        repB.StartDevice.Should().Be(DeviceTag2);
        repB.OwnerSince.Should().Be(cont.OwnerSince);
    }

    [Test]
    public async Task Start_once_and_continue_concurrent_in_both_orders_enforce_single_device_owner()
    {
        var flow = TwoStepCatalogFlow("sample-conc-sc");

        // Order A: START-once replay acquires instance lock first -> 200 for device A, then continue takes over for device B.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var locks = new SharedInMemoryDistributedLockProvider();
            var fence = new InMemoryRunClaimFence();
            var ledger = new InMemoryWorkflowStartLedger();

            await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);
            await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow]);

            var started = (await Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-sc-order-a", workflowId: "sample-conc-sc", startDevice: DeviceTag1), default))).Value!;

            var instLockKey = WorkflowInstanceLock.KeyForInstance(started.ElsaInstanceId);
            var startInsideLock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var contWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquireCount = 0;

            locks.BeforeAcquire = key =>
            {
                if (key != instLockKey) return;
                var n = Interlocked.Increment(ref acquireCount);
                if (n == 2)
                {
                    contWaiting.TrySetResult(true);
                }
            };
            locks.AfterAcquire = key =>
            {
                if (key == instLockKey && Volatile.Read(ref acquireCount) == 1)
                {
                    startInsideLock.TrySetResult(true);
                    releaseStart.Task.Wait(TimeSpan.FromSeconds(5));
                }
            };

            var tStart = Task.Run(() => Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-sc-order-a", workflowId: "sample-conc-sc", startDevice: DeviceTag1), default)));
            await startInsideLock.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var tCont = Task.Run(() => Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-sc-order-a", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag2,
            }, default)));
            await contWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseStart.TrySetResult(true);

            var rStart = await tStart.WaitAsync(TimeSpan.FromSeconds(5));
            var rCont = await tCont.WaitAsync(TimeSpan.FromSeconds(5));
            rStart.Ok.Should().BeTrue();
            rStart.Value!.StartDevice.Should().Be(DeviceTag1);
            rCont.Ok.Should().BeTrue();
            rCont.Value!.StartDevice.Should().Be(DeviceTag2);
            rCont.Value.OwnerSince.Should().BeGreaterThan(rStart.Value.OwnerSince!.Value);

            locks.BeforeAcquire = null;
            locks.AfterAcquire = null;
            var after = await Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-sc-order-a", workflowId: "sample-conc-sc", startDevice: DeviceTag1), default));
            (after.StatusCode, after.Error).Should().Be((409, "run_owned_by_other_device"));
        }

        // Order B: continue acquires instance lock first -> updates device to B; waiting START-once re-reads record -> 409 run_owned_by_other_device.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var locks = new SharedInMemoryDistributedLockProvider();
            var fence = new InMemoryRunClaimFence();
            var ledger = new InMemoryWorkflowStartLedger();

            await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);
            await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow]);

            var started = (await Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-sc-order-b", workflowId: "sample-conc-sc", startDevice: DeviceTag1), default))).Value!;

            var instLockKey = WorkflowInstanceLock.KeyForInstance(started.ElsaInstanceId);
            var contInsideLock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCont = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var startWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquireCount = 0;

            locks.BeforeAcquire = key =>
            {
                if (key != instLockKey) return;
                if (Interlocked.Increment(ref acquireCount) == 2)
                    startWaiting.TrySetResult(true);
            };
            locks.AfterAcquire = key =>
            {
                if (key == instLockKey && Volatile.Read(ref acquireCount) == 1)
                {
                    contInsideLock.TrySetResult(true);
                    releaseCont.Task.Wait(TimeSpan.FromSeconds(5));
                }
            };

            var tCont = Task.Run(() => Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-sc-order-b", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag2,
            }, default)));
            await contInsideLock.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var tStart = Task.Run(() => Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-sc-order-b", workflowId: "sample-conc-sc", startDevice: DeviceTag1), default)));
            await startWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseCont.TrySetResult(true);

            var rCont = await tCont.WaitAsync(TimeSpan.FromSeconds(5));
            var rStart = await tStart.WaitAsync(TimeSpan.FromSeconds(5));
            rCont.Ok.Should().BeTrue();
            rCont.Value!.StartDevice.Should().Be(DeviceTag2);
            (rStart.Ok, rStart.StatusCode, rStart.Error, rStart.RunId)
                .Should().Be((false, 409, "run_owned_by_other_device", "run-sc-order-b"));
        }
    }

    [Test]
    public async Task Start_once_check_order_and_capability_enforcement_leave_record_unchanged_on_422()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = TwoStepCatalogFlow("sample-order-check");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);

        var caps = new List<string> { BrainCellCapabilities.TemporaryErrorRetry };
        var started = (await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check", capabilities: caps), default))).Value!;
        var recSnapshot = await ledger.FindAsync("desktop", CallerA.TenantId, "run-order", default);

        // 1. Seat beats hash, device, capability.
        var wrongSeat = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", caller: CallerOtherSeat, workflowId: "sample-order-check",
                startHash: Hash2, startDevice: DeviceTag2, capabilities: []), default));
        (wrongSeat.StatusCode, wrongSeat.Error).Should().Be((409, "run_id_conflict"));

        // 2. Hash beats device & capability.
        var wrongHash = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash2, startDevice: DeviceTag2, capabilities: []), default));
        (wrongHash.StatusCode, wrongHash.Error).Should().Be((409, "start_request_mismatch"));

        // 4. Device beats capability on a live run.
        var wrongDevMissingCap = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash1, startDevice: DeviceTag2, capabilities: []), default));
        (wrongDevMissingCap.StatusCode, wrongDevMissingCap.Error, wrongDevMissingCap.RunId)
            .Should().Be((409, "run_owned_by_other_device", "run-order"));

        // 7. Same device lacking a required capability -> 422 client_update_required, nothing changed.
        var missingCap = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash1, startDevice: DeviceTag1, capabilities: []), default));
        (missingCap.StatusCode, missingCap.Error).Should().Be((422, "client_update_required"));
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-order", default)).Should().Be(recSnapshot);

        // 7 beats 8: after advancing, a caller lacking the required capability gets 422 (capability before first directive).
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-order", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = caps,
        }, default))).Ok.Should().BeTrue();

        var advMissingCap = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash1, startDevice: DeviceTag1, capabilities: []), default));
        (advMissingCap.StatusCode, advMissingCap.Error).Should().Be((422, "client_update_required"));

        // 3. Ended beats device & capability (and hash still beats ended).
        (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-order", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
        }, default))).Ok.Should().BeTrue();

        var endedWrongHash = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash2, startDevice: DeviceTag2, capabilities: []), default));
        (endedWrongHash.StatusCode, endedWrongHash.Error).Should().Be((409, "start_request_mismatch"));

        var endedWrongDev = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-order", workflowId: "sample-order-check",
                startHash: Hash1, startDevice: DeviceTag2, capabilities: []), default));
        (endedWrongDev.StatusCode, endedWrongDev.Error).Should().Be((409, "instance_finished"));
    }

    [Test]
    public async Task Pre_ledger_run_adopted_on_start_once_and_continue_with_device_tag_and_capabilities()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = TwoStepCatalogFlow("sample-adopt-own");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);

        var caps = new List<string> { BrainCellCapabilities.TemporaryErrorRetry };
        var seed = (await Bridge(cell, b => b.StartAsync(
            StartReq("run-tpl-adopt", workflowId: "sample-adopt-own", startHash: null, startDevice: null, capabilities: caps), default))).Value!;

        void CloneWithoutLedger(string newRunId, string newInstId)
        {
            var src = disk.Instances.List().Single(i => i.Id == seed.ElsaInstanceId);
            var copy = JsonSerializer.Deserialize<WorkflowInstance>(JsonSerializer.Serialize(src))!;
            copy.Id = newInstId;
            copy.CorrelationId = newRunId;
            copy.WorkflowState.Id = newInstId;
            copy.WorkflowState.CorrelationId = newRunId;
            copy.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRunId] = newRunId;
            disk.Instances.Add(copy, i => i.Id);
            foreach (var bm in disk.Bookmarks.List().Where(b => b.WorkflowInstanceId == seed.ElsaInstanceId).ToList())
            {
                disk.Bookmarks.Add(new Elsa.Workflows.Runtime.Entities.StoredBookmark
                {
                    Id = bm.Id + "-" + newRunId, Name = bm.Name, Hash = bm.Hash,
                    WorkflowInstanceId = newInstId, ActivityInstanceId = bm.ActivityInstanceId,
                    CorrelationId = newRunId, Payload = bm.Payload, Metadata = bm.Metadata, CreatedAt = bm.CreatedAt,
                }, b => b.Id);
            }
        }

        // Case A: pre-ledger run adopted on START-once returns capabilities, protocol_version, owner_since, repeated: true.
        CloneWithoutLedger("run-old-so", "legacy-so-001");
        var soRes = (await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-old-so", workflowId: "sample-adopt-own", capabilities: caps), default))).Value!;
        soRes.ElsaInstanceId.Should().Be("legacy-so-001");
        soRes.Repeated.Should().BeTrue();
        soRes.Capabilities.Should().Contain(BrainCellCapabilities.TemporaryErrorRetry);
        soRes.ProtocolVersion.Should().Be("v2");
        soRes.OwnerSince.Should().Be(0);

        // Case B: pre-ledger run adopted on ContinueAsync with start_device -> foreign START-once gets 409 run_owned_by_other_device.
        CloneWithoutLedger("run-old-cont", "legacy-cont-001");
        var contRes = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-old-cont", Caller = CallerA, ElsaInstanceId = "legacy-cont-001",
            StartDevice = DeviceTag2, Capabilities = caps,
        }, default))).Value!;
        contRes.StartDevice.Should().Be(DeviceTag2);
        contRes.OwnerSince.Should().BeGreaterThan(0);
        contRes.Capabilities.Should().Contain(BrainCellCapabilities.TemporaryErrorRetry);
        contRes.ProtocolVersion.Should().Be("v2");

        var foreignStart = await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-old-cont", workflowId: "sample-adopt-own", startDevice: DeviceTag1, capabilities: caps), default));
        (foreignStart.StatusCode, foreignStart.Error, foreignStart.RunId)
            .Should().Be((409, "run_owned_by_other_device", "run-old-cont"));
    }

    [Test]
    public async Task Two_concurrent_continues_on_two_cells_and_backwards_clock_produce_strictly_monotonic_owner_since()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var flow = TwoStepCatalogFlow("sample-mono");
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow], time: clock);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow], time: clock);

        var started = (await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-mono", workflowId: "sample-mono", startDevice: DeviceTag1), default))).Value!;
        started.OwnerSince.Should().Be(0);

        // Two concurrent continues at the exact same timestamp across two cells -> strictly distinct, monotonic owner_since.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () =>
        {
            await gate.Task;
            return await Bridge(cellA, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-mono", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag1,
            }, default));
        });
        var t2 = Task.Run(async () =>
        {
            await gate.Task;
            return await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-mono", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag2,
            }, default));
        });
        gate.TrySetResult(true);
        var pair = await Task.WhenAll(t1, t2);
        pair[0].Ok.Should().BeTrue();
        pair[1].Ok.Should().BeTrue();
        var s1 = pair[0].Value!.OwnerSince!.Value;
        var s2 = pair[1].Value!.OwnerSince!.Value;
        s1.Should().NotBe(s2, "concurrent continues must never produce the same owner_since");
        var maxAfterPair = Math.Max(s1, s2);
        var recAfterPair = (await ledger.FindAsync("desktop", CallerA.TenantId, "run-mono", default))!;
        recAfterPair.OwnerSince.Should().Be(maxAfterPair);

        // Clock moves backwards by 1 hour: continue still strictly increases owner_since to old + 1.
        clock.Advance(TimeSpan.FromHours(-1));
        var afterBackwards = (await Bridge(cellA, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-mono", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag1,
        }, default))).Value!;
        afterBackwards.OwnerSince.Should().Be(maxAfterPair + 1);

        // Gateway sends an owner_since ahead of the clock: cell raises to gateway + 1.
        var gwAhead = maxAfterPair + 50_000;
        var afterGw = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-mono", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
            StartDevice = DeviceTag2, OwnerSince = gwAhead,
        }, default))).Value!;
        afterGw.OwnerSince.Should().Be(gwAhead + 1);
    }

    [Test]
    public async Task Stale_owner_since_refuses_next_step_respond_and_cancel_by_token_for_root_and_child_while_missing_and_accepted_replay_work()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var twoStep = TwoStepCatalogFlow("sample-own-step");
        var qFlow = QuestionFirstCatalogFlow("sample-own-q");
        var childFlow = TwoStepCatalogFlow("sample-own-child");
        var parentFlow = SubFlowFirstParent("sample-own-parent", "sample-own-child");

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [twoStep, qFlow, childFlow]);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [twoStep, qFlow, childFlow]);
        await SeedDirectFlowAsync(cellA, parentFlow);
        await SeedDirectFlowAsync(cellB, parentFlow);

        // (a) Root next-step & cancel by token: stale owner_since -> 409 run_replaced, nothing changed; missing -> works.
        var sStep = (await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-own-step", workflowId: "sample-own-step", startDevice: DeviceTag1), default))).Value!;
        var contStep = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-own-step", Caller = CallerA, ElsaInstanceId = sStep.ElsaInstanceId, StartDevice = DeviceTag2,
        }, default))).Value!;
        var newSince = contStep.OwnerSince!.Value;

        var staleNext = await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-own-step", Caller = CallerA, ElsaInstanceId = sStep.ElsaInstanceId,
            BookmarkToken = sStep.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            OwnerSince = 0,
        }, default));
        (staleNext.Ok, staleNext.StatusCode, staleNext.Error).Should().Be((false, 409, "run_replaced"));
        fence.HasStoredInput(sStep.ElsaInstanceId).Should().BeFalse("rejected call must write no claim");

        var staleCancel = await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-own-step", Caller = CallerA, ElsaInstanceId = sStep.ElsaInstanceId, OwnerSince = 0,
        }, default));
        (staleCancel.Ok, staleCancel.StatusCode, staleCancel.Error).Should().Be((false, 409, "run_replaced"));
        disk.Instances.List().Single(i => i.Id == sStep.ElsaInstanceId).Status.Should().Be(WorkflowStatus.Running);

        // Missing owner_since behaves as today (succeeds).
        var missingOwnerNext = await Bridge(cellB, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-own-step", Caller = CallerA, ElsaInstanceId = sStep.ElsaInstanceId,
            BookmarkToken = sStep.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            OwnerSince = null,
        }, default));
        missingOwnerNext.Ok.Should().BeTrue();
        ((InternalCellDecision.Execute)missingOwnerNext.Value!.Decision).Step.StageId.Should().Be("step_two");

        // Current owner_since cancels cleanly by token.
        var validCancel = await Bridge(cellB, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-own-step", Caller = CallerA, ElsaInstanceId = sStep.ElsaInstanceId, OwnerSince = newSince,
        }, default));
        validCancel.Ok.Should().BeTrue();

        // (b) Root respond: stale owner_since -> 409 run_replaced, wait stays open; current owner_since -> succeeds.
        var sQ = (await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-own-q", workflowId: "sample-own-q", startDevice: DeviceTag1), default))).Value!;
        var waitId = ((InternalCellDecision.AwaitHuman)sQ.Decision).Wait.WaitId;
        var contQ = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-own-q", Caller = CallerA, ElsaInstanceId = sQ.ElsaInstanceId, StartDevice = DeviceTag2,
        }, default))).Value!;

        var staleResp = await Bridge(cellA, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-own-q", Caller = CallerA, ElsaInstanceId = sQ.ElsaInstanceId,
            BookmarkToken = sQ.BookmarkToken, WaitId = waitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, OwnerSince = 0,
        }, default));
        (staleResp.Ok, staleResp.StatusCode, staleResp.Error).Should().Be((false, 409, "run_replaced"));
        fence.HasStoredInput(sQ.ElsaInstanceId).Should().BeFalse();

        var okResp = await Bridge(cellB, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-own-q", Caller = CallerA, ElsaInstanceId = sQ.ElsaInstanceId,
            BookmarkToken = sQ.BookmarkToken, WaitId = waitId,
            Choice = "approve", AnsweredBy = AnsweredBy.User, OwnerSince = contQ.OwnerSince,
        }, default));
        okResp.Ok.Should().BeTrue();

        // (c) Child of the run: root's owner_since counts for child next-step & cancel by token.
        var sParent = (await Bridge(cellA, b => b.StartOnceAsync(
            StartReq("run-own-child", workflowId: "sample-own-parent", startDevice: DeviceTag1), default))).Value!;
        var child = ((InternalCellDecision.SpawnSubWorkflows)sParent.Decision).Body.Children.Single();
        var contParent = (await Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-own-child", Caller = CallerA, ElsaInstanceId = sParent.ElsaInstanceId, StartDevice = DeviceTag2,
        }, default))).Value!;

        var staleChildNext = await Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-own-child", Caller = CallerA, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            OwnerSince = 0,
        }, default));
        (staleChildNext.Ok, staleChildNext.StatusCode, staleChildNext.Error).Should().Be((false, 409, "run_replaced"));

        var staleChildCancel = await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-own-child", Caller = CallerA, ElsaInstanceId = child.ElsaInstanceId, OwnerSince = 0,
        }, default));
        (staleChildCancel.Ok, staleChildCancel.StatusCode, staleChildCancel.Error).Should().Be((false, 409, "run_replaced"));

        // (d) Already-accepted receipt on a child sent again with old owner_since still returns its stored answer.
        var acceptedChildReq = new InternalCellNextStepRequest
        {
            RunId = "run-own-child", Caller = CallerA, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "step_one",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            OwnerSince = contParent.OwnerSince,
        };
        await KillAfterBookmarkClaimAsync(cellB, acceptedChildReq);
        // Take over the root again so the previous owner_since is now stale.
        var contParent2 = (await Bridge(cellA, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-own-child", Caller = CallerA, ElsaInstanceId = sParent.ElsaInstanceId, StartDevice = DeviceTag1,
        }, default))).Value!;
        contParent2.OwnerSince.Should().BeGreaterThan(contParent.OwnerSince!.Value);

        // Re-sending the exact already-accepted child receipt with the OLD owner_since returns its stored answer (step_two).
        var replayAccepted = await Bridge(cellB, b => b.NextStepAsync(acceptedChildReq, default));
        replayAccepted.Ok.Should().BeTrue($"{replayAccepted.StatusCode} {replayAccepted.Error}");
        ((InternalCellDecision.Execute)replayAccepted.Value!.Decision).Step.StageId.Should().Be("step_two");
    }

    [Test]
    public async Task Continue_and_next_step_concurrent_in_both_orders_enforce_owner_since()
    {
        var flow = TwoStepCatalogFlow("sample-conc-cn");

        // Order A: continue acquires instance lock first -> bumps owner_since; waiting next-step with old value gets 409 run_replaced.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var locks = new SharedInMemoryDistributedLockProvider();
            var fence = new InMemoryRunClaimFence();
            var ledger = new InMemoryWorkflowStartLedger();

            await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);
            await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow]);

            var started = (await Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-cn-a", workflowId: "sample-conc-cn", startDevice: DeviceTag1), default))).Value!;
            var instLockKey = WorkflowInstanceLock.KeyForInstance(started.ElsaInstanceId);
            var contIn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCont = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;

            locks.BeforeAcquire = k =>
            {
                if (k == instLockKey && Interlocked.Increment(ref count) == 2) nextWaiting.TrySetResult(true);
            };
            locks.AfterAcquire = k =>
            {
                if (k == instLockKey && Volatile.Read(ref count) == 1)
                {
                    contIn.TrySetResult(true);
                    releaseCont.Task.Wait(TimeSpan.FromSeconds(5));
                }
            };

            var tCont = Task.Run(() => Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-cn-a", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag2,
            }, default)));
            await contIn.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var tNext = Task.Run(() => Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-cn-a", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
                BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "step_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                OwnerSince = 0,
            }, default)));
            await nextWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseCont.TrySetResult(true);

            var rCont = await tCont.WaitAsync(TimeSpan.FromSeconds(5));
            var rNext = await tNext.WaitAsync(TimeSpan.FromSeconds(5));
            rCont.Ok.Should().BeTrue();
            (rNext.Ok, rNext.StatusCode, rNext.Error).Should().Be((false, 409, "run_replaced"));
            DesktopStepMailbox.Read(disk.Instances.List().Single(i => i.Id == started.ElsaInstanceId)
                .WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.StageId.Should().Be("step_one");
        }

        // Order B: next-step acquires instance lock first -> advances to step_two; waiting continue returns step_two with bumped owner_since.
        {
            var disk = new OverdueWaitRestartTests.Stores();
            var locks = new SharedInMemoryDistributedLockProvider();
            var fence = new InMemoryRunClaimFence();
            var ledger = new InMemoryWorkflowStartLedger();

            await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow]);
            await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow]);

            var started = (await Bridge(cellA, b => b.StartOnceAsync(
                StartReq("run-cn-b", workflowId: "sample-conc-cn", startDevice: DeviceTag1), default))).Value!;
            var instLockKey = WorkflowInstanceLock.KeyForInstance(started.ElsaInstanceId);
            var nextIn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNext = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var contWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;

            locks.BeforeAcquire = k =>
            {
                if (k == instLockKey && Interlocked.Increment(ref count) == 2) contWaiting.TrySetResult(true);
            };
            locks.AfterAcquire = k =>
            {
                if (k == instLockKey && Volatile.Read(ref count) == 1)
                {
                    nextIn.TrySetResult(true);
                    releaseNext.Task.Wait(TimeSpan.FromSeconds(5));
                }
            };

            var tNext = Task.Run(() => Bridge(cellA, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-cn-b", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId,
                BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = "step_one",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                OwnerSince = 0,
            }, default)));
            await nextIn.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var tCont = Task.Run(() => Bridge(cellB, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-cn-b", Caller = CallerA, ElsaInstanceId = started.ElsaInstanceId, StartDevice = DeviceTag2,
            }, default)));
            await contWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseNext.TrySetResult(true);

            var rNext = await tNext.WaitAsync(TimeSpan.FromSeconds(5));
            var rCont = await tCont.WaitAsync(TimeSpan.FromSeconds(5));
            rNext.Ok.Should().BeTrue();
            ((InternalCellDecision.Execute)rNext.Value!.Decision).Step.StageId.Should().Be("step_two");
            rCont.Ok.Should().BeTrue();
            ((InternalCellDecision.Execute)rCont.Value!.Decision).Step.StageId.Should().Be("step_two");
            rCont.Value.OwnerSince.Should().BeGreaterThan(0);
            rCont.Value.StartDevice.Should().Be(DeviceTag2);
        }
    }

    [Test]
    public async Task Continue_by_run_id_alone_checks_seat_and_returns_ownership_capabilities_and_children()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var childFlow = TwoStepCatalogFlow("sample-byid-child");
        var parentFlow = SubFlowFirstParent("sample-byid-parent", "sample-byid-child");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [childFlow]);
        await SeedDirectFlowAsync(cell, parentFlow);

        var caps = new List<string> { BrainCellCapabilities.TemporaryErrorRetry };
        var started = (await Bridge(cell, b => b.StartOnceAsync(
            StartReq("run-by-id", workflowId: "sample-byid-parent", capabilities: caps), default))).Value!;
        var expectedChild = ((InternalCellDecision.SpawnSubWorkflows)started.Decision).Body.Children.Single();

        // Another seat calling continue by run_id alone gets 404 unknown_instance.
        var otherSeat = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-by-id", Caller = CallerOtherSeat, ElsaInstanceId = null, StartDevice = DeviceTag2,
        }, default));
        (otherSeat.Ok, otherSeat.StatusCode, otherSeat.Error).Should().Be((false, 404, "unknown_instance"));

        // Owning seat calling continue through HTTP by run_id alone (no elsa_instance_id) gets 200 with
        // owner_since, capabilities, protocol_version, start_device, and the open children.
        var (status, json) = await HttpContinueAsync(cell, new InternalCellContinueRequest
        {
            RunId = "run-by-id", Caller = CallerA, ElsaInstanceId = null,
            StartDevice = DeviceTag2, Capabilities = caps,
        });
        status.Should().Be(200);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("elsa_instance_id").GetString().Should().Be(started.ElsaInstanceId);
        doc.RootElement.GetProperty("owner_since").GetInt64().Should().BeGreaterThan(0);
        doc.RootElement.GetProperty("start_device").GetString().Should().Be(DeviceTag2);
        doc.RootElement.GetProperty("protocol_version").GetString().Should().Be("v2");
        doc.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(BrainCellCapabilities.TemporaryErrorRetry);
        var children = doc.RootElement.GetProperty("decision").GetProperty("body").GetProperty("children");
        children.GetArrayLength().Should().Be(1);
        children[0].GetProperty("elsa_instance_id").GetString().Should().Be(expectedChild.ElsaInstanceId);
    }

    [Test]
    public async Task Seat_erasure_deletes_all_seat_start_records_and_erase_mark_refuses_start()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger();
        var eraseMark = new InMemorySeatEraseMark();
        var flow = SimpleCatalogFlow("sample-erase-del");

        await using var cell = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow], seatEraseMark: eraseMark);

        // Create one open run, one ended run, one 'creating' record without instance for CallerA, and one run for CallerOtherSeat.
        await Bridge(cell, b => b.StartOnceAsync(StartReq("run-erase-open", workflowId: "sample-erase-del"), default));
        var ended = (await Bridge(cell, b => b.StartOnceAsync(StartReq("run-erase-ended", workflowId: "sample-erase-del"), default))).Value!;
        (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-erase-ended", Caller = CallerA, ElsaInstanceId = ended.ElsaInstanceId,
        }, default))).Ok.Should().BeTrue();
        await ledger.TryCreateAsync("desktop", CallerA.TenantId, "run-erase-creating", CallerA.SeatId, Hash1, DeviceTag1,
            ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, CallerA.TenantId, "run-erase-creating"),
            null, null, "v2", default);
        await Bridge(cell, b => b.StartOnceAsync(StartReq("run-erase-other", caller: CallerOtherSeat, workflowId: "sample-erase-del"), default));

        // Erase CallerA's seat and activate the erase mark.
        eraseMark.Mark("desktop", CallerA.TenantId, CallerA.SeatId);
        var eraser = new BrainCellSeatEraser(
            cell.GetRequiredService<IServiceScopeFactory>(),
            cell.GetRequiredService<BrainCellOptions>(),
            NullLogger<BrainCellSeatEraser>.Instance);
        (await eraser.EraseAsync(CallerA, default)).Ok.Should().BeTrue();

        // Zero rows with CallerA's tenant and seat remain; CallerOtherSeat's row is untouched.
        ledger.Snapshot().Where(r => r.TenantId == CallerA.TenantId && r.SeatId == CallerA.SeatId).Should().BeEmpty();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-erase-other", default)).Should().NotBeNull();

        // Both plain START and START-once while the erase mark is active are refused and create nothing.
        var refusedOnce = await Bridge(cell, b => b.StartOnceAsync(StartReq("run-erase-new", workflowId: "sample-erase-del"), default));
        (refusedOnce.Ok, refusedOnce.StatusCode, refusedOnce.Error).Should().Be((false, 400, ElsaBrainCellBridgeService.SeatErasedError));
        var refusedPlain = await Bridge(cell, b => b.StartAsync(StartReq("run-erase-new2", workflowId: "sample-erase-del", startHash: null, startDevice: null), default));
        (refusedPlain.Ok, refusedPlain.StatusCode, refusedPlain.Error).Should().Be((false, 400, ElsaBrainCellBridgeService.SeatErasedError));
        ledger.Snapshot().Where(r => r.TenantId == CallerA.TenantId && r.SeatId == CallerA.SeatId).Should().BeEmpty();
    }

    [Test]
    public async Task Ended_start_records_expire_30_days_after_end_concurrent_cleanup_is_safe_and_open_runs_over_90_days_stay()
    {
        // Verify default retention setting is 30 days and configurable via env/config.
        BrainCellOptions.DefaultStartRecordRetentionDays.Should().Be(30);
        var customCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BrainCell:Enabled"] = "true",
                ["BrainCell:Pool"] = "desktop",
                ["BrainCell:CellId"] = "c1",
                ["BrainCell:Key"] = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                ["BrainCell:StartRecordRetentionDays"] = "45",
            }).Build();
        BrainCellOptions.FromConfiguration(customCfg).StartRecordRetentionDays.Should().Be(45);

        var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var disk = new OverdueWaitRestartTests.Stores();
        var locks = new SharedInMemoryDistributedLockProvider();
        var fence = new InMemoryRunClaimFence();
        var ledger = new InMemoryWorkflowStartLedger(clock);
        var flow = TwoStepCatalogFlow("sample-ret-ended");

        await using var cellA = await StartCellAsync(disk, locks, fence, ledger, "cell-a", extraFlows: [flow], time: clock);
        await using var cellB = await StartCellAsync(disk, locks, fence, ledger, "cell-b", extraFlows: [flow], time: clock);

        // Day 0: start 4 runs:
        //  1. run-ret-open-100d: stays OPEN for > 90 days (100 days).
        //  2. run-ret-end-early-1: ended on Day 0 -> expired by Day 100 (> 30 days after end).
        //  3. run-ret-end-late: started on Day 0, ended on Day 85 -> only 15 days after end on Day 100 (kept: counted from end, not start).
        //  4. run-ret-end-early-2: ended on Day 0 -> also expired, tests concurrent cleanup across both cells.
        await Bridge(cellA, b => b.StartOnceAsync(StartReq("run-ret-open-100d", workflowId: "sample-ret-ended"), default));
        var rEarly1 = (await Bridge(cellA, b => b.StartOnceAsync(StartReq("run-ret-end-early-1", workflowId: "sample-ret-ended"), default))).Value!;
        var rEarly2 = (await Bridge(cellA, b => b.StartOnceAsync(StartReq("run-ret-end-early-2", workflowId: "sample-ret-ended"), default))).Value!;
        var rLate = (await Bridge(cellA, b => b.StartOnceAsync(StartReq("run-ret-end-late", workflowId: "sample-ret-ended"), default))).Value!;

        (await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-ret-end-early-1", Caller = CallerA, ElsaInstanceId = rEarly1.ElsaInstanceId }, default))).Ok.Should().BeTrue();
        (await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-ret-end-early-2", Caller = CallerA, ElsaInstanceId = rEarly2.ElsaInstanceId }, default))).Ok.Should().BeTrue();

        // Day 85: end run-ret-end-late (85 days after start).
        clock.Advance(TimeSpan.FromDays(85));
        (await Bridge(cellA, b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-ret-end-late", Caller = CallerA, ElsaInstanceId = rLate.ElsaInstanceId }, default))).Ok.Should().BeTrue();

        // Move to Day 100 (100 days after start; 100 days after early end; 15 days after late end).
        clock.Advance(TimeSpan.FromDays(15));
        var openInst = disk.Instances.List().Single(i => i.CorrelationId == "run-ret-open-100d");
        openInst.UpdatedAt = clock.GetUtcNow(); // open run actively maintained for 100 days

        // Run parked-run / start-record cleanup on BOTH cells concurrently!
        var sweepA = new BrainCellParkedRunService(
            cellA.GetRequiredService<IServiceScopeFactory>(),
            cellA.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        var sweepB = new BrainCellParkedRunService(
            cellB.GetRequiredService<IServiceScopeFactory>(),
            cellB.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);

        await Task.WhenAll(sweepA.SweepOnceAsync(default), sweepB.SweepOnceAsync(default));

        // Early-ended records (> 30 days since end) are deleted.
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-end-early-1", default)).Should().BeNull();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-end-early-2", default)).Should().BeNull();

        // Late-ended record (100 days since start, but only 15 days since end) is KEPT!
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-end-late", default)).Should().NotBeNull(
            "retention must count 30 days from the END of the run, not from start");

        // Open run older than 90 days keeps its record!
        var openRec = await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-open-100d", default);
        openRec.Should().NotBeNull("an open run older than 90 days must keep its start record");
        openRec!.State.Should().Be(StartLedgerState.Created);

        // Advance 16 more days (31 days after run-ret-end-late ended) -> now run-ret-end-late is pruned, open run STILL stays.
        clock.Advance(TimeSpan.FromDays(16));
        openInst.UpdatedAt = clock.GetUtcNow();
        await sweepA.SweepOnceAsync(default);
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-end-late", default)).Should().BeNull();
        (await ledger.FindAsync("desktop", CallerA.TenantId, "run-ret-open-100d", default)).Should().NotBeNull();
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
        public Task<(StartLedgerRecord Record, bool Inserted)> TryCreateAsync(string pool, string tenantId, string runId, string seatId, string? startHash, string? startDevice, string instanceId, string? definitionVersionId, IReadOnlyList<string>? capabilities, string? protocolVersion, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> TryUpdateCreatingAsync(string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId, CancellationToken ct, IReadOnlyList<string>? capabilities = null, string? protocolVersion = null) => throw new NotImplementedException();
        public Task<bool> TryMarkCreatedAsync(string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct, string? startDevice = null, string? definitionVersionId = null, IReadOnlyList<string>? capabilities = null, string? protocolVersion = null) => throw new NotImplementedException();
        public Task<StartLedgerRecord?> AdvanceOwnershipAsync(string pool, string tenantId, string runId, string? startDevice, long nowMs, long? gatewayOwnerSince, string? firstBookmarkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<StartLedgerRecord> TryAdoptAsync(string pool, string tenantId, string runId, string seatId, string instanceId, string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct, IReadOnlyList<string>? capabilities = null, string? protocolVersion = null, string? startDevice = null, long ownerSince = 0) => throw new NotImplementedException();
        public Task AdoptOrMarkEndedAsync(string pool, string tenantId, string runId, string seatId, string instanceId, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> PruneEndedRecordsAsync(DateTimeOffset endedBefore, int batchSize, CancellationToken ct) => throw new NotImplementedException();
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

    private static async Task<(int Status, string Body)> HttpStartOnceAsync(ServiceProvider cell, InternalCellStartRequest req)
    {
        using var scope = cell.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var bodyBytes = Encoding.UTF8.GetBytes(BrainCellWire.Serialize(req));
        http.Items[BrainCellAuthFilter.BodyItem] = bodyBytes;
        http.Items[BrainCellAuthFilter.TenantItem] = req.Caller.TenantId;
        var responseStream = new MemoryStream();
        http.Response.Body = responseStream;

        var result = await BrainCellEndpoints.StartOnce(
            http,
            scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(),
            scope.ServiceProvider.GetRequiredService<BrainCellOptions>(),
            default);
        await result.ExecuteAsync(http);
        responseStream.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(responseStream).ReadToEndAsync());
    }

    private static async Task<(int Status, string Body)> HttpContinueAsync(ServiceProvider cell, InternalCellContinueRequest req)
    {
        using var scope = cell.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var bodyBytes = Encoding.UTF8.GetBytes(BrainCellWire.Serialize(req));
        http.Items[BrainCellAuthFilter.BodyItem] = bodyBytes;
        http.Items[BrainCellAuthFilter.TenantItem] = req.Caller.TenantId;
        var responseStream = new MemoryStream();
        http.Response.Body = responseStream;

        var result = await BrainCellEndpoints.Continue(
            http,
            scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(),
            scope.ServiceProvider.GetRequiredService<BrainCellOptions>(),
            default);
        await result.ExecuteAsync(http);
        responseStream.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(responseStream).ReadToEndAsync());
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset value) => _now = value;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class InMemorySeatEraseMark : IBrainCellSeatEraseMark
    {
        private readonly ConcurrentDictionary<(string Pool, string TenantId, string SeatId), byte> _erased = new();
        public void Mark(string pool, string tenantId, string seatId) => _erased[(pool, tenantId, seatId)] = 1;
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct)
            => Task.FromResult(_erased.ContainsKey((pool, tenantId, seatId)));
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
        IBrainCellSeatLock? seatLock = null,
        IBrainCellSeatEraseMark? seatEraseMark = null,
        TimeProvider? time = null,
        int? startRecordRetentionDays = null)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(sharedLocks);
        services.AddSingleton(claimFence);
        services.AddSingleton(startLedger);
        if (seatLock is not null) services.AddSingleton(seatLock);
        if (seatEraseMark is not null) services.AddSingleton(seatEraseMark);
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
            StartRecordRetentionDays = startRecordRetentionDays ?? BrainCellOptions.DefaultStartRecordRetentionDays,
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
        public Action<string>? AfterAcquire { get; set; }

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
                owner.AfterAcquire?.Invoke(name);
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
                owner.AfterAcquire?.Invoke(name);
                return h;
            }

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!gate.Wait(timeout, ct)) return null;
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                owner.AfterAcquire?.Invoke(name);
                return h;
            }

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                owner.BeforeAcquire?.Invoke(name);
                if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false)) return null;
                owner.AcquiredLockNames.Enqueue(name);
                var h = new Handle(gate);
                owner._activeHandles.Add(h);
                owner.AfterAcquire?.Invoke(name);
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
