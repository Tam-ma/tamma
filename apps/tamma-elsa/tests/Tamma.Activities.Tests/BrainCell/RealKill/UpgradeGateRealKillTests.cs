using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL upgrade-gate kill tests covering:
/// - Start recovery during root creation and after first commit before HTTP reply (single root on replay);
/// - External-action receipt recovery via <c>/continue</c> without resending the receipt;
/// - Child final delivery receipts (<c>push</c>, <c>open_pull_request</c>, <c>merge</c>) recovered
///   through the parent via <c>/continue</c>, <c>/active</c>, and <c>/respond(resume_state)</c>;
/// - Cancellation preserving accepted action records before confirming cancel (root, child, and
///   interrupted between saving the action record and ending the run);
/// - Cancellation interrupted between descendants and root completing idempotently on replay;
/// - An accepted answer on a timed gate surviving across the wait's deadline.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillUpgradeGate")]
public class UpgradeGateRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller GateCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-gate",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static StepReceipt WorkReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
    };

    private static StepReceipt ActionDoneReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ActionOutcome = ActionOutcome.Done,
    };

    private static InternalCellStartRequest StartCatalogRequest(
        string runId, string workflowId, string thread, params string[] extraCapabilities) => new()
    {
        RunId = runId,
        Caller = GateCaller,
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = "Real kill upgrade gate", Summary = string.Empty, Labels = new(), Language = "csharp" },
        ProtocolVersion = "v3",
        RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        Capabilities = new[] { BrainCellCapabilities.FullV3 }.Concat(extraCapabilities).Distinct(StringComparer.Ordinal).ToList(),
    };

    private static InternalCellDirectiveResponse AsChildEnvelope(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _harness = await PostgresKillHarness.CreateTemplateAsync();

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    // ── 1. Start: SIGKILL during root creation (both rollback and late-commit outcomes) ──

    [Test]
    public async Task Start_SigKillDuringRootCreation_ReplayStartCreatesSingleRootAndCompletes()
    {
        // (a) Rollback outcome: terminate the blocked DB backend before releasing the trap so the
        //     INSERT rolls back cleanly, leaving 0 instances; replay /start creates 1 new root.
        await VerifyStartDuringRootCreationAsync(dbSuffix: "ug_st_rb", runId: "rk-gate-start-rb", terminateBackend: true);

        // (b) Late-commit outcome: release the trap after SIGKILL and wait until the old DB backend
        //     exits; 0 or 1 instance may exist, and replay /start returns that existing root (if saved)
        //     or creates 1 new root, with exactly 1 root total.
        await VerifyStartDuringRootCreationAsync(dbSuffix: "ug_st_lc", runId: "rk-gate-start-lc", terminateBackend: false);
    }

    private async Task VerifyStartDuringRootCreationAsync(string dbSuffix, string runId, bool terminateBackend)
    {
        await using var db = await _harness.CreateTestDbAsync(dbSuffix);
        var key = RealCellServerProcess.CreateTestCellKey();
        var startReq = StartCatalogRequest(runId, PostgresKillHarness.CatalogBasicFlowId, $"t-{dbSuffix}");

        int blockedPid;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);

            await using var trap = await PostgresKillHarness.InstallBeforeRootInsertTrapAsync(db.ConnectionString);
            var inflight = client1.StartAsync(startReq);
            blockedPid = await trap.WaitUntilBlockedAndGetPidAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            if (terminateBackend)
                await PostgresKillHarness.TerminateBackendAsync(db.ConnectionString, blockedPid);
            await trap.ReleaseAndDropAsync();
        }

        await PostgresKillHarness.WaitUntilBackendGoneAsync(db.ConnectionString, blockedPid);

        var preRestartIds = await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString);
        if (terminateBackend)
            preRestartIds.Should().BeEmpty("terminated backend must roll back the uncommitted root insert");
        else
            preRestartIds.Count.Should().BeLessOrEqualTo(1, "after SIGKILL during root insert, 0 or 1 instance is legal");

        DateTimeOffset? savedCreatedAt = preRestartIds.Count == 1
            ? (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, preRestartIds[0]))!.CreatedAt
            : null;

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var started = await MustOk(client2.StartAsync(startReq));
        ExpectExecute(started, "first");
        if (preRestartIds.Count == 1)
        {
            started.ElsaInstanceId.Should().Be(preRestartIds[0], "replaying /start must return the already-saved root");
            (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, started.ElsaInstanceId))!.CreatedAt
                .Should().Be(savedCreatedAt!.Value);
        }
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { started.ElsaInstanceId }, "replaying /start must result in exactly one root");

        // Second replay of /start returns the exact same root without creating a duplicate.
        var replayed = await MustOk(client2.StartAsync(startReq));
        replayed.ElsaInstanceId.Should().Be(started.ElsaInstanceId);
        replayed.BookmarkToken.Should().Be(started.BookmarkToken);
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { started.ElsaInstanceId });

        var atAsk = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, started, "first", WorkReceipt())));
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, started.ElsaInstanceId))
            .Should().NotContain(started.BookmarkToken, "initial bookmark must be consumed");
        var wait = ExpectAwaitHuman(atAsk, "ask");
        var atLast = await MustOk(client2.RespondAsync(RespondReq(GateCaller, runId, atAsk, wait.WaitId, "approve")));
        ExpectExecute(atLast, "last");
        var done = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atLast, "last", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, started.ElsaInstanceId,
            new[] { "first", "ask", "last" }, expectedHumanResumes: 1, expectedChildren: 0,
            expectedResume: (wait.WaitId, "approve", AnsweredBy.User),
            expectedAllInstancesInDb: new[] { started.ElsaInstanceId });
    }

    // ── 2. Start: SIGKILL after first commit before HTTP reply ──────────

    [Test]
    public async Task Start_SigKillAfterCommitBeforeReply_ReplayStartReturnsSameRootAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_st_aft");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-start-after-commit";
        var startReq = StartCatalogRequest(runId, PostgresKillHarness.CatalogBasicFlowId, "t-ug-st-aft");

        string committedRootId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            await using var proxy = new CutOffTcpProxy(server1.Port);
            proxy.HoldServerReplies();
            using var proxied = new SignedBridgeHttpClient(proxy.BaseUrl, server1.CellKey, server1.CellId, server1.Pool);
            await using var notify = await PostgresKillHarness.InstallAfterFirstRootCommitNotifyAsync(db.ConnectionString);

            var inflight = proxied.StartAsync(startReq);
            committedRootId = await notify.WaitForCommitAsync();
            await server1.SigKillAsync();
            proxy.DropActiveConnections();

            var interrupted = await ExpectInterruptedAsync(inflight, allowOk: false);
            interrupted.Should().BeNull("client must not receive the /start reply before SIGKILL");
        }

        // Exactly one committed root row with its initial bookmark and creation timestamp.
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { committedRootId });
        var snapBefore = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, committedRootId))!;
        var bmBefore = (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, committedRootId)).Should().ContainSingle().Subject;

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var replayed = await MustOk(client2.StartAsync(startReq));
        replayed.ElsaInstanceId.Should().Be(committedRootId, "replaying /start must return the committed root");
        replayed.BookmarkToken.Should().Be(bmBefore, "replaying /start must return the same initial bookmark");
        ExpectExecute(replayed, "first");
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, committedRootId))!.CreatedAt
            .Should().Be(snapBefore.CreatedAt);
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { committedRootId }, "exactly one root must exist after /start replay");

        var atAsk = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, replayed, "first", WorkReceipt())));
        var wait = ExpectAwaitHuman(atAsk, "ask");
        var atLast = await MustOk(client2.RespondAsync(RespondReq(GateCaller, runId, atAsk, wait.WaitId, "approve")));
        var done = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atLast, "last", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, committedRootId,
            new[] { "first", "ask", "last" }, expectedHumanResumes: 1, expectedChildren: 0,
            expectedResume: (wait.WaitId, "approve", AnsweredBy.User),
            expectedAllInstancesInDb: new[] { committedRootId });
    }

    // ── 3. External-action receipt (`push`) recovered via /continue without resending ──

    [Test]
    public async Task ExternalAction_PushReceiptKilledDuringSave_ContinueRecoversWithoutResendingAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_push");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-push-receipt";

        InternalCellDirectiveResponse atPush;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atPrep = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverRootFlowId, "t-ug-push", "calls_and_fill")));
            ExpectExecute(atPrep, "prep");
            atPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));
            ExpectExecute(atPush, "push_step").ExactCalls.Should().ContainSingle()
                .Which.Should().BeOfType<ExactCall.GitAction>().Which.ActionKey.Should().Be("push");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atPush.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, atPush, "push_step", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPush.ElsaInstanceId);
        claimedBm.Should().Be(atPush.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // /active is read-only: lists the pending root without a decision (decision_unreadable: not_readable),
        // never hands out the finished push step, and leaves the stored claim untouched.
        var activeBefore = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-push",
        });
        activeBefore.Ok.Should().BeTrue(activeBefore.SafeSummary);
        var activeRunBefore = activeBefore.Value!.Runs.Should().ContainSingle().Subject;
        activeRunBefore.ElsaInstanceId.Should().Be(atPush.ElsaInstanceId);
        activeRunBefore.Decision.Should().BeNull("read-only /active must never hand out a step with a pending claim");
        activeRunBefore.DecisionUnreadable.Should().BeTrue();
        activeRunBefore.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

        // /continue finishes the stored claim and returns the step AFTER push without supplying the push receipt again.
        var atAfter = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atPush.ElsaInstanceId,
        }));
        ExpectExecute(atAfter, "after");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPush.ElsaInstanceId))
            .Should().NotContain(atPush.BookmarkToken, "consumed push bookmark must be deleted");

        // After /continue finishes the claim, /active reflects the new stage cleanly.
        var activeAfter = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-push",
        });
        activeAfter.Ok.Should().BeTrue(activeAfter.SafeSummary);
        activeAfter.Value!.Runs.Should().ContainSingle().Subject.StageId.Should().Be("after");

        var dupPush = await client2.NextStepAsync(NextReq(GateCaller, runId, atPush, "push_step", ActionDoneReceipt()));
        (dupPush.StatusCode, dupPush.ErrorCode).Should().Be((409, "stale_bookmark"));

        var done = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atAfter, "after", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, atPush.ElsaInstanceId,
            new[] { "prep", "push_step", "after" }, expectedHumanResumes: 0, expectedChildren: 0,
            expectedDoneActions: new[] { "push" },
            expectedAllInstancesInDb: new[] { atPush.ElsaInstanceId });
    }

    // ── 4. Child final `push` receipt while sibling + parent remain open ──

    [Test]
    public async Task ChildFinalDelivery_PushWithOpenSibling_RecoveredThroughParentGivesEachStepOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_ch_push");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-child-push-open-sibling";

        InternalCellDirectiveResponse atList;
        InternalCellDirectiveResponse parentWaiting;
        InternalChildSpawn child0Spawn;
        InternalChildSpawn child1Spawn;
        InternalCellDirectiveResponse child0AtAct;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            atList = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverFanOutFlowId, "t-ug-ch-push",
                BrainCellCapabilities.ForEachFlows, "calls_and_fill")));
            ExpectExecute(atList, "list");

            parentWaiting = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atList, "list",
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 })));
            var children = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
            children.Should().HaveCount(2);
            child0Spawn = children[0];
            child1Spawn = children[1];

            // Advance child #0 to its final `push` step; keep child #1 open at `prep`.
            child0AtAct = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(child0Spawn, parentWaiting), "prep", WorkReceipt())));
            ExpectExecute(child0AtAct, "act").ExactCalls.Should().ContainSingle()
                .Which.Should().BeOfType<ExactCall.GitAction>().Which.ActionKey.Should().Be("push");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, child0AtAct.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, child0AtAct, "act", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Child #0 has its final push receipt durably claimed while its instance row is still Running.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, child0AtAct.ElsaInstanceId);
        claimedBm.Should().Be(child0AtAct.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Parent's own stale next-step never returns child #0's finished push step.
        var pStale = await client2.NextStepAsync(NextReq(GateCaller, runId, atList, "list",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 }));
        (pStale.StatusCode, pStale.ErrorCode).Should().Be((409, "stale_bookmark"));

        // Recover through the PARENT first via /continue: child #0 must NOT be handed out as executable;
        // only open sibling child #1 is returned!
        var parentCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
        }));
        var contBody = parentCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        contBody.Children.Should().ContainSingle("only the still-open sibling may be returned as executable");
        contBody.Children.Single().ElsaInstanceId.Should().Be(child1Spawn.ElsaInstanceId);
        contBody.Children.Single().Step.StageId.Should().Be("prep");
        contBody.ChildStates!.Should().ContainSingle(s => s.ChildRunId == child0Spawn.ElsaInstanceId && s.State == ChildRunState.Ended);
        contBody.ChildStates!.Should().ContainSingle(s => s.ChildRunId == child1Spawn.ElsaInstanceId && s.State == ChildRunState.Running);

        // /active also shows only open sibling child #1 as executable.
        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-ch-push",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        active.Value!.Runs.Should().ContainSingle().Subject.Children!
            .Should().ContainSingle().Which.ElsaInstanceId.Should().Be(child1Spawn.ElsaInstanceId);

        // Finish open sibling child #1, fan in both children, and complete parent.
        var child1AtAct = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(child1Spawn, parentWaiting), "prep", WorkReceipt())));
        var child1Done = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, child1AtAct, "act", ActionDoneReceipt())));
        child1Done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var fanInReceipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Items = new()
            {
                new StepReceiptItem { Id = child0Spawn.Target!, Status = "succeeded" },
                new StepReceiptItem { Id = child1Spawn.Target!, Status = "succeeded" },
            },
        };
        var childResults = new List<InternalChildResult>
        {
            new() { ElsaInstanceId = child0Spawn.ElsaInstanceId, Outcome = ChildOutcome.Completed },
            new() { ElsaInstanceId = child1Spawn.ElsaInstanceId, Outcome = ChildOutcome.Completed },
        };
        var atAfter = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, parentWaiting, "parts", fanInReceipt, childResults)));
        ExpectExecute(atAfter, "after");
        var rootDone = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atAfter, "after", WorkReceipt())));
        rootDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { parentWaiting.ElsaInstanceId, child0Spawn.ElsaInstanceId, child1Spawn.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, child0Spawn.ElsaInstanceId,
            new[] { "prep", "act" }, expectedHumanResumes: 0, expectedChildren: 0, expectedDoneActions: new[] { "push" });
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, child1Spawn.ElsaInstanceId,
            new[] { "prep", "act" }, expectedHumanResumes: 0, expectedChildren: 0, expectedDoneActions: new[] { "push" });
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, parentWaiting.ElsaInstanceId,
            new[] { "list", "parts", "after" }, expectedHumanResumes: 0, expectedChildren: 2, expectedAllInstancesInDb: tree);
    }

    // ── 5. Child final `open_pull_request` and `merge` recovered via /active and /respond(resume_state) ──

    [Test]
    public async Task ChildFinalDelivery_OpenPrAndMerge_ContinueActiveAndResumeStateGiveEachStepOnce()
    {
        await VerifyChildDeliveryRecoveredThroughParentAsync(
            dbSuffix: "ug_ch_pr",
            runId: "rk-gate-child-pr",
            parentWorkflowId: PostgresKillHarness.CatalogDeliverParentPrFlowId,
            actionKey: "open_pull_request",
            viaActive: true);

        await VerifyChildDeliveryRecoveredThroughParentAsync(
            dbSuffix: "ug_ch_mrg",
            runId: "rk-gate-child-merge",
            parentWorkflowId: PostgresKillHarness.CatalogDeliverParentMergeFlowId,
            actionKey: "merge",
            viaActive: false);
    }

    private async Task VerifyChildDeliveryRecoveredThroughParentAsync(
        string dbSuffix, string runId, string parentWorkflowId, string actionKey, bool viaActive)
    {
        await using var db = await _harness.CreateTestDbAsync(dbSuffix);
        var key = RealCellServerProcess.CreateTestCellKey();
        var threadId = $"t-{dbSuffix}";

        InternalCellDirectiveResponse s0;
        InternalCellDirectiveResponse atGate;
        InternalAwaitHuman gateWait;
        InternalCellDirectiveResponse parentWaiting;
        InternalCellDirectiveResponse childAtAct;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            s0 = await MustOk(client1.StartAsync(StartCatalogRequest(runId, parentWorkflowId, threadId, "calls_and_fill")));
            atGate = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, s0, "start", WorkReceipt())));
            gateWait = ExpectAwaitHuman(atGate, "ok");
            parentWaiting = await MustOk(client1.RespondAsync(RespondReq(GateCaller, runId, atGate, gateWait.WaitId, "approve")));
            var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
            childAtAct = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(childSpawn, parentWaiting), "prep", WorkReceipt())));
            ExpectExecute(childAtAct, "act").ExactCalls.Should().ContainSingle()
                .Which.Should().BeOfType<ExactCall.GitAction>().Which.ActionKey.Should().Be(actionKey);

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, childAtAct.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, childAtAct, "act", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Parent's own next-step and respond (without resume_state) never return the child's finished delivery step.
        (await client2.NextStepAsync(NextReq(GateCaller, runId, s0, "start", WorkReceipt())))
            .StatusCode.Should().Be(409);
        (await client2.RespondAsync(RespondReq(GateCaller, runId, atGate, gateWait.WaitId, "approve")))
            .StatusCode.Should().Be(409);
        (await client2.RespondAsync(RespondReq(GateCaller, runId, atGate, gateWait.WaitId, "decline")))
            .StatusCode.Should().Be(409);
        (await client2.NextStepAsync(NextReq(GateCaller, runId, parentWaiting, "deliver", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = childAtAct.ElsaInstanceId, Outcome = ChildOutcome.Completed } })))
            .StatusCode.Should().Be(409);

        if (viaActive)
        {
            // /active is read-only: lists the child without a decision (decision_unreadable: not_readable),
            // never hands out its finished delivery step, and leaves its claim untouched until /continue finishes it.
            var active = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = threadId,
            });
            active.Ok.Should().BeTrue(active.SafeSummary);
            var listedChild = active.Value!.Runs.Should().ContainSingle().Subject.Children.Should().ContainSingle().Subject;
            listedChild.ElsaInstanceId.Should().Be(childAtAct.ElsaInstanceId);
            listedChild.Decision.Should().BeNull($"read-only /active must never hand out finished child {actionKey} step");
            listedChild.DecisionUnreadable.Should().BeTrue();
            listedChild.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

            var parentCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
            }));
            parentCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty();
        }
        else
        {
            var resumed = await MustOk(client2.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = parentWaiting.ElsaInstanceId,
                BookmarkToken = parentWaiting.BookmarkToken, ResumeState = ResumeState.Suspended,
            }));
            resumed.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                .Subject.Body.Children.Should().BeEmpty(
                    $"/respond(resume_state) must not hand out finished child {actionKey} step again");
        }
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, childAtAct.ElsaInstanceId))
            .Should().NotContain(childAtAct.BookmarkToken, "consumed child delivery bookmark must be deleted");

        // Complete parent cleanly and verify exact ledger + done action.
        var atAfter = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, parentWaiting, "deliver", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = childAtAct.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        var rootDone = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atAfter, "after", WorkReceipt())));
        rootDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { parentWaiting.ElsaInstanceId, childAtAct.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, childAtAct.ElsaInstanceId,
            new[] { "prep", "act" }, expectedHumanResumes: 0, expectedChildren: 0, expectedDoneActions: new[] { actionKey });
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, parentWaiting.ElsaInstanceId,
            new[] { "start", "ok", "deliver", "after" }, expectedHumanResumes: 1, expectedChildren: 1,
            expectedResume: (gateWait.WaitId, "approve", AnsweredBy.User), expectedAllInstancesInDb: tree);
    }

    // ── 6. Cancel after accepted push receipt (push -> open_pull_request; root, child, kill between saves) ──

    [Test]
    public async Task Cancel_AfterAcceptedPushReceipt_RootAndChildSaveDoneActionBeforeConfirmingCancel()
    {
        // (a) Root (`push -> open_pull_request`): kill after durable claim of push receipt, restart,
        //     then interrupt cancel AFTER the done-action record commits and BEFORE the terminal Finished
        //     update commits; repeating cancel reports DoneActions=["push"] and OpenActions=empty (no open_pull_request).
        await using (var db = await _harness.CreateTestDbAsync("ug_can_rt"))
        {
            var key = RealCellServerProcess.CreateTestCellKey();
            const string runId = "rk-gate-cancel-root-push";

            InternalCellDirectiveResponse atPush;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                var atPrep = await MustOk(client1.StartAsync(StartCatalogRequest(
                    runId, PostgresKillHarness.CatalogDeliverPushThenPrFlowId, "t-ug-can-rt", "calls_and_fill")));
                atPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, atPush.ElsaInstanceId);
                var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, atPush, "first_act", ActionDoneReceipt()));
                await trap.WaitUntilBlockedAsync(server1);
                await server1.SigKillAsync();
                await ExpectInterruptedAsync(inflight);
                await trap.ReleaseAndDropAsync();
            }

            // Second server: trap ONLY the Finished update during /cancel so the done-action record commits first!
            await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server2.WaitReadyAsync();
                using var client2 = new SignedBridgeHttpClient(server2);

                await using var finTrap = await PostgresKillHarness.InstallBeforeInstanceFinishedUpdateTrapAsync(
                    db.ConnectionString, atPush.ElsaInstanceId);
                var cancelInflight = client2.CancelAsync(new InternalCellCancelRequest
                {
                    RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
                });
                await finTrap.WaitUntilBlockedAsync(server2);
                await server2.SigKillAsync();
                await ExpectInterruptedAsync(cancelInflight);
                await finTrap.ReleaseAndDropAsync();
            }

            // Done-action record is already durably saved (claim cleared) while instance is still Running before cancel finishes.
            (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().Be("Running");
            var (_, _, hasClaimAfterSave) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPush.ElsaInstanceId);
            hasClaimAfterSave.Should().BeFalse("done-action save must commit and clear the stored claim before cancel ends the run");

            // Third server: repeating /cancel finishes ending the run and still reports DoneActions=["push"] with empty OpenActions!
            await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server3.WaitReadyAsync();
            using var client3 = new SignedBridgeHttpClient(server3);

            var cancelled = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            var halt = cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
            halt.Reason.Code.Should().Be(HaltCode.Cancelled);
            cancelled.DoneActions.Should().Equal(new[] { "push" });
            halt.Reason.OpenActions.Should().BeNullOrEmpty("cancel must not advance to open_pull_request or leave push open");

            var repeat = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            repeat.DoneActions.Should().Equal(new[] { "push" });
            repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().BeEmpty();

            var evs = await client3.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = GateCaller, ElsaInstanceId = atPush.ElsaInstanceId });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            evs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
                .Select(e => (e.ActionKey, e.ActionOutcome))
                .Should().Equal(new[] { ((string?)"push", (string?)"done") });
        }

        // (b) Child (`push -> open_pull_request`): kill child after durable claim of push receipt, restart, then cancel root by RunId.
        await using (var db = await _harness.CreateTestDbAsync("ug_can_ch"))
        {
            var key = RealCellServerProcess.CreateTestCellKey();
            const string runId = "rk-gate-cancel-child-push";

            InternalCellDirectiveResponse parentWaiting;
            InternalCellDirectiveResponse childAtPush;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                var s0 = await MustOk(client1.StartAsync(StartCatalogRequest(
                    runId, PostgresKillHarness.CatalogDeliverParentPushThenPrFlowId, "t-ug-can-ch", "calls_and_fill")));
                var atGate = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, s0, "start", WorkReceipt())));
                var wait = ExpectAwaitHuman(atGate, "ok");
                parentWaiting = await MustOk(client1.RespondAsync(RespondReq(GateCaller, runId, atGate, wait.WaitId, "approve")));
                var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
                childAtPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(childSpawn, parentWaiting), "prep", WorkReceipt())));

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, childAtPush.ElsaInstanceId);
                var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, childAtPush, "first_act", ActionDoneReceipt()));
                await trap.WaitUntilBlockedAsync(server1);
                await server1.SigKillAsync();
                await ExpectInterruptedAsync(inflight);
                await trap.ReleaseAndDropAsync();
            }

            await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            var halt = cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
            halt.Reason.Code.Should().Be(HaltCode.Cancelled);
            cancelled.DoneActions.Should().Equal(new[] { "push" });
            halt.Reason.OpenActions.Should().BeNullOrEmpty("child cancel must not advance to open_pull_request");

            var repeat = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            repeat.DoneActions.Should().Equal(new[] { "push" });
            repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();

            foreach (var id in new[] { parentWaiting.ElsaInstanceId, childAtPush.ElsaInstanceId })
            {
                var snap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, id))!;
                snap.Status.Should().Be("Finished");
                snap.SubStatus.Should().Be("Cancelled");
                (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, id)).Should().BeEmpty();
                (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, id)).HasClaimedInput.Should().BeFalse();
            }
        }
    }

    // ── 9. Cancel after accepted open_pull_request receipt (open_pull_request -> merge) ──

    [Test]
    public async Task Cancel_AfterAcceptedOpenPrReceipt_RecordsDoneWithoutAdvancingToMerge()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_pr");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-root-pr";

        InternalCellDirectiveResponse atPr;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atPrep = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverPrThenMergeFlowId, "t-ug-can-pr", "calls_and_fill")));
            atPr = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atPr.ElsaInstanceId);
            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, atPr, "first_act", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Interrupt cancel between saving the done-action record and ending the run.
        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            await using var finTrap = await PostgresKillHarness.InstallBeforeInstanceFinishedUpdateTrapAsync(
                db.ConnectionString, atPr.ElsaInstanceId);
            var cancelInflight = client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            });
            await finTrap.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            await ExpectInterruptedAsync(cancelInflight);
            await finTrap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, atPr.ElsaInstanceId)).Should().Be("Running");
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPr.ElsaInstanceId)).HasClaimedInput.Should().BeFalse();

        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server3.WaitReadyAsync();
        using var client3 = new SignedBridgeHttpClient(server3);

        var cancelled = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        }));
        var halt = cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
        halt.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.DoneActions.Should().Equal(new[] { "open_pull_request" });
        halt.Reason.OpenActions.Should().BeNullOrEmpty("cancel must not advance to merge or leave open_pull_request open");

        var repeat = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        }));
        repeat.DoneActions.Should().Equal(new[] { "open_pull_request" });
        repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();

        var evs = await client3.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = GateCaller, ElsaInstanceId = atPr.ElsaInstanceId });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        evs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"open_pull_request", (string?)"done") });
    }

    // ── 7. Cancel interrupted between descendants and root ──────────────

    [Test]
    public async Task Cancel_SigKillBetweenDescendantsAndRoot_ReplayCancelCompletesIdempotently()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_mid");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-between-children-and-root";

        string rootId;
        string midId;
        string leafId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);

            var r0 = await MustOk(client1.StartAsync(StartCatalogRequest(runId, PostgresKillHarness.CatalogNestedRootFlowId, "t-ug-can-mid")));
            rootId = r0.ElsaInstanceId;
            var rootWait = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, r0, "root_start", WorkReceipt())));
            var midSpawn = rootWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            midId = midSpawn.ElsaInstanceId;
            var midWait = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(midSpawn, rootWait), "mid_start", WorkReceipt())));
            var leafSpawn = midWait.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            leafId = leafSpawn.ElsaInstanceId;
            var leafAsk = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(leafSpawn, midWait), "leaf_work", WorkReceipt())));
            ExpectAwaitHuman(leafAsk, "leaf_ask");

            // Block root's Finished update ONLY after descendants have already committed Finished.
            await using var trap = await PostgresKillHarness.InstallBeforeRootCancelAfterChildrenFinishedTrapAsync(
                db.ConnectionString, rootId);
            var cancelInflight = client1.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = rootId,
            });
            await trap.WaitUntilBlockedAsync(server1);

            // Confirm mid & leaf are already Finished while root is still Running!
            (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, leafId)).Should().Be("Finished");
            (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, midId)).Should().Be("Finished");
            (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, rootId)).Should().Be("Running");

            await server1.SigKillAsync();
            await ExpectInterruptedAsync(cancelInflight);
            await trap.ReleaseAndDropAsync();
        }

        // After SIGKILL: descendants finished, root still Running.
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, leafId)).Should().Be("Finished");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, midId)).Should().Be("Finished");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, rootId)).Should().Be("Running");

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Replaying /cancel finishes cancelling root idempotently without duplicating descendant events.
        var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = rootId,
        }));
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var repeat = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = rootId,
        }));
        repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { rootId, midId, leafId });

        foreach (var (id, reason) in new[] { (rootId, "cancelled"), (midId, "parent_cancelled"), (leafId, "parent_cancelled") })
        {
            var snap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, id))!;
            snap.Status.Should().Be("Finished");
            snap.SubStatus.Should().Be("Cancelled");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, id)).Should().BeEmpty();
            (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, id)).HasClaimedInput.Should().BeFalse();

            var evs = await client2.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = GateCaller, ElsaInstanceId = id });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            evs.Value!.HistoryIncomplete.Should().NotBe(true);
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == reason).Should().Be(1);
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished && e.Outcome == "cancelled").Should().Be(1);
        }
    }

    // ── 8. Accepted answer across a timed wait's deadline ───────────────

    [Test]
    public async Task TimedWait_AcceptedAnswerAcrossDeadline_AnswerWinsAfterRestartAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_timed");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-timed-wait";

        InternalCellDirectiveResponse atAsk;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atFirst = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogTimedGateFlowId, "t-ug-timed")));
            atAsk = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atFirst, "first", WorkReceipt())));
            wait = ExpectAwaitHuman(atAsk, "ask");
            wait.ExpiresAtMs.Should().BeGreaterThan(0, "timed gate must carry an explicit expiration timestamp");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atAsk.ElsaInstanceId);
            var inflight = client1.RespondAsync(RespondReq(GateCaller, runId, atAsk, wait.WaitId, "approve"));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Verify the accepted answer became durable well before the long initial deadline, then move the
        // deadline under deterministic test control right past acceptedAtMs so it is already overdue.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        claimedBm.Should().Be(atAsk.BookmarkToken);
        hasInput.Should().BeTrue();
        var acceptedAtMs = await PostgresKillHarness.GetClaimAcceptedAtMsAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        acceptedAtMs.Should().NotBeNull("durable claim must record the acceptance timestamp");
        acceptedAtMs!.Value.Should().BeLessThan(wait.ExpiresAtMs, "the claim must commit before the timed wait expires");

        var controlledDeadlineMs = acceptedAtMs.Value + 1;
        await PostgresKillHarness.ShortenTimedWaitDeadlineAfterClaimAsync(
            db.ConnectionString, atAsk.ElsaInstanceId, controlledDeadlineMs);

        while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= controlledDeadlineMs)
            await Task.Delay(25);

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // /continue FIRST with resumeUnclaimed OFF: the accepted answer wins across the expired deadline!
        var atLast = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atAsk.ElsaInstanceId,
        }));
        ExpectExecute(atLast, "last");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAsk.ElsaInstanceId))
            .Should().NotContain(atAsk.BookmarkToken, "consumed wait bookmark must be deleted after recovery");

        var dup = await client2.RespondAsync(RespondReq(GateCaller, runId, atAsk, wait.WaitId, "approve"));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var done = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, atLast, "last", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var evs = await client2.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atAsk.ElsaInstanceId,
        });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        evs.Value!.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired,
            "timely accepted answer must never be converted into a wait expiration");

        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, GateCaller, runId, atAsk.ElsaInstanceId,
            new[] { "first", "ask", "last" }, expectedHumanResumes: 1, expectedChildren: 0,
            expectedResume: (wait.WaitId, "approve", AnsweredBy.User),
            expectedAllInstancesInDb: new[] { atAsk.ElsaInstanceId });
    }

    // ── 10. Real SIGKILL between cancel action-save and terminal end save ─

    [Test]
    public async Task Cancel_InterruptedBetweenActionSaveAndEnd_ActiveHidesStepAndContinueFinishesCancel()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_mid2");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-between-saves";
        const string canaryRunId = "rk-gate-cancel-obs-canary";

        InternalCellDirectiveResponse atPush;
        InternalCellDirectiveResponse canary;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            canary = await MustOk(client1.StartAsync(StartCatalogRequest(
                canaryRunId, PostgresKillHarness.CatalogBasicFlowId, "t-ug-can-canary")));
            var atPrep = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverPushThenPrFlowId, "t-ug-can-m2", "calls_and_fill")));
            atPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atPush.ElsaInstanceId);
            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, atPush, "first_act", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Plant the canary marked run and boot the observer cell BEFORE the interrupted cancel,
        // waiting deterministically until the observer's startup sweep finishes the canary run
        // so the observer's next periodic sweep is a full interval away.
        await PostgresKillHarness.SetCancelRequestedMarkAsync(db.ConnectionString, canary.ElsaInstanceId, "cancelled");
        await using var serverObs = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-can-obs");
        await serverObs.WaitReadyAsync();
        await PostgresKillHarness.WaitUntilInstanceStatusAsync(db.ConnectionString, canary.ElsaInstanceId, "Finished", "Cancelled");
        using var clientObs = new SignedBridgeHttpClient(serverObs);

        // Real SIGKILL during /cancel AFTER the action record + cancel-in-progress mark commit, BEFORE Finished commits.
        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-can-w"))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            await using var finTrap = await PostgresKillHarness.InstallBeforeInstanceFinishedUpdateTrapAsync(
                db.ConnectionString, atPush.ElsaInstanceId);
            var cancelInflight = client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            });
            await finTrap.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            await ExpectInterruptedAsync(cancelInflight);
            await finTrap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().Be("Running");
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPush.ElsaInstanceId)).HasClaimedInput.Should().BeFalse();

        // BEFORE repeating /cancel: /active on the observer cell keeps the finished push step hidden.
        var active = await clientObs.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-can-m2",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        var listed = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
        listed.Decision.Should().BeNull("interrupted cancel must never hand out the finished push step");
        listed.DecisionUnreadable.Should().BeTrue();
        listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

        // BEFORE repeating /cancel: /continue finishes the interrupted cancel cleanly (never instance_faulted or Execute).
        var cont = await MustOk(clientObs.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atPush.ElsaInstanceId,
        }));
        var halt = cont.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
        halt.Reason.Code.Should().Be(HaltCode.Cancelled);
        halt.Reason.OpenActions.Should().BeNullOrEmpty("finished push must not appear in open actions");
        cont.EndedByCell.Should().BeTrue();

        var snap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, atPush.ElsaInstanceId))!;
        snap.Status.Should().Be("Finished");
        snap.SubStatus.Should().Be("Cancelled");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().BeEmpty();

        var evs = await clientObs.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atPush.ElsaInstanceId,
        });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        evs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"push", (string?)"done") });
    }

    // ── 11. Real two-process PostgreSQL list snapshot (/active and /open) ─

    [Test]
    public async Task ListSnapshot_TwoCells_ActiveAndOpenServeConsistentSnapshot()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_2cell_ls");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runIdA = "rk-gate-two-cells-list-a";
        const string runIdB = "rk-gate-two-cells-list-b";
        const string otherRunId = "rk-gate-two-cells-other";

        await using var readerRole = await PostgresKillHarness.CreateReaderRoleAsync(db.ConnectionString, db.Name);
        await using var serverA = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-list-a");
        await using var serverB = RealCellServerProcess.Start(readerRole.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-list-b");
        await serverA.WaitReadyAsync();
        await serverB.WaitReadyAsync();

        using var clientA = new SignedBridgeHttpClient(serverA);
        using var clientB = new SignedBridgeHttpClient(serverB);

        // Cell A starts two runs and advances both to "first_act" (push).
        var atPrep1 = await MustOk(clientA.StartAsync(StartCatalogRequest(
            runIdA, PostgresKillHarness.CatalogDeliverPushThenPrFlowId, "t-ug-2ls", "calls_and_fill")));
        var run1AtPush = await MustOk(clientA.NextStepAsync(NextReq(GateCaller, runIdA, atPrep1, "prep", WorkReceipt())));

        var atPrep2 = await MustOk(clientA.StartAsync(StartCatalogRequest(
            runIdB, PostgresKillHarness.CatalogDeliverPushThenPrFlowId, "t-ug-2ls", "calls_and_fill")));
        var run2AtPush = await MustOk(clientA.NextStepAsync(NextReq(GateCaller, runIdB, atPrep2, "prep", WorkReceipt())));

        // Order the two runs by instance id and insert 205 running filler rows strictly between them
        // so serverB's SnapshotBatchSize=200 reads firstRun in batch 1 and secondRun in batch 2.
        var (firstRunId, firstAtPush, secondRunId, secondAtPush) =
            string.CompareOrdinal(run1AtPush.ElsaInstanceId, run2AtPush.ElsaInstanceId) < 0
                ? (runIdA, run1AtPush, runIdB, run2AtPush)
                : (runIdB, run2AtPush, runIdA, run1AtPush);
        await PostgresKillHarness.InsertRunningFillerInstancesAsync(
            db.ConnectionString, firstAtPush.ElsaInstanceId, firstAtPush.ElsaInstanceId, 205);

        // Pause serverB's READ ONLY REPEATABLE READ snapshot on the first row of batch 1 (firstAtPush),
        // then commit BOTH runs on serverA before releasing so batch 2 starts a fresh SELECT strictly
        // after both commits and must still observe the exact same snapshot.
        await using (var batchBarrier = await PostgresKillHarness.InstallReadOnlySnapshotRowBarrierAsync(
            db.ConnectionString, readerRole.RoleName, firstAtPush.ElsaInstanceId))
        {
            var activeAcrossBatchesTask = clientB.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
            });
            await batchBarrier.WaitUntilBlockedAsync(serverB);

            // Writer (serverA, superuser bypassing RLS) commits BOTH runs to "second_act" between serverB's batches!
            var adv1 = await MustOk(clientA.NextStepAsync(NextReq(GateCaller, firstRunId, firstAtPush, "first_act", ActionDoneReceipt())));
            var adv2 = await MustOk(clientA.NextStepAsync(NextReq(GateCaller, secondRunId, secondAtPush, "first_act", ActionDoneReceipt())));
            ExpectExecute(adv1, "second_act");
            ExpectExecute(adv2, "second_act");

            await batchBarrier.ReleaseAndDropAsync();
            var activeAcrossBatches = await activeAcrossBatchesTask;
            activeAcrossBatches.Ok.Should().BeTrue(activeAcrossBatches.SafeSummary);
            activeAcrossBatches.Value!.More.Should().BeFalse();

            var snapFirst = activeAcrossBatches.Value.Runs.Should().ContainSingle(r => r.RunId == firstRunId).Subject;
            var snapSecond = activeAcrossBatches.Value.Runs.Should().ContainSingle(r => r.RunId == secondRunId).Subject;
            snapFirst.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId
                .Should().Be("first_act", "batch 1 must reflect the snapshot start before writer committed");
            snapSecond.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId
                .Should().Be("first_act", "batch 2 must reflect the exact same pre-commit snapshot (no torn read)");
        }

        // After the batch-boundary snapshot finishes, a fresh /active on Cell B sees both runs at "second_act".
        var activeAfter = await clientB.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
        });
        activeAfter.Ok.Should().BeTrue(activeAfter.SafeSummary);
        activeAfter.Value!.More.Should().BeFalse();
        foreach (var rid in new[] { firstRunId, secondRunId })
        {
            var listed = activeAfter.Value.Runs.Should().ContainSingle(r => r.RunId == rid).Subject;
            listed.DecisionUnreadable.Should().BeNull();
            listed.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("second_act");
        }

        // Also prove a pending claim on Cell A hides the step on Cell B across both /active and /open.
        var atSecond1 = activeAfter.Value.Runs.Single(r => r.RunId == firstRunId);
        await using (var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, firstAtPush.ElsaInstanceId))
        {
            var inflight = clientA.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = firstRunId, Caller = GateCaller, ElsaInstanceId = firstAtPush.ElsaInstanceId,
                BookmarkToken = atSecond1.BookmarkToken!, StageId = "second_act", StepSeq = 3,
                Receipt = ActionDoneReceipt(), Capabilities = new[] { BrainCellCapabilities.FullV3, "calls_and_fill" }.ToList(),
            });
            await trap.WaitUntilBlockedAsync(serverA);

            var activeDuring = await clientB.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
            });
            activeDuring.Ok.Should().BeTrue(activeDuring.SafeSummary);
            var listedDuring = activeDuring.Value!.Runs.Should().ContainSingle(r => r.RunId == firstRunId).Subject;
            listedDuring.Decision.Should().BeNull("second cell must hide a step with a committed claim");
            listedDuring.DecisionUnreadable.Should().BeTrue();
            listedDuring.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

            var openDuring = await clientB.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = GateCaller });
            openDuring.Ok.Should().BeTrue(openDuring.SafeSummary);
            var openListed = openDuring.Value!.Runs.Should().ContainSingle(r => r.RunId == firstRunId).Subject;
            openListed.WaitsForPerson.Should().BeFalse();

            await trap.ReleaseAndDropAsync();
            var advAfter = await MustOk(inflight);
            ExpectExecute(advAfter, "after");
        }

        // Corrupt a row belonging to another tenant: without independent owner metadata, both /active and /open set more=true.
        var otherCaller = new InternalCaller
        {
            TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c99",
            SeatId = "seat-rk-other",
            SeatTier = SeatTier.Pro,
            Pool = CellPool.Desktop,
        };
        var otherStart = new InternalCellStartRequest
        {
            RunId = otherRunId,
            Caller = otherCaller,
            WorkflowId = PostgresKillHarness.CatalogBasicFlowId,
            Issue = new IssueContext { Title = "Real kill upgrade gate", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-other", ThreadId = "t-ug-2ls-other", ProjectId = "proj-rk-other", Origin = RunOrigin.Chat },
            Capabilities = new[] { BrainCellCapabilities.FullV3 }.ToList(),
        };
        var otherInst = await MustOk(clientA.StartAsync(otherStart));
        await PostgresKillHarness.CorruptInstanceDataAsync(
            db.ConnectionString, otherInst.ElsaInstanceId,
            $"{{\"Tamma:BrainCell:TenantId\":\"{otherCaller.TenantId}\", truncated");

        var activeWithOtherCorrupt = await clientB.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
        });
        activeWithOtherCorrupt.Ok.Should().BeTrue(activeWithOtherCorrupt.SafeSummary);
        activeWithOtherCorrupt.Value!.More.Should().BeTrue("unreadable row without independent owner metadata must set more=true on /active");

        var openWithOtherCorrupt = await clientB.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = GateCaller });
        openWithOtherCorrupt.Ok.Should().BeTrue(openWithOtherCorrupt.SafeSummary);
        openWithOtherCorrupt.Value!.More.Should().BeTrue("unreadable row without independent owner metadata must set more=true on /open");
    }

    // ── 12. Real SIGKILL right after root cancel mark -> startup recovery with zero requests ──

    [Test]
    public async Task Cancel_SigKillRightAfterRootMark_StartupRecoveryFinishesWithoutAnyRequest()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_mark");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-root-mark";

        string rootId;
        InternalCellDirectiveResponse childAtPush;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var r0 = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverParentPushThenPrFlowId, "t-ug-can-mark", "calls_and_fill")));
            rootId = r0.ElsaInstanceId;
            var atOk = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, r0, "start", WorkReceipt())));
            var wait = atOk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            var spawned = await MustOk(client1.RespondAsync(RespondReq(GateCaller, runId, atOk, wait.WaitId, "approve")));
            var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            var childRef = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawned.WorkflowVersion, PackVersion = spawned.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };
            childAtPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, childRef, "prep", WorkReceipt())));

            // Accept child's push receipt into claim fence, then SIGKILL before child's state save.
            await using var claimTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, childAtPush.ElsaInstanceId);
            var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, childAtPush, "first_act", ActionDoneReceipt()));
            await claimTrap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await claimTrap.ReleaseAndDropAsync();
        }

        // Start server2 and issue /cancel on root: root's cancel mark commits FIRST, then child's
        // update hits the trap -> SIGKILL server2 right after the root mark commits.
        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);
            await using var childTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, childAtPush.ElsaInstanceId);
            var cancelTask = client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            });
            await childTrap.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            await ExpectInterruptedAsync(cancelTask);
            await childTrap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, rootId)).Should().Be("Running");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, childAtPush.ElsaInstanceId)).Should().Be("Running");
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, childAtPush.ElsaInstanceId)).HasClaimedInput.Should().BeTrue();

        // Start server3 and send ZERO bridge requests: its startup sweep must finish cancelling both root and child!
        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-can-boot");
        await server3.WaitReadyAsync();

        await PostgresKillHarness.WaitUntilInstanceStatusAsync(db.ConnectionString, rootId, "Finished", "Cancelled");
        await PostgresKillHarness.WaitUntilInstanceStatusAsync(db.ConnectionString, childAtPush.ElsaInstanceId, "Finished", "Cancelled");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, rootId)).Should().BeEmpty();
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, childAtPush.ElsaInstanceId)).Should().BeEmpty();
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, childAtPush.ElsaInstanceId)).HasClaimedInput.Should().BeFalse();

        using var client3 = new SignedBridgeHttpClient(server3);
        var childEvs = await client3.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = childAtPush.ElsaInstanceId,
        });
        childEvs.Ok.Should().BeTrue(childEvs.SafeSummary);
        childEvs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"push", (string?)"done") });
        childEvs.Value.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "parent_cancelled");

        var rootCancel = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        }));
        rootCancel.DoneActions.Should().Equal(new[] { "push" });
        rootCancel.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions.Should().BeNullOrEmpty();
    }

    // ── 13. Real SIGKILL between Elsa's child cancel and bridge's end -> direct child call recovers through root ──

    [Test]
    public async Task Cancel_SigKillBetweenElsaChildCancelAndBridgeEnd_DirectChildCallRecoversThroughRoot()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_half");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-half-child";
        const string canaryRunId = "rk-gate-cancel-half-canary";

        string rootId;
        InternalCellDirectiveResponse childAtPush;
        InternalCellDirectiveResponse canary;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            canary = await MustOk(client1.StartAsync(StartCatalogRequest(
                canaryRunId, PostgresKillHarness.CatalogBasicFlowId, "t-ug-half-canary")));

            var r0 = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverParentPushThenPrFlowId, "t-ug-can-half", "calls_and_fill")));
            rootId = r0.ElsaInstanceId;
            var atOk = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, r0, "start", WorkReceipt())));
            var wait = atOk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            var spawned = await MustOk(client1.RespondAsync(RespondReq(GateCaller, runId, atOk, wait.WaitId, "approve")));
            var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            var childRef = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawned.WorkflowVersion, PackVersion = spawned.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };
            childAtPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, childRef, "prep", WorkReceipt())));
        }

        // Boot observer server2 BEFORE the trapped cancel and wait for its startup sweep to finish the canary.
        await PostgresKillHarness.SetCancelRequestedMarkAsync(db.ConnectionString, canary.ElsaInstanceId, "cancelled");
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-half-obs");
        await server2.WaitReadyAsync();
        await PostgresKillHarness.WaitUntilInstanceStatusAsync(db.ConnectionString, canary.ElsaInstanceId, "Finished", "Cancelled");
        using var client2 = new SignedBridgeHttpClient(server2);

        // Cancel on server3, letting root's mark and Elsa's child.CancelAsync commit while trapping
        // EndAndMarkAsync's bridge ending update on child -> SIGKILL server3.
        await using (var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-half-w"))
        {
            await server3.WaitReadyAsync();
            using var client3 = new SignedBridgeHttpClient(server3);
            await using var bridgeEndTrap = await PostgresKillHarness.InstallBeforeBridgeCancelEndUpdateTrapAsync(
                db.ConnectionString, childAtPush.ElsaInstanceId);
            var cancelTask = client3.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            });
            await bridgeEndTrap.WaitUntilBlockedAsync(server3);
            await server3.SigKillAsync();
            await ExpectInterruptedAsync(cancelTask);
            await bridgeEndTrap.ReleaseAndDropAsync();
        }

        // Verify half-cancelled child under marked running root in DB.
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, rootId)).Should().Be("Running");
        var halfSnap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, childAtPush.ElsaInstanceId))!;
        halfSnap.Status.Should().Be("Finished");
        halfSnap.SubStatus.Should().Be("Cancelled");
        halfSnap.Directive?.Kind.Should().Be(DesktopDirectiveKinds.Execute, "bridge end save was interrupted before halt directive committed");

        // Direct /continue on the half-cancelled child must release child lock and finish through the marked root!
        var contChild = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = childAtPush.ElsaInstanceId,
        }));
        contChild.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code.Should().Be(HaltCode.Cancelled);

        var rootSnap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, rootId))!;
        rootSnap.Status.Should().Be("Finished");
        rootSnap.SubStatus.Should().Be("Cancelled");

        var childEvs = await client2.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = childAtPush.ElsaInstanceId,
        });
        childEvs.Ok.Should().BeTrue(childEvs.SafeSummary);
        childEvs.Value!.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "parent_cancelled");

        var rootCancel = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        }));
        rootCancel.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.OpenActions
            .Should().Equal(new[] { "push" }, "open push action from the half-cancelled child must appear in root's cancel answer");
    }

    // ── 14. Two cells cancelling the same run at once with real lock overlap ──

    [Test]
    public async Task Cancel_TwoCellsAtOnce_BothSucceedIdempotentlyWithSingleEvents()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_2cell");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-two-cells";

        string rootId;
        InternalCellDirectiveResponse childAtPush;
        await using (var server0 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-c2-prep"))
        {
            await server0.WaitReadyAsync();
            using var client0 = new SignedBridgeHttpClient(server0);
            var r0 = await MustOk(client0.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogDeliverParentPushThenPrFlowId, "t-ug-can-2c", "calls_and_fill")));
            rootId = r0.ElsaInstanceId;
            var atOk = await MustOk(client0.NextStepAsync(NextReq(GateCaller, runId, r0, "start", WorkReceipt())));
            var wait = atOk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            var spawned = await MustOk(client0.RespondAsync(RespondReq(GateCaller, runId, atOk, wait.WaitId, "approve")));
            var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            var childRef = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawned.WorkflowVersion, PackVersion = spawned.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };
            childAtPush = await MustOk(client0.NextStepAsync(NextReq(GateCaller, runId, childRef, "prep", WorkReceipt())));

            await using var claimTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, childAtPush.ElsaInstanceId);
            var inflight = client0.NextStepAsync(NextReq(GateCaller, runId, childAtPush, "first_act", ActionDoneReceipt()));
            await claimTrap.WaitUntilBlockedAsync(server0);
            await server0.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await claimTrap.ReleaseAndDropAsync();
        }

        await using var serverA = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-c2-a");
        await using var serverB = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-c2-b");
        await serverA.WaitReadyAsync();
        await serverB.WaitReadyAsync();
        using var clientA = new SignedBridgeHttpClient(serverA);
        using var clientB = new SignedBridgeHttpClient(serverB);

        var sinceUtc = await PostgresKillHarness.GetServerNowAsync(db.ConnectionString);
        await using var finTrap = await PostgresKillHarness.InstallBeforeInstanceFinishedUpdateTrapAsync(
            db.ConnectionString, childAtPush.ElsaInstanceId);

        var cancelA = clientA.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        });
        await finTrap.WaitUntilBlockedAsync(serverA);

        var cancelB = clientB.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        });
        await PostgresKillHarness.WaitUntilCompetingLockAttemptObservedAsync(
            db.ConnectionString, serverA, serverB, rootId, sinceUtc);

        await finTrap.ReleaseAndDropAsync();

        var resA = await MustOk(cancelA);
        var resB = await MustOk(cancelB);
        foreach (var res in new[] { resA, resB })
        {
            var halt = res.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
            halt.Reason.Code.Should().Be(HaltCode.Cancelled);
            halt.Reason.OpenActions.Should().BeNullOrEmpty();
            res.DoneActions.Should().Equal(new[] { "push" });
            res.DoneActionsIncomplete.Should().BeNull();
        }

        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, rootId)).Should().BeEmpty();
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, childAtPush.ElsaInstanceId)).Should().BeEmpty();

        var rootEvs = await clientA.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = GateCaller, ElsaInstanceId = rootId });
        rootEvs.Ok.Should().BeTrue(rootEvs.SafeSummary);
        rootEvs.Value!.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "cancelled");
        rootEvs.Value.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.RunFinished);

        var childEvs = await clientA.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = GateCaller, ElsaInstanceId = childAtPush.ElsaInstanceId });
        childEvs.Ok.Should().BeTrue(childEvs.SafeSummary);
        childEvs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (e.ActionKey, e.ActionOutcome))
            .Should().Equal(new[] { ((string?)"push", (string?)"done") });
        childEvs.Value.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == "parent_cancelled");
        childEvs.Value.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.RunFinished);
    }

    // ── 15. Real SIGKILL after accepted final child receipt -> root cancel preserves child completion ──

    [Test]
    public async Task Cancel_SigKillAfterAcceptedFinalChildReceipt_PreservesCompletedChildOutcome()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_can_acc_fin");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-cancel-child-final-receipt";

        string rootId;
        string childId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var r0 = await MustOk(client1.StartAsync(StartCatalogRequest(
                runId, PostgresKillHarness.CatalogFanOutFlowId, "t-ug-acc-fin", BrainCellCapabilities.ForEachFlows)));
            rootId = r0.ElsaInstanceId;
            var spawned = await MustOk(client1.NextStepAsync(NextReq(
                GateCaller, runId, r0, "list",
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 1 })));
            var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            childId = child.ElsaInstanceId;
            var childRef = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawned.WorkflowVersion, PackVersion = spawned.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };

            // Accept the child's final "look" receipt ("fine" -> complete) into the claim fence,
            // then SIGKILL before Elsa saves the child's Finished state.
            await using var claimTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, childId);
            var inflight = client1.NextStepAsync(NextReq(
                GateCaller, runId, childRef, "look",
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = "fine" }));
            await claimTrap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await claimTrap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, childId)).Should().Be("Running");
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, childId)).HasClaimedInput.Should().BeTrue();

        // Boot server2 and issue a person's /cancel on the root: the child's already-accepted final
        // receipt must be processed first so the child completes cleanly rather than being cancelled.
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-acc-fin-2");
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
        }));
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code.Should().Be(HaltCode.Cancelled);

        var rootSnap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, rootId))!;
        rootSnap.Status.Should().Be("Finished");
        rootSnap.SubStatus.Should().Be("Cancelled");

        var childSnap = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, childId))!;
        childSnap.Status.Should().Be("Finished");
        childSnap.SubStatus.Should().Be("Finished", "child's accepted final receipt must complete rather than end cancelled");
        childSnap.Directive?.Kind.Should().Be(DesktopDirectiveKinds.Complete);
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, childId)).HasClaimedInput.Should().BeFalse();

        var childEvs = await client2.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = childId,
        });
        childEvs.Ok.Should().BeTrue(childEvs.SafeSummary);
        childEvs.Value!.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Cancelled);
    }
}
