using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for <c>desktop-issue-cycle</c> and its
/// <c>desktop-subtask</c> fan-out children across all 9 matrix points plus the
/// <c>TAMMA_BRAIN_CELL_RESUME_UNCLAIMED=false</c> refusal check.
/// Speaks to the actual <c>Tamma.ElsaServer</c> binary exclusively through its signed
/// <c>/internal/brain/v1/*</c> HTTP API.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillIssueCycle")]
public class IssueCycleRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly string[] ExpectedFullCycleStages =
    {
        "plan", "implement", "verify", "sync", "review", "accept", "push", "open_pull_request", "merge",
    };

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
        => _harness = await PostgresKillHarness.CreateTemplateAsync();

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }

    // ── Shared builders ─────────────────────────────────────────────────

    private static InternalCaller Caller(string seat = "seat-rk-cycle") => new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = seat,
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread) => new()
    {
        DeviceId = "dev-rk-1",
        ThreadId = thread,
        ProjectId = "proj-rk-1",
        Origin = RunOrigin.Issue,
    };

    private static InternalCellStartRequest StartCycleRequest(
        string runId, string thread, bool planApproval = true, int fanOutWidth = 2)
    {
        var labels = new List<string> { "tamma:chore" };
        if (fanOutWidth > 0) labels.Add($"fanout:{fanOutWidth}");
        if (planApproval) labels.Add("plan-approval");
        return new InternalCellStartRequest
        {
            RunId = runId,
            Caller = Caller(),
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext
            {
                Title = "Real kill matrix cycle",
                Summary = string.Empty,
                Labels = labels,
                Language = "csharp",
            },
            ProtocolVersion = "v2",
            RunContext = Context(thread),
            Capabilities = new() { BrainCellCapabilities.Acceptance },
        };
    }

    private static StepReceipt DocReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new()
        {
            new DocumentSummary
            {
                Kind = DocumentKind.Summary,
                Sha256 = new string('a', 64),
                ByteLen = 16,
                Summary = "summary",
            },
        },
    };

    private static StepReceipt VerifiedReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = DocReceipt().Documents,
        TestsPassed = true,
        LintPassed = true,
    };

    private static StepReceipt ApprovedReviewReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = DocReceipt().Documents,
        ReviewApproved = true,
    };

    private static StepReceipt AcceptedReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = DocReceipt().Documents,
        Acceptance = new AcceptanceCounts { Criteria = 2, Met = 2, Unmet = 0, Untested = 0 },
    };

    private static StepReceipt ActionReceipt(ReceiptStatus status, ActionOutcome outcome, string actionKey) => new()
    {
        Status = status,
        Documents = DocReceipt().Documents,
        ActionOutcome = outcome,
        ActionKey = actionKey,
    };

    private static InternalCellNextStepRequest NextReq(
        string runId, InternalCellDirectiveResponse at, string stage, StepReceipt receipt,
        List<InternalChildResult>? children = null) => new()
    {
        RunId = runId,
        Caller = Caller(),
        ElsaInstanceId = at.ElsaInstanceId,
        BookmarkToken = at.BookmarkToken,
        StepSeq = 1,
        StageId = stage,
        Receipt = receipt,
        Children = children,
    };

    private static InternalCellRespondRequest RespondReq(
        string runId, InternalCellDirectiveResponse at, string waitId, string choice, AnsweredBy by = AnsweredBy.User) => new()
    {
        RunId = runId,
        Caller = Caller(),
        ElsaInstanceId = at.ElsaInstanceId,
        BookmarkToken = at.BookmarkToken,
        WaitId = waitId,
        Choice = choice,
        AnsweredBy = by,
    };

    private static InternalStep ExpectExecute(InternalCellDirectiveResponse resp, string stage)
    {
        var step = resp.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static InternalAwaitHuman ExpectAwaitHuman(InternalCellDirectiveResponse resp, string stage)
    {
        var wait = resp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.StageId.Should().Be(stage);
        return wait;
    }

    private static async Task<InternalCellDirectiveResponse> MustOk(Task<BridgeHttpResponse<InternalCellDirectiveResponse>> call)
    {
        var res = await call.ConfigureAwait(false);
        res.Ok.Should().BeTrue($"expected 200 OK, got {res.SafeSummary}");
        return res.Value!;
    }

    /// <summary>Drives every spawned <c>desktop-subtask</c> child through implement -> verify -> complete.</summary>
    private static async Task<List<InternalChildResult>> CompleteSubtasksAsync(
        SignedBridgeHttpClient client, string runId, InternalCellDirectiveResponse spawnResp)
    {
        var body = spawnResp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        var results = new List<InternalChildResult>();
        foreach (var child in body.Children)
        {
            child.WorkflowId.Should().Be(DesktopCyclePolicy.ChildWorkflowId);
            child.Step.StageId.Should().Be("implement");

            var cAt = new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId,
                BookmarkToken = child.BookmarkToken,
                WorkflowVersion = spawnResp.WorkflowVersion,
                PackVersion = spawnResp.PackVersion,
                Decision = new InternalCellDecision.Execute(child.Step),
            };
            var cVerify = await MustOk(client.NextStepAsync(NextReq(runId, cAt, "implement", DocReceipt())));
            ExpectExecute(cVerify, "verify");
            var cDone = await MustOk(client.NextStepAsync(NextReq(runId, cVerify, "verify", VerifiedReceipt())));
            cDone.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            results.Add(new InternalChildResult
            {
                ElsaInstanceId = child.ElsaInstanceId,
                Outcome = ChildOutcome.Completed,
            });
        }
        return results;
    }

    /// <summary>Finishes the cycle from <c>verify</c> through <c>push</c> approval, <c>open_pull_request</c>, and <c>merge</c>.</summary>
    private static async Task FinishFromVerifyAsync(
        SignedBridgeHttpClient client, string runId, InternalCellDirectiveResponse atVerify, bool askPushApproval = true)
    {
        ExpectExecute(atVerify, "verify");
        var atSync = await MustOk(client.NextStepAsync(NextReq(runId, atVerify, "verify", VerifiedReceipt())));
        ExpectExecute(atSync, "sync");
        var atReview = await MustOk(client.NextStepAsync(NextReq(runId, atSync, "sync", DocReceipt())));
        ExpectExecute(atReview, "review");
        var atAccept = await MustOk(client.NextStepAsync(NextReq(runId, atReview, "review", ApprovedReviewReceipt())));
        ExpectExecute(atAccept, "accept");
        var atPush = await MustOk(client.NextStepAsync(NextReq(runId, atAccept, "accept", AcceptedReceipt())));
        ExpectExecute(atPush, "push");

        if (askPushApproval)
        {
            var waitPush = await MustOk(client.NextStepAsync(
                NextReq(runId, atPush, "push", ActionReceipt(ReceiptStatus.Blocked, ActionOutcome.NeedsApproval, "push"))));
            var pw = ExpectAwaitHuman(waitPush, "push");
            atPush = await MustOk(client.RespondAsync(RespondReq(runId, waitPush, pw.WaitId, "approve")));
            ExpectExecute(atPush, "push");
        }

        var atPr = await MustOk(client.NextStepAsync(
            NextReq(runId, atPush, "push", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "push"))));
        ExpectExecute(atPr, "open_pull_request");
        var atMerge = await MustOk(client.NextStepAsync(
            NextReq(runId, atPr, "open_pull_request", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "open_pull_request"))));
        ExpectExecute(atMerge, "merge");
        var done = await MustOk(client.NextStepAsync(
            NextReq(runId, atMerge, "merge", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "merge"))));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    private static async Task AssertFinishedCleanlyAsync(
        SignedBridgeHttpClient client, string connStr, string runId, string instanceId,
        int expectedChildren, int expectedHumanResumes)
    {
        var evs = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = instanceId,
        });
        evs.Ok.Should().BeTrue($"events failed: {evs.StatusCode} {evs.ErrorCode}");
        PostgresKillHarness.AssertCleanLedger(evs.Value!, ExpectedFullCycleStages, expectedHumanResumes);

        (await PostgresKillHarness.GetChildInstanceIdsAsync(connStr, instanceId))
            .Should().HaveCount(expectedChildren, "exact child count must be preserved with no duplicates");
        (await PostgresKillHarness.GetBookmarkIdsAsync(connStr, instanceId))
            .Should().BeEmpty("finished instance must leave zero bookmarks");
        var (_, _, hasStoredInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, instanceId);
        hasStoredInput.Should().BeFalse("finished instance must clear any stored claim input");
    }

    // ── 1. Before a step is saved ───────────────────────────────────────

    [Test]
    public async Task BeforeStepSave_SigKill_RepeatsCleanlyAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_before");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-before-save";

        InternalCellDirectiveResponse atPlan;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-before")));
            ExpectExecute(atPlan, "plan");

            await using var trap = await PostgresKillHarness.InstallBeforeBookmarkDeleteTrapAsync(
                db.ConnectionString, atPlan.ElsaInstanceId, atPlan.BookmarkToken);

            var inflight = client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await inflight; } catch { /* expected connection drop on SIGKILL */ }
            await trap.ReleaseAndDropAsync();
        }

        // Uncommitted bookmark delete rolled back: bookmark intact and no claim input stored.
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId))
            .Should().Contain(atPlan.BookmarkToken);
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        hasInput.Should().BeFalse();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating the interrupted request succeeds once; a second repeat returns documented 409.
        var atWait = await MustOk(client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
        var planWait = ExpectAwaitHuman(atWait, "plan");

        var duplicate = await client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
        (duplicate.StatusCode, duplicate.ErrorCode).Should().Be((409, "awaiting_human"));

        var spawned = await MustOk(client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
        var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 2. During the save ──────────────────────────────────────────────

    [Test]
    public async Task DuringStepSave_SigKill_PrunesOrphanFinishesClaimAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_during");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-during-save";

        InternalCellDirectiveResponse atPlan;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-during")));
            ExpectExecute(atPlan, "plan");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atPlan.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await inflight; } catch { /* expected connection drop on SIGKILL */ }
            await trap.ReleaseAndDropAsync();
        }

        // Claim committed before WorkflowInstances rolled back: stored input present and orphan bookmark written.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        claimedBm.Should().Be(atPlan.BookmarkToken);
        hasInput.Should().BeTrue();
        var bmsAfterKill = await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        bmsAfterKill.Should().NotContain(atPlan.BookmarkToken);
        bmsAfterKill.Should().NotBeEmpty("PersistBookmarkMiddleware wrote an orphan bookmark before WorkflowInstances rolled back");

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating the interrupted request finishes the stored claim, prunes the orphan, and returns the wait.
        var atWait = await MustOk(client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
        var planWait = ExpectAwaitHuman(atWait, "plan");

        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId))
            .Should().Equal(atWait.BookmarkToken);

        var duplicate = await client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
        (duplicate.StatusCode, duplicate.ErrorCode).Should().Be((409, "awaiting_human"));

        var spawned = await MustOk(client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
        var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 3. After the save but before the client gets the reply ──────────

    [Test]
    public async Task AfterSaveBeforeReply_SigKill_RepeatReturns409AndContinueCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_after");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-after-save";

        InternalCellDirectiveResponse atPlan;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var direct1 = new SignedBridgeHttpClient(server1);
            atPlan = await MustOk(direct1.StartAsync(StartCycleRequest(runId, "t-after")));
            ExpectExecute(atPlan, "plan");

            await using var proxy = new CutOffTcpProxy(server1.Port);
            proxy.HoldServerReplies();
            using var proxiedClient = new SignedBridgeHttpClient(proxy.BaseUrl, server1.CellKey, server1.CellId, server1.Pool);

            await using var notify = await PostgresKillHarness.InstallAfterInstanceUpdateNotifyAsync(
                db.ConnectionString, atPlan.ElsaInstanceId);

            var inflight = proxiedClient.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));

            // PostgreSQL NOTIFY arrives strictly AFTER WorkflowInstances committed.
            await notify.WaitForCommitAsync();
            await server1.SigKillAsync();
            proxy.DropActiveConnections();

            var gotReply = false;
            try
            {
                await inflight;
                gotReply = true;
            }
            catch
            {
                // Expected: proxy severed the connection so the client never received the HTTP reply.
            }
            gotReply.Should().BeFalse("client must not receive the reply before SIGKILL");
        }

        // State committed cleanly before SIGKILL: stored claim already cleared.
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        hasInput.Should().BeFalse();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating the interrupted request gets documented 409 because the step was already saved.
        var repeat = await client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
        (repeat.StatusCode, repeat.ErrorCode).Should().Be((409, "awaiting_human"));

        // /continue recovers the saved plan-approval question cleanly.
        var atWait = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atPlan.ElsaInstanceId,
        }));
        var planWait = ExpectAwaitHuman(atWait, "plan");

        var spawned = await MustOk(client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
        var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 4. While waiting for a question ─────────────────────────────────

    [Test]
    public async Task WhileWaitingForQuestion_SigKill_PreservesQuestionAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_waitq");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-wait-question";

        InternalCellDirectiveResponse atWait;
        InternalAwaitHuman planWait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-waitq")));
            atWait = await MustOk(client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
            planWait = ExpectAwaitHuman(atWait, "plan");

            // SIGKILL while parked waiting for the person's answer.
            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // /active and /continue both return the exact same open question and bookmark token.
        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller(),
            DeviceId = "dev-rk-1",
            ThreadId = "t-waitq",
        });
        active.Ok.Should().BeTrue($"{active.StatusCode} {active.ErrorCode}");
        var run = active.Value!.Runs.Should().ContainSingle().Subject;
        run.BookmarkToken.Should().Be(atWait.BookmarkToken);
        run.WaitingFor.Should().Be("human");

        var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atWait.ElsaInstanceId,
        }));
        cont.BookmarkToken.Should().Be(atWait.BookmarkToken);
        ExpectAwaitHuman(cont, "plan").WaitId.Should().Be(planWait.WaitId);

        var spawned = await MustOk(client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
        var repeatResp = await client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
        (repeatResp.StatusCode, repeatResp.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, atWait.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 5. Just after an answer was accepted ────────────────────────────

    [Test]
    public async Task JustAfterAnswerAccepted_SigKill_PreservesAnswerRefusesConflictAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_ansacc");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-ans-accepted";

        InternalCellDirectiveResponse atWait;
        InternalAwaitHuman planWait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-ansacc")));
            atWait = await MustOk(client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
            planWait = ExpectAwaitHuman(atWait, "plan");

            // Block BEFORE WorkflowInstances UPDATE so TryClaimBookmarkAsync has ALREADY committed the accepted "approve".
            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atWait.ElsaInstanceId);

            var inflight = client1.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await inflight; } catch { /* expected connection drop on SIGKILL */ }
            await trap.ReleaseAndDropAsync();
        }

        // Accepted answer is durably stored in the claim row even though WorkflowInstances rolled back.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atWait.ElsaInstanceId);
        claimedBm.Should().Be(atWait.BookmarkToken);
        hasInput.Should().BeTrue();
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atWait.ElsaInstanceId))
            .Should().BeEmpty("no child started yet before WorkflowInstances saved");

        InternalCellDirectiveResponse atPushWait;
        InternalAwaitHuman pushWait;
        await using (var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            // Repeating the exact interrupted respond request returns the stored result (SpawnSubWorkflows) once.
            var spawned = await MustOk(client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
            var duplicate = await client2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
            (duplicate.StatusCode, duplicate.ErrorCode).Should().Be((409, "not_awaiting_human"));

            var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
            var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
            var atSync = await MustOk(client2.NextStepAsync(NextReq(runId, atVerify, "verify", VerifiedReceipt())));
            var atReview = await MustOk(client2.NextStepAsync(NextReq(runId, atSync, "sync", DocReceipt())));
            var atAccept = await MustOk(client2.NextStepAsync(NextReq(runId, atReview, "review", ApprovedReviewReceipt())));
            var atPush = await MustOk(client2.NextStepAsync(NextReq(runId, atAccept, "accept", AcceptedReceipt())));
            atPushWait = await MustOk(client2.NextStepAsync(
                NextReq(runId, atPush, "push", ActionReceipt(ReceiptStatus.Blocked, ActionOutcome.NeedsApproval, "push"))));
            pushWait = ExpectAwaitHuman(atPushWait, "push");

            // Also prove a conflicting answer after SIGKILL cannot replace the first accepted answer:
            // accept "approve", SIGKILL before save, then send "deny" on restart -> "approve" wins, "deny" gets 409!
            await using var trap2 = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atPushWait.ElsaInstanceId);

            var inflight2 = client2.RespondAsync(RespondReq(runId, atPushWait, pushWait.WaitId, "approve"));
            await trap2.WaitUntilBlockedAsync(server2);
            await server2.SigKillAsync();
            try { await inflight2; } catch { }
            await trap2.ReleaseAndDropAsync();
        }

        await using var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server3.WaitReadyAsync();
        using var client3 = new SignedBridgeHttpClient(server3);

        var conflict = await client3.RespondAsync(RespondReq(runId, atPushWait, pushWait.WaitId, "deny"));
        (conflict.StatusCode, conflict.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var atApprovedPush = await MustOk(client3.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atPushWait.ElsaInstanceId,
        }));
        ExpectExecute(atApprovedPush, "push").Brief.Should().Contain("Approval granted for action `push`");

        var atPr = await MustOk(client3.NextStepAsync(
            NextReq(runId, atApprovedPush, "push", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "push"))));
        var atMerge = await MustOk(client3.NextStepAsync(
            NextReq(runId, atPr, "open_pull_request", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "open_pull_request"))));
        var done = await MustOk(client3.NextStepAsync(
            NextReq(runId, atMerge, "merge", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "merge"))));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(client3, db.ConnectionString, runId, atWait.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 6. During fan-out (some children started) ───────────────────────

    [Test]
    public async Task DuringFanOut_SomeChildrenStarted_SigKill_ReusesExistingChildAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_fanout");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-fanout";

        InternalCellDirectiveResponse atPlan;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            // No plan-approval so NextStep("plan") advances directly into fan-out (2 desktop-subtask children).
            atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-fanout", planApproval: false, fanOutWidth: 2)));
            ExpectExecute(atPlan, "plan");

            // Allow child #0 to commit, then block child #1's INSERT on advisory lock.
            await using var trap = await PostgresKillHarness.InstallBeforeNthChildInsertTrapAsync(
                db.ConnectionString, atPlan.ElsaInstanceId, allowCommittedChildren: 1);

            var inflight = client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
            await trap.WaitUntilBlockedAsync(server1);

            // Confirm exactly 1 of 2 children is committed before SIGKILL.
            var midChildren = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId);
            midChildren.Should().HaveCount(1, "first child must be committed while second child is blocked");

            await server1.SigKillAsync();
            try { await inflight; } catch { }
            await trap.ReleaseAndDropAsync();
        }

        var persistedBeforeRestart = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        persistedBeforeRestart.Should().HaveCount(1);
        var firstChildId = persistedBeforeRestart.Single();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating the interrupted plan step gets 409 stale_bookmark (parent already saved SpawnRequest).
        var repeatPlan = await client2.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
        (repeatPlan.StatusCode, repeatPlan.ErrorCode).Should().Be((409, "stale_bookmark"));

        // /continue finishes SpawnAsync: reuses firstChildId, creates the second child, zero duplicates!
        var spawned = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atPlan.ElsaInstanceId,
        }));
        var spawnBody = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawnBody.Children.Should().HaveCount(2);
        spawnBody.Children.Select(c => c.ElsaInstanceId).Should().Contain(firstChildId, "already-started child must be reused");

        var afterChildren = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId);
        afterChildren.Should().HaveCount(2).And.Contain(firstChildId);

        var childResults = await CompleteSubtasksAsync(client2, runId, spawned);
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 1);
    }

    // ── 7. When children come back (fan-in) ─────────────────────────────

    [Test]
    public async Task WhenChildrenComeBack_FanInDuringSave_SigKill_AdvancesOnceAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_fanin");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-fanin";

        InternalCellDirectiveResponse spawned;
        List<InternalChildResult> childResults;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var atPlan = await MustOk(client1.StartAsync(StartCycleRequest(runId, "t-fanin", planApproval: false, fanOutWidth: 2)));
            spawned = await MustOk(client1.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
            childResults = await CompleteSubtasksAsync(client1, runId, spawned);

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, spawned.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            try { await inflight; } catch { }
            await trap.ReleaseAndDropAsync();
        }

        // Fan-in input was claimed & stored before WorkflowInstances rolled back.
        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, spawned.ElsaInstanceId);
        claimedBm.Should().Be(spawned.BookmarkToken);
        hasInput.Should().BeTrue();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        // Repeating the fan-in request returns verify once; a second repeat returns 409 stale_bookmark.
        var atVerify = await MustOk(client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        ExpectExecute(atVerify, "verify");

        var duplicate = await client2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults));
        (duplicate.StatusCode, duplicate.ErrorCode).Should().Be((409, "stale_bookmark"));

        await FinishFromVerifyAsync(client2, runId, atVerify);
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, runId, spawned.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 1);
    }

    // ── 8. During a deploy (old process SIGTERM while new process starts) ─

    [Test]
    public async Task DuringDeploy_GracefulSigTermWhileNewCellStarts_NoDoubleEffectAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_deploy");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-deploy";

        await using var serverOld = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true, cellId: "rk-deploy-old");
        await serverOld.WaitReadyAsync();
        using var clientOld = new SignedBridgeHttpClient(serverOld);

        var atPlan = await MustOk(clientOld.StartAsync(StartCycleRequest(runId, "t-deploy", planApproval: false, fanOutWidth: 2)));
        var spawned = await MustOk(clientOld.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
        var childResults = await CompleteSubtasksAsync(clientOld, runId, spawned);
        var atVerify = await MustOk(clientOld.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        ExpectExecute(atVerify, "verify");

        // Hold old server mid-save on verify while new cell boots concurrently against the exact same PostgreSQL DB.
        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atVerify.ElsaInstanceId);

        var oldInflight = clientOld.NextStepAsync(NextReq(runId, atVerify, "verify", VerifiedReceipt()));
        await trap.WaitUntilBlockedAsync(serverOld);

        // Boot the new cell process concurrently (deploy overlap).
        await using var serverNew = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true, cellId: "rk-deploy-new");
        await serverNew.WaitReadyAsync();
        using var clientNew = new SignedBridgeHttpClient(serverNew);

        // Stop old cell the normal way (SIGTERM) while simultaneously sending the same verify step to the new cell.
        var oldStopTask = serverOld.SigTermAsync(TimeSpan.FromSeconds(30));
        var newCompeting = clientNew.NextStepAsync(NextReq(runId, atVerify, "verify", VerifiedReceipt()));

        // Release DB lock: old cell commits cleanly and drains on SIGTERM; new cell serializes on advisory lock.
        await trap.ReleaseAndDropAsync();

        var oldRes = await oldInflight;
        var newRes = await newCompeting;
        var oldExitCode = await oldStopTask;
        oldExitCode.Should().Be(0, "graceful SIGTERM shutdown must exit cleanly after draining");

        // Exactly one of the two cells won the step (200 OK -> sync) and the other got 409 stale_bookmark!
        var okResponses = new[] { oldRes, newRes }.Where(r => r.Ok).ToList();
        var conflictResponses = new[] { oldRes, newRes }.Where(r => !r.Ok).ToList();
        okResponses.Should().ContainSingle("exactly one cell must advance verify");
        conflictResponses.Should().ContainSingle();
        (conflictResponses[0].StatusCode, conflictResponses[0].ErrorCode).Should().Be((409, "stale_bookmark"));

        var atSync = okResponses[0].Value!;
        ExpectExecute(atSync, "sync");

        // Run continues seamlessly on the new cell to completion.
        var atReview = await MustOk(clientNew.NextStepAsync(NextReq(runId, atSync, "sync", DocReceipt())));
        var atAccept = await MustOk(clientNew.NextStepAsync(NextReq(runId, atReview, "review", ApprovedReviewReceipt())));
        var atPush = await MustOk(clientNew.NextStepAsync(NextReq(runId, atAccept, "accept", AcceptedReceipt())));
        var waitPush = await MustOk(clientNew.NextStepAsync(
            NextReq(runId, atPush, "push", ActionReceipt(ReceiptStatus.Blocked, ActionOutcome.NeedsApproval, "push"))));
        var pw = ExpectAwaitHuman(waitPush, "push");
        var atPushApproved = await MustOk(clientNew.RespondAsync(RespondReq(runId, waitPush, pw.WaitId, "approve")));
        var atPr = await MustOk(clientNew.NextStepAsync(
            NextReq(runId, atPushApproved, "push", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "push"))));
        var atMerge = await MustOk(clientNew.NextStepAsync(
            NextReq(runId, atPr, "open_pull_request", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "open_pull_request"))));
        var done = await MustOk(clientNew.NextStepAsync(
            NextReq(runId, atMerge, "merge", ActionReceipt(ReceiptStatus.Succeeded, ActionOutcome.Done, "merge"))));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(clientNew, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 1);
    }

    // ── 9. Database restart while the cell keeps running ────────────────

    [Test]
    public async Task DatabaseRestart_WhileCellKeepsRunning_SameProcessRecoversAndCompletes()
    {
        await using var db = await _harness.CreateTestDbAsync("c_dbrest");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-dbrestart";

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await server.WaitReadyAsync();
        var originalPid = server.Pid;
        using var client = new SignedBridgeHttpClient(server);

        var atPlan = await MustOk(client.StartAsync(StartCycleRequest(runId, "t-dbrestart", planApproval: true, fanOutWidth: 2)));
        var atWait = await MustOk(client.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
        var planWait = ExpectAwaitHuman(atWait, "plan");

        // Block mid-save on approve, then restart PostgreSQL while the cell server keeps running!
        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atWait.ElsaInstanceId);

        var inflight = client.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
        await trap.WaitUntilBlockedAsync(server);

        // Real PostgreSQL restart while the cell stays up (same PID!).
        await PostgresKillHarness.RestartPostgresAsync(db.ConnectionString);
        await trap.ReleaseAndDropAsync();

        BridgeHttpResponse<InternalCellDirectiveResponse>? interruptedRes = null;
        try { interruptedRes = await inflight; } catch { /* transient DB disconnect */ }

        server.HasExited.Should().BeFalse("cell server must stay running across a PostgreSQL restart");
        server.Pid.Should().Be(originalPid);

        // Retry on the EXACT SAME running cell process: stored approval must finish cleanly without losing the answer.
        InternalCellDirectiveResponse spawned;
        if (interruptedRes is { Ok: true })
        {
            spawned = interruptedRes.Value!;
            var dup = await client.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
            (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));
        }
        else
        {
            spawned = await MustOk(client.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
            var dup = await client.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
            (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));
        }

        var childResults = await CompleteSubtasksAsync(client, runId, spawned);
        var atVerify = await MustOk(client.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(client, runId, atVerify);

        server.HasExited.Should().BeFalse();
        server.Pid.Should().Be(originalPid);
        await AssertFinishedCleanlyAsync(client, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }

    // ── 10. TAMMA_BRAIN_CELL_RESUME_UNCLAIMED=false refusal + recovery ──

    [Test]
    public async Task ResumeUnclaimedOff_RefusesUnclaimedMissingBookmarkUntouched_ThenOnFreesRun()
    {
        await using var db = await _harness.CreateTestDbAsync("c_unclaim");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-cycle-unclaimed";

        InternalCellDirectiveResponse atPlan;
        await using (var serverOff = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await serverOff.WaitReadyAsync();
            using var clientOff = new SignedBridgeHttpClient(serverOff);
            atPlan = await MustOk(clientOff.StartAsync(StartCycleRequest(runId, "t-unclaimed", planApproval: true, fanOutWidth: 2)));
            ExpectExecute(atPlan, "plan");

            // Simulate a run left stuck with a missing bookmark and NO fenced claim (pre-fix state).
            await PostgresKillHarness.SimulateUnclaimedMissingBookmarkAsync(
                db.ConnectionString, atPlan.ElsaInstanceId, atPlan.BookmarkToken, "orphan-rk-step");

            // With TAMMA_BRAIN_CELL_RESUME_UNCLAIMED=false: refused with 409 bookmark_claimed, orphan untouched!
            var refusedStep = await clientOff.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt()));
            (refusedStep.StatusCode, refusedStep.ErrorCode).Should().Be((409, "bookmark_claimed"));
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId))
                .Should().Contain("orphan-rk-step", "switch OFF must leave unclaimed stuck run untouched");
        }

        // Restart with TAMMA_BRAIN_CELL_RESUME_UNCLAIMED=true: frees the step and prunes the orphan!
        InternalCellDirectiveResponse atWait;
        InternalAwaitHuman planWait;
        await using (var serverOn = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true))
        {
            await serverOn.WaitReadyAsync();
            using var clientOn = new SignedBridgeHttpClient(serverOn);
            atWait = await MustOk(clientOn.NextStepAsync(NextReq(runId, atPlan, "plan", DocReceipt())));
            planWait = ExpectAwaitHuman(atWait, "plan");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atPlan.ElsaInstanceId))
                .Should().Equal(atWait.BookmarkToken);
        }

        // Now repeat the same refusal proof on a human question wait!
        await PostgresKillHarness.SimulateUnclaimedMissingBookmarkAsync(
            db.ConnectionString, atWait.ElsaInstanceId, atWait.BookmarkToken, "orphan-rk-wait");

        await using (var serverOff2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await serverOff2.WaitReadyAsync();
            using var clientOff2 = new SignedBridgeHttpClient(serverOff2);
            var refusedWait = await clientOff2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve"));
            (refusedWait.StatusCode, refusedWait.ErrorCode).Should().Be((409, "bookmark_claimed"));
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atWait.ElsaInstanceId))
                .Should().Contain("orphan-rk-wait", "switch OFF must leave unclaimed stuck human wait untouched");
        }

        await using var serverOn2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: true);
        await serverOn2.WaitReadyAsync();
        using var clientOn2 = new SignedBridgeHttpClient(serverOn2);

        var spawned = await MustOk(clientOn2.RespondAsync(RespondReq(runId, atWait, planWait.WaitId, "approve")));
        var childResults = await CompleteSubtasksAsync(clientOn2, runId, spawned);
        var atVerify = await MustOk(clientOn2.NextStepAsync(NextReq(runId, spawned, "implement", DocReceipt(), childResults)));
        await FinishFromVerifyAsync(clientOn2, runId, atVerify);
        await AssertFinishedCleanlyAsync(clientOn2, db.ConnectionString, runId, atPlan.ElsaInstanceId, expectedChildren: 2, expectedHumanResumes: 2);
    }
}
