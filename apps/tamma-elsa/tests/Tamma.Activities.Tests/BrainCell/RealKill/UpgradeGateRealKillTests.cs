using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL upgrade-gate kill tests covering:
/// - Start recovery during root creation and after first commit before HTTP reply (single root on replay);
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

    // ── 3. Cancel interrupted between descendants and root ──────────────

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

    // ── 4. Accepted answer across a timed wait's deadline ───────────────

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
}
