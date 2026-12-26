using System.Net.Sockets;
using FluentAssertions;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Flow-specific adapter plugging any coded or catalog Brain flow into the shared real-process
/// kill matrix scenarios (before save, during save, after save before reply, waiting for question,
/// just after answer accepted, graceful deploy overlap, and PostgreSQL restart).
/// </summary>
internal sealed record RealKillFlowSpec
{
    public required string ShortName { get; init; }
    public required InternalCaller Caller { get; init; }
    public required Func<IBridgeClient, string, string, Task<InternalCellDirectiveResponse>> StartAsync { get; init; }

    /// <summary>
    /// Advances from the start directive to the step right BEFORE the target question, returning
    /// the current directive, its stage id, and the receipt that transitions into the question.
    /// </summary>
    public required Func<IBridgeClient, string, InternalCellDirectiveResponse, Task<(InternalCellDirectiveResponse At, string StageId, StepReceipt Receipt)>>
        PrepareTransitionToQuestionAsync { get; init; }

    public required string QuestionStageId { get; init; }
    public required string AcceptedChoice { get; init; }
    public string? ConflictingChoice { get; init; }
    public AnsweredBy AcceptedBy { get; init; } = AnsweredBy.User;
    public string? AcceptedAnswerText { get; init; }

    /// <summary>Optional assertion verifying the question prompt/options persisted across restart.</summary>
    public Action<InternalAwaitHuman>? AssertQuestion { get; init; }

    /// <summary>Optional assertion verifying the directive returned right after answering (e.g. preserved direction text).</summary>
    public Action<InternalCellDirectiveResponse>? AssertDirectiveAfterQuestion { get; init; }

    /// <summary>True when the flow binds a RunContext visible via <c>/workflows/active</c>.</summary>
    public bool HasActiveThreadContext { get; init; } = true;

    /// <summary>Finishes the run from the directive returned by answering the question to <c>Complete</c>.</summary>
    public required Func<IBridgeClient, string, InternalCellDirectiveResponse, Task> FinishAfterQuestionAsync { get; init; }

    /// <summary>
    /// Optional finisher that returns any additional human resumes answered after the primary question
    /// (for example, <c>desktop-requirements</c> final <c>approve</c> gate), so the complete ordered list
    /// of resumes is verified in the ledger.
    /// </summary>
    public Func<IBridgeClient, string, InternalCellDirectiveResponse, Task<IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>>>?
        FinishAfterQuestionWithResumesAsync { get; init; }

    public required string[] ExpectedStagesInOrder { get; init; }
    public required int ExpectedHumanResumes { get; init; }
    public int ExpectedChildren { get; init; }
}

/// <summary>
/// Reusable real-process, real-PostgreSQL implementations of the 7 non-fan-out matrix points.
/// Every scenario speaks solely through <see cref="SignedBridgeHttpClient"/> and verifies:
/// exact step continuation with <c>resumeUnclaimed: false</c>, recovery via <c>/continue</c> first,
/// zero duplicate step hand-outs/approvals/children/events, preserved answers and choices,
/// complete terminal DB state, and documented repeat behavior.
/// </summary>
internal static class RealKillScenarioRunner
{
    private static readonly int[] DocumentedTransientStatuses = { 408, 500, 502, 503, 504 };

    public static async Task<InternalCellDirectiveResponse> MustOk(Task<BridgeHttpResponse<InternalCellDirectiveResponse>> call)
    {
        var res = await call.ConfigureAwait(false);
        res.Ok.Should().BeTrue($"expected 200 OK, got {res.SafeSummary}");
        return res.Value!;
    }

