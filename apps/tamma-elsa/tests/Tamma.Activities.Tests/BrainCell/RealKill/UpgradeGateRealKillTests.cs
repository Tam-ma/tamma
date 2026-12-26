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

        // Wait until the timed gate's deadline has definitively passed on wall clock before restarting.
        var targetPastDeadlineMs = wait.ExpiresAtMs + 1500;
        while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < targetPastDeadlineMs)
            await Task.Delay(100);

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

        InternalCellDirectiveResponse atPush;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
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

        // Real SIGKILL during /cancel AFTER the action record + cancel-in-progress mark commit, BEFORE Finished commits.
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

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().Be("Running");
        (await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPush.ElsaInstanceId)).HasClaimedInput.Should().BeFalse();

        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server3.WaitReadyAsync();
        using var client3 = new SignedBridgeHttpClient(server3);

        // BEFORE repeating /cancel: /active must keep the finished push step hidden (Decision == null, DecisionUnreadable == true).
        var active = await client3.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-can-m2",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        var listed = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
        listed.Decision.Should().BeNull("interrupted cancel must never hand out the finished push step");
        listed.DecisionUnreadable.Should().BeTrue();
        listed.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

        // BEFORE repeating /cancel: /continue finishes the interrupted cancel cleanly (never instance_faulted or Execute).
        var cont = await MustOk(client3.ContinueAsync(new InternalCellContinueRequest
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

        var evs = await client3.EventsAsync(new InternalCellEventsRequest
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
        const string runId = "rk-gate-two-cells-list";
        const string otherRunId = "rk-gate-two-cells-other";

        await using var serverA = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-list-a");
        await using var serverB = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-list-b");
        await serverA.WaitReadyAsync();
        await serverB.WaitReadyAsync();

        using var clientA = new SignedBridgeHttpClient(serverA);
        using var clientB = new SignedBridgeHttpClient(serverB);

        // Cell A starts a run and reaches its delivery step ("first_act": push).
        var atPrep = await MustOk(clientA.StartAsync(StartCatalogRequest(
            runId, PostgresKillHarness.CatalogDeliverPushThenPrFlowId, "t-ug-2ls", "calls_and_fill")));
        var atPush = await MustOk(clientA.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));

        // Hold Cell A's state save AFTER the durable bookmark claim commits in PostgreSQL.
        await using (var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atPush.ElsaInstanceId))
        {
            var inflight = clientA.NextStepAsync(NextReq(GateCaller, runId, atPush, "first_act", ActionDoneReceipt()));
            await trap.WaitUntilBlockedAsync(serverA);

            // Cell B (a second OS process) lists /active and /open against the same PostgreSQL DB:
            // the REPEATABLE READ READ ONLY snapshot observes the pending claim and hides first_act.
            var activeDuring = await clientB.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
            });
            activeDuring.Ok.Should().BeTrue(activeDuring.SafeSummary);
            var listedDuring = activeDuring.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
            listedDuring.Decision.Should().BeNull("second cell must hide a step with a committed claim");
            listedDuring.DecisionUnreadable.Should().BeTrue();
            listedDuring.DecisionUnreadableReason.Should().Be(UnreadableReason.NotReadable);

            var openDuring = await clientB.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = GateCaller });
            openDuring.Ok.Should().BeTrue(openDuring.SafeSummary);
            var openListed = openDuring.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
            openListed.WaitsForPerson.Should().BeFalse();

            await trap.ReleaseAndDropAsync();
            var advanced = await MustOk(inflight);
            ExpectExecute(advanced, "second_act");
        }

        // After Cell A commits, Cell B observes the next stage cleanly with no unreadable marker.
        var activeAfter = await clientB.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-2ls",
        });
        activeAfter.Ok.Should().BeTrue(activeAfter.SafeSummary);
        var listedAfter = activeAfter.Value!.Runs.Should().ContainSingle(r => r.RunId == runId).Subject;
        listedAfter.DecisionUnreadable.Should().BeNull();
        listedAfter.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("second_act");
        activeAfter.Value.More.Should().BeFalse();

        // Corrupt a row belonging to another tenant: ignored by GateCaller's /active and /open (more=false).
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
        activeWithOtherCorrupt.Value!.More.Should().BeFalse("unreadable row of another tenant must not set more=true");

        // Corrupt GateCaller's own row: both /active and /open from Cell B set more=true.
        await PostgresKillHarness.CorruptInstanceDataAsync(
            db.ConnectionString, atPush.ElsaInstanceId,
            $"{{\"Tamma:BrainCell:TenantId\":\"{GateCaller.TenantId}\", truncated");

        var activeWithOwnCorrupt = await clientB.ActiveAsync(new InternalCellActiveRequest { Caller = GateCaller });
        activeWithOwnCorrupt.Ok.Should().BeTrue(activeWithOwnCorrupt.SafeSummary);
        activeWithOwnCorrupt.Value!.More.Should().BeTrue("unreadable row of caller's tenant must set more=true on /active");

        var openWithOwnCorrupt = await clientB.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = GateCaller });
        openWithOwnCorrupt.Ok.Should().BeTrue(openWithOwnCorrupt.SafeSummary);
        openWithOwnCorrupt.Value!.More.Should().BeTrue("unreadable row of caller's tenant must set more=true on /open");
    }
}
