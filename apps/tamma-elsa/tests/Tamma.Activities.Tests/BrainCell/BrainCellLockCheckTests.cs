using System.Collections.Concurrent;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Medallion.Threading;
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
/// Targeted tests verifying every instance lock acquisition and under-lock recheck on the
/// parked-expiry, client-expiry, Desktop retention, and cancellation paths.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class BrainCellLockCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private static BrainFlowFile[] Flows()
        => WithEngines(new[]
        {
            File("lk-single", Flow("\"pools\": [\"desktop\"]", S("work"), S("after"))),
            File("lk-leaf", Flow("\"pools\": [\"desktop\"]", S("leaf_work"), S("leaf_after")), NoInputs),
            File("lk-root-1", Flow("\"pools\": [\"desktop\"]", S("r1"), Sub("call_child", "lk-leaf", Plain), S("r2"))),
            File("lk-root-2", Flow("\"pools\": [\"desktop\"]",
                S("prep"),
                """{ "stage_id": "fan", "title": "Fan", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "prep", "max": 4, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "lk-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("r2"))),
        });

    private static List<string> Caps()
        => StartRequest("lk-single", CellPool.Desktop).Capabilities!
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
        TestCell cell, string runId, InternalCellDirectiveResponse at, string stageId, StepReceipt? receipt = null)
    {
        var res = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(CellPool.Desktop), ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = stageId,
            Receipt = receipt ?? Done(), Capabilities = Caps(),
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task AgeAsync(TestCell cell, string instanceId, DateTimeOffset at)
    {
        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        inst.CreatedAt = at;
        inst.UpdatedAt = at;
        await store.SaveAsync(inst);
    }

    private static async Task<WorkflowInstance?> LoadAsync(TestCell cell, string instanceId)
    {
        using var scope = cell.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId });
    }

    [Test]
    public async Task ExpireParkedRun_WaitsForRootAndChildLocks_AndSparesRunWhenLocked()
    {
        var clock = new FixedClock(Now);
        var locks = new BusyLockProvider();
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock, change: s =>
        {
            s.AddSingleton<IDistributedLockProvider>(locks);
        });

        var r = await StartAsync(cell, "lk-root-1", "run-lk-exp");
        var sp = await NextAsync(cell, "run-lk-exp", r, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
        await AgeAsync(cell, r.ElsaInstanceId, Now.AddHours(-52));
        await AgeAsync(cell, child.ElsaInstanceId, Now.AddHours(-52));

        var idleBefore = BrainCellParkedRunService.IdleBefore(Now, BrainCellOptions.DefaultParkedRunHours);

        async Task<bool> ExpireAsync()
        {
            using var sc = cell.Services.CreateScope();
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            return await bridge.ExpireParkedRunAsync(r.ElsaInstanceId, idleBefore, default);
        }

        // Root lock held -> ExpireParkedRunAsync must time out without closing root or child.
        locks.Hold(r.ElsaInstanceId);
        await FluentActions.Awaiting(ExpireAsync).Should().ThrowAsync<TimeoutException>();
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Child lock held -> ExpireParkedRunAsync must time out without closing child or root.
        locks.Clear();
        locks.Hold(child.ElsaInstanceId);
        await FluentActions.Awaiting(ExpireAsync).Should().ThrowAsync<TimeoutException>();
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        locks.Clear();

        // Post-lock root status/parent/pool/engine recheck -> passing a child id or a root requiring a newer engine returns false.
        using (var sc = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(child.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-lock root recheck must reject non-root instance ids");
        }
        using (var sc = cell.Services.CreateScope())
        {
            var store = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = r.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = (BrainEngine.ApiVersion + 1).ToString();
            await store.SaveAsync(rInst);
        }
        (await ExpireAsync()).Should().BeFalse("under-lock root recheck must leave newer-engine roots open");
        using (var sc = cell.Services.CreateScope())
        {
            var store = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var rInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = r.ElsaInstanceId }))!;
            rInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = BrainEngine.ApiVersion.ToString();
            rInst.WorkflowState.Properties.Remove(ElsaBrainCellBridgeService.PropRunFormat);
            await store.SaveAsync(rInst);
        }
        (await ExpireAsync()).Should().BeFalse("a run an earlier engine started stays as it is");
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Post-lock root pool recheck -> a root carrying a different pool returns false.
        var wrongPool = await StartAsync(cell, "lk-single", "run-lk-wrong-pool");
        await AgeAsync(cell, wrongPool.ElsaInstanceId, Now.AddHours(-52));
        using (var sc = cell.Services.CreateScope())
        {
            var store = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var wpInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = wrongPool.ElsaInstanceId }))!;
            wpInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = "saas";
            await store.SaveAsync(wpInst);
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(wrongPool.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-lock root pool recheck expects matching cell pool");
        }
        (await LoadAsync(cell, wrongPool.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Under-child-locks child UpdatedAt equality recheck -> changing child UpdatedAt to another
        // timestamp still older than idleBefore as its child lock is acquired (after `before` snapshot)
        // causes ExpireParkedRunAsync to return false.
        var rTs = await StartAsync(cell, "lk-root-1", "run-lk-child-ts");
        var spTs = await NextAsync(cell, "run-lk-child-ts", rTs, "r1");
        var cTs = ((InternalCellDecision.SpawnSubWorkflows)spTs.Decision).Body.Children.Single();
        await AgeAsync(cell, rTs.ElsaInstanceId, Now.AddHours(-52));
        await AgeAsync(cell, cTs.ElsaInstanceId, Now.AddHours(-52));
        var tsFired = 0;
        locks.OnAcquired = key =>
        {
            if (key == WorkflowInstanceLock.KeyForInstance(cTs.ElsaInstanceId) && Interlocked.Exchange(ref tsFired, 1) == 0)
                AgeAsync(cell, cTs.ElsaInstanceId, Now.AddHours(-50)).GetAwaiter().GetResult();
        };
        try
        {
            using var sc = cell.Services.CreateScope();
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(rTs.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-child-locks timestamp equality check expects unchanged child UpdatedAt");
        }
        finally
        {
            locks.OnAcquired = null;
        }
        (await LoadAsync(cell, rTs.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, cTs.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Under-child-locks count / IsIdleChild recheck (with unchanged UpdatedAt) -> if a child
        // switches to an open-ended AwaitHuman wait without changing UpdatedAt as its lock is
        // acquired, ExpireParkedRunAsync must still return false.
        var waitFired = 0;
        locks.OnAcquired = key =>
        {
            if (key == WorkflowInstanceLock.KeyForInstance(cTs.ElsaInstanceId) && Interlocked.Exchange(ref waitFired, 1) == 0)
            {
                using var sc = cell.Services.CreateScope();
                var st = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var cInst = st.FindAsync(new WorkflowInstanceFilter { Id = cTs.ElsaInstanceId }).GetAwaiter().GetResult()!;
                cInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "leaf_work", WaitId = "w-lk-child", WaitKind = "decision",
                    BookmarkId = cTs.BookmarkToken, ExpiresAtMs = null,
                });
                st.SaveAsync(cInst).GetAwaiter().GetResult();
            }
        };
        try
        {
            using var sc = cell.Services.CreateScope();
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(rTs.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-child-locks IsIdleChild recheck expects idle child even with unchanged UpdatedAt");
        }
        finally
        {
            locks.OnAcquired = null;
        }
        (await LoadAsync(cell, rTs.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, cTs.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Post-lock root UpdatedAt >= idleBefore recheck: calling ExpireParkedRunAsync directly on a fresh root returns false.
        var fresh = await StartAsync(cell, "lk-single", "run-lk-fresh");
        using (var sc = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(fresh.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-lock root UpdatedAt >= idleBefore recheck must spare a fresh root");
        }
        (await LoadAsync(cell, fresh.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Post-lock IsAtClientStep / IsOpenEndedWait recheck: calling ExpireParkedRunAsync directly on an old waiting root returns false.
        await AgeAsync(cell, fresh.ElsaInstanceId, Now.AddHours(-52));
        using (var sc = cell.Services.CreateScope())
        {
            var store = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var fInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = fresh.ElsaInstanceId }))!;
            fInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "work", WaitId = "w-lk-1", WaitKind = "decision",
                BookmarkId = fresh.BookmarkToken, ExpiresAtMs = null,
            });
            await store.SaveAsync(fInst);
            var bridge = (ElsaBrainCellBridgeService)sc.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            (await bridge.ExpireParkedRunAsync(fresh.ElsaInstanceId, idleBefore, default))
                .Should().BeFalse("under-lock IsAtClientStep/IsOpenEndedWait recheck must spare a root waiting on a person");
        }
        (await LoadAsync(cell, fresh.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task ClientExpiry_RequiresRootAndChildLocks_AndPreChecksParentAndAllChildrenBeforeClosingAny()
    {
        var clock = new FixedClock(Now);
        var locks = new BusyLockProvider();
        var fence = new InMemoryRunClaimFence(clock);
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock, change: s =>
        {
            s.AddSingleton<IDistributedLockProvider>(locks);
            s.AddSingleton<IRunClaimFence>(fence);
        });

        // 1. Root lock held & child lock held -> RespondAsync(expired: true) returns 503 and closes nothing.
        var r = await StartAsync(cell, "lk-root-1", "run-lk-ce1");
        var sp = await NextAsync(cell, "run-lk-ce1", r, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();

        locks.Hold(r.ElsaInstanceId);
        var busyRoot = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-lk-ce1", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
            BookmarkToken = sp.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true, Capabilities = Caps(),
        }, default));
        busyRoot.Ok.Should().BeFalse();
        busyRoot.StatusCode.Should().Be(503);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        locks.Clear();
        locks.Hold(child.ElsaInstanceId);
        var busyChild = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-lk-ce1", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
            BookmarkToken = sp.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true, Capabilities = Caps(),
        }, default));
        busyChild.Ok.Should().BeFalse();
        busyChild.StatusCode.Should().Be(503);
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // Child is at AwaitHuman AND its lock is held -> WithTreeLockedAsync must acquire child locks BEFORE
        // HasOpenEndedWaitBelowAsync (returning 503, not 409 awaiting_human).
        using (var sc = cell.Services.CreateScope())
        {
            var store = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var cInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = child.ElsaInstanceId }))!;
            var origDir = cInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty];
            cInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "leaf_work", WaitId = "w-ce-1", WaitKind = "decision",
                BookmarkId = child.BookmarkToken, ExpiresAtMs = null,
            });
            await store.SaveAsync(cInst);
            var busyWaitingChild = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-lk-ce1", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
                BookmarkToken = sp.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true, Capabilities = Caps(),
            }, default));
            busyWaitingChild.Ok.Should().BeFalse();
            busyWaitingChild.StatusCode.Should().Be(503,
                "WithTreeLockedAsync must acquire child locks before HasOpenEndedWaitBelowAsync");
            cInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = origDir;
            await store.SaveAsync(cInst);
        }
        locks.Clear();

        // 2. Parent bookmark already deleted (CanClaimOrReplayBookmarkAsync fails) -> child stays Running!
        using (var scope = cell.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new Elsa.Workflows.Runtime.Filters.BookmarkFilter { BookmarkId = sp.BookmarkToken });
        }
        var refusedParent = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-lk-ce1", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
            BookmarkToken = sp.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true, Capabilities = Caps(),
        }, default));
        refusedParent.Ok.Should().BeFalse();
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running,
            "CanClaimOrReplayBookmarkAsync pre-check must prevent closing children when parent bookmark cannot be claimed");

        // 3. Two children where second's bookmark is gone -> checkOnly pre-check keeps first child Running.
        var r2 = await StartAsync(cell, "lk-root-2", "run-lk-ce2");
        var sp2 = await NextAsync(cell, "run-lk-ce2", r2, "prep",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 });
        var children2 = ((InternalCellDecision.SpawnSubWorkflows)sp2.Decision).Body.Children.ToList();
        using (var scope = cell.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                .DeleteAsync(new Elsa.Workflows.Runtime.Filters.BookmarkFilter { BookmarkId = children2[1].BookmarkToken });
        }

        var refusedChild = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-lk-ce2", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r2.ElsaInstanceId,
            BookmarkToken = sp2.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true, Capabilities = Caps(),
        }, default));
        refusedChild.Ok.Should().BeFalse();
        refusedChild.StatusCode.Should().Be(409);
        (await LoadAsync(cell, children2[0].ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running,
            "CloseExpiredChildrenAsync(checkOnly: true) must refuse before closing earlier sibling");
    }

    [Test]
    public async Task RetentionDelete_RechecksNewChildrenAndExpiryUnderAllLocks()
    {
        var clock = new FixedClock(Now);
        var locks = new BusyLockProvider();

        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock, change: s =>
        {
            s.AddSingleton<DesktopCellRetentionMetrics>();
            s.AddSingleton<IDistributedLockProvider>(locks);
        });

        // 1. Root becomes fresh right as its lock is acquired -> under-lock IsExpired recheck spares it.
        var r1 = await StartAsync(cell, "lk-single", "run-lk-ret1");
        await AgeAsync(cell, r1.ElsaInstanceId, Now.AddHours(-52));

        var r1Fired = 0;
        locks.OnAcquired = key =>
        {
            if (key == WorkflowInstanceLock.KeyForInstance(r1.ElsaInstanceId) && Interlocked.Exchange(ref r1Fired, 1) == 0)
                AgeAsync(cell, r1.ElsaInstanceId, Now.AddHours(-1)).GetAwaiter().GetResult();
        };

        var retSvc = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);

        (await retSvc.SweepOnceAsync(default)).Should().Be(0, "under-lock IsExpired recheck must spare a run that became fresh");
        (await LoadAsync(cell, r1.ElsaInstanceId)).Should().NotBeNull();
        locks.OnAcquired = null;

        // 2. A new child appears right as c2's lock is acquired -> under-all-locks new-child check returns null and deletes nothing.
        var r2 = await StartAsync(cell, "lk-root-1", "run-lk-ret2");
        var sp2 = await NextAsync(cell, "run-lk-ret2", r2, "r1");
        var c2 = ((InternalCellDecision.SpawnSubWorkflows)sp2.Decision).Body.Children.Single();
        await AgeAsync(cell, r2.ElsaInstanceId, Now.AddHours(-52));
        await AgeAsync(cell, c2.ElsaInstanceId, Now.AddHours(-52));

        var r2Fired = 0;
        var extraChildId = "lk-late-grandchild";
        locks.OnAcquired = key =>
        {
            if (key == WorkflowInstanceLock.KeyForInstance(c2.ElsaInstanceId) && Interlocked.Exchange(ref r2Fired, 1) == 0)
            {
                using var sc = cell.Services.CreateScope();
                var st = sc.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var cInst = st.FindAsync(new WorkflowInstanceFilter { Id = c2.ElsaInstanceId }).GetAwaiter().GetResult()!;
                var gc = new WorkflowInstance
                {
                    Id = extraChildId,
                    DefinitionId = cInst.DefinitionId,
                    DefinitionVersionId = cInst.DefinitionVersionId,
                    Version = cInst.Version,
                    ParentWorkflowInstanceId = c2.ElsaInstanceId,
                    CorrelationId = cInst.CorrelationId,
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    CreatedAt = Now.AddHours(-52),
                    UpdatedAt = Now.AddHours(-52),
                    WorkflowState = new Elsa.Workflows.State.WorkflowState
                    {
                        Id = extraChildId,
                        DefinitionId = cInst.DefinitionId,
                        DefinitionVersionId = cInst.DefinitionVersionId,
                        DefinitionVersion = cInst.Version,
                        Status = WorkflowStatus.Running,
                        SubStatus = WorkflowSubStatus.Suspended,
                        Properties = new Dictionary<string, object>(cInst.WorkflowState.Properties, StringComparer.Ordinal),
                    },
                };
                st.SaveAsync(gc).GetAwaiter().GetResult();
            }
        };

        (await retSvc.SweepOnceAsync(default)).Should().Be(0, "under-lock unlocked-child check must abort deletion when a new descendant appeared");
        (await LoadAsync(cell, r2.ElsaInstanceId)).Should().NotBeNull();
        (await LoadAsync(cell, c2.ElsaInstanceId)).Should().NotBeNull();
        (await LoadAsync(cell, extraChildId)).Should().NotBeNull();
        locks.OnAcquired = null;
    }

    [Test]
    public async Task Cancel_RequiresRootAndChildLocks_AndVerifiesChildOwnershipUnderChildLock()
    {
        var clock = new FixedClock(Now);
        var locks = new BusyLockProvider();
        await using var cell = await BuildCellAsync(CellPool.Desktop, Flows(), clock: clock, change: s =>
        {
            s.AddSingleton<IDistributedLockProvider>(locks);
        });

        var r = await StartAsync(cell, "lk-root-1", "run-lk-can");
        var sp = await NextAsync(cell, "run-lk-can", r, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();

        // 1. Root lock held -> CancelAsync returns 503 and keeps root and child Running.
        locks.Hold(r.ElsaInstanceId);
        var busyRoot = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-lk-can", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        busyRoot.Ok.Should().BeFalse();
        busyRoot.StatusCode.Should().Be(503);
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);

        // 2. Child lock held -> CancelAsync returns 503 and keeps child and root Running.
        locks.Clear();
        locks.Hold(child.ElsaInstanceId);
        var busyChild = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-lk-can", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        busyChild.Ok.Should().BeFalse();
        busyChild.StatusCode.Should().Be(503);
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running);
        locks.Clear();

        // 3. Child with mismatched tenant under parent -> EndChildLockedAsync skips child while cancelling parent.
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var cInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = child.ElsaInstanceId }))!;
            cInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropTenant] = "tenant-foreign";
            await store.SaveAsync(cInst);
        }
        var ok = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-lk-can", Caller = Caller(CellPool.Desktop), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
        (await LoadAsync(cell, r.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Finished);
        (await LoadAsync(cell, child.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running,
            "EndChildLockedAsync checks child tenant ownership under lock");

        // 4. Child with mismatched pool under parent -> EndChildLockedAsync skips child while cancelling parent.
        var rPool = await StartAsync(cell, "lk-root-1", "run-lk-can-pool");
        var spPool = await NextAsync(cell, "run-lk-can-pool", rPool, "r1");
        var childPool = ((InternalCellDecision.SpawnSubWorkflows)spPool.Decision).Body.Children.Single();
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var cInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = childPool.ElsaInstanceId }))!;
            cInst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropPool] = "saas";
            await store.SaveAsync(cInst);
        }
        var okPool = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-lk-can-pool", Caller = Caller(CellPool.Desktop), ElsaInstanceId = rPool.ElsaInstanceId,
        }, default));
        okPool.Ok.Should().BeTrue($"{okPool.StatusCode} {okPool.Error}");
        (await LoadAsync(cell, rPool.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Finished);
        (await LoadAsync(cell, childPool.ElsaInstanceId))!.Status.Should().Be(WorkflowStatus.Running,
            "EndChildLockedAsync checks child pool ownership under lock");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class BusyLockProvider : IDistributedLockProvider
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _keys = new(StringComparer.Ordinal);

        public Action<string>? OnAcquired { get; set; }
        public void Hold(string instanceId) { lock (_held) _held.Add(WorkflowInstanceLock.KeyForInstance(instanceId)); }
        public void Clear() { lock (_held) _held.Clear(); }
        public IDistributedLock CreateLock(string name) => new LockImpl(this, name);

        private sealed class LockImpl(BusyLockProvider owner, string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => TryAcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => AcquireAsync(timeout, ct).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
            {
                lock (owner._held) { if (owner._held.Contains(name)) return null; }
                var sem = owner._keys.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
                var wait = timeout == Timeout.InfiniteTimeSpan || timeout > TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : timeout;
                if (!await sem.WaitAsync(wait, ct)) return null;
                owner.OnAcquired?.Invoke(name);
                return new Handle(sem);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
                => await TryAcquireAsync(timeout ?? TimeSpan.FromMilliseconds(50), ct) ?? throw new TimeoutException($"Lock '{name}' busy.");

            private sealed class Handle(SemaphoreSlim sem) : IDistributedSynchronizationHandle
            {
                private int _disposed;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) sem.Release(); }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }
}