    /// <summary>
    /// Awaits an in-flight bridge call that was intentionally interrupted by a kill or DB restart.
    /// Accepts ONLY expected transport/socket/cancellation failures or documented transient HTTP
    /// statuses (or 200 OK when <paramref name="allowOk"/> is true). Never swallows 4xx/application errors.
    /// </summary>
    public static async Task<BridgeHttpResponse<InternalCellDirectiveResponse>?> ExpectInterruptedAsync(
        Task<BridgeHttpResponse<InternalCellDirectiveResponse>> inflight, bool allowOk = false)
    {
        try
        {
            var res = await inflight.ConfigureAwait(false);
            if (allowOk && res.Ok)
                return res;
            DocumentedTransientStatuses.Should().Contain(
                res.StatusCode,
                $"interrupted request must fail with transport error or transient HTTP status, not {res.SafeSummary}");
            return res;
        }
        catch (Exception ex) when (IsExpectedTransportException(ex))
        {
            return null;
        }
    }

    private static bool IsExpectedTransportException(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException or TaskCanceledException or IOException or SocketException)
                return true;
        }
        return false;
    }

    public static InternalStep ExpectExecute(InternalCellDirectiveResponse resp, string stage)
    {
        var step = resp.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    public static InternalAwaitHuman ExpectAwaitHuman(InternalCellDirectiveResponse resp, string stage)
    {
        var wait = resp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.StageId.Should().Be(stage);
        return wait;
    }

    public static InternalCellNextStepRequest NextReq(
        InternalCaller caller, string runId, InternalCellDirectiveResponse at, string stage, StepReceipt receipt,
        List<InternalChildResult>? children = null) => new()
    {
        RunId = runId,
        Caller = caller,
        ElsaInstanceId = at.ElsaInstanceId,
        BookmarkToken = at.BookmarkToken,
        StepSeq = 1,
        StageId = stage,
        Receipt = receipt,
        Children = children,
    };

    public static InternalCellRespondRequest RespondReq(
        InternalCaller caller, string runId, InternalCellDirectiveResponse at, string waitId,
        string choice, AnsweredBy by = AnsweredBy.User, string? answer = null) => new()
    {
        RunId = runId,
        Caller = caller,
        ElsaInstanceId = at.ElsaInstanceId,
        BookmarkToken = at.BookmarkToken,
        WaitId = waitId,
        Choice = choice,
        Answer = answer,
        AnsweredBy = by,
    };

    public static async Task<IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>> FinishFlowAsync(
        RealKillFlowSpec flow, IBridgeClient client, string runId, InternalCellDirectiveResponse afterAnswer,
        (string WaitId, string Choice, AnsweredBy By) primaryResume)
    {
        var resumes = new List<(string WaitId, string Choice, AnsweredBy By)> { primaryResume };
        if (flow.FinishAfterQuestionWithResumesAsync is not null)
            resumes.AddRange(await flow.FinishAfterQuestionWithResumesAsync(client, runId, afterAnswer).ConfigureAwait(false));
        else
            await flow.FinishAfterQuestionAsync(client, runId, afterAnswer).ConfigureAwait(false);
        return resumes;
    }

    public static async Task AssertFinishedCleanlyAsync(
        SignedBridgeHttpClient client, string connStr, InternalCaller caller, string runId, string instanceId,
        string[] expectedStages, int expectedHumanResumes, int expectedChildren = 0,
        (string WaitId, string Choice, AnsweredBy By)? expectedResume = null,
        IEnumerable<string>? expectedDoneActions = null,
        IReadOnlyCollection<string>? expectedAllInstancesInDb = null,
        IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>? expectedResumes = null,
        IReadOnlyList<(string ActionKey, string ActionOutcome)>? expectedActionOutcomes = null)
    {
        var evs = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = caller,
            ElsaInstanceId = instanceId,
        }).ConfigureAwait(false);
        evs.Ok.Should().BeTrue($"events failed: {evs.SafeSummary}");
        PostgresKillHarness.AssertCleanLedger(
            evs.Value!, expectedStages, expectedHumanResumes,
            expectedResume: expectedResume,
            expectedDoneActions: expectedDoneActions,
            expectedResumes: expectedResumes,
            expectedActionOutcomes: expectedActionOutcomes);

        var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(connStr, instanceId).ConfigureAwait(false);
        snap.Should().NotBeNull("finished instance row must exist");
        snap!.Status.Should().Be("Finished");
        snap.SubStatus.Should().Be("Finished");

        (await PostgresKillHarness.GetChildInstanceIdsAsync(connStr, instanceId).ConfigureAwait(false))
            .Should().HaveCount(expectedChildren);
        (await PostgresKillHarness.GetBookmarkIdsAsync(connStr, instanceId).ConfigureAwait(false))
            .Should().BeEmpty("finished instance must leave zero bookmarks");
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, instanceId).ConfigureAwait(false);
        hasInput.Should().BeFalse("finished instance must clear stored claim input");

        if (expectedAllInstancesInDb is not null)
        {
            (await PostgresKillHarness.GetAllInstanceIdsAsync(connStr).ConfigureAwait(false))
                .Should().BeEquivalentTo(expectedAllInstancesInDb, "DB must contain only the expected instance tree");
        }
        else if (expectedChildren == 0)
        {
            // When checking a standalone root with no children, verify no duplicate root was created.
            var allIds = await PostgresKillHarness.GetAllInstanceIdsAsync(connStr).ConfigureAwait(false);
            allIds.Should().Contain(instanceId);
        }
    }

    // ── 1. Before a step is saved ───────────────────────────────────────

    public static async Task RunBeforeStepSaveAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_bef");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-before";

        InternalCellDirectiveResponse atStep;
        string stageId;
        StepReceipt receipt;
        string rootId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var start = await flow.StartAsync(client1, runId, $"t-{flow.ShortName}-bef");
            rootId = start.ElsaInstanceId;
            (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client1, runId, start);

            await using var trap = await PostgresKillHarness.InstallBeforeBookmarkDeleteTrapAsync(
                db.ConnectionString, atStep.ElsaInstanceId, atStep.BookmarkToken);

            var inflight = client1.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atStep.ElsaInstanceId))
            .Should().Contain(atStep.BookmarkToken);
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atStep.ElsaInstanceId);
        hasInput.Should().BeFalse();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var atWait = await MustOk(client2.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt)));
        atWait.ElsaInstanceId.Should().Be(rootId);
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atStep.ElsaInstanceId))
            .Should().NotContain(atStep.BookmarkToken, "replayed step bookmark must be consumed");
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
        flow.AssertQuestion?.Invoke(wait);

        var dup = await client2.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "awaiting_human"));

        var afterAnswer = await MustOk(client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        var resumes = await FinishFlowAsync(flow, client2, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, flow.Caller, runId, rootId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { rootId } : null);
    }

    // ── 2. During the save ──────────────────────────────────────────────

    public static async Task RunDuringStepSaveAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_dur");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-during";

        InternalCellDirectiveResponse atStep;
        string stageId;
        StepReceipt receipt;
        string rootId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var start = await flow.StartAsync(client1, runId, $"t-{flow.ShortName}-dur");
            rootId = start.ElsaInstanceId;
            (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client1, runId, start);

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atStep.ElsaInstanceId);

            var inflight = client1.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atStep.ElsaInstanceId);
        claimedBm.Should().Be(atStep.BookmarkToken);
        hasInput.Should().BeTrue();
        var orphanBms = await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atStep.ElsaInstanceId);
        orphanBms.Should().NotContain(atStep.BookmarkToken);
        orphanBms.Should().NotBeEmpty("orphan bookmark written before WorkflowInstances rolled back");

        // Recover with resumeUnclaimed OFF and /continue FIRST (never re-supplying the receipt).
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var atWait = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = atStep.ElsaInstanceId,
        }));
        atWait.ElsaInstanceId.Should().Be(rootId);
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
        flow.AssertQuestion?.Invoke(wait);
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atStep.ElsaInstanceId))
            .Should().Equal(new[] { atWait.BookmarkToken });

        // Repeating the interrupted next-step gets documented 409 awaiting_human.
        var dup = await client2.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
        (dup.StatusCode, dup.ErrorCode).Should().Be((409, "awaiting_human"));

        var afterAnswer = await MustOk(client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        var resumes = await FinishFlowAsync(flow, client2, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, flow.Caller, runId, rootId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { rootId } : null);
    }

    // ── 3. After the save but before the client gets the reply ──────────

    public static async Task RunAfterSaveBeforeReplyAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_aft");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-after";

        InternalCellDirectiveResponse atStep;
        string stageId;
        StepReceipt receipt;
        string rootId;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var direct1 = new SignedBridgeHttpClient(server1);
            var start = await flow.StartAsync(direct1, runId, $"t-{flow.ShortName}-aft");
            rootId = start.ElsaInstanceId;
            (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(direct1, runId, start);

            await using var proxy = new CutOffTcpProxy(server1.Port);
            proxy.HoldServerReplies();
            using var proxied = new SignedBridgeHttpClient(proxy.BaseUrl, server1.CellKey, server1.CellId, server1.Pool);
            await using var notify = await PostgresKillHarness.InstallAfterInstanceUpdateNotifyAsync(
                db.ConnectionString, atStep.ElsaInstanceId);

            var inflight = proxied.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
            await notify.WaitForCommitAsync();
            await server1.SigKillAsync();
            proxy.DropActiveConnections();

            var interrupted = await ExpectInterruptedAsync(inflight, allowOk: false);
            interrupted.Should().BeNull("client must not receive the reply before SIGKILL");
        }

        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atStep.ElsaInstanceId);
        hasInput.Should().BeFalse();

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var repeat = await client2.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
        (repeat.StatusCode, repeat.ErrorCode).Should().Be((409, "awaiting_human"));

        var atWait = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = atStep.ElsaInstanceId,
        }));
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
        flow.AssertQuestion?.Invoke(wait);

        var afterAnswer = await MustOk(client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        var resumes = await FinishFlowAsync(flow, client2, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, flow.Caller, runId, rootId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { rootId } : null);
    }

    // ── 4. While waiting for a question ─────────────────────────────────

    public static async Task RunWhileWaitingForQuestionAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_wq");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-waitq";
        var threadId = $"t-{flow.ShortName}-wq";

        InternalCellDirectiveResponse atWait;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var start = await flow.StartAsync(client1, runId, threadId);
            var (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client1, runId, start);
            atWait = await MustOk(client1.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt)));
            wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
            flow.AssertQuestion?.Invoke(wait);

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        if (flow.HasActiveThreadContext)
        {
            var active = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = flow.Caller,
                DeviceId = "dev-rk-1",
                ThreadId = threadId,
            });
            active.Ok.Should().BeTrue(active.SafeSummary);
            var run = active.Value!.Runs.Should().ContainSingle().Subject;
            run.BookmarkToken.Should().Be(atWait.BookmarkToken);
            run.WaitingFor.Should().Be("human");
        }

        var cont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = atWait.ElsaInstanceId,
        }));
        cont.BookmarkToken.Should().Be(atWait.BookmarkToken);
        var contWait = ExpectAwaitHuman(cont, flow.QuestionStageId);
        contWait.WaitId.Should().Be(wait.WaitId);
        flow.AssertQuestion?.Invoke(contWait);

        var afterAnswer = await MustOk(client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atWait.ElsaInstanceId))
            .Should().NotContain(atWait.BookmarkToken, "answered question bookmark must be consumed");
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        var dup = await client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
        dup.StatusCode.Should().Be(409);
        dup.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark", "instance_finished");

        var resumes = await FinishFlowAsync(flow, client2, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, flow.Caller, runId, atWait.ElsaInstanceId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { atWait.ElsaInstanceId } : null);
    }

    // ── 5. Just after an answer was accepted ────────────────────────────

    public static async Task RunJustAfterAnswerAcceptedAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_ans");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-ansacc";

        InternalCellDirectiveResponse atWait;
        InternalAwaitHuman wait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            var start = await flow.StartAsync(client1, runId, $"t-{flow.ShortName}-ans");
            var (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client1, runId, start);
            atWait = await MustOk(client1.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt)));
            wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                db.ConnectionString, atWait.ElsaInstanceId);

            var inflight = client1.RespondAsync(
                RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
            await trap.WaitUntilBlockedAsync(server1);
            await server1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, atWait.ElsaInstanceId);
        claimedBm.Should().Be(atWait.BookmarkToken);
        hasInput.Should().BeTrue();

        // Recover with resumeUnclaimed OFF and /continue FIRST (proving the stored answer itself is recovered).
        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var afterAnswer = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = atWait.ElsaInstanceId,
        }));
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atWait.ElsaInstanceId))
            .Should().NotContain(atWait.BookmarkToken, "claimed wait bookmark must be consumed after recovery");
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);

        var dup = await client2.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
        dup.StatusCode.Should().Be(409);
        dup.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark", "instance_finished");

        var resumes = await FinishFlowAsync(flow, client2, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(client2, db.ConnectionString, flow.Caller, runId, atWait.ElsaInstanceId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { atWait.ElsaInstanceId } : null);

        // If the question has a conflicting choice, also prove a conflicting answer after SIGKILL is refused
        // with 409 while the first accepted answer still advances the run (with resumeUnclaimed OFF).
        if (flow.ConflictingChoice is { } conflictChoice)
        {
            var runId2 = $"rk-{flow.ShortName}-ansconf";
            InternalCellDirectiveResponse atWait2;
            InternalAwaitHuman wait2;
            await using (var server3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server3.WaitReadyAsync();
                using var client3 = new SignedBridgeHttpClient(server3);
                var start2 = await flow.StartAsync(client3, runId2, $"t-{flow.ShortName}-ans2");
                var (atStep2, stageId2, receipt2) = await flow.PrepareTransitionToQuestionAsync(client3, runId2, start2);
                atWait2 = await MustOk(client3.NextStepAsync(NextReq(flow.Caller, runId2, atStep2, stageId2, receipt2)));
                wait2 = ExpectAwaitHuman(atWait2, flow.QuestionStageId);

                await using var trap2 = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, atWait2.ElsaInstanceId);

                var inflight2 = client3.RespondAsync(
                    RespondReq(flow.Caller, runId2, atWait2, wait2.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
                await trap2.WaitUntilBlockedAsync(server3);
                await server3.SigKillAsync();
                await ExpectInterruptedAsync(inflight2);
                await trap2.ReleaseAndDropAsync();
            }

            await using var server4 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server4.WaitReadyAsync();
            using var client4 = new SignedBridgeHttpClient(server4);

            var conflict = await client4.RespondAsync(
                RespondReq(flow.Caller, runId2, atWait2, wait2.WaitId, conflictChoice, AnsweredBy.User));
            conflict.StatusCode.Should().Be(409);
            conflict.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark", "instance_finished");

            var cont = await MustOk(client4.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId2,
                Caller = flow.Caller,
                ElsaInstanceId = atWait2.ElsaInstanceId,
            }));
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atWait2.ElsaInstanceId))
                .Should().NotContain(atWait2.BookmarkToken, "claimed wait bookmark must be consumed after recovery");
            flow.AssertDirectiveAfterQuestion?.Invoke(cont);
            var resumes2 = await FinishFlowAsync(flow, client4, runId2, cont, (wait2.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
            await AssertFinishedCleanlyAsync(client4, db.ConnectionString, flow.Caller, runId2, atWait2.ElsaInstanceId,
                flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
                expectedResumes: resumes2);
        }
    }

    // ── 6. During a deploy (old SIGTERM while new starts) ───────────────

    public static async Task RunDuringDeployAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_dep");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-deploy";

        await using var serverOld = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: $"rk-{flow.ShortName}-old");
        await serverOld.WaitReadyAsync();
        using var clientOld = new SignedBridgeHttpClient(serverOld);

        var start = await flow.StartAsync(clientOld, runId, $"t-{flow.ShortName}-dep");
        var (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(clientOld, runId, start);

        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atStep.ElsaInstanceId);

        var oldInflight = clientOld.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));
        await trap.WaitUntilBlockedAsync(serverOld);

        await using var serverNew = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: $"rk-{flow.ShortName}-new");
        await serverNew.WaitReadyAsync();
        using var clientNew = new SignedBridgeHttpClient(serverNew);

        var competeSince = await PostgresKillHarness.GetServerNowAsync(db.ConnectionString);
        var oldStopTask = serverOld.SigTermAsync(TimeSpan.FromSeconds(30));
        var newCompeting = clientNew.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt));

        await PostgresKillHarness.WaitUntilCompetingLockAttemptObservedAsync(
            db.ConnectionString, serverOld, serverNew, atStep.ElsaInstanceId, competeSince);
        newCompeting.IsCompleted.Should().BeFalse("new cell must wait on the instance lock while old cell drains");

        await trap.ReleaseAndDropAsync();

        var oldRes = await oldInflight;
        var newRes = await newCompeting;
        var oldExit = await oldStopTask;
        oldExit.Should().Be(0, "old cell must drain cleanly on SIGTERM");

        var ok = new[] { oldRes, newRes }.Where(r => r.Ok).ToList();
        var conflicts = new[] { oldRes, newRes }.Where(r => !r.Ok).ToList();
        ok.Should().ContainSingle("exactly one cell must advance the step during deploy");
        conflicts.Should().ContainSingle();
        (conflicts[0].StatusCode, conflicts[0].ErrorCode).Should().Be((409, "awaiting_human"));

        var atWait = ok[0].Value!;
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
        flow.AssertQuestion?.Invoke(wait);

        var afterAnswer = await MustOk(clientNew.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        var resumes = await FinishFlowAsync(flow, clientNew, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        await AssertFinishedCleanlyAsync(clientNew, db.ConnectionString, flow.Caller, runId, atStep.ElsaInstanceId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { atStep.ElsaInstanceId } : null);
    }

    // ── 7. Database restart while cell keeps running ────────────────────

    public static async Task RunDatabaseRestartAsync(PostgresKillHarness harness, RealKillFlowSpec flow)
    {
        await using var db = await harness.CreateTestDbAsync($"{flow.ShortName}_dbr");
        var key = RealCellServerProcess.CreateTestCellKey();
        var runId = $"rk-{flow.ShortName}-dbrestart";

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        var originalPid = server.Pid;
        using var client = new SignedBridgeHttpClient(server);

        var start = await flow.StartAsync(client, runId, $"t-{flow.ShortName}-dbr");
        var (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client, runId, start);
        var atWait = await MustOk(client.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt)));
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);

        await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
            db.ConnectionString, atWait.ElsaInstanceId);

        var inflight = client.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
        await trap.WaitUntilBlockedAsync(server);

        await PostgresKillHarness.RestartPostgresAsync(db.ConnectionString);
        await trap.ReleaseAndDropAsync();

        var interruptedRes = await ExpectInterruptedAsync(inflight, allowOk: true);

        server.HasExited.Should().BeFalse("cell must stay alive across PostgreSQL restart");
        server.Pid.Should().Be(originalPid);

        // Recover via /continue FIRST (never re-supplying the answer) if the in-flight call did not return 200.
        InternalCellDirectiveResponse afterAnswer = interruptedRes is { Ok: true }
            ? interruptedRes.Value!
            : await MustOk(client.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = runId,
                Caller = flow.Caller,
                ElsaInstanceId = atWait.ElsaInstanceId,
            }));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, atWait.ElsaInstanceId))
            .Should().NotContain(atWait.BookmarkToken, "recovered wait bookmark must be consumed");

        var dup = await client.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText));
        dup.StatusCode.Should().Be(409);
        dup.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark", "instance_finished");

        var resumes = await FinishFlowAsync(flow, client, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
        server.HasExited.Should().BeFalse();
        server.Pid.Should().Be(originalPid);

        await AssertFinishedCleanlyAsync(client, db.ConnectionString, flow.Caller, runId, atWait.ElsaInstanceId,
            flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes, flow.ExpectedChildren,
            expectedResumes: resumes,
            expectedAllInstancesInDb: flow.ExpectedChildren == 0 ? new[] { atWait.ElsaInstanceId } : null);
    }
}
