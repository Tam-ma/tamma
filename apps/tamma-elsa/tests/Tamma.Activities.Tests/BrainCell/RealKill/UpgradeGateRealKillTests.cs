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

    // ── 1. Start: SIGKILL during root creation ──────────────────────────

    [Test]
    public async Task Start_SigKillDuringRootCreation_ReplayStartCreatesSingleRootAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("ug_st_ins");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-gate-start-insert";
        var startReq = StartCatalogRequest(runId, PostgresKillHarness.CatalogBasicFlowId, "t-ug-st-ins");

        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);

            await using var trap = await PostgresKillHarness.InstallBeforeRootInsertTrapAsync(db.ConnectionString);
            var inflight = client1.StartAsync(startReq);
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Uncommitted root insert rolled back: zero instances exist in DB.
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEmpty();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var started = await MustOk(client2.StartAsync(startReq));
        ExpectExecute(started, "first");
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { started.ElsaInstanceId }, "replaying /start must create exactly one root");

        // Second replay of /start returns the exact same root without creating a duplicate.
        var replayed = await MustOk(client2.StartAsync(startReq));
        replayed.ElsaInstanceId.Should().Be(started.ElsaInstanceId);
        replayed.BookmarkToken.Should().Be(started.BookmarkToken);
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { started.ElsaInstanceId });

        var atAsk = await MustOk(client2.NextStepAsync(NextReq(GateCaller, runId, started, "first", WorkReceipt())));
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

        // /active on a root with a pending accepted push receipt advances cleanly and never hands out push again.
        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = "t-ug-push",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        var activeRun = active.Value!.Runs.Should().ContainSingle().Subject;
        activeRun.StageId.Should().Be("after", "finished push step must never be handed out again by /active");

        // /continue returns the step AFTER push without supplying the push receipt again.
        var atAfter = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = GateCaller, ElsaInstanceId = atPush.ElsaInstanceId,
        }));
        ExpectExecute(atAfter, "after");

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
            var active = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = GateCaller, DeviceId = "dev-rk-1", ThreadId = threadId,
            });
            active.Ok.Should().BeTrue(active.SafeSummary);
            active.Value!.Runs.Should().ContainSingle().Subject.Children.Should().BeEmpty(
                $"/active must not hand out finished child {actionKey} step again");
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

    // ── 6. Cancel after accepted push receipt (root, child, and kill between saving record & ending run) ──

    [Test]
    public async Task Cancel_AfterAcceptedPushReceipt_RootAndChildSaveDoneActionBeforeConfirmingCancel()
    {
        // (a) Root: kill after durable claim of push receipt, restart, then interrupt cancel AFTER
        //     the done-action record commits and BEFORE the terminal Finished update commits!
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
                    runId, PostgresKillHarness.CatalogDeliverRootFlowId, "t-ug-can-rt", "calls_and_fill")));
                atPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, atPrep, "prep", WorkReceipt())));

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, atPush.ElsaInstanceId);
                var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, atPush, "push_step", ActionDoneReceipt()));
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

            // Third server: repeating /cancel finishes ending the run and still reports DoneActions = ["push"]!
            await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server3.WaitReadyAsync();
            using var client3 = new SignedBridgeHttpClient(server3);

            var cancelled = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            var halt = cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject;
            halt.Reason.Code.Should().Be(HaltCode.Cancelled);
            cancelled.DoneActions.Should().Contain("push");
            halt.Reason.OpenActions.Should().BeNullOrEmpty();

            var repeat = await MustOk(client3.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            repeat.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            repeat.DoneActions.Should().Contain("push");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPush.ElsaInstanceId)).Should().BeEmpty();
        }

        // (b) Child: kill child after durable claim of push receipt, restart, then cancel root by RunId.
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
                    runId, PostgresKillHarness.CatalogDeliverParentFlowId, "t-ug-can-ch", "calls_and_fill")));
                var atGate = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, s0, "start", WorkReceipt())));
                var wait = ExpectAwaitHuman(atGate, "ok");
                parentWaiting = await MustOk(client1.RespondAsync(RespondReq(GateCaller, runId, atGate, wait.WaitId, "approve")));
                var childSpawn = parentWaiting.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
                childAtPush = await MustOk(client1.NextStepAsync(NextReq(GateCaller, runId, AsChildEnvelope(childSpawn, parentWaiting), "prep", WorkReceipt())));

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, childAtPush.ElsaInstanceId);
                var inflight = client1.NextStepAsync(NextReq(GateCaller, runId, childAtPush, "push_step", ActionDoneReceipt()));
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
            cancelled.DoneActions.Should().Contain("push");
            halt.Reason.OpenActions.Should().BeNullOrEmpty();

            var repeat = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = GateCaller, ElsaInstanceId = null,
            }));
            repeat.DoneActions.Should().Contain("push");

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
}
