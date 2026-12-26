using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Elsa 3.11+ persists a <c>Running/Pending</c> (<c>IsExecuting=true</c>) row before the first
/// activity runs. These tests verify <see cref="BrainCellWorkflowRestarter"/>,
/// <see cref="TammaWorkflowStartPersistence"/>, and <see cref="ElsaBrainCellBridgeService"/>
/// handle interrupted starts across retries, never-retried runs, restarter-vs-retry races,
/// BrainCell sub-flow children, and non-BrainCell <c>DispatchWorkflow</c> children.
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

    private static async Task<WorkflowInstance> InsertHalfMadePendingRowAsync(
        IServiceProvider sp,
        string definitionId,
        string runId,
        InternalCaller caller,
        string? instanceId = null,
        string? parentInstanceId = null)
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
            Properties = new Dictionary<string, object>
            {
                ["Tamma:BrainCell:TenantId"] = caller.TenantId,
                ["Tamma:BrainCell:SeatId"] = caller.SeatId,
                ["Tamma:BrainCell:Pool"] = Pool.ToWire(),
                ["Tamma:BrainCell:RunId"] = runId,
                ["Tamma:BrainCell:WorkflowId"] = definitionId,
                [DesktopStepMailbox.FlowIdProperty] = definitionId,
            },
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
        await store.AddAsync(row);
        return row;
    }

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
                "BrainCellWorkflowRestarter must delete abandoned unstarted Pending rows instead of faulting them");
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

        // Even before RestartInterruptedWorkflowsTask sweeps, /active and /open must not surface it.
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

        // Now simulate a Pending half-made BrainCell child (never reached directive) and verify
        // BrainCellWorkflowRestarter deletes it instead of faulting it with Input=null.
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
    public async Task InterruptedNonBrainDispatchWorkflowChild_StartPersistencePreservesInput_AndRestarterRecoversChild()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<NonBrainParentWorkflow>();
            elsa.AddWorkflow<NonBrainChildWorkflow>();
        });
        services.AddBrainCellStartRecovery();

        await using var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);

        // Simulate a kill inside NonBrainChildWorkflow right after IWorkflowStartPersistence.CreateAsync:
        // create the child's Pending row via the registered IWorkflowStartPersistence with real Input,
        // then restart it through IWorkflowRestarter (passing Input=null on DispatchWorkflowInstanceRequest).
        var defs = sp.GetRequiredService<IWorkflowDefinitionService>();
        var graph = (await defs.FindWorkflowGraphAsync(NonBrainChildWorkflow.DefId, Elsa.Common.Models.VersionOptions.Published))!;
        var startPersistence = sp.GetRequiredService<IWorkflowStartPersistence>();
        var childId = Guid.NewGuid().ToString("N");
        var wec = await WorkflowExecutionContext.CreateAsync(
            sp,
            graph,
            childId,
            correlationId: "corr-child",
            parentWorkflowInstanceId: "parent-inst-1",
            input: new Dictionary<string, object> { ["greeting"] = "hello-from-parent" },
            properties: new Dictionary<string, object> { ["ParentInstanceId"] = "parent-inst-1" });
        wec.ScheduleWorkflow();
        await startPersistence.CreateAsync(wec, default);

        // Verify the transient Pending row carries the child's input.
        var store = sp.GetRequiredService<IWorkflowInstanceStore>();
        var pending = (await store.FindAsync(new WorkflowInstanceFilter { Id = childId }))!;
        pending.SubStatus.Should().Be(WorkflowSubStatus.Pending);
        pending.IsExecuting.Should().BeTrue();
        pending.WorkflowState.Input.Should().ContainKey("greeting");

        // Restart via IWorkflowRestarter (exactly as RestartInterruptedWorkflowsTask does: Input=null).
        using (var scope = sp.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowRestarter>().RestartWorkflowAsync(childId);

        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(sp, childId, TimeSpan.FromSeconds(10));
        finalState.SubStatus.Should().Be(WorkflowSubStatus.Finished);
        finalState.Incidents.Should().BeEmpty();
        finalState.Output["echoed"]?.ToString().Should().Be("echo:hello-from-parent");
        finalState.Input.Should().NotContainKey("greeting", "undeclared start input is not kept past first commit");
    }

    public sealed class NonBrainParentWorkflow : WorkflowBase
    {
        public const string DefId = "test-nonbrain-parent";
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new DispatchWorkflow
                    {
                        WorkflowDefinitionId = new(NonBrainChildWorkflow.DefId),
                        WaitForCompletion = new(true),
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
                        OutputName = new("echoed"),
                        OutputValue = new(ctx =>
                        {
                            var g = ctx.GetInput<string>("greeting");
                            if (string.IsNullOrEmpty(g))
                                throw new InvalidOperationException("missing greeting input");
                            return (object)$"echo:{g}";
                        }),
                    },
                },
            };
        }
    }
}
