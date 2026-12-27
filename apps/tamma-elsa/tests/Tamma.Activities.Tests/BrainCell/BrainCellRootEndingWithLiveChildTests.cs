using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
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
/// Verifies deterministic child reuse after an interrupted spawn and documents exact behavior
/// when a root ends by each non-normal route (faulted, halted, escalated, client_unsupported,
/// or interrupted cancel/expiry) while a child is still running.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class BrainCellRootEndingWithLiveChildTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private static BrainFlowFile[] Flows()
        => WithEngines(new[]
        {
            File("re-leaf", Flow("\"pools\": [\"desktop\"]", S("leaf_work"), S("leaf_done")), NoInputs),
            File("re-root-1", Flow("\"pools\": [\"desktop\"]", S("r1"), Sub("call_child", "re-leaf", Plain), S("r2"))),
            File("re-root-2", Flow("\"pools\": [\"desktop\"]",
                S("prep"),
                """{ "stage_id": "fan", "title": "Fan", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "prep", "max": 4, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "re-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("r2"))),
        });

    private static List<string> Caps()
        => StartRequest("re-root-1", CellPool.Desktop).Capabilities!
            .Concat(new[] { BrainCellCapabilities.ForEachFlows, "calls_and_fill" })
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private static async Task<InternalCellDirectiveResponse> StartAsync(TestCell cell, string flowId, string runId)
    {
        var req = StartRequest(flowId, CellPool.Desktop);
        var res = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = flowId, Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = Caps(), RunContext = req.RunContext,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task<InternalCellDirectiveResponse> NextAsync(
        TestCell cell, string runId, InternalCellDirectiveResponse at, string stageId, StepReceipt? receipt = null,
        List<InternalChildResult>? children = null)
    {
        var res = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = stageId,
            Receipt = receipt ?? Done(), Children = children, Capabilities = Caps(),
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task<WorkflowInstance> LoadAsync(TestCell cell, string id)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = id }))!;
    }

    private static async Task<List<WorkflowInstance>> ChildrenOfAsync(TestCell cell, string parentId)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { parentId } })).ToList();
    }

    private static async Task<List<Elsa.Workflows.Runtime.Entities.StoredBookmark>> BookmarksOfAsync(TestCell cell, string instanceId)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId })).ToList();
    }

    private static async Task<(InternalCellDirectiveResponse Root, InternalChildSpawn Child)> SpawnSingleChildAsync(
        TestCell cell, string runId)
    {
        var r = await StartAsync(cell, "re-root-1", runId);
        var sp = await NextAsync(cell, runId, r, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
        return (sp, child);
    }

    [Test]
    public async Task InterruptedSpawnBetweenChildCreateAndParentSave_ReusesExactChildAndLeavesNoOrphanOnComplete()
    {
        var clock = new FixedClock(Now);
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock);

        var runId = "run-interrupted-spawn";
        var r = await StartAsync(cell, "re-root-1", runId);

        // Simulate crash right after child is created and saved, BEFORE parent's AwaitChildren directive is saved.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.BeforeFanOutResumeForTesting = () => throw new InvalidOperationException("simulated crash before parent save");
            var res = await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
                BookmarkToken = r.BookmarkToken, StepSeq = 1, StageId = "r1",
                Receipt = Done(), Capabilities = Caps(),
            }, default);
            res.Ok.Should().BeFalse();
            res.StatusCode.Should().Be(500);
            res.Error.Should().Be("fan_out_failed");
        }

        // Child row exists in store, while parent is still at SpawnRequest (not yet AwaitChildren).
        var childrenAfterCrash = await ChildrenOfAsync(cell, r.ElsaInstanceId);
        childrenAfterCrash.Should().ContainSingle();
        var originalChildId = childrenAfterCrash[0].Id;
        var originalCreatedAt = childrenAfterCrash[0].CreatedAt;
        var parentAfterCrash = await LoadAsync(cell, r.ElsaInstanceId);
        DesktopStepMailbox.Read(parentAfterCrash.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!.Kind
            .Should().Be(DesktopDirectiveKinds.SpawnRequest);

        // After restart, /continue re-enters SpawnSubFlowAsync and reuses the EXACT deterministic child id.
        var resumed = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId, Capabilities = Caps(),
        }, default));
        resumed.Ok.Should().BeTrue($"{resumed.StatusCode} {resumed.Error}");
        var spawnBody = ((InternalCellDecision.SpawnSubWorkflows)resumed.Value!.Decision).Body;
        spawnBody.Children.Should().ContainSingle();
        spawnBody.Children[0].ElsaInstanceId.Should().Be(originalChildId);

        var childrenAfterContinue = await ChildrenOfAsync(cell, r.ElsaInstanceId);
        childrenAfterContinue.Should().ContainSingle("deterministic SubFlowChildId must reuse existing child without creating a second one");
        childrenAfterContinue[0].CreatedAt.Should().Be(originalCreatedAt);

        // Drive child and parent to completion; verify zero running children remain.
        var ch = spawnBody.Children[0];
        var chEnv = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = ch.ElsaInstanceId, BookmarkToken = ch.BookmarkToken, Decision = new InternalCellDecision.Execute(ch.Step),
            WorkflowId = ch.WorkflowId, WorkflowVersion = "1.0.0", PackVersion = "test-pack",
        };
        var chStep2 = await NextAsync(cell, runId, chEnv, "leaf_work");
        var chDone = await NextAsync(cell, runId, chStep2, "leaf_done");
        chDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var parentR2 = await NextAsync(cell, runId, resumed.Value, "call_child",
            children: new List<InternalChildResult> { new() { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed } });
        var parentDone = await NextAsync(cell, runId, parentR2, "r2");
        parentDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var finalChildren = await ChildrenOfAsync(cell, r.ElsaInstanceId);
        finalChildren.Should().ContainSingle();
        finalChildren[0].Status.Should().Be(WorkflowStatus.Finished);
    }

    [TestCase("faulted")]
    [TestCase("halted_step_expired")]
    [TestCase("halted_run_expired")]
    [TestCase("escalated")]
    [TestCase("client_unsupported")]
    public async Task RootEndedNonCancelWay_WithLiveChild_CancelByRunIdOrRootLeavesChildOpen_ChildTokenCancelsAndDirectCallsAdvance(string route)
    {
        var clock = new FixedClock(Now);
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock);

        var runId = $"run-ended-{route}";
        var (root, child) = await SpawnSingleChildAsync(cell, runId);

        // Put root into the target ended state while leaving child Running.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = root.ElsaInstanceId }))!;
            inst.Status = WorkflowStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.FinishedAt = Now.AddMinutes(-10);
            inst.WorkflowState.Bookmarks.Clear();

            switch (route)
            {
                case "faulted":
                    inst.SubStatus = WorkflowSubStatus.Faulted;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Faulted;
                    break;
                case "halted_step_expired":
                    inst.SubStatus = WorkflowSubStatus.Finished;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
                    inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                    {
                        Kind = DesktopDirectiveKinds.Halt, StageId = "call_child", ReasonCode = "step_expired", Message = "step expired",
                    });
                    break;
                case "halted_run_expired":
                    inst.SubStatus = WorkflowSubStatus.Cancelled;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                    inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                    {
                        Kind = DesktopDirectiveKinds.Halt, StageId = "call_child", ReasonCode = ElsaBrainCellBridgeService.RunExpiredCode, Message = "expired",
                    });
                    break;
                case "escalated":
                    inst.SubStatus = WorkflowSubStatus.Finished;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
                    inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                    {
                        Kind = DesktopDirectiveKinds.Escalate, StageId = "call_child", ReasonCode = "blocked", Message = "escalated",
                    });
                    break;
                case "client_unsupported":
                    inst.SubStatus = WorkflowSubStatus.Cancelled;
                    inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                    inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                    {
                        Kind = DesktopDirectiveKinds.Halt, StageId = "call_child", ReasonCode = "cancelled", Message = "The client can no longer run this flow.",
                    });
                    DesktopEventLedger.AppendTo(inst.WorkflowState.Properties, new DesktopRunEvent
                    {
                        AtMs = Now.AddMinutes(-10).ToUnixTimeMilliseconds(), Kind = DesktopRunEventKinds.Cancelled, StageId = "call_child", ReasonCode = "client_unsupported",
                    });
                    break;
            }
            await store.SaveAsync(inst);
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new BookmarkFilter { WorkflowInstanceId = root.ElsaInstanceId });
        }

        // 1. /active and /open do not list the finished root or the live child.
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(CellPool.Desktop), Capabilities = Caps() }, default));
        active.Ok.Should().BeTrue();
        active.Value!.Runs.Should().BeEmpty();

        var open = await cell.Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(CellPool.Desktop), Capabilities = Caps() }, default));
        open.Ok.Should().BeTrue();
        open.Value!.Runs.Should().BeEmpty();

        // 2. Child has no Elsa.Delay timer bookmarks (cannot advance by itself).
        (await BookmarksOfAsync(cell, child.ElsaInstanceId))
            .Where(b => b.Name == "Elsa.Delay")
            .Should().BeEmpty();

        // 3. Cancel by run_id returns the root's final decision (or 500 instance_faulted for faulted) and leaves child Running.
        var cancelByRunId = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop),
        }, default));
        if (route == "faulted")
        {
            cancelByRunId.Ok.Should().BeFalse();
            cancelByRunId.StatusCode.Should().Be(500);
            cancelByRunId.Error.Should().Be("instance_faulted");
        }
        else
        {
            cancelByRunId.Ok.Should().BeTrue($"{cancelByRunId.StatusCode} {cancelByRunId.Error}");
        }
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            $"cancel by run_id on {route} root must leave live child Running");

        // 4. Cancel by root token returns the same result and leaves child Running.
        var cancelByRoot = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        if (route == "faulted")
        {
            cancelByRoot.Ok.Should().BeFalse();
            cancelByRoot.StatusCode.Should().Be(500);
            cancelByRoot.Error.Should().Be("instance_faulted");
        }
        else
        {
            cancelByRoot.Ok.Should().BeTrue();
        }
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            $"cancel by root token on {route} root must leave live child Running");

        // 5. Direct /continue and /next-step on the child with its own token STILL hand out steps.
        var childCont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = child.ElsaInstanceId, Capabilities = Caps(),
        }, default));
        childCont.Ok.Should().BeTrue();
        childCont.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Subject.Step.StageId.Should().Be("leaf_work");

        var childNext = await NextAsync(cell, runId, childCont.Value, "leaf_work");
        childNext.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Subject.Step.StageId.Should().Be("leaf_done");

        // 6. Cancel by child's own token stops the child.
        var cancelByChild = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = child.ElsaInstanceId,
        }, default));
        cancelByChild.Ok.Should().BeTrue();
        cancelByChild.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Subject.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        var runIdReply = cancelByRunId.Ok ? cancelByRunId.Value!.Decision.GetType().Name : $"{cancelByRunId.StatusCode}:{cancelByRunId.Error}";
        var rootReply = cancelByRoot.Ok ? cancelByRoot.Value!.Decision.GetType().Name : $"{cancelByRoot.StatusCode}:{cancelByRoot.Error}";
        TestContext.Out.WriteLine($"Route={route}: cancelByRunId={runIdReply}, cancelByRoot={rootReply}, childStillAdvanced=true, cancelByChild=Cancelled");
    }

    [TestCase("interrupted_mid_children_cancel")]
    [TestCase("interrupted_mid_children_parked_expiry")]
    [TestCase("interrupted_after_root_cancel_async_before_import")]
    public async Task RootEndingInterruptedByCrash_PersonCancelReachesRemainingLiveChild(string mode)
    {
        var clock = new FixedClock(Now);
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock);

        var runId = $"run-{mode}";
        var r = await StartAsync(cell, "re-root-2", runId);
        var sp = await NextAsync(cell, runId, r, "prep",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 });
        var children = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.ToList();
        children.Should().HaveCount(2);

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var bookmarks = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();

            if (mode is "interrupted_mid_children_cancel" or "interrupted_mid_children_parked_expiry")
            {
                // Child 0 already ended; child 1 and root are still Running (crash mid-children).
                var c0 = (await store.FindAsync(new WorkflowInstanceFilter { Id = children[0].ElsaInstanceId }))!;
                c0.Status = WorkflowStatus.Finished;
                c0.SubStatus = WorkflowSubStatus.Cancelled;
                c0.WorkflowState.Status = WorkflowStatus.Finished;
                c0.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                c0.WorkflowState.Bookmarks.Clear();
                c0.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.Halt, StageId = "leaf_work",
                    ReasonCode = mode == "interrupted_mid_children_cancel" ? "cancelled" : ElsaBrainCellBridgeService.RunExpiredCode,
                    Message = "ended",
                });
                await store.SaveAsync(c0);
                await bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = c0.Id });
            }
            else
            {
                // Root already had Elsa CancelAsync() (Finished/Cancelled) but crashed BEFORE ImportStateAsync wrote terminal directive
                // (halfCancelled == true for both interrupted cancel and interrupted parked expiry).
                var rootInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = sp.ElsaInstanceId }))!;
                rootInst.Status = WorkflowStatus.Finished;
                rootInst.SubStatus = WorkflowSubStatus.Cancelled;
                rootInst.WorkflowState.Status = WorkflowStatus.Finished;
                rootInst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
                await store.SaveAsync(rootInst);
            }
        }

        // Before cancel retry, direct /continue on live child[1] still returns its step.
        var childBefore = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = children[1].ElsaInstanceId, Capabilities = Caps(),
        }, default));
        childBefore.Ok.Should().BeTrue();
        childBefore.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Person cancel by run_id reaches and ends BOTH root and remaining live child[1].
        var cancel = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop),
        }, default));
        cancel.Ok.Should().BeTrue($"{cancel.StatusCode} {cancel.Error}");
        cancel.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Subject.Reason.Code.Should().Be(HaltCode.Cancelled);

        (await LoadAsync(cell, sp.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await LoadAsync(cell, children[1].ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await LoadAsync(cell, children[1].ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
    }

    [Test]
    public async Task ParentContinue_WhileChildLockIsHeld_DoesNotAcquireChildLockAndReturnsChildStep()
    {
        var clock = new FixedClock(Now);
        var locks = new RecordingBusyLockProvider();
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock, change: s =>
        {
            s.AddSingleton<IDistributedLockProvider>(locks);
        });

        var runId = "run-parent-continue-child-lock";
        var (root, child) = await SpawnSingleChildAsync(cell, runId);

        locks.ResetObserved();
        locks.Hold(child.ElsaInstanceId);

        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = root.ElsaInstanceId, Capabilities = Caps(),
        }, default));

        cont.Ok.Should().BeTrue("parent /continue does not lock children and returns immediately even while child lock is held");
        locks.ObservedKeys.Should().Contain(WorkflowInstanceLock.KeyForInstance(root.ElsaInstanceId));
        locks.ObservedKeys.Should().NotContain(WorkflowInstanceLock.KeyForInstance(child.ElsaInstanceId),
            "parent /continue reads children without acquiring child locks");
        var body = cont.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().ContainSingle(c => c.ElsaInstanceId == child.ElsaInstanceId && c.Step.StageId == "leaf_work");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingBusyLockProvider : IDistributedLockProvider
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private readonly List<string> _observed = new();
        public IReadOnlyList<string> ObservedKeys { get { lock (_observed) return _observed.ToList(); } }
        public void Hold(string instanceId) { lock (_held) _held.Add(WorkflowInstanceLock.KeyForInstance(instanceId)); }
        public void ResetObserved() { lock (_observed) _observed.Clear(); }
        public IDistributedLock CreateLock(string name) => new LockImpl(this, name);

        private sealed class LockImpl(RecordingBusyLockProvider owner, string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                lock (owner._observed) owner._observed.Add(name);
                lock (owner._held) { if (owner._held.Contains(name)) return ValueTask.FromResult<IDistributedSynchronizationHandle?>(null); }
                return ValueTask.FromResult<IDistributedSynchronizationHandle?>(new NoopHandle());
            }
            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
                => await TryAcquireAsync(timeout ?? TimeSpan.FromMilliseconds(50), ct) ?? throw new TimeoutException($"Lock '{name}' busy.");
            private sealed class NoopHandle : IDistributedSynchronizationHandle
            {
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }
}
