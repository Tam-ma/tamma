using System.Text.Json;
using Elsa.Agents;
using Elsa.Agents.Persistence.EFCore;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Requests;
using Elsa.Workflows.Runtime.Responses;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Elsa 3.11+ persists a <c>Running/Pending</c> (<c>IsExecuting=true</c>) row before the first
/// activity runs. These tests verify <see cref="BrainCellWorkflowRestarter"/>,
/// <see cref="TammaWorkflowStartPersistence"/>, and <see cref="ElsaBrainCellBridgeService"/>
/// across retries, never-retried runs, restarter-vs-retry races, orderly shutdown drain deadline
/// breaches (<c>SubStatus=Interrupted, IsExecuting=false</c>), mid-execution kills, ambiguous or
/// corrupt root/child snapshots, BrainCell sub-flow children, and non-BrainCell
/// <c>DispatchWorkflow</c> children with allowlisted typed inputs and parent completion.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellStartRecoveryTests
{
    private const CellPool Pool = CellPool.Saas;

    private static BrainFlowFile SampleFlowWithRequiredInput(string id = "plan") =>
        SampleSubFlows.File(id, Flow("""
            "inputs": { "mode": ["alpha", "beta"] }
            """,
            S("beta_stage", """ "when": [{ "input": "mode", "in": ["beta"] }], "routes": { "pass": "complete" } """),
            S("alpha_stage", """ "routes": { "pass": "complete" } """)));

    private static InternalCellStartRequest MakeStartRequest(string flowId, string runId, Dictionary<string, string>? inputs = null)
    {
        var r = StartRequest(flowId, Pool);
        return new InternalCellStartRequest
        {
            RunId = runId,
            Caller = r.Caller,
            WorkflowId = flowId,
            Issue = r.Issue,
            ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities,
            RunContext = r.RunContext,
            Inputs = inputs,
        };
    }

    private static async Task<WorkflowInstance> InsertHalfMadePendingRowAsync(
        IServiceProvider sp,
        string definitionId,
        string runId,
        InternalCaller caller,
        string? instanceId = null,
        string? parentInstanceId = null,
        bool stampInitialSnapshot = true,
        Action<WorkflowInstance>? mutate = null)
    {
        using var scope = sp.CreateScope();
        var defs = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        var def = (await defs.FindManyAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = definitionId,
            VersionOptions = Elsa.Common.Models.VersionOptions.Published,
        })).First();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var id = instanceId ?? Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.AddMinutes(-20);
        var props = new Dictionary<string, object>
        {
            ["Tamma:BrainCell:TenantId"] = caller.TenantId,
            ["Tamma:BrainCell:SeatId"] = caller.SeatId,
            ["Tamma:BrainCell:Pool"] = Pool.ToWire(),
            ["Tamma:BrainCell:RunId"] = runId,
            ["Tamma:BrainCell:WorkflowId"] = definitionId,
            [DesktopStepMailbox.FlowIdProperty] = definitionId,
        };
        if (stampInitialSnapshot)
            props[TammaWorkflowStartPersistence.InitialStartSnapshotPropertyKey] = "true";

        var state = new WorkflowState
        {
            Id = id,
            DefinitionId = def.DefinitionId,
            DefinitionVersionId = def.Id,
            DefinitionVersion = def.Version,
            CorrelationId = runId,
            ParentWorkflowInstanceId = parentInstanceId,
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Pending,
            IsExecuting = true,
            CreatedAt = now,
            UpdatedAt = now,
            Properties = props,
        };
        var row = new WorkflowInstance
        {
            Id = id,
            DefinitionId = def.DefinitionId,
            DefinitionVersionId = def.Id,
            Version = def.Version,
            CorrelationId = runId,
            ParentWorkflowInstanceId = parentInstanceId,
            Status = WorkflowStatus.Running,
            SubStatus = WorkflowSubStatus.Pending,
            IsExecuting = true,
            CreatedAt = now,
            UpdatedAt = now,
            WorkflowState = state,
        };
        mutate?.Invoke(row);
        await store.AddAsync(row);
        return row;
    }

    [Test]
    public async Task InterruptedStart_ClientRetryBeforeRestarter_RemovesPendingRowAndStartsCleanly()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var req = MakeStartRequest(flow.FlowId, "run-retry-before",
            inputs: new Dictionary<string, string> { ["mode"] = "beta" });

        var halfMade = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, req.RunId, req.Caller);

        var res = await cell.Bridge(b => b.StartAsync(req, default));
        res.Ok.Should().BeTrue($"retry should succeed, got {res.StatusCode} {res.Error}");
        res.Value!.ElsaInstanceId.Should().NotBe(halfMade.Id);
        var exec = res.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        exec.Step.StageId.Should().Be("beta_stage", "real start input mode=beta must reach Init");

        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var all = (await store.FindManyAsync(new WorkflowInstanceFilter { CorrelationId = req.RunId })).ToList();
        all.Should().HaveCount(1);
        all[0].Id.Should().Be(res.Value.ElsaInstanceId);
        all[0].SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        all[0].WorkflowState.Properties.Should().NotContainKey(
            TammaWorkflowStartPersistence.InitialStartSnapshotPropertyKey,
            "initial snapshot marker must not remain after first real commit");
        DesktopEventLedger.ReadEvents(all[0].WorkflowState)
            .Count(e => e.Kind == DesktopRunEventKinds.RunStarted).Should().Be(1);
    }

    [Test]
    public async Task InterruptedStart_RestarterRunsFirst_DeletesPendingRow_AndClientRetrySucceeds()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var req = MakeStartRequest(flow.FlowId, "run-restarter-first",
            inputs: new Dictionary<string, string> { ["mode"] = "beta" });

        var halfMade = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, req.RunId, req.Caller);

        using (var scope = cell.Services.CreateScope())
        {
            var restarter = scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>();
            await restarter.RestartWorkflowAsync(halfMade.Id);
        }

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = halfMade.Id })).Should().BeNull(
                "BrainCellWorkflowRestarter must delete abandoned proven initial-snapshot Pending rows instead of faulting them");
        }

        var res = await cell.Bridge(b => b.StartAsync(req, default));
        res.Ok.Should().BeTrue($"retry after restarter must succeed, got {res.StatusCode} {res.Error}");
        var exec = res.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        exec.Step.StageId.Should().Be("beta_stage");
    }

    [Test]
    public async Task InterruptedStart_ClientNeverRetries_HiddenFromActiveAndOpen_AndRemovedByRestarter()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var caller = Caller(Pool);
        var halfMade = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, "run-abandoned", caller);

        // Even before RestartInterruptedWorkflowsTask sweeps, /active and /open must not surface a proven first snapshot.
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default));
        active.Ok.Should().BeTrue();
        active.Value!.Runs.Should().BeEmpty();
        active.Value.More.Should().BeFalse("unstarted Pending row must not trigger More=true");

        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default));
        open.Ok.Should().BeTrue();
        open.Value!.Runs.Should().BeEmpty();

        // Once RestartInterruptedWorkflowsTask runs, the half-made row is deleted from storage.
        using (var scope = cell.Services.CreateScope())
        {
            var restarter = scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>();
            await restarter.RestartWorkflowAsync(halfMade.Id);
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindManyAsync(new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Running }))
                .Should().BeEmpty();
        }
    }

    [Test]
    public async Task InterruptedStart_RestarterAndClientRetryAtSameMoment_ProducesExactlyOneRun()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var req = MakeStartRequest(flow.FlowId, "run-race",
            inputs: new Dictionary<string, string> { ["mode"] = "beta" });

        var halfMade = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, req.RunId, req.Caller);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarterTask = Task.Run(async () =>
        {
            await gate.Task;
            using var scope = cell.Services.CreateScope();
            var restarter = scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>();
            await restarter.RestartWorkflowAsync(halfMade.Id);
        });
        var retryTask = Task.Run(async () =>
        {
            await gate.Task;
            return await cell.Bridge(b => b.StartAsync(req, default));
        });

        gate.SetResult();
        await Task.WhenAll(restarterTask, retryTask);

        var res = await retryTask;
        res.Ok.Should().BeTrue($"concurrent retry must succeed, got {res.StatusCode} {res.Error}");
        var exec = res.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        exec.Step.StageId.Should().Be("beta_stage");

        using var verifyScope = cell.Services.CreateScope();
        var store = verifyScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var all = (await store.FindManyAsync(new WorkflowInstanceFilter { CorrelationId = req.RunId })).ToList();
        all.Should().HaveCount(1);
        all[0].SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        all[0].WorkflowState.Incidents.Should().BeEmpty();
    }

    [Test]
    public async Task OrderlyStopDeadlineBreach_AndMidExecutionKill_ArePassedThroughToInnerRestarter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<SimpleFinishWorkflow>();
        });
        services.AddBrainCellStartRecovery();

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        var drainedId = Guid.NewGuid().ToString("N");
        var killedId = Guid.NewGuid().ToString("N");
        using (var setupScope = sp.CreateScope())
        {
            var scopedSp = setupScope.ServiceProvider;
            var defs = scopedSp.GetRequiredService<IWorkflowDefinitionService>();
            var graph = (await defs.FindWorkflowGraphAsync(SimpleFinishWorkflow.DefId, Elsa.Common.Models.VersionOptions.Published))!;
            var store = scopedSp.GetRequiredService<IWorkflowInstanceStore>();
            var mapper = scopedSp.GetRequiredService<Elsa.Workflows.Management.Mappers.WorkflowStateMapper>();
            var extractor = scopedSp.GetRequiredService<IWorkflowStateExtractor>();

            // 1) Orderly stop that hits its drain deadline: TryMarkInterruptedAsync sets
            //    Status=Running, SubStatus=Interrupted, IsExecuting=false.
            //    InterruptedRecoveryScanner must NOT be swallowed by BrainCellWorkflowRestarter.
            var drainedWec = await WorkflowExecutionContext.CreateAsync(scopedSp, graph, drainedId, correlationId: "corr-drain");
            drainedWec.ScheduleWorkflow();
            var drainedState = extractor.Extract(drainedWec);
            drainedState.SubStatus = WorkflowSubStatus.Executing;
            drainedState.IsExecuting = true;
            await store.AddAsync(mapper.Map(drainedState)!);

            var marked = await store.TryMarkInterruptedAsync(drainedId);
            marked.Should().BeTrue();
            var afterMark = (await store.FindAsync(new WorkflowInstanceFilter { Id = drainedId }))!;
            afterMark.Status.Should().Be(WorkflowStatus.Running);
            afterMark.SubStatus.Should().Be(WorkflowSubStatus.Interrupted);
            afterMark.IsExecuting.Should().BeFalse("Elsa marks deadline-breached runs IsExecuting=false");

            // 2) Hard kill mid-execution: Status=Running, SubStatus=Executing, IsExecuting=true.
            var killedWec = await WorkflowExecutionContext.CreateAsync(scopedSp, graph, killedId, correlationId: "corr-kill");
            killedWec.ScheduleWorkflow();
            var killedState = extractor.Extract(killedWec);
            killedState.SubStatus = WorkflowSubStatus.Executing;
            killedState.IsExecuting = true;
            await store.AddAsync(mapper.Map(killedState)!);
        }

        using (var scope = sp.CreateScope())
        {
            var scanner = scope.ServiceProvider.GetRequiredService<IInterruptedRecoveryScanner>();
            var requeued = await scanner.ScanAndRequeueAsync(default);
            requeued.Should().Be(1);
        }

        var drainedFinal = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, drainedId, TimeSpan.FromSeconds(10));
        drainedFinal.Status.Should().Be(WorkflowStatus.Finished);
        drainedFinal.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        drainedFinal.Output["done"]?.ToString().Should().Be("ok");

        using (var scope = sp.CreateScope())
        {
            var restarter = scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>();
            await restarter.RestartWorkflowAsync(killedId);
        }

        var killedFinal = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, killedId, TimeSpan.FromSeconds(10));
        killedFinal.Status.Should().Be(WorkflowStatus.Finished);
        killedFinal.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        killedFinal.Output["done"]?.ToString().Should().Be("ok");
    }

    [Test]
    public async Task AmbiguousOrCorruptPendingRoot_IsKeptAndReported_NeverSilentlyDeleted()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var caller = Caller(Pool);

        // Case A: Pending row WITHOUT InitialStartSnapshotPropertyKey (cannot prove no work ran).
        var noMarker = await InsertHalfMadePendingRowAsync(
            cell.Services, flow.FlowId, "run-no-marker", caller, stampInitialSnapshot: false);

        // Case B: Pending row WITH corrupt/unreadable directive JSON (even if marker present).
        var corruptDirective = await InsertHalfMadePendingRowAsync(
            cell.Services, flow.FlowId, "run-corrupt-dir", caller, stampInitialSnapshot: true,
            mutate: r => r.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{not-valid-json");

        // Case C: Pending row WITH ExecutionLogSequence > 0 (work already started).
        var withProgress = await InsertHalfMadePendingRowAsync(
            cell.Services, flow.FlowId, "run-progress", caller, stampInitialSnapshot: true,
            mutate: r => r.WorkflowState.ExecutionLogSequence = 1);

        // Case D: Pending row WITH a stored bookmark in IBookmarkStore.
        var withBookmark = await InsertHalfMadePendingRowAsync(
            cell.Services, flow.FlowId, "run-with-bm", caller, stampInitialSnapshot: true);
        using (var scope = cell.Services.CreateScope())
        {
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            await bmStore.SaveAsync(new StoredBookmark
            {
                Id = "bm-ambiguous-root",
                ActivityTypeName = "Tamma.BrainCell.WaitForDesktopStepActivity",
                Hash = "h",
                WorkflowInstanceId = withBookmark.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        // Restarter must NOT delete any of the four ambiguous rows.
        using (var scope = cell.Services.CreateScope())
        {
            var restarter = scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>();
            foreach (var row in new[] { noMarker, corruptDirective, withProgress, withBookmark })
                await restarter.RestartWorkflowAsync(row.Id);
        }

        // OpenRunsAsync must NOT silently hide ambiguous Pending rows.
        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default));
        open.Ok.Should().BeTrue();
        open.Value!.Runs.Select(r => r.RunId).Should().Contain(new[] { "run-no-marker", "run-corrupt-dir", "run-progress" });

        // StartAsync retry must keep each ambiguous row intact, report 409 run_ambiguous (not 500),
        // and surface the ambiguous count in /internal/brain/v1/health.
        foreach (var (runId, rowId) in new[]
        {
            ("run-no-marker", noMarker.Id),
            ("run-corrupt-dir", corruptDirective.Id),
            ("run-progress", withProgress.Id),
            ("run-with-bm", withBookmark.Id),
        })
        {
            var retry = await cell.Bridge(b => b.StartAsync(
                MakeStartRequest(flow.FlowId, runId, new Dictionary<string, string> { ["mode"] = "beta" }), default));
            retry.Ok.Should().BeFalse($"ambiguous row {runId} must not be deleted/overwritten");
            retry.StatusCode.Should().Be(409, $"ambiguous row {runId} must return 409 run_ambiguous instead of 500");
            retry.Error.Should().Be("run_ambiguous");

            using var verifyScope = cell.Services.CreateScope();
            var store = verifyScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = rowId })).Should().NotBeNull(
                $"ambiguous row {runId} must be preserved for inspection");
        }

        var tracker = cell.Services.GetRequiredService<BrainCellAmbiguousRunTracker>();
        tracker.Count.Should().BeGreaterOrEqualTo(4);
        var health = (Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<Dictionary<string, object?>>)BrainCellEndpoints.Health(
            cell.Services.GetRequiredService<BrainCellOptions>(),
            cell.Services.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>(),
            cell.Services.GetRequiredService<Tamma.ElsaServer.WorkflowSeedReadiness>(),
            tracker);
        health.Value!["ambiguous_runs"].Should().Be(tracker.Count);
    }

    [Test]
    public async Task OrderlyStopDeadlineBreach_DuringFirstStartOfMarkedBrainRun_NeedsInput_DeletesMarkedRow_AndClientRetrySucceeds()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);

        // Case 1: Orderly shutdown drain deadline turns marked Pending row into
        // SubStatus=Interrupted, IsExecuting=false via TryMarkInterruptedAsync;
        // InterruptedRecoveryScanner runs BEFORE client retries.
        var req1 = MakeStartRequest(flow.FlowId, "run-drain-scanner-first",
            inputs: new Dictionary<string, string> { ["mode"] = "beta" });
        var half1 = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, req1.RunId, req1.Caller);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.TryMarkInterruptedAsync(half1.Id)).Should().BeTrue();
            var afterMark = (await store.FindAsync(new WorkflowInstanceFilter { Id = half1.Id }))!;
            afterMark.SubStatus.Should().Be(WorkflowSubStatus.Interrupted);
            afterMark.IsExecuting.Should().BeFalse();

            var scanner = scope.ServiceProvider.GetRequiredService<IInterruptedRecoveryScanner>();
            await scanner.ScanAndRequeueAsync(default);

            (await store.FindAsync(new WorkflowInstanceFilter { Id = half1.Id })).Should().BeNull(
                "marked initial snapshot turned Interrupted by orderly stop must be deleted, not restarted without input");
        }

        var res1 = await cell.Bridge(b => b.StartAsync(req1, default));
        res1.Ok.Should().BeTrue($"client retry must succeed, got {res1.StatusCode} {res1.Error}");
        res1.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Subject.Step.StageId.Should().Be("beta_stage", "input mode=beta must be used on retry");

        // Case 2: Client retries BEFORE scanner after TryMarkInterruptedAsync turned marked Pending into Interrupted.
        var req2 = MakeStartRequest(flow.FlowId, "run-drain-retry-first",
            inputs: new Dictionary<string, string> { ["mode"] = "beta" });
        var half2 = await InsertHalfMadePendingRowAsync(cell.Services, flow.FlowId, req2.RunId, req2.Caller);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.TryMarkInterruptedAsync(half2.Id)).Should().BeTrue();
        }

        var res2 = await cell.Bridge(b => b.StartAsync(req2, default));
        res2.Ok.Should().BeTrue($"client retry before scanner must succeed, got {res2.StatusCode} {res2.Error}");
        res2.Value!.ElsaInstanceId.Should().NotBe(half2.Id);
        res2.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Subject.Step.StageId.Should().Be("beta_stage");
    }

    [Test]
    public async Task AmbiguousOrCorruptSubFlowChild_WithCorruptDirectiveOrWrongParent_IsKeptWithBookmarksAndReported()
    {
        var childFlow = SampleSubFlows.File("sample-child-guard", Flow("""
            "outcomes": {"found": "complete", "missing": "escalate"}
            """, S("look")), Contract);
        var parentFlow = SampleSubFlows.File("parent-guard", Flow("",
            S("first"),
            Sub("run", "sample-child-guard", """ "routes": { "found": "complete", "missing": "escalate", "completed": "complete", "escalated": "escalate", "halted": "halt" } """,
                inputs: """{"target": "child-input-alpha"}""")));

        await using var cell = await BuildCellAsync(Pool, [parentFlow, childFlow]);
        var req = MakeStartRequest(parentFlow.FlowId, "run-corrupt-child");

        var first = await cell.Bridge(b => b.StartAsync(req, default));
        first.Ok.Should().BeTrue();

        // Crash right after the child starts and before parent records ChildInstanceIds.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new InvalidOperationException("simulated crash");
            var crashed = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = req.RunId,
                Caller = req.Caller,
                ElsaInstanceId = first.Value!.ElsaInstanceId,
                BookmarkToken = first.Value.BookmarkToken,
                StepSeq = 1,
                StageId = "first",
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            }, default);
            crashed.Ok.Should().BeFalse();
            crashed.Error.Should().Be("fan_out_failed");
        }

        // Locate the started child and corrupt its directive JSON while keeping its real bookmark intact.
        string childId;
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var child = (await store.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { first.Value!.ElsaInstanceId } })).Single();
            childId = child.Id;
            child.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{corrupt-json";
            await store.SaveAsync(child);
        }

        // Replay via StartAsync -> SpawnSubFlowAsync must NOT delete the child or its bookmarks,
        // and must return 409 run_ambiguous (not 500).
        var retry = await cell.Bridge(b => b.StartAsync(req, default));
        retry.Ok.Should().BeFalse();
        retry.StatusCode.Should().Be(409);
        retry.Error.Should().Be("run_ambiguous");

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = childId })).Should().NotBeNull(
                "corrupt-directive child must be kept untouched");
            (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = childId })).Should().NotBeEmpty(
                "corrupt-directive child's bookmarks must not be deleted");

            // Also verify wrong-parent identity mismatch refuses to delete even a Pending initial snapshot.
            var child = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
            child.ParentWorkflowInstanceId = "some-other-parent";
            child.SubStatus = WorkflowSubStatus.Pending;
            child.IsExecuting = true;
            child.WorkflowState.ParentWorkflowInstanceId = "some-other-parent";
            child.WorkflowState.SubStatus = WorkflowSubStatus.Pending;
            child.WorkflowState.IsExecuting = true;
            child.WorkflowState.Properties.Remove(DesktopStepMailbox.DirectiveProperty);
            child.WorkflowState.Properties.Remove(DesktopStepMailbox.EventsProperty);
            child.WorkflowState.Properties[TammaWorkflowStartPersistence.InitialStartSnapshotPropertyKey] = "true";
            child.WorkflowState.Bookmarks.Clear();
            child.WorkflowState.ActivityExecutionContexts.Clear();
            child.WorkflowState.ExecutionLogSequence = 0;
            await store.SaveAsync(child);
        }

        var wrongParentRetry = await cell.Bridge(b => b.StartAsync(req, default));
        wrongParentRetry.Ok.Should().BeFalse();
        wrongParentRetry.StatusCode.Should().Be(409);
        wrongParentRetry.Error.Should().Be("run_ambiguous");

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = childId })).Should().NotBeNull(
                "child with mismatched ParentWorkflowInstanceId must never be deleted");
        }
    }

    [Test]
    public async Task InterruptedSubFlowChildStart_RestarterDeletesHalfMadeChild_AndParentRecoverySpawnsOneChild()
    {
        var childFlow = SampleSubFlows.File("sample-child-rec", Flow("""
            "outcomes": {"found": "complete", "missing": "escalate"}
            """, S("look")), Contract);
        var parentFlow = SampleSubFlows.File("parent-rec", Flow("",
            S("first"),
            Sub("run", "sample-child-rec", """ "routes": { "found": "complete", "missing": "escalate", "completed": "complete", "escalated": "escalate", "halted": "halt" } """,
                inputs: """{"target": "child-input-alpha"}""")));

        await using var cell = await BuildCellAsync(Pool, [parentFlow, childFlow]);
        var req = MakeStartRequest(parentFlow.FlowId, "run-subflow-rec");

        var first = await cell.Bridge(b => b.StartAsync(req, default));
        first.Ok.Should().BeTrue($"initial start failed: {first.StatusCode} {first.Error}");
        var step = first.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        step.Step.StageId.Should().Be("first");

        var next = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = req.RunId,
            Caller = req.Caller,
            ElsaInstanceId = first.Value.ElsaInstanceId,
            BookmarkToken = first.Value.BookmarkToken,
            StepSeq = 1,
            StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
        }, default));
        next.Ok.Should().BeTrue($"parent advance to sub_flow failed: {next.StatusCode} {next.Error}");
        var spawned = next.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawned.Children.Should().HaveCount(1);
        spawned.Children[0].Inputs.Should().ContainKey("target").WhoseValue.Should().Be("child-input-alpha");

        // Proven initial-snapshot Pending BrainCell child (never reached directive) is deleted by restarter.
        var halfChild = await InsertHalfMadePendingRowAsync(
            cell.Services, childFlow.FlowId, req.RunId, req.Caller, parentInstanceId: first.Value.ElsaInstanceId);
        using (var scope = cell.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>().RestartWorkflowAsync(halfChild.Id);
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            (await store.FindAsync(new WorkflowInstanceFilter { Id = halfChild.Id })).Should().BeNull();
        }
    }

    [Test]
    public async Task InterruptedNonBrainDispatchWorkflowChild_AllInputsAllowlisted_RecoversTypedInputs_AndParentFinishes()
    {
        var interceptedChildId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<NonBrainAllowlistedParentWorkflow>();
            elsa.AddWorkflow<NonBrainChildWorkflow>();
        });
        services.AddBrainCellStartRecovery();

        DecorateDispatcherForFirstChildKill(services, NonBrainChildWorkflow.DefId, interceptedChildId);

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        var runtime = sp.GetRequiredService<IWorkflowRuntime>();
        var parentClient = await runtime.CreateClientAsync();
        await parentClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(NonBrainAllowlistedParentWorkflow.DefId),
            CorrelationId = "corr-parent-child-allowlisted",
        });

        var childId = await interceptedChildId.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var parentBefore = await parentClient.ExportStateAsync();
        parentBefore.Status.Should().Be(WorkflowStatus.Running);
        parentBefore.SubStatus.Should().Be(WorkflowSubStatus.Suspended);

        // Verify the transient Pending row persisted all allowlisted typed inputs and NO omitted marker.
        using (var scope = sp.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var pending = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
            pending.SubStatus.Should().Be(WorkflowSubStatus.Pending);
            pending.IsExecuting.Should().BeTrue();
            pending.WorkflowState.Input.Should().ContainKeys("ParentInstanceId", "repository", "issueNumber", "draft", "addLabels");
            pending.WorkflowState.Properties.Should().NotContainKey(TammaWorkflowStartPersistence.OmittedStartInputsPropertyKey);
        }

        using (var scope = sp.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>().RestartWorkflowAsync(childId);

        var finalChild = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, childId, TimeSpan.FromSeconds(10));
        finalChild.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        finalChild.Incidents.Should().BeEmpty();
        finalChild.Output["summary"]?.ToString().Should().Be("acme/app#42:True:tamma:triaging");
        finalChild.Input.Should().NotContainKey("repository", "transient start input is not kept past first commit");
        finalChild.Input.Should().NotContainKey("issueNumber");

        var finalParent = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, parentClient.WorkflowInstanceId, TimeSpan.FromSeconds(10));
        finalParent.Status.Should().Be(WorkflowStatus.Finished);
        finalParent.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        finalParent.Incidents.Should().BeEmpty();
        finalParent.Output["parentResult"]?.ToString().Should().Be("parent-got:acme/app#42:True:tamma:triaging");
    }

    [Test]
    public async Task InterruptedNonBrainDispatchWorkflowChild_WithOmittedInputs_FaultsVisiblyWithNamesOnly_NeverRestartsEmpty_AndParentSeesFailure()
    {
        var interceptedChildId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var childBodyExecuted = false;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<Action>(() => childBodyExecuted = true);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<NonBrainOmittedInputParentWorkflow>();
            elsa.AddWorkflow<NonBrainOmittedInputChildWorkflow>();
        });
        services.AddBrainCellStartRecovery();

        DecorateDispatcherForFirstChildKill(services, NonBrainOmittedInputChildWorkflow.DefId, interceptedChildId);

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        var runtime = sp.GetRequiredService<IWorkflowRuntime>();
        var parentClient = await runtime.CreateClientAsync();
        await parentClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(NonBrainOmittedInputParentWorkflow.DefId),
            CorrelationId = "corr-parent-child-omitted",
        });

        var childId = await interceptedChildId.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Verify omitted input values were NEVER persisted — only their sorted names were stored.
        using (var scope = sp.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var pending = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
            pending.WorkflowState.Input.Should().ContainKey("repository");
            pending.WorkflowState.Input.Should().NotContainKeys("requirement", "context", "workItemJson", "variables", "message", "secretToken");
            pending.WorkflowState.Properties[TammaWorkflowStartPersistence.OmittedStartInputsPropertyKey]?.ToString()
                .Should().Be("context,message,requirement,secretToken,variables,workItemJson");
            var serialized = JsonSerializer.Serialize(pending.WorkflowState);
            serialized.Should().NotContain("sensitive-requirement-text");
            serialized.Should().NotContain("super-secret-value");
            serialized.Should().NotContain("human-freeform-message");
        }

        // Restarter must NOT run the child with empty values; it must fault visibly and wake the parent.
        using (var scope = sp.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>().RestartWorkflowAsync(childId);

        childBodyExecuted.Should().BeFalse("child with omitted inputs must never be restarted with empty values");

        using (var scope = sp.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var faultedChild = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
            faultedChild.Status.Should().Be(WorkflowStatus.Finished);
            faultedChild.SubStatus.Should().Be(WorkflowSubStatus.Faulted);
            faultedChild.IsExecuting.Should().BeFalse();
            faultedChild.WorkflowState.Incidents.Should().HaveCount(1);
            var incident = faultedChild.WorkflowState.Incidents.Single();
            incident.Message.Should().Contain("context,message,requirement,secretToken,variables,workItemJson");
            incident.Message.Should().NotContain("sensitive-requirement-text");
            incident.Message.Should().NotContain("super-secret-value");
            TammaWorkflowStartPersistence.DefaultAllowedChildRecoveryInputs.Should().NotContain("topic");
            TammaWorkflowStartPersistence.DefaultAllowedChildRecoveryInputs.Should().NotContain("message");
        }

        // Parent must resume and see the structured failure output instead of hanging forever.
        var finalParent = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, parentClient.WorkflowInstanceId, TimeSpan.FromSeconds(10));
        finalParent.Status.Should().Be(WorkflowStatus.Finished);
        finalParent.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        finalParent.Output["parentError"]?.ToString().Should().Be(BrainCellWorkflowRestarter.OmittedStartInputsErrorCode);
        finalParent.Output["parentOmitted"]?.ToString().Should().Be("context,message,requirement,secretToken,variables,workItemJson");
    }

    [Test]
    public async Task MigrateOnlyRunner_RequiresProductionEfFactories_VerifiesExactMigrations_NoRemoteFetch_AndLeavesRunsUntouched()
    {
        var flow = SampleFlowWithRequiredInput();
        await using var cell = await BuildCellAsync(Pool, [flow]);
        var caller = Caller(Pool);

        // Seed one ambiguous Pending root (no marker) and verify migrate-only counts it without mutating it.
        var ambiguous = await InsertHalfMadePendingRowAsync(
            cell.Services, flow.FlowId, "run-migrate-only-ambiguous", caller, stampInitialSnapshot: false);

        var seeder = new Tamma.ElsaServer.WorkflowSeeder(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<IConfiguration>(),
            cell.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Tamma.ElsaServer.WorkflowSeeder>>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            cell.Services.GetRequiredService<Tamma.ElsaServer.WorkflowSeedReadiness>(),
            flowStore: cell.Services.GetService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreReader>());

        // 1. Missing any required production EF factory MUST throw (never silently skip).
        var missingFactoryServices = new ServiceCollection();
        missingFactoryServices.AddSingleton(seeder);
        missingFactoryServices.AddSingleton(cell.Services.GetRequiredService<Tamma.ElsaServer.WorkflowSeedReadiness>());
        missingFactoryServices.AddSingleton(cell.Services.GetRequiredService<BrainCellOptions>());
        missingFactoryServices.AddSingleton(cell.Services.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>());
        missingFactoryServices.AddSingleton(cell.Services.GetRequiredService<IServiceScopeFactory>());
        missingFactoryServices.AddLogging();
        await using (var missingSp = missingFactoryServices.BuildServiceProvider())
        {
            var act = () => TammaMigrateOnlyRunner.RunAsync(missingSp, default);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*IDbContextFactory<ManagementElsaDbContext>*");
        }

        // 2. Register the REAL production PostgreSQL EF factories via Elsa's production UseEntityFrameworkCore wiring,
        //    and prove every expected 3.11.3 migration ID exists in each context's real EF migrations assembly.
        const string dummyConn = "Host=127.0.0.1;Database=elsa_metadata_only;Username=elsa;Password=unused";
        var efServices = new ServiceCollection();
        efServices.AddLogging();
        efServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        efServices.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseEntityFrameworkCore(ef => ef.UsePostgreSql(dummyConn)));
            elsa.UseWorkflowRuntime(r => r.UseEntityFrameworkCore(ef => ef.UsePostgreSql(dummyConn)));
            elsa.UseAgentPersistence(p => p.UseEntityFrameworkCore(ef => ef.UsePostgreSql(dummyConn)));
        });
        await using var efSp = efServices.BuildServiceProvider();

        var mgmtFactory = efSp.GetRequiredService<IDbContextFactory<ManagementElsaDbContext>>();
        var rtFactory = efSp.GetRequiredService<IDbContextFactory<RuntimeElsaDbContext>>();
        var agentsFactory = efSp.GetRequiredService<IDbContextFactory<AgentsDbContext>>();

        var wrapperServices = new ServiceCollection();
        wrapperServices.AddSingleton(mgmtFactory);
        wrapperServices.AddSingleton(rtFactory);
        wrapperServices.AddSingleton(agentsFactory);
        wrapperServices.AddSingleton(seeder);
        wrapperServices.AddSingleton(cell.Services.GetRequiredService<Tamma.ElsaServer.WorkflowSeedReadiness>());
        wrapperServices.AddSingleton(cell.Services.GetRequiredService<BrainCellOptions>());
        wrapperServices.AddSingleton(cell.Services.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>());
        wrapperServices.AddSingleton(cell.Services.GetRequiredService<IServiceScopeFactory>());
        wrapperServices.AddLogging();
        await using var migrateSp = wrapperServices.BuildServiceProvider();

        // Metadata-verifying migrator calls CreateDbContextAsync on the real production factories and
        // verifies every expected 3.11.3 migration ID is genuinely present in db.Database.GetMigrations().
        var metadataMigrator = new MetadataVerifyingMigrator();
        var report = await TammaMigrateOnlyRunner.RunAsync(migrateSp, metadataMigrator, default);
        metadataMigrator.VerifiedContexts.Should().BeEquivalentTo(new[]
        {
            nameof(ManagementElsaDbContext),
            nameof(RuntimeElsaDbContext),
            nameof(AgentsDbContext),
        });
        report.DefinitionsCount.Should().BeGreaterOrEqualTo(1);
        report.RunningInstancesCount.Should().Be(1);
        report.AmbiguousRunsCount.Should().Be(1);
        report.AppliedMigrationsByContext[nameof(ManagementElsaDbContext)]
            .Should().Contain(TammaMigrateOnlyRunner.ExpectedManagementMigrations);
        report.AppliedMigrationsByContext[nameof(RuntimeElsaDbContext)]
            .Should().Contain(TammaMigrateOnlyRunner.ExpectedRuntimeMigrations);
        report.AppliedMigrationsByContext[nameof(AgentsDbContext)]
            .Should().Contain(TammaMigrateOnlyRunner.ExpectedAgentsMigrations);

        // 3. Ambiguous row was NOT touched, deleted, or restarted.
        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var after = (await store.FindAsync(new WorkflowInstanceFilter { Id = ambiguous.Id }))!;
        after.Status.Should().Be(WorkflowStatus.Running);
        after.SubStatus.Should().Be(WorkflowSubStatus.Pending);

        // 4. With remote flow fetch disabled and no kept set in DB, migrate-only MUST fail without calling remote store.
        var remoteCalled = false;
        var emptyState = new Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState(new BrainFlowStoreOptions());
        var throwingStore = new FailingRemoteStore(() => remoteCalled = true);
        var reader = new Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreReader(
            new BrainFlowStoreOptions(),
            emptyState,
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreReader>.Instance,
            store: throwingStore,
            cell: cell.Services.GetRequiredService<BrainCellOptions>());
        var emptyReadiness = new Tamma.ElsaServer.WorkflowSeedReadiness();
        var offlineSeeder = new Tamma.ElsaServer.WorkflowSeeder(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<IConfiguration>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Tamma.ElsaServer.WorkflowSeeder>.Instance,
            cell.Services.GetRequiredService<BrainCellOptions>(),
            emptyReadiness,
            flowStore: reader);

        var offlineServices = new ServiceCollection();
        offlineServices.AddSingleton(mgmtFactory);
        offlineServices.AddSingleton(rtFactory);
        offlineServices.AddSingleton(agentsFactory);
        offlineServices.AddSingleton(offlineSeeder);
        offlineServices.AddSingleton(emptyReadiness);
        offlineServices.AddSingleton(cell.Services.GetRequiredService<BrainCellOptions>());
        offlineServices.AddSingleton(emptyState);
        offlineServices.AddSingleton(cell.Services.GetRequiredService<IServiceScopeFactory>());
        offlineServices.AddLogging();
        await using var offlineSp = offlineServices.BuildServiceProvider();

        var failAct = () => TammaMigrateOnlyRunner.RunAsync(offlineSp, new MetadataVerifyingMigrator(), default);
        await failAct.Should().ThrowAsync<InvalidOperationException>();
        remoteCalled.Should().BeFalse("TAMMA_MIGRATE_ONLY must never contact the remote flow relay");
    }

    private sealed class MetadataVerifyingMigrator : IMigrateOnlyDatabaseMigrator
    {
        public List<string> VerifiedContexts { get; } = new();

        public async Task<IReadOnlyList<string>> MigrateAndVerifyAsync<TContext>(
            IDbContextFactory<TContext> factory,
            IReadOnlyCollection<string> expectedMigrationIds,
            Microsoft.Extensions.Logging.ILogger? logger,
            CancellationToken ct) where TContext : DbContext
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var available = db.Database.GetMigrations().ToList();
            var missing = expectedMigrationIds.Where(id => !available.Contains(id, StringComparer.Ordinal)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException($"{typeof(TContext).Name} missing migrations: {string.Join(", ", missing)}");
            VerifiedContexts.Add(typeof(TContext).Name);
            return available;
        }
    }

    private sealed class FailingRemoteStore(Action onCalled) : IBrainFlowObjectStore
    {
        public Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct)
        {
            onCalled();
            throw new InvalidOperationException("remote store must not be called in migrate-only mode");
        }
    }

    private static void DecorateDispatcherForFirstChildKill(
        ServiceCollection services,
        string targetDefinitionId,
        TaskCompletionSource<string> interceptedChildId)
    {
        var dispDesc = services.Last(d => d.ServiceType == typeof(IWorkflowDispatcher));
        services.Remove(dispDesc);
        ((IServiceCollection)services).Add(new Microsoft.Extensions.DependencyInjection.ServiceDescriptor(
            typeof(IWorkflowDispatcher),
            sp =>
            {
                var inner = dispDesc switch
                {
                    { ImplementationInstance: IWorkflowDispatcher i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowDispatcher)f(sp),
                    { ImplementationType: { } t } => (IWorkflowDispatcher)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException("No inner IWorkflowDispatcher"),
                };
                return new KillAfterChildStartPersistDispatcher(inner, sp, targetDefinitionId, interceptedChildId);
            },
            dispDesc.Lifetime));
    }

    private sealed class KillAfterChildStartPersistDispatcher(
        IWorkflowDispatcher inner,
        IServiceProvider sp,
        string targetDefinitionId,
        TaskCompletionSource<string> capturedChildId) : IWorkflowDispatcher
    {
        public async Task<DispatchWorkflowResponse> DispatchAsync(
            DispatchWorkflowDefinitionRequest request,
            DispatchWorkflowOptions? options,
            CancellationToken cancellationToken = default)
        {
            using (var scope = sp.CreateScope())
            {
                var scopedSp = scope.ServiceProvider;
                var defs = scopedSp.GetRequiredService<IWorkflowDefinitionService>();
                var graph = await defs.FindWorkflowGraphAsync(
                    WorkflowDefinitionHandle.ByDefinitionVersionId(request.DefinitionVersionId),
                    cancellationToken);
                if (graph is not null
                    && string.Equals(graph.Workflow.Identity.DefinitionId, targetDefinitionId, StringComparison.Ordinal)
                    && !capturedChildId.Task.IsCompleted)
                {
                    var childId = request.InstanceId ?? Guid.NewGuid().ToString("N");
                    var wec = await WorkflowExecutionContext.CreateAsync(
                        scopedSp,
                        graph,
                        childId,
                        correlationId: request.CorrelationId,
                        parentWorkflowInstanceId: request.ParentWorkflowInstanceId,
                        input: request.Input,
                        properties: request.Properties,
                        cancellationToken: cancellationToken);
                    wec.ScheduleWorkflow();
                    var startPersistence = scopedSp.GetRequiredService<IWorkflowStartPersistence>();
                    await startPersistence.CreateAsync(wec, cancellationToken);

                    // Round-trip WorkflowState through IWorkflowStateSerializer to match PostgreSQL JSON persistence.
                    var store = scopedSp.GetRequiredService<IWorkflowInstanceStore>();
                    var serializer = scopedSp.GetRequiredService<IWorkflowStateSerializer>();
                    var saved = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }, cancellationToken))!;
                    saved.WorkflowState = serializer.Deserialize(serializer.Serialize(saved.WorkflowState));
                    await store.SaveAsync(saved, cancellationToken);

                    capturedChildId.TrySetResult(childId);
                    return DispatchWorkflowResponse.Success();
                }
            }

            return await inner.DispatchAsync(request, options, cancellationToken);
        }

        public Task<DispatchWorkflowResponse> DispatchAsync(
            DispatchWorkflowInstanceRequest request,
            DispatchWorkflowOptions? options,
            CancellationToken cancellationToken = default)
            => inner.DispatchAsync(request, options, cancellationToken);

        public Task<DispatchWorkflowResponse> DispatchAsync(
            DispatchTriggerWorkflowsRequest request,
            DispatchWorkflowOptions? options,
            CancellationToken cancellationToken = default)
            => inner.DispatchAsync(request, options, cancellationToken);

        public Task<DispatchWorkflowResponse> DispatchAsync(
            DispatchResumeWorkflowsRequest request,
            DispatchWorkflowOptions? options,
            CancellationToken cancellationToken = default)
            => inner.DispatchAsync(request, options, cancellationToken);
    }

    public sealed class SimpleFinishWorkflow : WorkflowBase
    {
        public const string DefId = "test-simple-finish";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("done"),
                        OutputValue = new(_ => (object)"ok"),
                    },
                },
            };
        }
    }

    public sealed class NonBrainAllowlistedParentWorkflow : WorkflowBase
    {
        public const string DefId = "test-nonbrain-allowlisted-parent";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            var childResult = builder.WithVariable<IDictionary<string, object>?>().WithWorkflowStorage();
            builder.Root = new Sequence
            {
                Activities =
                {
                    new DispatchWorkflow
                    {
                        WorkflowDefinitionId = new(NonBrainChildWorkflow.DefId),
                        Input = new(_ => (IDictionary<string, object>?)new Dictionary<string, object>
                        {
                            ["repository"] = "acme/app",
                            ["issueNumber"] = 42,
                            ["draft"] = true,
                            ["addLabels"] = new[] { "tamma:triaging" },
                        }),
                        WaitForCompletion = new(true),
                        Result = new(childResult),
                    },
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("parentResult"),
                        OutputValue = new(ctx =>
                        {
                            var res = childResult.Get(ctx);
                            var summary = res is not null && res.TryGetValue("summary", out var v) ? v?.ToString() : "missing";
                            return (object)$"parent-got:{summary}";
                        }),
                    },
                },
            };
        }
    }

    public sealed class NonBrainChildWorkflow : WorkflowBase
    {
        public const string DefId = "test-nonbrain-child";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("summary"),
                        OutputValue = new(ctx =>
                        {
                            var repo = ctx.GetInput<string>("repository");
                            var issueNum = ctx.GetInput<int>("issueNumber");
                            var draft = ctx.GetInput<bool>("draft");
                            var labels = ctx.GetInput<string[]>("addLabels") ?? Array.Empty<string>();
                            if (string.IsNullOrEmpty(repo) || issueNum != 42 || !draft || labels.Length != 1)
                                throw new InvalidOperationException($"missing/wrong typed inputs: repo={repo}, issue={issueNum}, draft={draft}, labels={labels.Length}");
                            return (object)$"{repo}#{issueNum}:{draft}:{string.Join(",", labels)}";
                        }),
                    },
                },
            };
        }
    }

    public sealed class NonBrainOmittedInputParentWorkflow : WorkflowBase
    {
        public const string DefId = "test-nonbrain-omitted-parent";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            var childResult = builder.WithVariable<IDictionary<string, object>?>().WithWorkflowStorage();
            builder.Root = new Sequence
            {
                Activities =
                {
                    new DispatchWorkflow
                    {
                        WorkflowDefinitionId = new(NonBrainOmittedInputChildWorkflow.DefId),
                        Input = new(_ => (IDictionary<string, object>?)new Dictionary<string, object>
                        {
                            ["repository"] = "acme/app",
                            ["requirement"] = "sensitive-requirement-text",
                            ["context"] = "extra-context-text",
                            ["workItemJson"] = "{\"body\":\"private\"}",
                            ["variables"] = new Dictionary<string, object> { ["k"] = "v" },
                            ["message"] = "human-freeform-message",
                            ["secretToken"] = "super-secret-value",
                        }),
                        WaitForCompletion = new(true),
                        Result = new(childResult),
                    },
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("parentError"),
                        OutputValue = new(ctx =>
                        {
                            var res = childResult.Get(ctx);
                            return (object)(res is not null && res.TryGetValue("error", out var v) ? v?.ToString() ?? "" : "");
                        }),
                    },
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("parentOmitted"),
                        OutputValue = new(ctx =>
                        {
                            var res = childResult.Get(ctx);
                            return (object)(res is not null && res.TryGetValue("omittedStartInputs", out var v) ? v?.ToString() ?? "" : "");
                        }),
                    },
                },
            };
        }
    }

    public sealed class NonBrainOmittedInputChildWorkflow : WorkflowBase
    {
        public const string DefId = "test-nonbrain-omitted-child";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new Elsa.Workflows.Management.Activities.SetOutput.SetOutput
                    {
                        OutputName = new("ran"),
                        OutputValue = new(ctx =>
                        {
                            ctx.GetRequiredService<Action>()();
                            return (object)"should-not-run";
                        }),
                    },
                },
            };
        }
    }
}
