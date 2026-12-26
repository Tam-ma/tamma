using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for a catalog flow with <c>for_each</c>
/// parallel <c>sub_flow</c> children (<c>kill-catalog-fanout</c> -&gt; 2 × <c>sample-kill-child</c>
/// -&gt; <c>approve</c> gate -&gt; <c>after</c> -&gt; complete). Covers all 9/9 matrix points.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillCatalogFanOut")]
public class CatalogFanOutRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller FanOutCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-cat-fanout",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static readonly string[] ExpectedStages = { "list", "parts", "approve", "after" };
    private static readonly string[] ExpectedChildStages = { "look" };

    private static InternalCellStartRequest StartFanOutRequest(string runId, string thread) => new()
    {
        RunId = runId,
        Caller = FanOutCaller,
        WorkflowId = PostgresKillHarness.CatalogFanOutFlowId,
        Issue = new IssueContext { Title = "Real kill catalog fanout", Summary = string.Empty, Labels = new(), Language = "csharp" },
        ProtocolVersion = "v3",
        RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        Capabilities = new() { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
    };

    private static StepReceipt ListTwoTargetsReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
        Targets = 2,
    };

    private static StepReceipt ChildFineReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
        Result = "fine",
    };

    private static StepReceipt WorkReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
    };

    private static async Task<(StepReceipt FanInReceipt, List<InternalChildResult> ChildResults)> CompleteChildrenAsync(
        IBridgeClient client, string runId, InternalCellDirectiveResponse spawnResp)
    {
        var body = spawnResp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().HaveCount(2);

        // Verify distinct target-to-child mappings and exact 0-based per-target inputs.
        body.Children.Select(c => c.ElsaInstanceId).Distinct(StringComparer.Ordinal).Should().HaveCount(2);
        body.Children.Select(c => (c.Target, Index: c.Inputs?["index"])).Should().BeEquivalentTo(
            new[] { ("target-0", "0"), ("target-1", "1") },
            "each for_each child must receive its exact 0-based target and index pair");
        body.Children.Should().OnlyContain(c => c.Inputs != null && c.Inputs["count"] == "2");

        var items = new List<StepReceiptItem>();
        var results = new List<InternalChildResult>();
        foreach (var child in body.Children)
        {
            child.WorkflowId.Should().Be(PostgresKillHarness.CatalogChildFlowId);
            child.Step.StageId.Should().Be("look");

            var cAt = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId,
                BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawnResp.WorkflowVersion,
                PackVersion = spawnResp.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };
            var cDone = await MustOk(client.NextStepAsync(NextReq(FanOutCaller, runId, cAt, "look", ChildFineReceipt())));
            cDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            items.Add(new StepReceiptItem { Id = child.Target!, Status = "succeeded" });
            results.Add(new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Completed });
        }

        return (new StepReceipt { Status = ReceiptStatus.Succeeded, Items = items }, results);
    }

    private static async Task FinishAfterQuestionAsync(SignedBridgeHttpClient client, string runId, InternalCellDirectiveResponse atAfter)
    {
        ExpectExecute(atAfter, "after");
        var done = await MustOk(client.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    private static async Task AssertFanOutFinishedCleanlyAsync(
        SignedBridgeHttpClient client, string connStr, string runId, string rootId,
        (string WaitId, string Choice, AnsweredBy By)? expectedResume = null)
    {
        var childIds = await PostgresKillHarness.GetChildInstanceIdsAsync(connStr, rootId);
        childIds.Should().HaveCount(2);

        var expectedTree = new List<string> { rootId };
        expectedTree.AddRange(childIds);

        await AssertFinishedCleanlyAsync(
            client, connStr, FanOutCaller, runId, rootId,
            ExpectedStages, expectedHumanResumes: 1, expectedChildren: 2,
            expectedResume: expectedResume,
            expectedAllInstancesInDb: expectedTree);

        foreach (var childId in childIds)
        {
            await AssertFinishedCleanlyAsync(
                client, connStr, FanOutCaller, runId, childId,
                ExpectedChildStages, expectedHumanResumes: 0, expectedChildren: 0);
        }
    }

    private static async Task<(InternalCellDirectiveResponse AtApprove, InternalAwaitHuman Wait)> AdvanceToApproveGateAsync(
        SignedBridgeHttpClient client, string runId, string thread)
    {
        var atList = await MustOk(client.StartAsync(StartFanOutRequest(runId, thread)));
        ExpectExecute(atList, "list");
        var spawned = await MustOk(client.NextStepAsync(NextReq(FanOutCaller, runId, atList, "list", ListTwoTargetsReceipt())));
        var (fanInReceipt, childResults) = await CompleteChildrenAsync(client, runId, spawned);
        var atApprove = await MustOk(client.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults)));
        return (atApprove, ExpectAwaitHuman(atApprove, "approve"));
    }

    private static async Task FinishFromSpawnedAsync(
        SignedBridgeHttpClient client, string connStr, string runId, InternalCellDirectiveResponse spawned)
    {
        var (fanInReceipt, childResults) = await CompleteChildrenAsync(client, runId, spawned);
        var atApprove = await MustOk(client.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults)));
        var wait = ExpectAwaitHuman(atApprove, "approve");
        var atAfter = await MustOk(client.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
        await FinishAfterQuestionAsync(client, runId, atAfter);
        await AssertFanOutFinishedCleanlyAsync(client, connStr, runId, spawned.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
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

    // ── 1. Before a step is saved (on `after`) ──────────────────────────

    [Test]
    public async Task BeforeStepSave_SigKill_RepeatsCleanlyAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_before");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-before";

        InternalCellDirectiveResponse atAfter;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            (var atApprove, wait) = await AdvanceToApproveGateAsync(client1, runId, "t-cf-bef");
            atAfter = await MustOk(client1.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
            ExpectExecute(atAfter, "after");

            await using var trap = await PostgresKillHarness.InstallBeforeBookmarkDeleteTrapAsync(
                db.ConnectionString, atAfter.ElsaInstanceId, atAfter.BookmarkToken);

            var inflight = client1.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAfter.ElsaInstanceId))
            .Should().Contain(atAfter.BookmarkToken);

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var done = await MustOk(client2.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAfter.ElsaInstanceId))
            .Should().NotContain(atAfter.BookmarkToken, "replayed bookmark must be consumed");

        var dup = await client2.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "instance_finished"));

        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, atAfter.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 2. During the save (on `after`) ─────────────────────────────────

    [Test]
    public async Task DuringStepSave_SigKill_FinishesClaimAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_during");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-during";

        InternalCellDirectiveResponse atAfter;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            (var atApprove, wait) = await AdvanceToApproveGateAsync(client1, runId, "t-cf-dur");
            atAfter = await MustOk(client1.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
            ExpectExecute(atAfter, "after");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atAfter.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAfter.ElsaInstanceId);
        claimedBm.Should().Be(atAfter.BookmarkToken);
        hasInput.Should().BeTrue();

        // Recover with resumeUnclaimed OFF and /continue FIRST.
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var done = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = atAfter.ElsaInstanceId,
        }));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAfter.ElsaInstanceId))
            .Should().NotContain(atAfter.BookmarkToken, "claimed bookmark must be consumed after recovery");

        var dup = await client2.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "instance_finished"));

        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, atAfter.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 3. After the save before reply ──────────────────────────────────

    [Test]
    public async Task AfterSaveBeforeReply_SigKill_RepeatReturns409AndContinueReturnsComplete()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_after");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-after";

        InternalCellDirectiveResponse atAfter;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var direct1 = new SignedBridgeHttpClient(server1);
            (var atApprove, wait) = await AdvanceToApproveGateAsync(direct1, runId, "t-cf-aft");
            atAfter = await MustOk(direct1.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
            ExpectExecute(atAfter, "after");

            await using var proxy = new CutOffTcpProxy(server1.Port);
            proxy.HoldServerReplies();
            using var proxied = new SignedBridgeHttpClient(proxy.BaseUrl, server1.CellKey, server1.CellId, server1.Pool);
            await using var notify = await PostgresKillHarness.InstallAfterInstanceUpdateNotifyAsync(
                db.ConnectionString, atAfter.ElsaInstanceId);

            var inflight = proxied.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
            await notify.WaitForCommitAsync();
            await server1.SigKillAsync();
            proxy.DropActiveConnections();

            var interrupted = await ExpectInterruptedAsync(inflight, allowOk: false);
            interrupted.Should().BeNull();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var repeat = await client2.NextStepAsync(NextReq(FanOutCaller, runId, atAfter, "after", WorkReceipt()));
        (repeat.StatusCode, repeat.ErrorCode).Should().Be((409, "instance_finished"));

        var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = atAfter.ElsaInstanceId,
        }));
        cont.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, atAfter.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 4. While waiting for a question ─────────────────────────────────

    [Test]
    public async Task WhileWaitingForQuestion_SigKill_PreservesQuestionAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_waitq");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-waitq";

        InternalCellDirectiveResponse atApprove;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            (atApprove, wait) = await AdvanceToApproveGateAsync(client1, runId, "t-cf-wq");
            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = atApprove.ElsaInstanceId,
        }));
        cont.BookmarkToken.Should().Be(atApprove.BookmarkToken);
        ExpectAwaitHuman(cont, "approve").WaitId.Should().Be(wait.WaitId);

        var atAfter = await MustOk(client2.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
        var dup = await client2.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve"));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        await FinishAfterQuestionAsync(client2, runId, atAfter);
        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, atApprove.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 5. Just after an answer was accepted ────────────────────────────

    [Test]
    public async Task JustAfterAnswerAccepted_SigKill_PreservesAnswerRefusesConflictAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_ans");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-ans";

        InternalCellDirectiveResponse atApprove;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            (atApprove, wait) = await AdvanceToApproveGateAsync(client1, runId, "t-cf-ans");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atApprove.ElsaInstanceId);

            var inflight = client1.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve"));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atApprove.ElsaInstanceId);
        claimedBm.Should().Be(atApprove.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Conflicting "decline" is rejected with 409 while stored "approve" advances the run to "after"!
        var conflict = await client2.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "decline"));
        (conflict.StatusCode, conflict.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var atAfter = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = atApprove.ElsaInstanceId,
        }));
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atApprove.ElsaInstanceId))
            .Should().NotContain(atApprove.BookmarkToken, "claimed wait bookmark must be consumed after recovery");
        await FinishAfterQuestionAsync(client2, runId, atAfter);
        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, atApprove.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 6. During fan-out (some children started) ───────────────────────

    [Test]
    public async Task DuringFanOut_SomeChildrenStarted_SigKill_ReusesExistingChildAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_fanout");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-fanout";

        InternalCellDirectiveResponse atList;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            atList = await MustOk(client1.StartAsync(StartFanOutRequest(runId, "t-cf-fanout")));
            ExpectExecute(atList, "list");

            await using var trap = await PostgresKillHarness.InstallBeforeNthChildInsertTrapAsync(
                db.ConnectionString, atList.ElsaInstanceId, allowCommittedChildren: 1);

            var inflight = client1.NextStepAsync(NextReq(FanOutCaller, runId, atList, "list", ListTwoTargetsReceipt()));
            await trap.WaitUntilBlockedAsync(server1);

            (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atList.ElsaInstanceId))
                .Should().HaveCount(1, "child #0 must be committed while child #1 is blocked");

            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Capture first child's exact creation identity (CreatedAt + initial BookmarkId) before recovery.
        var firstChildId = (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atList.ElsaInstanceId)).Single();
        var firstChildSnapBefore = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, firstChildId))!;
        var firstChildBookmarkBefore = (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, firstChildId)).Should().ContainSingle().Subject;

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // /continue FIRST: reuses existing child with identical creation identity & bookmark!
        var spawned = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = atList.ElsaInstanceId,
        }));
        var body = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().HaveCount(2);
        var reusedChild = body.Children.Should().ContainSingle(c => c.ElsaInstanceId == firstChildId,
            "existing for_each sub_flow child must be reused").Subject;
        reusedChild.BookmarkToken.Should().Be(firstChildBookmarkBefore, "reused child must keep its original bookmark token");
        reusedChild.Target.Should().Be("target-0", "reused first child must stay bound to target-0");
        reusedChild.Inputs.Should().NotBeNull();
        reusedChild.Inputs!["index"].Should().Be("0");
        reusedChild.Inputs["count"].Should().Be("2");
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, firstChildId))!.CreatedAt
            .Should().Be(firstChildSnapBefore.CreatedAt, "reused child row must not be deleted and recreated");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atList.ElsaInstanceId))
            .Should().NotContain(atList.BookmarkToken, "parent list bookmark must be consumed after fan-out recovery");

        var repeat = await client2.NextStepAsync(NextReq(FanOutCaller, runId, atList, "list", ListTwoTargetsReceipt()));
        (repeat.StatusCode, repeat.ErrorCode).Should().Be((409, "stale_bookmark"));

        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atList.ElsaInstanceId))
            .Should().HaveCount(2).And.Contain(firstChildId);

        await FinishFromSpawnedAsync(client2, db.ConnectionString, runId, spawned);
    }

    // ── 7. When children come back (fan-in) ─────────────────────────────

    [Test]
    public async Task WhenChildrenComeBack_FanInDuringSave_SigKill_AdvancesOnceAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_fanin");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-fanin";

        InternalCellDirectiveResponse spawned;
        StepReceipt fanInReceipt;
        List<InternalChildResult> childResults;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atList = await MustOk(client1.StartAsync(StartFanOutRequest(runId, "t-cf-fanin")));
            spawned = await MustOk(client1.NextStepAsync(NextReq(FanOutCaller, runId, atList, "list", ListTwoTargetsReceipt())));
            (fanInReceipt, childResults) = await CompleteChildrenAsync(client1, runId, spawned);

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, spawned.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, spawned.ElsaInstanceId);
        claimedBm.Should().Be(spawned.BookmarkToken);
        hasInput.Should().BeTrue();

        // Recover with resumeUnclaimed OFF and /continue FIRST (never re-supplying fan-in).
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var atApprove = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FanOutCaller,
            ElsaInstanceId = spawned.ElsaInstanceId,
        }));
        var wait = ExpectAwaitHuman(atApprove, "approve");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, spawned.ElsaInstanceId))
            .Should().NotContain(spawned.BookmarkToken, "fan-in bookmark must be consumed after recovery");

        var dup = await client2.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "awaiting_human"));

        var atAfter = await MustOk(client2.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
        await FinishAfterQuestionAsync(client2, runId, atAfter);
        await AssertFanOutFinishedCleanlyAsync(client2, db.ConnectionString, runId, spawned.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 8. During a deploy ──────────────────────────────────────────────

    [Test]
    public async Task DuringDeploy_GracefulSigTermWhileNewCellStarts_NoDoubleEffectAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_deploy");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-deploy";

        await using var serverOld = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-cf-old");
        await serverOld.WaitReadyAsync();
        using var clientOld = new SignedBridgeHttpClient(serverOld);

        var atList = await MustOk(clientOld.StartAsync(StartFanOutRequest(runId, "t-cf-dep")));
        var spawned = await MustOk(clientOld.NextStepAsync(NextReq(FanOutCaller, runId, atList, "list", ListTwoTargetsReceipt())));
        var (fanInReceipt, childResults) = await CompleteChildrenAsync(clientOld, runId, spawned);

        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, spawned.ElsaInstanceId);

        var oldInflight = clientOld.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults));
        await trap.WaitUntilBlockedAsync(serverOld);

        await using var serverNew = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-cf-new");
        await serverNew.WaitReadyAsync();
        using var clientNew = new SignedBridgeHttpClient(serverNew);

        var competeSince = await PostgresKillHarness.GetServerNowAsync(db.ConnectionString);
        var oldStop = serverOld.SigTermAsync(TimeSpan.FromSeconds(30));
        var newCompeting = clientNew.NextStepAsync(NextReq(FanOutCaller, runId, spawned, "parts", fanInReceipt, childResults));
        await PostgresKillHarness.WaitUntilCompetingLockAttemptObservedAsync(
            db.ConnectionString, serverOld, serverNew, spawned.ElsaInstanceId, competeSince);
        newCompeting.IsCompleted.Should().BeFalse("new cell must wait on the instance lock while old cell drains");
        await trap.ReleaseAndDropAsync();

        var oldRes = await oldInflight;
        var newRes = await newCompeting;
        (await oldStop).Should().Be(0);

        var ok = new[] { oldRes, newRes }.Where(r => r.Ok).ToList();
        var conflicts = new[] { oldRes, newRes }.Where(r => !r.Ok).ToList();
        ok.Should().ContainSingle();
        conflicts.Should().ContainSingle();
        (conflicts[0].StatusCode, conflicts[0].ErrorCode).Should().Be((409, "awaiting_human"));

        var atApprove = ok[0].Value!;
        var wait = ExpectAwaitHuman(atApprove, "approve");
        var atAfter = await MustOk(clientNew.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve")));
        await FinishAfterQuestionAsync(clientNew, runId, atAfter);
        await AssertFanOutFinishedCleanlyAsync(clientNew, db.ConnectionString, runId, spawned.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }

    // ── 9. Database restart while cell keeps running ────────────────────

    [Test]
    public async Task DatabaseRestart_WhileCellKeepsRunning_SameProcessRecoversAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("cf_dbrest");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catfan-dbrest";

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        var originalPid = server.Pid;
        using var client = new SignedBridgeHttpClient(server);

        var (atApprove, wait) = await AdvanceToApproveGateAsync(client, runId, "t-cf-dbr");

        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atApprove.ElsaInstanceId);

        var inflight = client.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve"));
        await trap.WaitUntilBlockedAsync(server);

        await PostgresKillHarness.RestartPostgresAsync(db.ConnectionString);
        await trap.ReleaseAndDropAsync();

        var interruptedRes = await ExpectInterruptedAsync(inflight, allowOk: true);

        server.HasExited.Should().BeFalse();
        server.Pid.Should().Be(originalPid);

        // Recover via /continue FIRST without re-supplying the answer.
        var atAfter = interruptedRes is { Ok: true }
            ? interruptedRes.Value!
            : await MustOk(client.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId,
                Caller = FanOutCaller,
                ElsaInstanceId = atApprove.ElsaInstanceId,
            }));
        var dup = await client.RespondAsync(RespondReq(FanOutCaller, runId, atApprove, wait.WaitId, "approve"));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        await FinishAfterQuestionAsync(client, runId, atAfter);
        server.HasExited.Should().BeFalse();
        server.Pid.Should().Be(originalPid);

        await AssertFanOutFinishedCleanlyAsync(client, db.ConnectionString, runId, atApprove.ElsaInstanceId, (wait.WaitId, "approve", AnsweredBy.User));
    }
}
