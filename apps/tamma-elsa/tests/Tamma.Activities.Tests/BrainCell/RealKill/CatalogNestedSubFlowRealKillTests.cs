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
///   is recovered with zero duplicate children or step hand-outs.
/// - Cancelling the root ends all three levels at once and nothing continues afterwards (both
///   directly and after a <c>SIGKILL</c> + restart while the question two levels down is open).
/// - A <c>SIGKILL</c> while the middle flow's row is being saved after creating the innermost child
///   reuses the exact same child id on <c>continue</c>, and racing the child's final receipt against
///   the parent's <c>continue</c> loses no result and runs nothing twice.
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

        // Level 1 -> Level 2 (root spawns sample-kill-mid)
        var rootWaitingMid = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, atRootStart, "root_start", WorkReceipt())));
        var midSpawn = rootWaitingMid.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        midSpawn.WorkflowId.Should().Be(PostgresKillHarness.CatalogNestedMidFlowId);
        var atMidStart = AsChildEnvelope(midSpawn, rootWaitingMid);
        ExpectExecute(atMidStart, "mid_start");

        // Level 2 -> Level 3 (mid spawns sample-kill-leaf)
        var midWaitingLeaf = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt())));
        var leafSpawn = midWaitingLeaf.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        leafSpawn.WorkflowId.Should().Be(PostgresKillHarness.CatalogNestedLeafFlowId);
        var atLeafWork = AsChildEnvelope(leafSpawn, midWaitingLeaf);
        ExpectExecute(atLeafWork, "leaf_work");

        // Level 3 reaches its human question `leaf_ask`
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

        // Level 2 joins Level 3 exactly once
        var midAtDone = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(midAtDone, "mid_done");
        var midDup = await client.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (midDup.StatusCode, midDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var midComplete = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, midAtDone, "mid_done", WorkReceipt())));
        midComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Level 1 joins Level 2 exactly once
        var rootAtDone = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(rootAtDone, "root_done");
        var rootDup = await client.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (rootDup.StatusCode, rootDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var rootComplete = await MustOk(client.NextStepAsync(NextReq(NestedCaller, runId, rootAtDone, "root_done", WorkReceipt())));
        rootComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Verify every level has a clean ledger, exact child count, zero bookmarks, and zero stored inputs.
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.LeafAtAsk.ElsaInstanceId, LeafStages, expectedHumanResumes: 1, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.MidWaitingLeaf.ElsaInstanceId, MidStages, expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client, connStr, NestedCaller, runId, stack.RootWaitingMid.ElsaInstanceId, RootStages, expectedHumanResumes: 0, expectedChildren: 1);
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
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-term");

            var exitCode = await server1.SigTermAsync();
            exitCode.Should().Be(0, "normal SIGTERM restart must exit cleanly");
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Innermost question survives restart with exact WaitId and BookmarkToken; parents still wait cleanly.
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

        // Answer reaches the innermost run; repeat returns 409; every parent continues exactly once.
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
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-kill");

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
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
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-ans");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.LeafAtAsk.ElsaInstanceId);

            var inflight = client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await inflight; } catch { }
            await trap.ReleaseAndDropAsync();
        }

        // Accepted answer durably stored on leaf while WorkflowInstances rolled back.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, stack.LeafAtAsk.ElsaInstanceId);
        claimedBm.Should().Be(stack.LeafAtAsk.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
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
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-up");

            var leafAtDone = await MustOk(client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve")));
            var leafDone = await MustOk(client1.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt())));
            leafDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            // SIGKILL #1: during Level 2 (mid) fan-in when leaf comes back!
            await using var midTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.MidWaitingLeaf.ElsaInstanceId);

            var midInflight = client1.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            await midTrap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await midInflight; } catch { }
            await midTrap.ReleaseAndDropAsync();
        }

        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            // Repeat mid fan-in -> succeeds once, duplicate returns 409.
            var midAtDone = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
            ExpectExecute(midAtDone, "mid_done");
            var midDup = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            (midDup.StatusCode, midDup.ErrorCode).Should().Be((409, "stale_bookmark"));

            var midDone = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, midAtDone, "mid_done", WorkReceipt())));
            midDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            // SIGKILL #2: during Level 1 (root) fan-in when mid comes back!
            await using var rootTrap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, stack.RootWaitingMid.ElsaInstanceId);

            var rootInflight = client2.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
            await rootTrap.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            try { await rootInflight; } catch { }
            await rootTrap.ReleaseAndDropAsync();
        }

        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server3.WaitReadyAsync();
        using var client3 = new SignedBridgeHttpClient(server3);

        // Repeat root fan-in -> succeeds once, duplicate returns 409, then root finishes!
        var rootAtDone = await MustOk(client3.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(rootAtDone, "root_done");
        var rootDup = await client3.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Completed } }));
        (rootDup.StatusCode, rootDup.ErrorCode).Should().Be((409, "stale_bookmark"));

        var rootDone = await MustOk(client3.NextStepAsync(NextReq(NestedCaller, runId, rootAtDone, "root_done", WorkReceipt())));
        rootDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.LeafAtAsk.ElsaInstanceId, LeafStages, expectedHumanResumes: 1, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.MidWaitingLeaf.ElsaInstanceId, MidStages, expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, NestedCaller, runId, stack.RootWaitingMid.ElsaInstanceId, RootStages, expectedHumanResumes: 0, expectedChildren: 1);
    }

    // ── 5. Cancel of the root ends all 3 levels at once & nothing goes on ─

    [Test]
    public async Task NestedSubFlow_CancelRoot_EndsAllThreeLevelsAtOnceAndNothingContinuesAfterwards()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_canc");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-cancel";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-cancel");

            // Cancel ONLY the root run!
            var cancelled = await MustOk(client1.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId,
                Caller = NestedCaller,
                ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
            }));
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            // All 3 levels must be Finished immediately with zero bookmarks left.
            foreach (var id in new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId })
            {
                (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, id)).Should().Be("Finished");
                (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, id)).Should().BeEmpty();
            }

            // Nothing can advance at any level!
            var lateAnswer = await client1.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
            if (lateAnswer.Ok)
            {
                lateAnswer.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                    .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            }
            else
            {
                (lateAnswer.StatusCode, lateAnswer.ErrorCode).Should().Be((409, "instance_finished"));
            }

            var lateMid = await client1.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateMid.StatusCode, lateMid.ErrorCode).Should().Be((409, "instance_finished"));

            var lateRoot = await client1.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateRoot.StatusCode, lateRoot.ErrorCode).Should().Be((409, "instance_finished"));

            await server1.SigTermAsync();
        }

        // After a restart, every level stays cancelled and nothing resumes or appears active.
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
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

        foreach (var id in new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId })
        {
            var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
            }));
            cont.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var evs = await client2.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
            });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            evs.Value!.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed, "late answer must never apply to a cancelled run");
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished).Should().Be(1);
        }
    }

    // ── 6. SIGKILL while question two levels down is open -> restart -> cancel root ──

    [Test]
    public async Task NestedSubFlow_SigKillAtQuestion_RestartThenCancelRoot_EndsAllLevelsAndLateAnswerChangesNothing()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_kcan");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-kill-then-cancel";

        NestedStack stack;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            stack = await DriveToInnermostQuestionAsync(client1, runId, "t-ns-kcan");

            // SIGKILL while the question two levels down is open.
            await server1.SigKillAsync();
        }

        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            // Cancel the root after restart: all three levels must end as cancelled with zero bookmarks left.
            var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId,
                Caller = NestedCaller,
                ElsaInstanceId = stack.RootWaitingMid.ElsaInstanceId,
            }));
            cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            foreach (var id in new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId })
            {
                (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, id)).Should().Be("Finished");
                (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, id)).Should().BeEmpty();
                var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
                }));
                cont.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                    .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            }

            // A late answer to the grandchild changes nothing.
            var lateAnswer = await client2.RespondAsync(RespondReq(NestedCaller, runId, stack.LeafAtAsk, stack.LeafWait.WaitId, "approve"));
            if (lateAnswer.Ok)
            {
                lateAnswer.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                    .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
            }
            else
            {
                (lateAnswer.StatusCode, lateAnswer.ErrorCode).Should().Be((409, "instance_finished"));
            }

            var lateMid = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.MidWaitingLeaf, "call_leaf", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.LeafAtAsk.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateMid.StatusCode, lateMid.ErrorCode).Should().Be((409, "instance_finished"));

            var lateRoot = await client2.NextStepAsync(NextReq(NestedCaller, runId, stack.RootWaitingMid, "call_mid", WorkReceipt(),
                new() { new InternalChildResult { ElsaInstanceId = stack.MidWaitingLeaf.ElsaInstanceId, Outcome = ChildOutcome.Halted } }));
            (lateRoot.StatusCode, lateRoot.ErrorCode).Should().Be((409, "instance_finished"));

            foreach (var id in new[] { stack.RootWaitingMid.ElsaInstanceId, stack.MidWaitingLeaf.ElsaInstanceId, stack.LeafAtAsk.ElsaInstanceId })
            {
                var evs = await client2.EventsAsync(new InternalCellEventsRequest
                {
                    RunId = runId, Caller = NestedCaller, ElsaInstanceId = id,
                });
                evs.Ok.Should().BeTrue(evs.SafeSummary);
                evs.Value!.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed, "late answer must never apply after root cancel");
                evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished).Should().Be(1);
            }

            var active = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = NestedCaller,
                DeviceId = "dev-rk-1",
                ThreadId = "t-ns-kcan",
            });
            active.Ok.Should().BeTrue(active.SafeSummary);
            active.Value!.Runs.Should().BeEmpty();
        }
    }

    // ── 7. SIGKILL while middle flow saves after creating grandchild + concurrent last-receipt & continue ──

    [Test]
    public async Task NestedSubFlow_SigKillDuringMidSaveAfterLeafCreated_ContinueReusesLeafAndConcurrentFinishSucceedsOnce()
    {
        await using var db = await _harness.CreateTestDbAsync("ns_midsp");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-nested-mid-spawn-save";

        InternalCellDirectiveResponse rootWaitingMid;
        InternalCellDirectiveResponse atMidStart;
        string createdLeafId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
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

            // Block mid's WorkflowInstances UPDATE only AFTER leaf has been inserted under mid
            // (leaf already created in DB, mid's row recording it is mid-save).
            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateWhenChildExistsTrapAsync(
                db.ConnectionString, atMidStart.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt()));
            await trap.WaitUntilBlockedAsync(server1);

            var childrenDuringKill = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId);
            childrenDuringKill.Should().ContainSingle("grandchild must already exist while middle flow save is blocked");
            createdLeafId = childrenDuringKill.Single();

            await server1.SigKillAsync();
            try { await inflight; } catch { }
            await trap.ReleaseAndDropAsync();
        }

        // Still exactly one grandchild in DB after SIGKILL.
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId))
            .Should().Equal(createdLeafId);

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating mid_start gets 409 stale_bookmark (mid already saved SpawnRequest before spawning leaf).
        var repeatMidStart = await client2.NextStepAsync(NextReq(NestedCaller, runId, atMidStart, "mid_start", WorkReceipt()));
        (repeatMidStart.StatusCode, repeatMidStart.ErrorCode).Should().Be((409, "stale_bookmark"));

        // /continue on mid returns the EXACT SAME grandchild id, and still only one grandchild exists.
        var midWaitingLeaf = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            ElsaInstanceId = atMidStart.ElsaInstanceId,
        }));
        var leafSpawn = midWaitingLeaf.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;
        leafSpawn.ElsaInstanceId.Should().Be(createdLeafId, "continue after restart must return the exact same grandchild id");
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atMidStart.ElsaInstanceId))
            .Should().Equal(createdLeafId, "exactly one grandchild must exist with no duplicate");

        // Drive grandchild through its work step and question two levels down to its last step.
        var atLeafWork = AsChildEnvelope(leafSpawn, midWaitingLeaf);
        ExpectExecute(atLeafWork, "leaf_work");
        var leafAtAsk = await MustOk(client2.NextStepAsync(NextReq(NestedCaller, runId, atLeafWork, "leaf_work", WorkReceipt())));
        var leafWait = ExpectAwaitHuman(leafAtAsk, "leaf_ask");
        var leafAtDone = await MustOk(client2.RespondAsync(RespondReq(NestedCaller, runId, leafAtAsk, leafWait.WaitId, "approve")));
        ExpectExecute(leafAtDone, "leaf_done");

        // Send the grandchild's last receipt and the middle parent's continue AT THE SAME TIME:
        // no result is lost and nothing runs twice.
        using var client2b = new SignedBridgeHttpClient(server2);
        var leafFinishTask = client2.NextStepAsync(NextReq(NestedCaller, runId, leafAtDone, "leaf_done", WorkReceipt()));
        var midContinueTask = client2b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = NestedCaller,
            ElsaInstanceId = midWaitingLeaf.ElsaInstanceId,
        });
        await Task.WhenAll(leafFinishTask, midContinueTask);

        var leafCompleteRes = await leafFinishTask;
        leafCompleteRes.Ok.Should().BeTrue($"concurrent grandchild final receipt must succeed: {leafCompleteRes.SafeSummary}");
        leafCompleteRes.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var midContRes = await midContinueTask;
        midContRes.Ok.Should().BeTrue($"concurrent parent continue must succeed: {midContRes.SafeSummary}");
        midContRes.Value!.BookmarkToken.Should().Be(midWaitingLeaf.BookmarkToken);
        midContRes.Value.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();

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

        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, createdLeafId, LeafStages, expectedHumanResumes: 1, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, midWaitingLeaf.ElsaInstanceId, MidStages, expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, NestedCaller, runId, rootWaitingMid.ElsaInstanceId, RootStages, expectedHumanResumes: 0, expectedChildren: 1);
    }
}
