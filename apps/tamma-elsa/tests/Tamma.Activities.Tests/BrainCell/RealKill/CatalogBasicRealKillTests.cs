using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for a plain catalog flow
/// (<c>kill-catalog-basic</c>: <c>first</c> -&gt; <c>ask</c> gate -&gt; <c>last</c> -&gt; complete).
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// this plain catalog flow has no <c>sub_flow</c> stages; those are covered by
/// <see cref="CatalogFanOutRealKillTests"/> and <see cref="CatalogNestedSubFlowRealKillTests"/>).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillCatalogBasic")]
public class CatalogBasicRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller CatalogCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-cat-basic",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "catbasic",
        Caller = CatalogCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = CatalogCaller,
            WorkflowId = PostgresKillHarness.CatalogBasicFlowId,
            Issue = new IssueContext { Title = "Real kill catalog basic", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3 },
        })),
        PrepareTransitionToQuestionAsync = (_, _, atFirst) =>
        {
            ExpectExecute(atFirst, "first");
            return Task.FromResult((atFirst, "first", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }));
        },
        QuestionStageId = "ask",
        AcceptedChoice = "approve",
        ConflictingChoice = "decline",
        AcceptedBy = AnsweredBy.User,
        FinishAfterQuestionAsync = async (client, runId, atLast) =>
        {
            ExpectExecute(atLast, "last");
            var done = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atLast, "last",
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })));
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        },
        ExpectedStagesInOrder = new[] { "first", "ask", "last" },
        ExpectedHumanResumes = 1,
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

    [Test] public Task BeforeStepSave() => RunBeforeStepSaveAsync(_harness, Spec);
    [Test] public Task DuringStepSave() => RunDuringStepSaveAsync(_harness, Spec);
    [Test] public Task AfterSaveBeforeReply() => RunAfterSaveBeforeReplyAsync(_harness, Spec);
    [Test] public Task WhileWaitingForQuestion() => RunWhileWaitingForQuestionAsync(_harness, Spec);
    [Test] public Task JustAfterAnswerAccepted() => RunJustAfterAnswerAcceptedAsync(_harness, Spec);
    [Test] public Task DuringDeploy() => RunDuringDeployAsync(_harness, Spec);
    [Test] public Task DatabaseRestart() => RunDatabaseRestartAsync(_harness, Spec);

    [Test]
    public async Task DatabaseRestartWhileAnswerIsTaken()
    {
        // Case 1: PostgreSQL restarts at BEFORE UPDATE on tamma_brain_run_claims before the claim commits.
        await VerifyDatabaseRestartBeforeClaimCommitAsync();

        // Case 2a: PostgreSQL restarts at BEFORE DELETE on Elsa.Bookmarks after the claim committed
        // and before WorkflowInstances is saved — recovered by sending the same answer again.
        await VerifyDatabaseRestartAfterClaimBeforeSaveAsync(recoverViaSweep: false);

        // Case 2b: Same interruption point — recovered automatically by the background sweep without
        // resending the answer.
        await VerifyDatabaseRestartAfterClaimBeforeSaveAsync(recoverViaSweep: true);
    }

    private static InternalCellStartRequest StartTimedGateRequest(string runId, string thread) => new()
    {
        RunId = runId,
        Caller = CatalogCaller,
        WorkflowId = PostgresKillHarness.CatalogTimedGateFlowId,
        Issue = new IssueContext { Title = "Real kill answer restart", Summary = string.Empty, Labels = new(), Language = "csharp" },
        ProtocolVersion = "v3",
        RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        Capabilities = new() { BrainCellCapabilities.FullV3 },
    };

    private static StepReceipt WorkReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
    };

    private static async Task AssertInterruptedWith503OrBrokenConnectionAsync(
        Task<BridgeHttpResponse<InternalCellDirectiveResponse>> inflight)
    {
        var interrupted = await ExpectInterruptedAsync(inflight, allowOk: false);
        if (interrupted is not null)
        {
            interrupted.StatusCode.Should().Be(
                503,
                $"database restart while taking an answer must return 503 or break the connection, not {interrupted.SafeSummary}");
        }
    }

    private async Task VerifyDatabaseRestartBeforeClaimCommitAsync()
    {
        await using var db = await _harness.CreateTestDbAsync("cb_ans_pre");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-catbasic-ans-before-claim";

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        var originalPid = server.Pid;
        using var client = new SignedBridgeHttpClient(server);

        var atFirst = await MustOk(client.StartAsync(StartTimedGateRequest(runId, "t-cb-ans-pre")));
        ExpectExecute(atFirst, "first");
        var atAsk = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atFirst, "first", WorkReceipt())));
        var wait = ExpectAwaitHuman(atAsk, "ask");

        await using var trap = await PostgresKillHarness.InstallBeforeClaimInputUpdateTrapAsync(
            db.ConnectionString, atAsk.ElsaInstanceId);

        var inflight = client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User));
        await trap.WaitUntilBlockedAsync(server);

        await PostgresKillHarness.RestartPostgresAsync(db.ConnectionString);
        await trap.ReleaseAndDropAsync();

        await AssertInterruptedWith503OrBrokenConnectionAsync(inflight);
        server.HasExited.Should().BeFalse("cell must stay alive across PostgreSQL restart");
        server.Pid.Should().Be(originalPid);

        // Claim never committed and run was never faulted.
        var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        snap.Should().NotBeNull();
        snap!.Status.Should().Be("Running");
        snap.SubStatus.Should().Be("Suspended", "database restart before claim commit must never fault the run");
        snap.Directive.Should().NotBeNull();
        snap.Directive!.StageId.Should().Be("ask");
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        hasInput.Should().BeFalse("uncommitted claim must roll back across PostgreSQL restart");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAsk.ElsaInstanceId))
            .Should().Contain(atAsk.BookmarkToken, "uncommitted bookmark delete must roll back");

        // Sending the same answer again moves the run on exactly once.
        var atLast = await MustOk(client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User)));
        ExpectExecute(atLast, "last");
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAsk.ElsaInstanceId))
            .Should().NotContain(atAsk.BookmarkToken);

        var dup = await client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var done = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atLast, "last", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(
            client, db.ConnectionString, CatalogCaller, runId, atAsk.ElsaInstanceId,
            new[] { "first", "ask", "last" }, expectedHumanResumes: 1, expectedChildren: 0,
            expectedResume: (wait.WaitId, "approve", AnsweredBy.User),
            expectedAllInstancesInDb: new[] { atAsk.ElsaInstanceId });
    }

    private async Task VerifyDatabaseRestartAfterClaimBeforeSaveAsync(bool recoverViaSweep)
    {
        await using var db = await _harness.CreateTestDbAsync(recoverViaSweep ? "cb_ans_swp" : "cb_ans_rep");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = recoverViaSweep ? "rk-catbasic-ans-after-claim-sweep" : "rk-catbasic-ans-after-claim-replay";

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        var originalPid = server.Pid;
        using var client = new SignedBridgeHttpClient(server);

        var atFirst = await MustOk(client.StartAsync(StartTimedGateRequest(runId, recoverViaSweep ? "t-cb-ans-swp" : "t-cb-ans-rep")));
        ExpectExecute(atFirst, "first");
        var atAsk = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atFirst, "first", WorkReceipt())));
        var wait = ExpectAwaitHuman(atAsk, "ask");

        var delayBookmarkId = await PostgresKillHarness.GetDelayBookmarkIdAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        delayBookmarkId.Should().NotBeNullOrWhiteSpace("timed gate must persist an Elsa.Delay bookmark row");
        delayBookmarkId.Should().NotBe(atAsk.BookmarkToken);

        // Trap the post-claim Elsa.Delay bookmark delete (strictly after TryClaimBookmarkAsync committed
        // and strictly before WorkflowInstances is updated).
        await using var trap = await PostgresKillHarness.InstallBeforeBookmarkDeleteTrapAsync(
            db.ConnectionString, atAsk.ElsaInstanceId, delayBookmarkId!);

        var inflight = client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User));
        await trap.WaitUntilBlockedAsync(server);

        var (_, claimedBeforeRestart, hasInputBeforeRestart) =
            await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        claimedBeforeRestart.Should().Be(atAsk.BookmarkToken, "claim must already be committed when Elsa deletes the delay bookmark");
        hasInputBeforeRestart.Should().BeTrue("accepted answer must already be durable when Elsa deletes the delay bookmark");

        await PostgresKillHarness.RestartPostgresAsync(db.ConnectionString);
        await trap.ReleaseAndDropAsync();

        await AssertInterruptedWith503OrBrokenConnectionAsync(inflight);
        server.HasExited.Should().BeFalse("cell must stay alive across PostgreSQL restart");
        server.Pid.Should().Be(originalPid);

        // Run must NOT be faulted; its committed claim is still pending ahead of WorkflowInstances save.
        var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        snap.Should().NotBeNull();
        snap!.Status.Should().Be("Running");
        snap.SubStatus.Should().Be("Suspended", "database restart after claim commit must never fault the run");
        snap.Directive.Should().NotBeNull();
        snap.Directive!.StageId.Should().Be("ask");
        var (_, claimedAfterRestart, hasInputAfterRestart) =
            await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        claimedAfterRestart.Should().Be(atAsk.BookmarkToken);
        hasInputAfterRestart.Should().BeTrue("committed claim must survive PostgreSQL restart");

        InternalCellDirectiveResponse atLast;
        if (recoverViaSweep)
        {
            // Do NOT resend the answer or call /continue: let BrainCellOverdueTimerService on the same live
            // cell pick up the committed claim automatically and advance the run from `ask` to `last`.
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(75);
            var settledBySweep = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                var (_, _, stillPending) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atAsk.ElsaInstanceId);
                var current = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, atAsk.ElsaInstanceId);
                if (!stillPending
                    && current is { Status: "Running", SubStatus: "Suspended" }
                    && current.Directive is { Kind: DesktopDirectiveKinds.Execute, StageId: "last" })
                {
                    settledBySweep = true;
                    break;
                }
                await Task.Delay(200);
            }

            settledBySweep.Should().BeTrue("background sweep must settle the committed answer without resending it");
            server.HasExited.Should().BeFalse();
            server.Pid.Should().Be(originalPid);

            atLast = await MustOk(client.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId,
                Caller = CatalogCaller,
                ElsaInstanceId = atAsk.ElsaInstanceId,
            }));
        }
        else
        {
            // Sending the same answer again settles the committed claim and moves the run on once.
            atLast = await MustOk(client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User)));
        }

        ExpectExecute(atLast, "last");
        var remainingBms = await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atAsk.ElsaInstanceId);
        remainingBms.Should().NotContain(atAsk.BookmarkToken);
        remainingBms.Should().NotContain(delayBookmarkId!);

        var dup = await client.RespondAsync(RespondReq(CatalogCaller, runId, atAsk, wait.WaitId, "approve", AnsweredBy.User));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "not_awaiting_human"));

        var done = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atLast, "last", WorkReceipt())));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(
            client, db.ConnectionString, CatalogCaller, runId, atAsk.ElsaInstanceId,
            new[] { "first", "ask", "last" }, expectedHumanResumes: 1, expectedChildren: 0,
            expectedResume: (wait.WaitId, "approve", AnsweredBy.User),
            expectedAllInstancesInDb: new[] { atAsk.ElsaInstanceId });
    }
}
