using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL tests for nested catalog sub-flows with a question two levels down
/// (started run <c>kill-catalog-nested-root</c> -&gt; child <c>sample-kill-mid</c> -&gt; grandchild
/// <c>sample-kill-leaf</c>, where the grandchild asks a human question <c>leaf_ask</c>):
/// - The question two levels down survives both a normal restart (<c>SIGTERM</c>) and a <c>SIGKILL</c>.
/// - The answer reaches the innermost run and every parent continues exactly once.
/// - A <c>SIGKILL</c> during the innermost answer and during fan-in back up through both parents
///   is recovered with <c>resumeUnclaimed: false</c> and <c>/continue</c> first, with zero duplicate
///   children or step hand-outs.
/// - Cancelling the root ends all three levels at once and nothing continues afterwards (both
///   directly and after a <c>SIGKILL</c> + restart while the question two levels down is open).
/// - A <c>SIGKILL</c> while the middle flow's row is being saved after creating the innermost child
///   reuses the exact same child id and creation identity on <c>continue</c>, and overlapping the
///   child's final save with the parent's <c>continue</c> loses no result and runs nothing twice.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillNestedSubFlow")]
public class CatalogNestedSubFlowRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller NestedCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-nested",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static readonly string[] RootStages = { "root_start", "call_mid", "root_done" };
    private static readonly string[] MidStages = { "mid_start", "call_leaf", "mid_done" };
    private static readonly string[] LeafStages = { "leaf_work", "leaf_ask", "leaf_done" };

    private sealed record NestedStack(
        InternalCellDirectiveResponse RootWaitingMid,
        InternalCellDirectiveResponse MidWaitingLeaf,
        InternalCellDirectiveResponse LeafAtAsk,
        InternalAwaitHuman LeafWait);

    private static StepReceipt WorkReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
    };

    private static InternalCellDirectiveResponse AsChildEnvelope(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    private static async Task<NestedStack> DriveToInnermostQuestionAsync(
        SignedBridgeHttpClient client, string runId, string thread)
    {
        var atRootStart = await MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            WorkflowId = PostgresKillHarness.CatalogNestedRootFlowId,
            Issue = new IssueContext { Title = "Nested sub-flow kill test", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3 },
        }));
        ExpectExecute(atRootStart, "root_start");

        var rootWaitingMid = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, atRootStart, "root_start", WorkReceipt())));
        var midSpawn = rootWaitingMid.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        midSpawn.WorkflowId.Should().Be(PostgresKillHarness.CatalogNestedMidFlowId);
        var atMidStart = AsChildEnvelope(midSpawn, rootWaitingMid);
        ExpectExecute(atMidStart, "mid_start");

        var midWaitingLeaf = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt())));
        var leafSpawn = midWaitingLeaf.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        leafSpawn.WorkflowId.Should().Be(PostgresKillHarness.CatalogNestedLeafFlowId);
        var atLeafWork = AsChildEnvelope(leafSpawn, midWaitingLeaf);
        ExpectExecute(atLeafWork, "leaf_work");

        var leafAtAsk = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, atLeafWork, "leaf_work", WorkReceipt())));
        var leafWait = ExpectAwaitHuman(leafAtAsk, "leaf_ask");

        return new NestedStack(rootWaitingMid, midWaitingLeaf, leafAtAsk, leafWait);
    }

    private static async Task UnwindFromLeafDoneAsync(
        SignedBridgeHttpClient client, string connStr, string runId, NestedStack stack, InternalCellDirectiveResponse leafAtDone)
    {
        ExpectExecute(leafAtDone, "leaf_done");
        var leafComplete = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt())));
        leafComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var midAtDone = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(midAtDone, "mid_done");
        var midDup = await client.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (midDup.StatusCode, midDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var midComplete = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, midAtDone, "mid_done", WorkReceipt())));
        midComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var rootAtDone = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(rootAtDone, "root_done");
        var rootDup = await client.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (rootDup.StatusCode, rootDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var rootComplete = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, rootAtDone, "root_done", WorkReceipt())));
        rootComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.LeafAtAsk.ElsaInstanceId, LeafStages,
            expectedHumanResumes: 1, expectedChildren: 0, expectedResume: (stack.LeafWait.WaitId, "approve", AnsweredBy.User));
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.MidWaitingLeaf.ElsaInstanceId, MidStages,
            expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.RootWaitingMid.ElsaInstanceId, RootStages,
            expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);
    }

    private static async Task AssertAllThreeCancelledCleanlyAsync(
        SignedBridgeHttpClient client, string connStr, string runId, string rootId, string midId, string leafId)
    {
        var tree = new[] { rootId, midId, leafId };
        (await PostgresKillHarness.GetAllInstanceIdsAsync(connStr))
            .Should().BeEquivalentTo(tree, "exactly the three cancelled instances must exist in DB");

        foreach (var (id, expectedCancelReason) in new[] { (rootId, "cancelled"), (midId, "parent_cancelled"), (leafId, "parent_cancelled") })
        {
            var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(connStr, id);
            snap.Should().NotBeNull();
            snap!.Status.Should().Be("Finished");
            snap.SubStatus.Should().Be("Cancelled");
            snap.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Halt);
            snap.Directive.ReasonCode.Should().Be("cancelled");

            (await PostgresKillHarness.GetBookmarkIdsAsync(connStr, id)).Should().BeEmpty();
            var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, id);
            hasInput.Should().BeFalse("cancelled instance must clear stored claim input");

            var cont = await MustOk(client.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
            }));
            cont.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var evs = await client.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
            });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            evs.Value!.HistoryIncomplete.Should().NotBe(true);
            evs.Value.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed, "late answer must never apply to a cancelled run");
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == expectedCancelReason)
                .Should().Be(1, $"exact cancellation reason '{expectedCancelReason}' must be recorded once");
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished && e.Outcome == "cancelled")
                .Should().Be(1, "run.finished(cancelled) must be recorded once");
        }
    }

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

    // ── 1. Normal restart (SIGTERM) while waiting at innermost question ─

    [Test]
    public async Task NestedSubFlow_NormalRestart_QuestionSurvivesAndEveryParentContinuesOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_term");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-sigterm";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-term");

            var exitCode = await server1.SigTermAsync();
            exitCode.Should().Be(0, "normal SIGTERM restart must exit cleanly");
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var leafCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId,
        }));
        leafCont.BookmarkToken.Should().Be(stack.LeafAtAsk.BookmarkToken);
        ExpectAwaitHuman(leafCont, "leaf_ask").WaitId.Should().Be(stack.LeafWait.WaitId);

        var midCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId,
        }));
        midCont.BookmarkToken.Should().Be(stack.MidWaitingLeaf.BookmarkToken);
        midCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Which.Body.ChildStates!.Single().State.Should().Be(ChildRunState.WaitingForPerson);

        var rootCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
        }));
        rootCont.BookmarkToken.Should().Be(stack.RootWaitingMid.BookmarkToken);
        rootCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Which.Body.ChildStates!.Single().State.Should().Be(ChildRunState.WaitingForPerson);

        var leafAtDone = await MustOk(client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
        var leafDup = await client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
        (leafDup.StatusCode, leafDup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        await UnwindFromLeafDoneAsync(client2, db.ConnectionString, runId, stack, leafAtDone);
    }

    // ── 2. SIGKILL while waiting at innermost question ──────────────────

    [Test]
    public async Task NestedSubFlow_SigKill_QuestionSurvivesAndEveryParentContinuesOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_kill");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-sigkill";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-kill");

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var leafCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId,
        }));
        leafCont.BookmarkToken.Should().Be(stack.LeafAtAsk.BookmarkToken);
        ExpectAwaitHuman(leafCont, "leaf_ask").WaitId.Should().Be(stack.LeafWait.WaitId);

        var leafAtDone = await MustOk(client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
        var leafDup = await client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
        (leafDup.StatusCode, leafDup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        await UnwindFromLeafDoneAsync(client2, db.ConnectionString, runId, stack, leafAtDone);
    }

    // ── 3. SIGKILL during the innermost answer ──────────────────────────

    [Test]
    public async Task NestedSubFlow_SigKillDuringAnswer_AnswerReachesLeafAndParentsContinueOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_ans");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-ans-kill";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-ans");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.LeafAtAsk.ElsaInstanceId);

            var inflight = client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, stack.LeafAtAsk.ElsaInstanceId);
        claimedBm.Should().Be(stack.LeafAtAsk.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Conflicting "decline" cannot overwrite the accepted "approve"; stored "approve" advances leaf to leaf_done!
        var conflict = await client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "decline"));
        (conflict.StatusCode, conflict.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var leafAtDone = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId,
        }));
        await UnwindFromLeafDoneAsync(client2, db.ConnectionString, runId, stack, leafAtDone);
    }

    // ── 4. SIGKILL during the way back up to BOTH parents (mid + root) ──

    [Test]
    public async Task NestedSubFlow_SigKillDuringWayBackUp_MidAndRootFanInRecoverOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_up");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-way-up";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-up");

            var leafAtDone = await MustOk(client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
            var leafDone = await MustOk(client1.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt())));
            leafDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            await using var midTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.MidWaitingLeaf.ElsaInstanceId);

            var midInflight = client1.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            await midTrap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(midInflight);
            await midTrap.ReleaseAndDropAsync();
        }

        // Recover mid fan-in with resumeUnclaimed OFF and /continue FIRST!
        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var midAtDone = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId,
            }));
            ExpectExecute(midAtDone, "mid_done");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, stack.MidWaitingLeaf.ElsaInstanceId))
                .Should().NotContain(stack.MidWaitingLeaf.BookmarkToken, "consumed mid fan-in bookmark must be deleted");
            var midDup = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            (midDup.StatusCode, midDup.ErrorCode).Should().Be((409, "stale_bookmark"));

            var midDone = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, midAtDone, "mid_done", WorkReceipt())));
            midDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            await using var rootTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.RootWaitingMid.ElsaInstanceId);

            var rootInflight = client2.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            await rootTrap.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            await ExpectInterruptedAsync(rootInflight);
            await rootTrap.ReleaseAndDropAsync();
        }

        // Recover root fan-in with resumeUnclaimed OFF and /continue FIRST!
        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server3.WaitReadyAsync();
        using var client3 = new SignedBridgeHttpClient(server3);

        var rootAtDone = await MustOk(client3.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = NestedCaller, ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
        }));
        ExpectExecute(rootAtDone, "root_done");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, stack.RootWaitingMid.ElsaInstanceId))
            .Should().NotContain(stack.RootWaitingMid.BookmarkToken, "consumed root fan-in bookmark must be deleted");
        var rootDup = await client3.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (rootDup.StatusCode, rootDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var rootDone = await MustOk(client3.NextStepAsync(NextReq(NestedCaller, runId, rootAtDone, "root_done", WorkReceipt())));
        rootDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.LeafAtAsk.ElsaInstanceId, LeafStages,
            expectedHumanResumes: 1, expectedChildren: 0, expectedResume: (stack.LeafWait.WaitId, "approve", AnsweredBy.User));
        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.MidWaitingLeaf.ElsaInstanceId, MidStages,
            expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.RootWaitingMid.ElsaInstanceId, RootStages,
            expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);
    }

    // ── 5. Cancel of the root ends all 3 levels at once & nothing goes on ─

    [Test]
    public async Task NestedSubFlow_CancelRoot_EndsAllThreeLevelsAtOnceAndNothingContinuesAfterwards()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_canc");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-cancel";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-cancel");

            var cancelled = await MustOk(client1.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId,
                Caller = NestedCaller,
                ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
            }));
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            // A late human answer to a cancelled run returns 200 with Halt(Cancelled) and EndedByCell=true.
            var lateAnswer = await MustOk(client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
            lateAnswer.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            lateAnswer.EndedByCell.Should().BeTrue();

            var lateMid = await client1.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateMid.StatusCode, lateMid.ErrorCode).Should().Be((409, "instance_finished"));

            var lateRoot = await client1.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateRoot.StatusCode, lateRoot.ErrorCode).Should().Be((409, "instance_finished"));

            await server1.SigTermAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = NestedCaller,
            DeviceId = "dev-rk-1",
            ThreadId = "t-ns-cancel",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        active.Value!.Runs.Should().BeEmpty("no cancelled level may remain active after restart");

        await AssertAllThreeCancelledCleanlyAsync(
            client2, db.ConnectionString, runId,
            stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId);
    }

    // ── 6. SIGKILL while question two levels down is open -> restart -> cancel root ──

    [Test]
    public async Task NestedSubFlow_SigKillAtQuestion_RestartThenCancelRoot_EndsAllLevelsAndLateAnswerChangesNothing()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_kcan");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-kill-then-cancel";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-kcan");

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
        }));
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        // A late human answer to a cancelled run returns 200 with Halt(Cancelled) and EndedByCell=true.
        var lateAnswer = await MustOk(client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
        lateAnswer.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        lateAnswer.EndedByCell.Should().BeTrue();

        var lateMid = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
        (lateMid.StatusCode, lateMid.ErrorCode).Should().Be((409, "instance_finished"));

        var lateRoot = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
        (lateRoot.StatusCode, lateRoot.ErrorCode).Should().Be((409, "instance_finished"));

        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = NestedCaller,
            DeviceId = "dev-rk-1",
            ThreadId = "t-ns-kcan",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        active.Value!.Runs.Should().BeEmpty();

        // Re-check all three rows, exact cancellation outcomes, claims, bookmarks, and complete tree AFTER late calls.
        await AssertAllThreeCancelledCleanlyAsync(
            client2, db.ConnectionString, runId,
            stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId);
    }

    // ── 7. SIGKILL while middle flow saves after creating grandchild + real overlap on leaf finish & parent continue ──

    [Test]
    public async Task NestedSubFlow_SigKillDuringMidSaveAfterLeafCreated_ContinueReusesLeafAndConcurrentFinishSucceedsOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_midsp");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-mid-spawn-save";

        InternalCellDirectiveResponse rootWaitingMid;
        InternalCellDirectiveResponse atMidStart;
        string createdLeafId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);

            var atRootStart = await MustOk(client1.StartAsync(new InternalCellStartRequest
            {
                RunId = runId,
                Caller = NestedCaller,
                WorkflowId = PostgresKillHarness.CatalogNestedRootFlowId,
                Issue = new IssueContext { Title = "Nested mid-spawn save kill", Summary = string.Empty, Labels = new(), Language = "csharp" },
                ProtocolVersion = "v3",
                RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = "t-ns-midsp", ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
                Capabilities = new() { BrainCellCapabilities.FullV3 },
            }));
            ExpectExecute(atRootStart, "root_start");

            rootWaitingMid = await MustOk(client1.NextStepAsync(NextReq(NestedCaller, runId, atRootStart, "root_start", WorkReceipt())));
            var midSpawn = rootWaitingMid.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
            atMidStart = AsChildEnvelope(midSpawn, rootWaitingMid);
            ExpectExecute(atMidStart, "mid_start");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateWhenChildExistsTrapAsync(
                db.ConnectionString, atMidStart.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt()));
            await trap.WaitUntilBlockedAsync(server1);

            var childrenDuringKill = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId);
            childrenDuringKill.Should().ContainSingle("grandchild must already exist while middle flow save is blocked");
            createdLeafId = childrenDuringKill.Single();

            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Verify post-kill DB state: grandchild exists with captured creation identity & bookmark,
        // while middle row still carries SpawnRequest and its pending child-ID claim.
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId))
            .Should().ContainSingle().Which.Should().Be(createdLeafId);
        var leafSnapBefore = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdLeafId))!;
        var leafBookmarkBefore = (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, createdLeafId)).Should().ContainSingle().Subject;

        var midSnapAfterKill = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, atMidStart.ElsaInstanceId))!;
        midSnapAfterKill.Status.Should().Be("Running");
        midSnapAfterKill.Directive.Should().NotBeNull();
        midSnapAfterKill.Directive!.Kind.Should().Be(DesktopDirectiveKinds.SpawnRequest,
            "middle row must still carry SpawnRequest after SIGKILL during its post-spawn save");
        var (_, midClaimBm, midHasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atMidStart.ElsaInstanceId);
        midClaimBm.Should().Be(midSnapAfterKill.Directive.BookmarkId,
            "middle claim row must hold the pending SpawnRequest bookmark");
        midHasInput.Should().BeTrue();
        (await PostgresKillHarness.ClaimInputContainsAsync(db.ConnectionString, atMidStart.ElsaInstanceId, createdLeafId))
            .Should().BeTrue("middle pending claim must carry the created grandchild id");

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // /continue on mid FIRST (before any stale mid_start retry): returns the exact same grandchild id,
        // original bookmark token, and creation identity with still exactly one grandchild in DB!
        var midWaitingLeaf = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            ElsaInstanceId = atMidStart.ElsaInstanceId,
        }));
        var leafSpawn = midWaitingLeaf.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        leafSpawn.ElsaInstanceId.Should().Be(createdLeafId, "continue after restart must return the exact same grandchild id");
        leafSpawn.BookmarkToken.Should().Be(leafBookmarkBefore, "reused grandchild must keep its original bookmark token");
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdLeafId))!.CreatedAt
            .Should().Be(leafSnapBefore.CreatedAt, "reused grandchild row must not be deleted and recreated");
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId))
            .Should().Equal(new[] { createdLeafId }, "exactly one grandchild must exist with no duplicate");

        // Repeating stale mid_start returns 409 stale_bookmark.
        var repeatMidStart = await client2.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt()));
        (repeatMidStart.StatusCode, repeatMidStart.ErrorCode).Should().Be((409, "stale_bookmark"));

        // Drive grandchild through its work step and question two levels down to its last step.
        var atLeafWork = AsChildEnvelope(leafSpawn, midWaitingLeaf);
        ExpectExecute(atLeafWork, "leaf_work");
        var leafAtAsk = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, atLeafWork, "leaf_work", WorkReceipt())));
        var leafWait = ExpectAwaitHuman(leafAtAsk, "leaf_ask");
        var leafAtDone = await MustOk(client2.RespondAsync(RespondReq(NestedCaller, runId, leafAtAsk, leafWait.WaitId, "approve")));
        ExpectExecute(leafAtDone, "leaf_done");

        // Force a REAL overlap: hold leaf's final WorkflowInstances UPDATE with a DB trigger while
        // issuing mid's /continue concurrently, confirm overlap, then release!
        using var client2b = new SignedBridgeHttpClient(server2);
        Task<BridgeHttpResponse<InternalCellDirectiveResponse>> leafFinishTask;
        Task<BridgeHttpResponse<InternalCellDirectiveResponse>> midContinueTask;
        await using (var leafSaveTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, createdLeafId))
        {
            leafFinishTask = client2.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt()));
            await leafSaveTrap.WaitUntilBlockedAsync(server2);

            // Leaf's claim is committed and its final save is blocked; now start parent's /continue concurrently.
            var competeSince = await PostgresKillHarness.GetServerNowAsync(db.ConnectionString);
            midContinueTask = client2b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId,
                Caller = NestedCaller,
                ElsaInstanceId = midWaitingLeaf.ElsaInstanceId,
            });

            // Observe real overlap in PostgreSQL: parent /continue holds mid's lock and issues a fresh
            // competing attempt for leaf's exact lock key while leaf's final save is trapped.
            await PostgresKillHarness.WaitUntilCompetingLockAttemptObservedAsync(
                db.ConnectionString, server2, server2, createdLeafId, competeSince, parentInstanceId: midWaitingLeaf.ElsaInstanceId);
            midContinueTask.IsCompleted.Should().BeFalse(
                "parent /continue must wait on the in-flight grandchild save instead of projecting its finished step");

            await leafSaveTrap.ReleaseAndDropAsync();
        }

        await Task.WhenAll(leafFinishTask, midContinueTask);

        var leafCompleteRes = await leafFinishTask;
        leafCompleteRes.Ok.Should().BeTrue($"concurrent grandchild final receipt must succeed: {leafCompleteRes.SafeSummary}");
        leafCompleteRes.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var midContRes = await midContinueTask;
        midContRes.Ok.Should().BeTrue($"concurrent parent continue must succeed: {midContRes.SafeSummary}");
        midContRes.Value!.BookmarkToken.Should().Be(midWaitingLeaf.BookmarkToken);
        var midContBody = midContRes.Value.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        midContBody.Children.Should().BeEmpty("parent continue overlapping leaf's final save must never hand out leaf_done again");

        // Repeat /continue on mid after completion: still zero executable children.
        var midContAfter = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            ElsaInstanceId = midWaitingLeaf.ElsaInstanceId,
        }));
        midContAfter.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().BeEmpty();

        // Repeating the grandchild's final receipt returns 409 instance_finished (nothing runs twice).
        var leafDup = await client2.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt()));
        (leafDup.StatusCode, leafDup.ErrorCode).Should().Be((409, "instance_finished"));

        // Report upwards once through mid and once through root.
        var midAtDone = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, midWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = createdLeafId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(midAtDone, "mid_done");
        var midDup = await client2.NextStepAsync(NextReq(NestedCaller, runId, midWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = createdLeafId, Outcome = ChildOutcome.Completed } }));
        (midDup.StatusCode, midDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var midComplete = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, midAtDone, "mid_done", WorkReceipt())));
        midComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var rootAtDone = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, rootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = midWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(rootAtDone, "root_done");
        var rootDup = await client2.NextStepAsync(NextReq(NestedCaller, runId, rootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = midWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (rootDup.StatusCode, rootDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var rootComplete = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, rootAtDone, "root_done", WorkReceipt())));
        rootComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { rootWaitingMid.ElsaInstanceId, midWaitingLeaf.ElsaInstanceId, createdLeafId };
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, createdLeafId, LeafStages,
            expectedHumanResumes: 1, expectedChildren: 0, expectedResume: (leafWait.WaitId, "approve", AnsweredBy.User));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, midWaitingLeaf.ElsaInstanceId, MidStages,
            expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, rootWaitingMid.ElsaInstanceId, RootStages,
            expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);
    }
}
