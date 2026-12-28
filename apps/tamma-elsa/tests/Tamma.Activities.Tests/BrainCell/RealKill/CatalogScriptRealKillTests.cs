using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Exercise three nested sample flows through the signed bridge client with PostgreSQL checks.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillNestedScripts")]
public class CatalogScriptRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller ScriptCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-scripts",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal sealed class StepTracker
    {
        private readonly HashSet<(string InstanceId, string StageId, string BookmarkToken)> _seenTokens = new();
        private readonly Dictionary<(string FlowId, string StageId), int> _counts = new();

        public void RecordStep(string flowId, string instanceId, string stageId, string bookmarkToken)
        {
            if (_seenTokens.Add((instanceId, stageId, bookmarkToken)))
            {
                var key = (flowId, stageId);
                _counts[key] = _counts.GetValueOrDefault(key) + 1;
            }
        }

        public InternalStep RecordExecute(string flowId, InternalCellDirectiveResponse resp, string expectedStage)
        {
            var step = ExpectExecute(resp, expectedStage);
            RecordStep(flowId, resp.ElsaInstanceId, expectedStage, resp.BookmarkToken);
            return step;
        }

        public void RecordSpawnChildren(InternalCellDirectiveResponse resp)
        {
            if (resp.Decision is InternalCellDecision.SpawnSubWorkflows spawn)
            {
                foreach (var child in spawn.Body.Children)
                    RecordStep(child.WorkflowId, child.ElsaInstanceId, child.Step.StageId, child.BookmarkToken);
            }
        }

        public int Count(string flowId, string stageId)
            => _counts.GetValueOrDefault((flowId, stageId));
    }

    private sealed record InstanceLogicalState(
        string Id,
        string Status,
        string SubStatus,
        DateTimeOffset CreatedAt,
        DesktopStepDirective? Directive,
        List<string> Bookmarks,
        string? ClaimedBookmarkId,
        bool HasClaimedInput,
        bool? HistoryIncomplete,
        List<RunEventDto> Events);

    private sealed record TreeLogicalSnapshot(
        List<string> AllDbInstanceIds,
        List<InstanceLogicalState> Instances);

    private static async Task<TreeLogicalSnapshot> CaptureTreeLogicalSnapshotAsync(
        SignedBridgeHttpClient client, string connStr, string runId, IReadOnlyList<string> treeIds)
    {
        var allDbIds = await PostgresKillHarness.GetAllInstanceIdsAsync(connStr);
        var states = new List<InstanceLogicalState>(treeIds.Count);
        foreach (var id in treeIds)
        {
            var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(connStr, id);
            snap.Should().NotBeNull($"instance '{id}' must exist when capturing tree snapshot");
            var bookmarks = await PostgresKillHarness.GetBookmarkIdsAsync(connStr, id);
            var (_, claimedBookmarkId, hasClaimedInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, id);
            var evs = await client.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId,
                Caller = ScriptCaller,
                ElsaInstanceId = id,
            });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            states.Add(new InstanceLogicalState(
                id,
                snap!.Status,
                snap.SubStatus,
                snap.CreatedAt,
                snap.Directive,
                bookmarks,
                claimedBookmarkId,
                hasClaimedInput,
                evs.Value!.HistoryIncomplete,
                evs.Value.Events));
        }
        return new TreeLogicalSnapshot(allDbIds, states);
    }

    private sealed record ThreeLevelHandles(
        InternalCellDirectiveResponse MainWaitingPart,
        InternalCellDirectiveResponse PartWaitingTurn,
        InternalCellDirectiveResponse TurnCurrent);

    private static StepReceipt PassReceipt(BrainRole role = BrainRole.Developer) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = role,
    };

    private static StepReceipt ResultReceipt(string result, BrainRole role = BrainRole.Developer) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = role,
        Result = result,
    };

    private static StepReceipt FailedReceipt(BrainRole role = BrainRole.Developer) => new()
    {
        Status = ReceiptStatus.Failed,
        ExecutedRole = role,
    };

    private static InternalCellStartRequest StartMainReq(string runId, string threadId) => new()
    {
        RunId = runId,
        Caller = ScriptCaller,
        WorkflowId = PostgresKillHarness.SampleMainFlowId,
        Issue = new IssueContext
        {
            Title = "Nested flow script",
            Summary = string.Empty,
            Labels = new(),
            Language = "csharp",
        },
        ProtocolVersion = "v3",
        RunContext = new RunContext
        {
            DeviceId = "dev-rk-scripts-1",
            ThreadId = threadId,
            ProjectId = "proj-rk-scripts-1",
            Origin = RunOrigin.Chat,
        },
        Capabilities = new() { BrainCellCapabilities.FullV3 },
    };

    private static InternalCellDirectiveResponse AsChildEnvelope(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    internal static InternalChildSpawn ExpectSingleSpawn(
        InternalCellDirectiveResponse resp,
        string expectedStageId,
        string expectedWorkflowId,
        string expectedFirstStep,
        StepTracker tracker)
    {
        tracker.RecordSpawnChildren(resp);
        var body = resp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.StageId.Should().Be(expectedStageId);
        var child = body.Children.Should().ContainSingle().Subject;
        child.WorkflowId.Should().Be(expectedWorkflowId);
        child.Step.StageId.Should().Be(expectedFirstStep);
        var state = body.ChildStates.Should().ContainSingle().Subject;
        state.ChildRunId.Should().Be(child.ElsaInstanceId);
        state.State.Should().Be(ChildRunState.Running);
        return child;
    }

    internal static void ExpectWaitingForOpenChild(
        InternalCellDirectiveResponse resp,
        string expectedStageId,
        string expectedBookmarkToken,
        string expectedChildId,
        ChildRunState expectedState,
        StepTracker tracker,
        bool expectNoExecutableChildren = true)
    {
        tracker.RecordSpawnChildren(resp);
        resp.BookmarkToken.Should().Be(expectedBookmarkToken);
        var body = resp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.StageId.Should().Be(expectedStageId);
        if (expectNoExecutableChildren)
            body.Children.Should().BeEmpty("parent waiting on an already-claimed child must not hand out executable child steps");
        var state = body.ChildStates.Should().ContainSingle().Subject;
        state.ChildRunId.Should().Be(expectedChildId);
        state.State.Should().Be(expectedState);
    }

    internal static void ExpectWaitingForFinishedChild(
        InternalCellDirectiveResponse resp,
        string expectedStageId,
        string expectedBookmarkToken,
        string finishedChildId,
        StepTracker tracker)
    {
        tracker.RecordSpawnChildren(resp);
        resp.BookmarkToken.Should().Be(expectedBookmarkToken);
        var body = resp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.StageId.Should().Be(expectedStageId);
        body.Children.Should().BeEmpty("a finished child awaiting report must not be handed out as executable");
        (body.ChildStates ?? new List<ChildStateDto>())
            .Where(s => s.State != ChildRunState.Ended)
            .Should().BeEmpty($"no open child may appear in ChildStates while finished child '{finishedChildId}' awaits report");
    }

    internal static void AssertActiveTreeHasNoExecutableSteps(ActiveRunDto rootRun, StepTracker tracker)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        Walk(rootRun);

        void Walk(ActiveRunDto node)
        {
            visited.Add(node.ElsaInstanceId).Should().BeTrue(
                $"active tree must not contain duplicate instance id '{node.ElsaInstanceId}'");
            if (node.Decision is InternalCellDecision.Execute exec)
            {
                tracker.RecordStep(
                    string.IsNullOrEmpty(node.FlowId) ? node.WorkflowId : node.FlowId,
                    node.ElsaInstanceId,
                    exec.Step.StageId,
                    node.BookmarkToken);
                (node.Decision is InternalCellDecision.Execute).Should().BeFalse(
                    $"active node '{node.ElsaInstanceId}' must not expose an executable step while a question is open");
            }
            if (node.Decision is InternalCellDecision.SpawnSubWorkflows spawn)
            {
                foreach (var child in spawn.Body.Children)
                    tracker.RecordStep(child.WorkflowId, child.ElsaInstanceId, child.Step.StageId, child.BookmarkToken);
                spawn.Body.Children.Should().BeEmpty(
                    $"active node '{node.ElsaInstanceId}' must not expose executable child steps while a question is open");
            }
            node.WaitingFor.Should().NotBe("step",
                $"active node '{node.ElsaInstanceId}' must not be waiting on an executable step while a question is open");
            foreach (var child in node.Children ?? Enumerable.Empty<ActiveRunDto>())
                Walk(child);
        }
    }

    private static InternalAwaitHuman ExpectNoTimeoutAsk(
        InternalCellDirectiveResponse resp, string expectedStageId, string expectedReasonCode, params string[] expectedChoices)
    {
        var wait = ExpectAwaitHuman(resp, expectedStageId);
        wait.ReasonCode.Should().Be(expectedReasonCode);
        wait.ExpiresAtMs.Should().Be(0, "every wait in these flows has timeout: none");
        foreach (var choice in expectedChoices)
            wait.Options.Select(o => o.Id).Should().Contain(choice);
        return wait;
    }

    private static void AssertSameQuestion(InternalAwaitHuman actual, InternalAwaitHuman expected)
    {
        actual.WaitId.Should().Be(expected.WaitId);
        actual.StageId.Should().Be(expected.StageId);
        actual.Kind.Should().Be(expected.Kind);
        actual.ReasonCode.Should().Be(expected.ReasonCode);
        actual.Question.Should().Be(expected.Question);
        actual.ExpiresAtMs.Should().Be(expected.ExpiresAtMs);
        actual.Options.Should().BeEquivalentTo(expected.Options, opt => opt.WithStrictOrdering());
    }

    private static Task<InternalCellDirectiveResponse> ContinueAsync(
        SignedBridgeHttpClient client, string runId, string instanceId)
        => MustOk(client.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
            ElsaInstanceId = instanceId,
        }));

    private static Task<InternalCellDirectiveResponse> ReportChildAsync(
        SignedBridgeHttpClient client,
        string runId,
        InternalCellDirectiveResponse parentWaiting,
        string parentStageId,
        string childInstanceId,
        ChildOutcome outcome = ChildOutcome.Completed)
        => MustOk(client.NextStepAsync(NextReq(
            ScriptCaller,
            runId,
            parentWaiting,
            parentStageId,
            PassReceipt(BrainRole.Orchestrator),
            new() { new InternalChildResult { ElsaInstanceId = childInstanceId, Outcome = outcome } })));

    private static async Task<ThreeLevelHandles> DriveToTurnWorkAsync(
        SignedBridgeHttpClient client, string runId, string threadId, StepTracker tracker)
    {
        var atPrepare = await MustOk(client.StartAsync(StartMainReq(runId, threadId)));
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare, "prepare");

        var mainWaitingPart = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atPrepare, "prepare", PassReceipt())));
        var partSpawn = ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
        var atOpenPart = AsChildEnvelope(partSpawn, mainWaitingPart);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart, "open_part");

        var partWaitingTurn = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atOpenPart, "open_part", PassReceipt())));
        var turnSpawn = ExpectSingleSpawn(partWaitingTurn, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
        var atGetPrompt = AsChildEnvelope(turnSpawn, partWaitingTurn);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt, "get_prompt");

        var atWork = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atGetPrompt, "get_prompt", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork, "work");

        return new ThreeLevelHandles(mainWaitingPart, partWaitingTurn, atWork);
    }

    private static async Task<(ThreeLevelHandles Handles, InternalCellDirectiveResponse TurnAtWait, InternalAwaitHuman Wait)>
        DriveToLevel3QuestionAsync(SignedBridgeHttpClient client, string runId, string threadId, StepTracker tracker)
    {
        var handles = await DriveToTurnWorkAsync(client, runId, threadId, tracker);
        var turnAtWait = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, handles.TurnCurrent, "work", ResultReceipt("question"))));
        var wait = ExpectNoTimeoutAsk(turnAtWait, "work", "needs_answer", "answer", "stop");
        return (handles with { TurnCurrent = turnAtWait }, turnAtWait, wait);
    }

    private static async Task<(ThreeLevelHandles Handles, InternalCellDirectiveResponse PartAtWait, InternalAwaitHuman Wait)>
        DriveToLevel2QuestionAsync(SignedBridgeHttpClient client, string runId, string threadId, StepTracker tracker)
    {
        var handles = await DriveToTurnWorkAsync(client, runId, threadId, tracker);
        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, handles.TurnCurrent, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
        var turnComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt())));
        turnComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft = await ReportChildAsync(client, runId, handles.PartWaitingTurn, "draft_turn", handles.TurnCurrent.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");

        var partAtWait = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("questions"))));
        var wait = ExpectNoTimeoutAsk(partAtWait, "check_draft", "needs_answer", "answer", "stop");
        return (handles, partAtWait, wait);
    }

    private static async Task<(string PartId, string TurnId, InternalCellDirectiveResponse MainAtWrite)>
        RunOnePartRoundToWriteAsync(
            SignedBridgeHttpClient client,
            string runId,
            InternalCellDirectiveResponse mainWaitingPart,
            StepTracker tracker)
    {
        var partSpawn = ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
        var atOpenPart = AsChildEnvelope(partSpawn, mainWaitingPart);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart, "open_part");

        var partWaitingTurn = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atOpenPart, "open_part", PassReceipt())));
        var turnSpawn = ExpectSingleSpawn(partWaitingTurn, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
        var atGetPrompt = AsChildEnvelope(turnSpawn, partWaitingTurn);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt, "get_prompt");

        var atWork = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atGetPrompt, "get_prompt", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork, "work");

        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWork, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");

        var turnComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt())));
        turnComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft = await ReportChildAsync(client, runId, partWaitingTurn, "draft_turn", turnSpawn.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");

        var partComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none"))));
        partComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var mainAtWrite = await ReportChildAsync(client, runId, mainWaitingPart, "ask_part", partSpawn.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, mainAtWrite, "write");

        return (partSpawn.ElsaInstanceId, turnSpawn.ElsaInstanceId, mainAtWrite);
    }

    private static async Task AssertCompletedInstanceAsync(
        SignedBridgeHttpClient client,
        string connStr,
        string runId,
        string instanceId,
        string expectedFlowOutcome,
        IEnumerable<string> expectedStagesInOrder,
        IEnumerable<string> expectedChildIds,
        IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>? expectedResumes = null)
    {
        var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(connStr, instanceId);
        snap.Should().NotBeNull();
        snap!.Status.Should().Be("Finished");
        snap.SubStatus.Should().Be("Finished");
        snap.Directive.Should().NotBeNull();
        snap.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Complete);
        snap.Directive.FlowOutcome.Should().Be(expectedFlowOutcome);

        (await PostgresKillHarness.GetBookmarkIdsAsync(connStr, instanceId)).Should().BeEmpty();
        var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, instanceId);
        hasInput.Should().BeFalse();

        (await PostgresKillHarness.GetChildInstanceIdsAsync(connStr, instanceId))
            .Should().BeEquivalentTo(expectedChildIds);

        var evs = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
            ElsaInstanceId = instanceId,
        });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        var resumes = expectedResumes ?? Array.Empty<(string WaitId, string Choice, AnsweredBy By)>();
        PostgresKillHarness.AssertCleanLedger(
            evs.Value!,
            expectedStagesInOrder,
            expectedHumanResumedCount: resumes.Count,
            expectedFinishedOutcome: "completed",
            expectedResumes: resumes);
        evs.Value!.Events.Last(e => e.Kind == DesktopRunEventKinds.RunFinished).ReasonCode
            .Should().Be(expectedFlowOutcome);
    }

    private static async Task AssertAllThreeCancelledAsync(
        SignedBridgeHttpClient client, string connStr, string runId, string mainId, string partId, string turnId)
    {
        var tree = new[] { mainId, partId, turnId };
        (await PostgresKillHarness.GetAllInstanceIdsAsync(connStr))
            .Should().BeEquivalentTo(tree, "no extra instances may be created during cancel");

        foreach (var (id, expectedReason) in new[] { (mainId, "cancelled"), (partId, "parent_cancelled"), (turnId, "parent_cancelled") })
        {
            var snap = await PostgresKillHarness.GetInstanceSnapshotAsync(connStr, id);
            snap.Should().NotBeNull();
            snap!.Status.Should().Be("Finished");
            snap.SubStatus.Should().Be("Cancelled");
            snap.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Halt);
            snap.Directive.ReasonCode.Should().Be("cancelled");

            (await PostgresKillHarness.GetBookmarkIdsAsync(connStr, id)).Should().BeEmpty();
            var (_, _, hasInput) = await PostgresKillHarness.GetClaimRowAsync(connStr, id);
            hasInput.Should().BeFalse();

            var cont = await ContinueAsync(client, runId, id);
            cont.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

            var evs = await client.EventsAsync(new InternalCellEventsRequest
            {
                RunId = runId,
                Caller = ScriptCaller,
                ElsaInstanceId = id,
            });
            evs.Ok.Should().BeTrue(evs.SafeSummary);
            evs.Value!.HistoryIncomplete.Should().NotBe(true);
            evs.Value.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed);
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode == expectedReason)
                .Should().Be(1);
            evs.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished && e.Outcome == "cancelled")
                .Should().Be(1);
        }

        var active = await client.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = ScriptCaller,
            DeviceId = "dev-rk-scripts-1",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        active.Value!.Runs.Should().BeEmpty("nothing may remain open after cancelling the started run");
    }

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _harness = await PostgresKillHarness.CreateTemplateAsync();

        // Check the harness against a newly started sample workflow.
        await using var probeDb = await _harness.CreateTestDbAsync("sc_compat");
        var key = RealCellServerProcess.CreateTestCellKey();
        await using var probeServer = RealCellServerProcess.Start(probeDb.ConnectionString, key, resumeUnclaimed: false, cellId: "sc-compat");
        await probeServer.WaitReadyAsync();
        using var probeClient = new SignedBridgeHttpClient(probeServer);
        var started = await MustOk(probeClient.StartAsync(StartMainReq("rk-sc-compat", "t-sc-compat")));
        ExpectExecute(started, "prepare");
        var continued = await MustOk(probeClient.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "rk-sc-compat",
            Caller = ScriptCaller,
            ElsaInstanceId = started.ElsaInstanceId,
        }));
        ExpectExecute(continued, "prepare");
        continued.BookmarkToken.Should().Be(started.BookmarkToken);
        await PostgresKillHarness.VerifyHarnessCompatibilityAsync(
            probeDb.ConnectionString,
            started.ElsaInstanceId,
            started.BookmarkToken,
            PostgresKillHarness.SampleMainFlowId,
            "prepare");
    }

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    // ── Script 1: Clear path ────────────────────────────────────────────

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script01_ClearPath_EndsMainAsWritten()
    {
        await using var db = await _harness.CreateTestDbAsync("sc01_clear");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc01-clear";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var handles = await DriveToTurnWorkAsync(client, runId, "t-sc01", tracker);
        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, handles.TurnCurrent, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");

        var turnComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt())));
        turnComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft = await ReportChildAsync(client, runId, handles.PartWaitingTurn, "draft_turn", handles.TurnCurrent.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");

        var partComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none"))));
        partComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atWrite = await ReportChildAsync(client, runId, handles.MainWaitingPart, "ask_part", handles.PartWaitingTurn.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");

        var mainComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done"))));
        mainComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = handles.TurnCurrent.ElsaInstanceId;

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, partId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId });

        tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "save_answer").Should().Be(0);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(0);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1);
    }

    // ── Script 2: Question at level 3 ───────────────────────────────────

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script02_QuestionAtLevel3_ParentsAdvanceOnlyAfterChildReported()
    {
        await using var db = await _harness.CreateTestDbAsync("sc02_q3");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc02-q3";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var (handles, turnAtWait, wait) = await DriveToLevel3QuestionAsync(client, runId, "t-sc02", tracker);
        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = turnAtWait.ElsaInstanceId;

        ExpectWaitingForOpenChild(
            await ContinueAsync(client, runId, partId),
            "draft_turn", handles.PartWaitingTurn.BookmarkToken, turnId, ChildRunState.WaitingForPerson, tracker);
        ExpectWaitingForOpenChild(
            await ContinueAsync(client, runId, mainId),
            "ask_part", handles.MainWaitingPart.BookmarkToken, partId, ChildRunState.WaitingForPerson, tracker);

        var atWorkOn = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, turnAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null)));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOn, "work_on");

        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWorkOn, "work_on", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");

        var turnComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt())));
        turnComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Before Desktop reports the finished turn, neither parent may advance on its own
        // or hand out executable child steps.
        ExpectWaitingForFinishedChild(
            await ContinueAsync(client, runId, partId),
            "draft_turn", handles.PartWaitingTurn.BookmarkToken, turnId, tracker);
        ExpectWaitingForOpenChild(
            await ContinueAsync(client, runId, mainId),
            "ask_part", handles.MainWaitingPart.BookmarkToken, partId, ChildRunState.Running, tracker);

        // Report finished turn -> part continues to check_draft.
        var atCheckDraft = await ReportChildAsync(client, runId, handles.PartWaitingTurn, "draft_turn", turnId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");

        var partComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none"))));
        partComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Before Desktop reports the finished part, main must not advance on its own.
        ExpectWaitingForFinishedChild(
            await ContinueAsync(client, runId, mainId),
            "ask_part", handles.MainWaitingPart.BookmarkToken, partId, tracker);

        var atWrite = await ReportChildAsync(client, runId, handles.MainWaitingPart, "ask_part", partId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");

        var mainComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done"))));
        mainComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
            expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, partId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId });

        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1, "get_prompt must not run again");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1, "work must not run again");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1);
    }

    // ── Script 3: Question at level 2 ───────────────────────────────────

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script03_QuestionAtLevel2_AnswerRunsSaveAnswerThenWriteWithoutRerunningTurn()
    {
        await using var db = await _harness.CreateTestDbAsync("sc03_q2");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc03-q2";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var (handles, partAtWait, wait) = await DriveToLevel2QuestionAsync(client, runId, "t-sc03", tracker);
        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = partAtWait.ElsaInstanceId;
        var turnId = handles.TurnCurrent.ElsaInstanceId;

        ExpectWaitingForOpenChild(
            await ContinueAsync(client, runId, mainId),
            "ask_part", handles.MainWaitingPart.BookmarkToken, partId, ChildRunState.WaitingForPerson, tracker);

        var atSaveAnswer = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, partAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null)));
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atSaveAnswer, "save_answer");

        var partComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveAnswer, "save_answer", PassReceipt())));
        partComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atWrite = await ReportChildAsync(client, runId, handles.MainWaitingPart, "ask_part", partId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");

        var mainComplete = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done"))));
        mainComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, partId, "answered",
            new[] { "open_part", "draft_turn", "check_draft", "save_answer" }, new[] { turnId },
            expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId });

        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1, "sample-turn must not run again");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1, "sample-turn must not run again");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(0);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1, "sample-turn must not run again");
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "save_answer").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(1);
    }

    // ── Script 4: Kill while waiting (level 3 and level 2) ──────────────

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script04_KillWhileWaiting_SameQuestionRemainsOpenAndAdvancesAfterRestart()
    {
        var key = RealCellServerProcess.CreateTestCellKey();

        // Level 3 wait (sample-turn: work -> question)
        {
            await using var db = await _harness.CreateTestDbAsync("sc04_w3");
            const string runId = "rk-sc04-w3";
            var tracker = new StepTracker();

            ThreeLevelHandles handles;
            InternalCellDirectiveResponse turnAtWait;
            InternalAwaitHuman wait;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                (handles, turnAtWait, wait) = await DriveToLevel3QuestionAsync(client1, runId, "t-sc04-w3", tracker);
                await server1.SigKillAsync();
            }

            await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var mainId = handles.MainWaitingPart.ElsaInstanceId;
            var partId = handles.PartWaitingTurn.ElsaInstanceId;
            var turnId = turnAtWait.ElsaInstanceId;

            var turnCont = await ContinueAsync(client2, runId, turnId);
            turnCont.BookmarkToken.Should().Be(turnAtWait.BookmarkToken);
            var turnWaitAfter = ExpectNoTimeoutAsk(turnCont, "work", "needs_answer", "answer", "stop");
            AssertSameQuestion(turnWaitAfter, wait);

            var active = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = ScriptCaller,
                DeviceId = "dev-rk-scripts-1",
                ThreadId = "t-sc04-w3",
            });
            active.Ok.Should().BeTrue(active.SafeSummary);
            var activeRoot = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runId && r.ElsaInstanceId == mainId).Subject;
            AssertActiveTreeHasNoExecutableSteps(activeRoot, tracker);

            var atWorkOn = await MustOk(client2.RespondAsync(
                RespondReq(ScriptCaller, runId, turnCont, wait.WaitId, "answer", AnsweredBy.User, answer: null)));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOn, "work_on");

            var atSaveUsage = await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWorkOn, "work_on", PassReceipt())));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atCheckDraft = await ReportChildAsync(client2, runId, handles.PartWaitingTurn, "draft_turn", turnId);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atWrite = await ReportChildAsync(client2, runId, handles.MainWaitingPart, "ask_part", partId);
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, turnId, "finished",
                new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
                expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, partId, "nothing_open",
                new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, mainId, "written",
                new[] { "prepare", "ask_part", "write" }, new[] { partId });

            tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
            tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(1);
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1);
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);
        }

        // Level 2 wait (sample-part: check_draft -> questions)
        {
            await using var db = await _harness.CreateTestDbAsync("sc04_w2");
            const string runId = "rk-sc04-w2";
            var tracker = new StepTracker();

            ThreeLevelHandles handles;
            InternalCellDirectiveResponse partAtWait;
            InternalAwaitHuman wait;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                (handles, partAtWait, wait) = await DriveToLevel2QuestionAsync(client1, runId, "t-sc04-w2", tracker);
                await server1.SigKillAsync();
            }

            await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var mainId = handles.MainWaitingPart.ElsaInstanceId;
            var partId = partAtWait.ElsaInstanceId;
            var turnId = handles.TurnCurrent.ElsaInstanceId;

            var partCont = await ContinueAsync(client2, runId, partId);
            partCont.BookmarkToken.Should().Be(partAtWait.BookmarkToken);
            var partWaitAfter = ExpectNoTimeoutAsk(partCont, "check_draft", "needs_answer", "answer", "stop");
            AssertSameQuestion(partWaitAfter, wait);

            var activeL2 = await client2.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = ScriptCaller,
                DeviceId = "dev-rk-scripts-1",
                ThreadId = "t-sc04-w2",
            });
            activeL2.Ok.Should().BeTrue(activeL2.SafeSummary);
            var activeRootL2 = activeL2.Value!.Runs.Should().ContainSingle(r => r.RunId == runId && r.ElsaInstanceId == mainId).Subject;
            AssertActiveTreeHasNoExecutableSteps(activeRootL2, tracker);

            var atSaveAnswer = await MustOk(client2.RespondAsync(
                RespondReq(ScriptCaller, runId, partCont, wait.WaitId, "answer", AnsweredBy.User, answer: null)));
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atSaveAnswer, "save_answer");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atSaveAnswer, "save_answer", PassReceipt()))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atWrite = await ReportChildAsync(client2, runId, handles.MainWaitingPart, "ask_part", partId);
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, turnId, "finished",
                new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, partId, "answered",
                new[] { "open_part", "draft_turn", "check_draft", "save_answer" }, new[] { turnId },
                expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, mainId, "written",
                new[] { "prepare", "ask_part", "write" }, new[] { partId });

            tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
            tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(1);
            tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1);
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1);
        }
    }

    // ── Script 5: Kill while answer is being taken (level 3 and level 2) ──

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script05_KillWhileAnswerIsTaken_AdvancesOnceAndRepeatChangesNothing()
    {
        var key = RealCellServerProcess.CreateTestCellKey();

        // Level 3 answer (sample-turn: work -> work_on)
        {
            await using var db = await _harness.CreateTestDbAsync("sc05_a3");
            const string runId = "rk-sc05-a3";
            var tracker = new StepTracker();

            ThreeLevelHandles handles;
            InternalCellDirectiveResponse turnAtWait;
            InternalAwaitHuman wait;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                (handles, turnAtWait, wait) = await DriveToLevel3QuestionAsync(client1, runId, "t-sc05-a3", tracker);

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, turnAtWait.ElsaInstanceId);
                var inflight = client1.RespondAsync(
                    RespondReq(ScriptCaller, runId, turnAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null));
                await trap.WaitUntilBlockedAsync(server1);
                await server1.SigKillAsync();
                await ExpectInterruptedAsync(inflight);
                await trap.ReleaseAndDropAsync();
            }

            var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, turnAtWait.ElsaInstanceId);
            claimedBm.Should().Be(turnAtWait.BookmarkToken);
            hasInput.Should().BeTrue();

            await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var mainId = handles.MainWaitingPart.ElsaInstanceId;
            var partId = handles.PartWaitingTurn.ElsaInstanceId;
            var turnId = turnAtWait.ElsaInstanceId;

            var atWorkOn = await ContinueAsync(client2, runId, turnId);
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOn, "work_on");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, turnId))
                .Should().NotContain(turnAtWait.BookmarkToken);

            // Second send of the same answer (and a conflicting choice) must be refused and change nothing.
            var repeatSame = await client2.RespondAsync(
                RespondReq(ScriptCaller, runId, turnAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null));
            repeatSame.StatusCode.Should().Be(409);
            repeatSame.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");

            var repeatStop = await client2.RespondAsync(
                RespondReq(ScriptCaller, runId, turnAtWait, wait.WaitId, "stop", AnsweredBy.User, answer: null));
            repeatStop.StatusCode.Should().Be(409);
            repeatStop.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");

            var stillWorkOn = await ContinueAsync(client2, runId, turnId);
            stillWorkOn.BookmarkToken.Should().Be(atWorkOn.BookmarkToken, "Both responses must identify the same open work_on step.");
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, stillWorkOn, "work_on");

            var atSaveUsage = await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWorkOn, "work_on", PassReceipt())));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atCheckDraft = await ReportChildAsync(client2, runId, handles.PartWaitingTurn, "draft_turn", turnId);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atWrite = await ReportChildAsync(client2, runId, handles.MainWaitingPart, "ask_part", partId);
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, turnId, "finished",
                new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
                expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, partId, "nothing_open",
                new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, mainId, "written",
                new[] { "prepare", "ask_part", "write" }, new[] { partId });

            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1, "work must not run again");
            tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(1, "Both responses must identify the same open work_on step.");
        }

        // Level 2 answer (sample-part: check_draft -> save_answer)
        {
            await using var db = await _harness.CreateTestDbAsync("sc05_a2");
            const string runId = "rk-sc05-a2";
            var tracker = new StepTracker();

            ThreeLevelHandles handles;
            InternalCellDirectiveResponse partAtWait;
            InternalAwaitHuman wait;
            await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
            {
                await server1.WaitReadyAsync();
                using var client1 = new SignedBridgeHttpClient(server1);
                (handles, partAtWait, wait) = await DriveToLevel2QuestionAsync(client1, runId, "t-sc05-a2", tracker);

                await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(
                    db.ConnectionString, partAtWait.ElsaInstanceId);
                var inflight = client1.RespondAsync(
                    RespondReq(ScriptCaller, runId, partAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null));
                await trap.WaitUntilBlockedAsync(server1);
                await server1.SigKillAsync();
                await ExpectInterruptedAsync(inflight);
                await trap.ReleaseAndDropAsync();
            }

            var (_, claimedBm, hasInput) = await PostgresKillHarness.GetClaimRowAsync(db.ConnectionString, partAtWait.ElsaInstanceId);
            claimedBm.Should().Be(partAtWait.BookmarkToken);
            hasInput.Should().BeTrue();

            await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
            await server2.WaitReadyAsync();
            using var client2 = new SignedBridgeHttpClient(server2);

            var mainId = handles.MainWaitingPart.ElsaInstanceId;
            var partId = partAtWait.ElsaInstanceId;
            var turnId = handles.TurnCurrent.ElsaInstanceId;

            var atSaveAnswer = await ContinueAsync(client2, runId, partId);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atSaveAnswer, "save_answer");
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, partId))
                .Should().NotContain(partAtWait.BookmarkToken);

            var repeatSame = await client2.RespondAsync(
                RespondReq(ScriptCaller, runId, partAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null));
            repeatSame.StatusCode.Should().Be(409);
            repeatSame.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");

            var stillSaveAnswer = await ContinueAsync(client2, runId, partId);
            stillSaveAnswer.BookmarkToken.Should().Be(atSaveAnswer.BookmarkToken);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, stillSaveAnswer, "save_answer");

            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atSaveAnswer, "save_answer", PassReceipt()))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var atWrite = await ReportChildAsync(client2, runId, handles.MainWaitingPart, "ask_part", partId);
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
            (await MustOk(client2.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, turnId, "finished",
                new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, partId, "answered",
                new[] { "open_part", "draft_turn", "check_draft", "save_answer" }, new[] { turnId },
                expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
            await AssertCompletedInstanceAsync(client2, db.ConnectionString, runId, mainId, "written",
                new[] { "prepare", "ask_part", "write" }, new[] { partId });

            tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
            tracker.Count(PostgresKillHarness.SamplePartFlowId, "save_answer").Should().Be(1);
        }
    }

    // ── Script 6: Kill while a step is open at levels 1, 2, and 3 ───────

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script06_KillWhileStepIsOpenAtLevels1_2_3_ResumesSameOpenStepWithoutRerunningDoneSteps()
    {
        await using var db = await _harness.CreateTestDbAsync("sc06_open");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc06-open";
        var tracker = new StepTracker();

        // Kill 1: open step at level 1 (prepare)
        InternalCellDirectiveResponse atPrepare;
        await using (var s1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc06-c1"))
        {
            await s1.WaitReadyAsync();
            using var c1 = new SignedBridgeHttpClient(s1);
            atPrepare = await MustOk(c1.StartAsync(StartMainReq(runId, "t-sc06")));
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare, "prepare");
            await s1.SigKillAsync();
        }

        // Kill 2: open step at level 2 (open_part)
        InternalCellDirectiveResponse mainWaitingPart;
        InternalCellDirectiveResponse atOpenPart;
        await using (var s2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc06-c2"))
        {
            await s2.WaitReadyAsync();
            using var c2 = new SignedBridgeHttpClient(s2);

            var prepCont = await ContinueAsync(c2, runId, atPrepare.ElsaInstanceId);
            prepCont.BookmarkToken.Should().Be(atPrepare.BookmarkToken);
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, prepCont, "prepare");

            mainWaitingPart = await MustOk(c2.NextStepAsync(
                NextReq(ScriptCaller, runId, prepCont, "prepare", PassReceipt())));
            var partSpawn = ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
            atOpenPart = AsChildEnvelope(partSpawn, mainWaitingPart);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart, "open_part");
            await s2.SigKillAsync();
        }

        // Kill 3: open step at level 3 (get_prompt)
        InternalCellDirectiveResponse partWaitingTurn;
        InternalCellDirectiveResponse atGetPrompt;
        await using (var s3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc06-c3"))
        {
            await s3.WaitReadyAsync();
            using var c3 = new SignedBridgeHttpClient(s3);

            var openPartCont = await ContinueAsync(c3, runId, atOpenPart.ElsaInstanceId);
            openPartCont.BookmarkToken.Should().Be(atOpenPart.BookmarkToken);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, openPartCont, "open_part");

            var mainCont = await ContinueAsync(c3, runId, mainWaitingPart.ElsaInstanceId);
            var mainContSpawn = ExpectSingleSpawn(mainCont, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
            mainContSpawn.ElsaInstanceId.Should().Be(atOpenPart.ElsaInstanceId);

            partWaitingTurn = await MustOk(c3.NextStepAsync(
                NextReq(ScriptCaller, runId, openPartCont, "open_part", PassReceipt())));
            var turnSpawn = ExpectSingleSpawn(partWaitingTurn, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
            atGetPrompt = AsChildEnvelope(turnSpawn, partWaitingTurn);
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt, "get_prompt");
            await s3.SigKillAsync();
        }

        // Kill 4: open step at level 3 after question answer (work_on)
        InternalCellDirectiveResponse atWorkOn;
        InternalAwaitHuman wait;
        await using (var s4 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc06-c4"))
        {
            await s4.WaitReadyAsync();
            using var c4 = new SignedBridgeHttpClient(s4);

            var getPromptCont = await ContinueAsync(c4, runId, atGetPrompt.ElsaInstanceId);
            getPromptCont.BookmarkToken.Should().Be(atGetPrompt.BookmarkToken);
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, getPromptCont, "get_prompt");

            var atWork = await MustOk(c4.NextStepAsync(
                NextReq(ScriptCaller, runId, getPromptCont, "get_prompt", PassReceipt())));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork, "work");

            var turnAtWait = await MustOk(c4.NextStepAsync(
                NextReq(ScriptCaller, runId, atWork, "work", ResultReceipt("question"))));
            wait = ExpectNoTimeoutAsk(turnAtWait, "work", "needs_answer", "answer", "stop");

            atWorkOn = await MustOk(c4.RespondAsync(
                RespondReq(ScriptCaller, runId, turnAtWait, wait.WaitId, "answer", AnsweredBy.User, answer: null)));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOn, "work_on");
            await s4.SigKillAsync();
        }

        // Restart and finish cleanly from work_on
        await using var s5 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc06-c5");
        await s5.WaitReadyAsync();
        using var c5 = new SignedBridgeHttpClient(s5);

        var workOnCont = await ContinueAsync(c5, runId, atWorkOn.ElsaInstanceId);
        workOnCont.BookmarkToken.Should().Be(atWorkOn.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, workOnCont, "work_on");

        var atSaveUsage = await MustOk(c5.NextStepAsync(
            NextReq(ScriptCaller, runId, workOnCont, "work_on", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
        (await MustOk(c5.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var mainId = mainWaitingPart.ElsaInstanceId;
        var partId = partWaitingTurn.ElsaInstanceId;
        var turnId = atWorkOn.ElsaInstanceId;

        var atCheckDraft = await ReportChildAsync(c5, runId, partWaitingTurn, "draft_turn", turnId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
        (await MustOk(c5.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atWrite = await ReportChildAsync(c5, runId, mainWaitingPart, "ask_part", partId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
        (await MustOk(c5.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
            expectedResumes: new[] { (wait.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, partId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId });

        tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1);
    }

    // ── Script 7: Kill after child finished before parent knows (both levels) ──

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script07_KillAfterChildFinishedBeforeParentKnows_AdvancesParentWithoutRerunningChild()
    {
        await using var db = await _harness.CreateTestDbAsync("sc07_fanin");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc07-fanin";
        var tracker = new StepTracker();

        // Phase 1: Finish sample-turn, then SIGKILL before sample-part is told.
        ThreeLevelHandles handles;
        await using (var s1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc07-c1"))
        {
            await s1.WaitReadyAsync();
            using var c1 = new SignedBridgeHttpClient(s1);
            handles = await DriveToTurnWorkAsync(c1, runId, "t-sc07", tracker);
            var atSaveUsage = await MustOk(c1.NextStepAsync(
                NextReq(ScriptCaller, runId, handles.TurnCurrent, "work", ResultReceipt("done"))));
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
            (await MustOk(c1.NextStepAsync(
                NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            await s1.SigKillAsync();
        }

        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = handles.TurnCurrent.ElsaInstanceId;

        // Phase 2: Restart -> verify turn is complete & part still waits -> SIGKILL mid-save while part takes turn's result.
        await using (var s2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc07-c2"))
        {
            await s2.WaitReadyAsync();
            using var c2 = new SignedBridgeHttpClient(s2);

            (await ContinueAsync(c2, runId, turnId)).Decision.Should().BeOfType<InternalCellDecision.Complete>();
            var partCont = await ContinueAsync(c2, runId, partId);
            ExpectWaitingForFinishedChild(partCont, "draft_turn", handles.PartWaitingTurn.BookmarkToken, turnId, tracker);
            (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, partId))
                .Should().Equal(new[] { turnId }, "finished turn must never be spawned again");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(db.ConnectionString, partId);
            var inflight = c2.NextStepAsync(NextReq(
                ScriptCaller, runId, partCont, "draft_turn", PassReceipt(BrainRole.Orchestrator),
                new() { new InternalChildResult { ElsaInstanceId = turnId, Outcome = ChildOutcome.Completed } }));
            await trap.WaitUntilBlockedAsync(s2);
            await s2.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Phase 3: Restart -> /continue recovers part at check_draft -> finish part -> SIGKILL before main is told.
        await using (var s3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc07-c3"))
        {
            await s3.WaitReadyAsync();
            using var c3 = new SignedBridgeHttpClient(s3);

            var atCheckDraft = await ContinueAsync(c3, runId, partId);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");

            var partState = await PostgresKillHarness.GetCatalogFlowStateAsync(db.ConnectionString, partId);
            partState.WorkflowId.Should().Be(PostgresKillHarness.SamplePartFlowId);
            partState.CurrentStageId.Should().Be("check_draft");
            partState.Results.Should().ContainKey("draft_turn")
                .WhoseValue.Should().Be("finished");

            var dupReportTurn = await c3.NextStepAsync(NextReq(
                ScriptCaller, runId, handles.PartWaitingTurn, "draft_turn", PassReceipt(BrainRole.Orchestrator),
                new() { new InternalChildResult { ElsaInstanceId = turnId, Outcome = ChildOutcome.Completed } }));
            (dupReportTurn.StatusCode, dupReportTurn.ErrorCode).Should().Be((409, "stale_bookmark"));

            (await MustOk(c3.NextStepAsync(
                NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();

            await s3.SigKillAsync();
        }

        // Phase 4: Restart -> verify part is complete & main still waits -> SIGKILL mid-save while main takes part's result.
        await using (var s4 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc07-c4"))
        {
            await s4.WaitReadyAsync();
            using var c4 = new SignedBridgeHttpClient(s4);

            (await ContinueAsync(c4, runId, partId)).Decision.Should().BeOfType<InternalCellDecision.Complete>();
            var mainCont = await ContinueAsync(c4, runId, mainId);
            ExpectWaitingForFinishedChild(mainCont, "ask_part", handles.MainWaitingPart.BookmarkToken, partId, tracker);
            (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, mainId))
                .Should().Equal(new[] { partId }, "finished part must never be spawned again");

            await using var trap = await PostgresKillHarness.InstallBeforeInstanceUpdateTrapAsync(db.ConnectionString, mainId);
            var inflight = c4.NextStepAsync(NextReq(
                ScriptCaller, runId, mainCont, "ask_part", PassReceipt(BrainRole.Orchestrator),
                new() { new InternalChildResult { ElsaInstanceId = partId, Outcome = ChildOutcome.Completed } }));
            await trap.WaitUntilBlockedAsync(s4);
            await s4.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap.ReleaseAndDropAsync();
        }

        // Phase 5: Restart -> /continue recovers main at write -> finish as written.
        await using var s5 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc07-c5");
        await s5.WaitReadyAsync();
        using var c5 = new SignedBridgeHttpClient(s5);

        var atWrite = await ContinueAsync(c5, runId, mainId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");

        var mainState = await PostgresKillHarness.GetCatalogFlowStateAsync(db.ConnectionString, mainId);
        mainState.WorkflowId.Should().Be(PostgresKillHarness.SampleMainFlowId);
        mainState.CurrentStageId.Should().Be("write");
        mainState.Results.Should().ContainKey("ask_part")
            .WhoseValue.Should().Be("nothing_open");

        var dupReportPart = await c5.NextStepAsync(NextReq(
            ScriptCaller, runId, handles.MainWaitingPart, "ask_part", PassReceipt(BrainRole.Orchestrator),
            new() { new InternalChildResult { ElsaInstanceId = partId, Outcome = ChildOutcome.Completed } }));
        (dupReportPart.StatusCode, dupReportPart.ErrorCode).Should().Be((409, "stale_bookmark"));

        (await MustOk(c5.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, partId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId });
        await AssertCompletedInstanceAsync(c5, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId });

        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(1);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(1);
    }

    // ── Script 8: Kill while a child is being saved as started (both levels) ──

    [Test]
    [Category("RealKillNestedScriptsA")]
    public async Task Script08_KillWhileChildIsSavedAsStarted_ReusesExactSingleChildAtEachLevel()
    {
        await using var db = await _harness.CreateTestDbAsync("sc08_spawn");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc08-spawn";
        var tracker = new StepTracker();

        // Level 1 -> Level 2: SIGKILL while sample-main saves after creating sample-part.
        string mainId;
        string createdPartId;
        PostgresKillHarness.InstanceRowSnapshot partSnapBefore;
        await using (var s1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc08-c1"))
        {
            await s1.WaitReadyAsync();
            using var c1 = new SignedBridgeHttpClient(s1);
            var atPrepare = await MustOk(c1.StartAsync(StartMainReq(runId, "t-sc08")));
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare, "prepare");
            mainId = atPrepare.ElsaInstanceId;

            await using var trap1 = await PostgresKillHarness.InstallBeforeInstanceUpdateWhenChildExistsTrapAsync(
                db.ConnectionString, mainId);
            var inflight = c1.NextStepAsync(NextReq(ScriptCaller, runId, atPrepare, "prepare", PassReceipt()));
            await trap1.WaitUntilBlockedAsync(s1);

            var children = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, mainId);
            children.Should().ContainSingle("sample-part row must exist before sample-main row save finishes");
            createdPartId = children[0];
            partSnapBefore = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdPartId))!;
            partSnapBefore.Should().NotBeNull();

            await s1.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap1.ReleaseAndDropAsync();
        }

        // Level 2 -> Level 3: Restart, verify single reused sample-part, then SIGKILL while sample-part saves after creating sample-turn.
        InternalCellDirectiveResponse mainWaitingPart;
        string createdTurnId;
        PostgresKillHarness.InstanceRowSnapshot turnSnapBefore;
        await using (var s2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc08-c2"))
        {
            await s2.WaitReadyAsync();
            using var c2 = new SignedBridgeHttpClient(s2);

            mainWaitingPart = await ContinueAsync(c2, runId, mainId);
            var partSpawn = ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
            partSpawn.ElsaInstanceId.Should().Be(createdPartId, "continue must reuse the exact sample-part created before SIGKILL");

            (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, mainId))
                .Should().Equal(new[] { createdPartId }, "exactly one sample-part child must exist");
            (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdPartId))!.CreatedAt
                .Should().Be(partSnapBefore.CreatedAt, "reused sample-part row must not be deleted and recreated");

            var atOpenPart = AsChildEnvelope(partSpawn, mainWaitingPart);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart, "open_part");

            await using var trap2 = await PostgresKillHarness.InstallBeforeInstanceUpdateWhenChildExistsTrapAsync(
                db.ConnectionString, createdPartId);
            var inflight = c2.NextStepAsync(NextReq(ScriptCaller, runId, atOpenPart, "open_part", PassReceipt()));
            await trap2.WaitUntilBlockedAsync(s2);

            var grandchildren = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, createdPartId);
            grandchildren.Should().ContainSingle("sample-turn row must exist before sample-part row save finishes");
            createdTurnId = grandchildren[0];
            turnSnapBefore = (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdTurnId))!;
            turnSnapBefore.Should().NotBeNull();

            await s2.SigKillAsync();
            await ExpectInterruptedAsync(inflight);
            await trap2.ReleaseAndDropAsync();
        }

        // Restart, verify single reused sample-turn, and finish cleanly.
        await using var s3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc08-c3");
        await s3.WaitReadyAsync();
        using var c3 = new SignedBridgeHttpClient(s3);

        var partWaitingTurn = await ContinueAsync(c3, runId, createdPartId);
        var turnSpawn = ExpectSingleSpawn(partWaitingTurn, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
        turnSpawn.ElsaInstanceId.Should().Be(createdTurnId, "continue must reuse the exact sample-turn created before SIGKILL");

        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, createdPartId))
            .Should().Equal(new[] { createdTurnId }, "exactly one sample-turn child must exist");
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, createdTurnId))!.CreatedAt
            .Should().Be(turnSnapBefore.CreatedAt, "reused sample-turn row must not be deleted and recreated");

        var atGetPrompt = AsChildEnvelope(turnSpawn, partWaitingTurn);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt, "get_prompt");

        var atWork = await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atGetPrompt, "get_prompt", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork, "work");

        var atSaveUsage = await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atWork, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft = await ReportChildAsync(c3, runId, partWaitingTurn, "draft_turn", createdTurnId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atWrite = await ReportChildAsync(c3, runId, mainWaitingPart, "ask_part", createdPartId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, createdPartId, createdTurnId });

        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, createdTurnId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, createdPartId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { createdTurnId });
        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { createdPartId });
    }

    // ── Script 9: Cancel started run while level 3 waits ────────────────

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script09_CancelStartedRunWhileLevel3Waits_EndsAllThreeAsCancelled()
    {
        await using var db = await _harness.CreateTestDbAsync("sc09_can");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc09-can";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var (handles, turnAtWait, _) = await DriveToLevel3QuestionAsync(client, runId, "t-sc09", tracker);
        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = turnAtWait.ElsaInstanceId;

        var cancelled = await MustOk(client.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
        }));
        cancelled.ElsaInstanceId.Should().Be(mainId);
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        await AssertAllThreeCancelledAsync(client, db.ConnectionString, runId, mainId, partId, turnId);
    }

    // ── Script 10: Kill, restart, then cancel ───────────────────────────

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script10_KillRestartThenCancel_EndsAllThreeAsCancelled()
    {
        await using var db = await _harness.CreateTestDbAsync("sc10_kcan");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc10-kcan";
        var tracker = new StepTracker();

        ThreeLevelHandles handles;
        InternalCellDirectiveResponse turnAtWait;
        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            (handles, turnAtWait, _) = await DriveToLevel3QuestionAsync(client1, runId, "t-sc10", tracker);
            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);

        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = turnAtWait.ElsaInstanceId;

        var cancelled = await MustOk(client2.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
        }));
        cancelled.ElsaInstanceId.Should().Be(mainId);
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        await AssertAllThreeCancelledAsync(client2, db.ConnectionString, runId, mainId, partId, turnId);
    }

    // ── Script 11: Cancel only the turn ─────────────────────────────────

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script11_CancelOnlyTurn_PartAndMainTakeHaltedAndEndStoppedNotFailed()
    {
        await using var db = await _harness.CreateTestDbAsync("sc11_cturn");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc11-cturn";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var (handles, turnAtWait, _) = await DriveToLevel3QuestionAsync(client, runId, "t-sc11", tracker);
        var mainId = handles.MainWaitingPart.ElsaInstanceId;
        var partId = handles.PartWaitingTurn.ElsaInstanceId;
        var turnId = turnAtWait.ElsaInstanceId;

        // Cancel ONLY sample-turn.
        var turnCancel = await MustOk(client.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
            ElsaInstanceId = turnId,
        }));
        turnCancel.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, turnId)).Should().Be("Finished");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, partId)).Should().Be("Running");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, mainId)).Should().Be("Running");

        // Report halted turn to sample-part -> sample-part takes 'halted' -> ends stopped, not failed.
        var partEnded = await ReportChildAsync(client, runId, handles.PartWaitingTurn, "draft_turn", turnId, ChildOutcome.Halted);
        partEnded.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var partSnap = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, partId);
        partSnap.Should().NotBeNull();
        partSnap!.Status.Should().Be("Finished");
        partSnap.SubStatus.Should().Be("Finished", "part must end stopped, not faulted");
        partSnap.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Halt);
        partSnap.Directive.ReasonCode.Should().Be("cancelled");

        var partEvents = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
            ElsaInstanceId = partId,
        });
        partEvents.Ok.Should().BeTrue(partEvents.SafeSummary);
        var partFinish = partEvents.Value!.Events.Last(e => e.Kind == DesktopRunEventKinds.RunFinished);
        partFinish.Outcome.Should().Be("halted");
        partFinish.ReasonCode.Should().Be("cancelled");

        // Report halted part to sample-main -> sample-main takes 'halted' -> ends stopped, not failed.
        var mainEnded = await ReportChildAsync(client, runId, handles.MainWaitingPart, "ask_part", partId, ChildOutcome.Halted);
        mainEnded.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var mainSnap = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, mainId);
        mainSnap.Should().NotBeNull();
        mainSnap!.Status.Should().Be("Finished");
        mainSnap.SubStatus.Should().Be("Finished", "main must end stopped, not faulted");
        mainSnap.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Halt);
        mainSnap.Directive.ReasonCode.Should().Be("cancelled");

        var mainEvents = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = ScriptCaller,
            ElsaInstanceId = mainId,
        });
        mainEvents.Ok.Should().BeTrue(mainEvents.SafeSummary);
        var mainFinish = mainEvents.Value!.Events.Last(e => e.Kind == DesktopRunEventKinds.RunFinished);
        mainFinish.Outcome.Should().Be("halted");
        mainFinish.ReasonCode.Should().Be("cancelled");

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        foreach (var id in new[] { mainId, partId, turnId })
            (await PostgresKillHarness.GetBookmarkIdsAsync(db.ConnectionString, id)).Should().BeEmpty();

        var active = await client.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = ScriptCaller,
            DeviceId = "dev-rk-scripts-1",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        active.Value!.Runs.Should().BeEmpty();
    }

    // ── Script 12: A step fails at each level; choose "retry" ───────────

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script12_StepFailsAtEachLevel_RetryHandsOutNewAttemptWithoutRerunningEarlierSteps()
    {
        await using var db = await _harness.CreateTestDbAsync("sc12_retry");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc12-retry";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        // Level 1: prepare fails -> choose retry -> new attempt -> passes.
        var atPrepare1 = await MustOk(client.StartAsync(StartMainReq(runId, "t-sc12")));
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare1, "prepare");

        var prepareFailed = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atPrepare1, "prepare", FailedReceipt())));
        var prepareWait = ExpectNoTimeoutAsk(prepareFailed, "prepare", "step_failed", "retry", "stop");

        var atPrepare2 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, prepareFailed, prepareWait.WaitId, "retry", AnsweredBy.User, answer: null)));
        atPrepare2.BookmarkToken.Should().NotBe(atPrepare1.BookmarkToken, "retry must hand out a fresh step bookmark");
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare2, "prepare");

        var mainWaitingPart = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atPrepare2, "prepare", PassReceipt())));
        var partSpawn = ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
        var atOpenPart1 = AsChildEnvelope(partSpawn, mainWaitingPart);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart1, "open_part");

        // Level 2: open_part fails -> choose retry -> new attempt -> passes (prepare never runs again).
        var openPartFailed = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atOpenPart1, "open_part", FailedReceipt())));
        var openPartWait = ExpectNoTimeoutAsk(openPartFailed, "open_part", "step_failed", "retry", "stop");

        var atOpenPart2 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, openPartFailed, openPartWait.WaitId, "retry", AnsweredBy.User, answer: null)));
        atOpenPart2.BookmarkToken.Should().NotBe(atOpenPart1.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart2, "open_part");

        var partWaitingTurn = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atOpenPart2, "open_part", PassReceipt())));
        var turnSpawn = ExpectSingleSpawn(partWaitingTurn, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
        var atGetPrompt = AsChildEnvelope(turnSpawn, partWaitingTurn);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt, "get_prompt");

        // Level 3: get_prompt passes, then work fails -> choose retry -> new attempt -> passes (get_prompt never runs again).
        var atWork1 = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atGetPrompt, "get_prompt", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork1, "work");

        var workFailed = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWork1, "work", FailedReceipt())));
        var workWait = ExpectNoTimeoutAsk(workFailed, "work", "step_failed", "retry", "stop");

        var atWork2 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, workFailed, workWait.WaitId, "retry", AnsweredBy.User, answer: null)));
        atWork2.BookmarkToken.Should().NotBe(atWork1.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork2, "work");

        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWork2, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft = await ReportChildAsync(client, runId, partWaitingTurn, "draft_turn", turnSpawn.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft, "check_draft", ResultReceipt("none")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Level 1 post-child: write fails -> choose retry -> new attempt -> done (sample-part never runs again).
        var atWrite1 = await ReportChildAsync(client, runId, mainWaitingPart, "ask_part", partSpawn.ElsaInstanceId);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite1, "write");

        var writeFailed = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite1, "write", FailedReceipt())));
        var writeWait = ExpectNoTimeoutAsk(writeFailed, "write", "step_failed", "retry", "stop");

        var atWrite2 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, writeFailed, writeWait.WaitId, "retry", AnsweredBy.User, answer: null)));
        atWrite2.BookmarkToken.Should().NotBe(atWrite1.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite2, "write");

        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite2, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var mainId = mainWaitingPart.ElsaInstanceId;
        var partId = partWaitingTurn.ElsaInstanceId;
        var turnId = turnSpawn.ElsaInstanceId;

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, partId, turnId });

        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, turnId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>(),
            expectedResumes: new[] { (workWait.WaitId, "retry", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, partId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnId },
            expectedResumes: new[] { (openPartWait.WaitId, "retry", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partId },
            expectedResumes: new[]
            {
                (prepareWait.WaitId, "retry", AnsweredBy.User),
                (writeWait.WaitId, "retry", AnsweredBy.User),
            });

        tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(2);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(2);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(2);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(1, "step before failing work must not run again");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(2);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "save_usage").Should().Be(1);
    }

    // ── Script 13: Late answer to cancelled run & answer to already-answered question ──

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script13_LateAnswerToCancelledRunReturnsEndedStateAndRepeatAnswerIsRefused()
    {
        await using var db = await _harness.CreateTestDbAsync("sc13_late");
        var key = RealCellServerProcess.CreateTestCellKey();
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        // Part A: Answer to a question that is already answered is refused and moves nothing.
        const string runIdA = "rk-sc13-answered";
        var (handlesA, turnAtWaitA, waitA) = await DriveToLevel3QuestionAsync(client, runIdA, "t-sc13-a", tracker);
        var mainIdA = handlesA.MainWaitingPart.ElsaInstanceId;
        var partIdA = handlesA.PartWaitingTurn.ElsaInstanceId;
        var turnIdA = turnAtWaitA.ElsaInstanceId;
        var treeA = new[] { mainIdA, partIdA, turnIdA };

        var atWorkOn = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runIdA, turnAtWaitA, waitA.WaitId, "answer", AnsweredBy.User, answer: null)));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOn, "work_on");

        var beforePartA = await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdA, treeA);

        var dupOldToken = await client.RespondAsync(
            RespondReq(ScriptCaller, runIdA, turnAtWaitA, waitA.WaitId, "answer", AnsweredBy.User, answer: null));
        dupOldToken.StatusCode.Should().Be(409);
        dupOldToken.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");
        (await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdA, treeA))
            .Should().BeEquivalentTo(beforePartA, opt => opt.WithStrictOrdering());

        var dupStopOldToken = await client.RespondAsync(
            RespondReq(ScriptCaller, runIdA, turnAtWaitA, waitA.WaitId, "stop", AnsweredBy.User, answer: null));
        dupStopOldToken.StatusCode.Should().Be(409);
        dupStopOldToken.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");
        (await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdA, treeA))
            .Should().BeEquivalentTo(beforePartA, opt => opt.WithStrictOrdering());

        var dupCurrentToken = await client.RespondAsync(
            RespondReq(ScriptCaller, runIdA, atWorkOn, waitA.WaitId, "stop", AnsweredBy.User, answer: null));
        dupCurrentToken.StatusCode.Should().Be(409);
        dupCurrentToken.ErrorCode.Should().BeOneOf("not_awaiting_human", "stale_bookmark");
        (await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdA, treeA))
            .Should().BeEquivalentTo(beforePartA, opt => opt.WithStrictOrdering());

        var contA = await ContinueAsync(client, runIdA, turnIdA);
        contA.BookmarkToken.Should().Be(atWorkOn.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, contA, "work_on");

        var atSaveUsage = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atWorkOn, "work_on", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage, "save_usage");
        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atSaveUsage, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var atCheckDraft = await ReportChildAsync(client, runIdA, handlesA.PartWaitingTurn, "draft_turn", turnIdA);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft, "check_draft");
        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atCheckDraft, "check_draft", ResultReceipt("none")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var atWrite = await ReportChildAsync(client, runIdA, handlesA.MainWaitingPart, "ask_part", partIdA);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWrite, "write");
        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atWrite, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertCompletedInstanceAsync(client, db.ConnectionString, runIdA, turnIdA, "finished",
            new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
            expectedResumes: new[] { (waitA.WaitId, "answer", AnsweredBy.User) });

        // Part B: Late answer to a cancelled run returns 200 with the terminal halt/cancelled state
        // (with the done: token) and changes nothing; late fan-in reports return 409.
        const string runIdB = "rk-sc13-cancelled";
        var (handlesB, turnAtWaitB, waitB) = await DriveToLevel3QuestionAsync(client, runIdB, "t-sc13-b", tracker);
        var mainIdB = handlesB.MainWaitingPart.ElsaInstanceId;
        var partIdB = handlesB.PartWaitingTurn.ElsaInstanceId;
        var turnIdB = turnAtWaitB.ElsaInstanceId;
        var treeB = new[] { mainIdB, partIdB, turnIdB };

        var cancelB = await MustOk(client.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runIdB,
            Caller = ScriptCaller,
        }));
        cancelB.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        // Capture the observed run state before the late requests.
        var beforePartB = await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdB, treeB);
        foreach (var inst in beforePartB.Instances)
        {
            inst.Status.Should().Be("Finished");
            inst.SubStatus.Should().Be("Cancelled");
            inst.Directive!.Kind.Should().Be(DesktopDirectiveKinds.Halt);
            inst.Directive.ReasonCode.Should().Be("cancelled");
            inst.Bookmarks.Should().BeEmpty();
            inst.HasClaimedInput.Should().BeFalse();
            inst.HistoryIncomplete.Should().NotBe(true);
            inst.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed);
        }

        var expectedDoneToken = $"done:{turnIdB}";
        var lateAnswer1 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runIdB, turnAtWaitB, waitB.WaitId, "answer", AnsweredBy.User, answer: null)));
        lateAnswer1.ElsaInstanceId.Should().Be(turnIdB);
        lateAnswer1.BookmarkToken.Should().Be(expectedDoneToken);
        var lateHalt1 = lateAnswer1.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        lateHalt1.Code.Should().Be(HaltCode.Cancelled);
        var afterLate1 = await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdB, treeB);
        afterLate1.Should().BeEquivalentTo(beforePartB, opt => opt.WithStrictOrdering());
        afterLate1.Instances.Should().OnlyContain(i => !i.HasClaimedInput, "A late answer must leave no pending input.");

        var lateAnswer2 = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runIdB, turnAtWaitB, waitB.WaitId, "answer", AnsweredBy.User, answer: null)));
        lateAnswer2.ElsaInstanceId.Should().Be(turnIdB);
        lateAnswer2.BookmarkToken.Should().Be(expectedDoneToken);
        lateAnswer2.WorkflowVersion.Should().Be(lateAnswer1.WorkflowVersion);
        lateAnswer2.PackVersion.Should().Be(lateAnswer1.PackVersion);
        var lateHalt2 = lateAnswer2.Decision.Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason;
        lateHalt2.Code.Should().Be(HaltCode.Cancelled);
        lateHalt2.Message.Should().Be(lateHalt1.Message);
        var afterLate2 = await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdB, treeB);
        afterLate2.Should().BeEquivalentTo(beforePartB, opt => opt.WithStrictOrdering());
        afterLate2.Instances.Should().OnlyContain(i => !i.HasClaimedInput, "A late answer must leave no pending input.");

        var lateFanInPart = await client.NextStepAsync(NextReq(
            ScriptCaller, runIdB, handlesB.PartWaitingTurn, "draft_turn", PassReceipt(BrainRole.Orchestrator),
            new() { new InternalChildResult { ElsaInstanceId = turnIdB, Outcome = ChildOutcome.Halted } }));
        lateFanInPart.StatusCode.Should().Be(409);
        lateFanInPart.ErrorCode.Should().BeOneOf("instance_finished", "stale_bookmark");
        (await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdB, treeB))
            .Should().BeEquivalentTo(beforePartB, opt => opt.WithStrictOrdering());

        var lateFanInMain = await client.NextStepAsync(NextReq(
            ScriptCaller, runIdB, handlesB.MainWaitingPart, "ask_part", PassReceipt(BrainRole.Orchestrator),
            new() { new InternalChildResult { ElsaInstanceId = partIdB, Outcome = ChildOutcome.Halted } }));
        lateFanInMain.StatusCode.Should().Be(409);
        lateFanInMain.ErrorCode.Should().BeOneOf("instance_finished", "stale_bookmark");
        var afterPartB = await CaptureTreeLogicalSnapshotAsync(client, db.ConnectionString, runIdB, treeB);
        afterPartB.Should().BeEquivalentTo(beforePartB, opt => opt.WithStrictOrdering());
        foreach (var inst in afterPartB.Instances)
        {
            inst.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.Resumed);
            inst.Events.Should().NotContain(e => e.Choice != null);
        }
    }

    // ── Script 14: Open questions survive startup sweeps with backdated timestamps ──

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script14_OpenQuestionsSurviveStartupSweepsWithBackdatedTimestamps()
    {
        await using var db = await _harness.CreateTestDbAsync("sc14_30d");
        var key = RealCellServerProcess.CreateTestCellKey();
        var trackerA = new StepTracker();
        var trackerB = new StepTracker();
        var trackerCanary = new StepTracker();

        const string runIdA = "rk-sc14-q3";
        const string runIdB = "rk-sc14-q2";
        const string canaryRetentionRunId = "rk-sc14-ret";
        const string canaryParkedRunId = "rk-sc14-park";

        ThreeLevelHandles handlesA;
        InternalCellDirectiveResponse turnAtWaitA;
        InternalAwaitHuman waitA;

        ThreeLevelHandles handlesB;
        InternalCellDirectiveResponse partAtWaitB;
        InternalAwaitHuman waitB;

        string[] canaryRetentionIds;
        string canaryParkedMainId;

        await using (var server1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc14-c1"))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);

            // Target A: level-3 question open (timeout: none).
            (handlesA, turnAtWaitA, waitA) = await DriveToLevel3QuestionAsync(client1, runIdA, "t-sc14-a", trackerA);

            // Target B: level-2 question open (timeout: none).
            (handlesB, partAtWaitB, waitB) = await DriveToLevel2QuestionAsync(client1, runIdB, "t-sc14-b", trackerB);

            // Prepare two control runs and backdate the test timestamps. Wait for both startup checks.
            var c1Start = await MustOk(client1.StartAsync(StartMainReq(canaryRetentionRunId, "t-sc14-ret")));
            trackerCanary.RecordExecute(PostgresKillHarness.SampleMainFlowId, c1Start, "prepare");
            var c1MainWaiting = await MustOk(client1.NextStepAsync(
                NextReq(ScriptCaller, canaryRetentionRunId, c1Start, "prepare", PassReceipt())));
            var (c1PartId, c1TurnId, c1AtWrite) = await RunOnePartRoundToWriteAsync(
                client1, canaryRetentionRunId, c1MainWaiting, trackerCanary);
            (await MustOk(client1.NextStepAsync(
                NextReq(ScriptCaller, canaryRetentionRunId, c1AtWrite, "write", ResultReceipt("done")))))
                .Decision.Should().BeOfType<InternalCellDecision.Complete>();
            canaryRetentionIds = new[] { c1Start.ElsaInstanceId, c1PartId, c1TurnId };

            var c2Start = await MustOk(client1.StartAsync(StartMainReq(canaryParkedRunId, "t-sc14-park")));
            trackerCanary.RecordExecute(PostgresKillHarness.SampleMainFlowId, c2Start, "prepare");
            canaryParkedMainId = c2Start.ElsaInstanceId;

            var exitCode = await server1.SigTermAsync();
            exitCode.Should().Be(0);
        }

        var runAIds = new[]
        {
            handlesA.MainWaitingPart.ElsaInstanceId,
            handlesA.PartWaitingTurn.ElsaInstanceId,
            turnAtWaitA.ElsaInstanceId,
        };
        var runBIds = new[]
        {
            handlesB.MainWaitingPart.ElsaInstanceId,
            partAtWaitB.ElsaInstanceId,
            handlesB.TurnCurrent.ElsaInstanceId,
        };

        // Every backdated instance fits inside a single sweep batch/page of both services.
        var allBeforeSweeps = await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString);
        allBeforeSweeps.Should().HaveCount(10);
        allBeforeSweeps.Count.Should().BeLessThan(DesktopCellRetentionService.BatchSize);
        allBeforeSweeps.Count.Should().BeLessThan(BrainCellParkedRunService.DefaultPageSize);
        allBeforeSweeps.Count.Should().BeLessThan(BrainCellParkedRunService.DefaultMaxCandidatesPerSweep);

        var (genBeforeA, _, _) = await PostgresKillHarness.GetClaimRowAsync(
            db.ConnectionString, handlesA.MainWaitingPart.ElsaInstanceId);
        var (genBeforeB, _, _) = await PostgresKillHarness.GetClaimRowAsync(
            db.ConnectionString, handlesB.MainWaitingPart.ElsaInstanceId);
        genBeforeA.Should().NotBeNull("target root A must have a claim row after advancing past prepare");
        genBeforeB.Should().NotBeNull("target root B must have a claim row after advancing past prepare");

        await PostgresKillHarness.BackdateInstanceTimestampsAsync(db.ConnectionString, runAIds, TimeSpan.FromDays(30));
        await PostgresKillHarness.BackdateInstanceTimestampsAsync(db.ConnectionString, runBIds, TimeSpan.FromDays(30));
        await PostgresKillHarness.BackdateInstanceTimestampsAsync(db.ConnectionString, canaryRetentionIds, TimeSpan.FromDays(30));
        await PostgresKillHarness.BackdateInstanceTimestampsAsync(db.ConnectionString, new[] { canaryParkedMainId }, TimeSpan.FromHours(30));
        await PostgresKillHarness.MarkInterruptedCancelAsync(db.ConnectionString, canaryParkedMainId);

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc14-c2", captureSweepSummaries: true);
        await server2.WaitReadyAsync();

        var retentionSummary = await server2.WaitForRetentionSweepSummaryAsync();
        retentionSummary.Should().Be((3L, 0L, 0L), "retention sweep must finish cleanly after deleting the 3-instance control run");
        var parkedSummary = await server2.WaitForParkedSweepSummaryAsync();
        parkedSummary.Should().Be((1, 0), "cancel-recovery sweep must finish cleanly after closing the interrupted cancel control run");

        foreach (var id in canaryRetentionIds)
            await PostgresKillHarness.WaitUntilInstanceDeletedAsync(db.ConnectionString, id);
        await PostgresKillHarness.WaitUntilInstanceStatusAsync(
            db.ConnectionString,
            canaryParkedMainId,
            "Finished",
            "Cancelled",
            expectedDirectiveReasonCode: "cancelled");

        // Open runs are skipped by both finished-only retention and cancel-recovery sweeps without taking claims.
        var (genAfterA, _, _) = await PostgresKillHarness.GetClaimRowAsync(
            db.ConnectionString, handlesA.MainWaitingPart.ElsaInstanceId);
        var (genAfterB, _, _) = await PostgresKillHarness.GetClaimRowAsync(
            db.ConnectionString, handlesB.MainWaitingPart.ElsaInstanceId);
        genAfterA.Should().Be(genBeforeA, "startup sweeps must leave open target root A untouched");
        genAfterB.Should().Be(genBeforeB, "startup sweeps must leave open target root B untouched");

        using var client2 = new SignedBridgeHttpClient(server2);

        // Both 30-day-old question runs must still be open with identical question details and bookmarks.
        var turnContA = await ContinueAsync(client2, runIdA, turnAtWaitA.ElsaInstanceId);
        turnContA.BookmarkToken.Should().Be(turnAtWaitA.BookmarkToken);
        var turnWaitAfterA = ExpectNoTimeoutAsk(turnContA, "work", "needs_answer", "answer", "stop");
        AssertSameQuestion(turnWaitAfterA, waitA);

        var partContB = await ContinueAsync(client2, runIdB, partAtWaitB.ElsaInstanceId);
        partContB.BookmarkToken.Should().Be(partAtWaitB.BookmarkToken);
        var partWaitAfterB = ExpectNoTimeoutAsk(partContB, "check_draft", "needs_answer", "answer", "stop");
        AssertSameQuestion(partWaitAfterB, waitB);

        var active = await client2.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = ScriptCaller,
            DeviceId = "dev-rk-scripts-1",
        });
        active.Ok.Should().BeTrue(active.SafeSummary);
        var activeRunA = active.Value!.Runs.Should().ContainSingle(r => r.RunId == runIdA).Subject;
        var activeRunB = active.Value.Runs.Should().ContainSingle(r => r.RunId == runIdB).Subject;
        AssertActiveTreeHasNoExecutableSteps(activeRunA, trackerA);
        AssertActiveTreeHasNoExecutableSteps(activeRunB, trackerB);

        // Answering Run A completes all three levels cleanly as written.
        var atWorkOnA = await MustOk(client2.RespondAsync(
            RespondReq(ScriptCaller, runIdA, turnContA, waitA.WaitId, "answer", AnsweredBy.User, answer: null)));
        trackerA.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWorkOnA, "work_on");
        var atSaveUsageA = await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atWorkOnA, "work_on", PassReceipt())));
        trackerA.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsageA, "save_usage");
        (await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atSaveUsageA, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var atCheckDraftA = await ReportChildAsync(client2, runIdA, handlesA.PartWaitingTurn, "draft_turn", turnAtWaitA.ElsaInstanceId);
        trackerA.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraftA, "check_draft");
        (await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atCheckDraftA, "check_draft", ResultReceipt("none")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var atWriteA = await ReportChildAsync(client2, runIdA, handlesA.MainWaitingPart, "ask_part", handlesA.PartWaitingTurn.ElsaInstanceId);
        trackerA.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWriteA, "write");
        (await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdA, atWriteA, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdA, turnAtWaitA.ElsaInstanceId, "finished",
            new[] { "get_prompt", "work", "work_on", "save_usage" }, Array.Empty<string>(),
            expectedResumes: new[] { (waitA.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdA, handlesA.PartWaitingTurn.ElsaInstanceId, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turnAtWaitA.ElsaInstanceId });
        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdA, handlesA.MainWaitingPart.ElsaInstanceId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { handlesA.PartWaitingTurn.ElsaInstanceId });

        // Answering Run B completes cleanly as written.
        var atSaveAnswerB = await MustOk(client2.RespondAsync(
            RespondReq(ScriptCaller, runIdB, partContB, waitB.WaitId, "answer", AnsweredBy.User, answer: null)));
        trackerB.RecordExecute(PostgresKillHarness.SamplePartFlowId, atSaveAnswerB, "save_answer");
        (await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdB, atSaveAnswerB, "save_answer", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var atWriteB = await ReportChildAsync(client2, runIdB, handlesB.MainWaitingPart, "ask_part", partAtWaitB.ElsaInstanceId);
        trackerB.RecordExecute(PostgresKillHarness.SampleMainFlowId, atWriteB, "write");
        (await MustOk(client2.NextStepAsync(
            NextReq(ScriptCaller, runIdB, atWriteB, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdB, handlesB.TurnCurrent.ElsaInstanceId, "finished",
            new[] { "get_prompt", "work", "save_usage" }, Array.Empty<string>());
        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdB, partAtWaitB.ElsaInstanceId, "answered",
            new[] { "open_part", "draft_turn", "check_draft", "save_answer" }, new[] { handlesB.TurnCurrent.ElsaInstanceId },
            expectedResumes: new[] { (waitB.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(client2, db.ConnectionString, runIdB, handlesB.MainWaitingPart.ElsaInstanceId, "written",
            new[] { "prepare", "ask_part", "write" }, new[] { partAtWaitB.ElsaInstanceId });

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(runAIds.Concat(runBIds).Append(canaryParkedMainId));
        trackerA.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);
        trackerA.Count(PostgresKillHarness.SampleTurnFlowId, "work_on").Should().Be(1);
        trackerB.Count(PostgresKillHarness.SamplePartFlowId, "check_draft").Should().Be(1);
        trackerB.Count(PostgresKillHarness.SamplePartFlowId, "save_answer").Should().Be(1);
    }

    // ── Script 15: Second round resumes and rejects first round reports ──

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script15_SecondRoundResumesAndRejectsFirstRoundReports()
    {
        await using var db = await _harness.CreateTestDbAsync("sc15_again");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc15-again";
        var tracker = new StepTracker();

        string mainId;
        string part1Id;
        string turn1Id;
        int part1EventsBeforeRound2;
        int turn1EventsBeforeRound2;
        InternalCellDirectiveResponse mainWaitingPart2;
        InternalCellDirectiveResponse atOpenPart2;

        // Round 1 completes as nothing_open; write -> again spawns a brand-new part2; kill while part2's open_part is open.
        await using (var s1 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc15-c1"))
        {
            await s1.WaitReadyAsync();
            using var c1 = new SignedBridgeHttpClient(s1);

            var atPrepare = await MustOk(c1.StartAsync(StartMainReq(runId, "t-sc15")));
            tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare, "prepare");
            mainId = atPrepare.ElsaInstanceId;

            var mainWaitingPart1 = await MustOk(c1.NextStepAsync(
                NextReq(ScriptCaller, runId, atPrepare, "prepare", PassReceipt())));
            InternalCellDirectiveResponse mainAtWrite1;
            (part1Id, turn1Id, mainAtWrite1) = await RunOnePartRoundToWriteAsync(c1, runId, mainWaitingPart1, tracker);

            var mainStateAfterRound1 = await PostgresKillHarness.GetCatalogFlowStateAsync(db.ConnectionString, mainId);
            mainStateAfterRound1.WorkflowId.Should().Be(PostgresKillHarness.SampleMainFlowId);
            mainStateAfterRound1.CurrentStageId.Should().Be("write");
            mainStateAfterRound1.Results.Should().ContainKey("ask_part")
                .WhoseValue.Should().Be("nothing_open", "round 1 must record part1's nothing_open outcome");

            var part1Evs = await c1.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = ScriptCaller, ElsaInstanceId = part1Id });
            part1Evs.Ok.Should().BeTrue(part1Evs.SafeSummary);
            part1EventsBeforeRound2 = part1Evs.Value!.Events.Count;

            var turn1Evs = await c1.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = ScriptCaller, ElsaInstanceId = turn1Id });
            turn1Evs.Ok.Should().BeTrue(turn1Evs.SafeSummary);
            turn1EventsBeforeRound2 = turn1Evs.Value!.Events.Count;

            mainWaitingPart2 = await MustOk(c1.NextStepAsync(
                NextReq(ScriptCaller, runId, mainAtWrite1, "write", ResultReceipt("again"))));
            var part2Spawn = ExpectSingleSpawn(mainWaitingPart2, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
            part2Spawn.ElsaInstanceId.Should().NotBe(part1Id, "second round must spawn a new sample-part instance");

            atOpenPart2 = AsChildEnvelope(part2Spawn, mainWaitingPart2);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atOpenPart2, "open_part");

            await s1.SigKillAsync();
        }

        // Restart 1: verify part2's open_part continues, part1's result is refused, then advance to turn2 and kill inside turn2.
        string part2Id = atOpenPart2.ElsaInstanceId;
        InternalCellDirectiveResponse part2WaitingTurn2;
        InternalCellDirectiveResponse atGetPrompt2;
        await using (var s2 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc15-c2"))
        {
            await s2.WaitReadyAsync();
            using var c2 = new SignedBridgeHttpClient(s2);

            var mainCont = await ContinueAsync(c2, runId, mainId);
            var resumedPart2Spawn = ExpectSingleSpawn(mainCont, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
            resumedPart2Spawn.ElsaInstanceId.Should().Be(part2Id);

            // Reporting the first child's finished result to the second ask_part round must be refused.
            var replayPart1 = await c2.NextStepAsync(NextReq(
                ScriptCaller, runId, mainCont, "ask_part", PassReceipt(BrainRole.Orchestrator),
                new() { new InternalChildResult { ElsaInstanceId = part1Id, Outcome = ChildOutcome.Completed } }));
            (replayPart1.StatusCode, replayPart1.ErrorCode).Should().Be((409, "fan_in_mismatch"));

            var openPart2Cont = await ContinueAsync(c2, runId, part2Id);
            openPart2Cont.BookmarkToken.Should().Be(atOpenPart2.BookmarkToken);
            tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, openPart2Cont, "open_part");

            part2WaitingTurn2 = await MustOk(c2.NextStepAsync(
                NextReq(ScriptCaller, runId, openPart2Cont, "open_part", PassReceipt())));
            var turn2Spawn = ExpectSingleSpawn(part2WaitingTurn2, "draft_turn", PostgresKillHarness.SampleTurnFlowId, "get_prompt", tracker);
            turn2Spawn.ElsaInstanceId.Should().NotBe(turn1Id, "second round must spawn a new sample-turn instance");

            atGetPrompt2 = AsChildEnvelope(turn2Spawn, part2WaitingTurn2);
            tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atGetPrompt2, "get_prompt");

            await s2.SigKillAsync();
        }

        // Restart 2: verify turn2's get_prompt continues, turn1's result is refused on part2,
        // finish round 2 with distinct outcome 'answered', verify parent recorded 'answered', then write -> done.
        string turn2Id = atGetPrompt2.ElsaInstanceId;
        await using var s3 = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false, cellId: "sc15-c3");
        await s3.WaitReadyAsync();
        using var c3 = new SignedBridgeHttpClient(s3);

        var replayTurn1 = await c3.NextStepAsync(NextReq(
            ScriptCaller, runId, part2WaitingTurn2, "draft_turn", PassReceipt(BrainRole.Orchestrator),
            new() { new InternalChildResult { ElsaInstanceId = turn1Id, Outcome = ChildOutcome.Completed } }));
        (replayTurn1.StatusCode, replayTurn1.ErrorCode).Should().Be((409, "fan_in_mismatch"));

        var getPrompt2Cont = await ContinueAsync(c3, runId, turn2Id);
        getPrompt2Cont.BookmarkToken.Should().Be(atGetPrompt2.BookmarkToken);
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, getPrompt2Cont, "get_prompt");

        var atWork2 = await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, getPrompt2Cont, "get_prompt", PassReceipt())));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atWork2, "work");
        var atSaveUsage2 = await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atWork2, "work", ResultReceipt("done"))));
        tracker.RecordExecute(PostgresKillHarness.SampleTurnFlowId, atSaveUsage2, "save_usage");
        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveUsage2, "save_usage", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atCheckDraft2 = await ReportChildAsync(c3, runId, part2WaitingTurn2, "draft_turn", turn2Id);
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atCheckDraft2, "check_draft");
        var part2AtWait = await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atCheckDraft2, "check_draft", ResultReceipt("questions"))));
        var part2Wait = ExpectNoTimeoutAsk(part2AtWait, "check_draft", "needs_answer", "answer", "stop");
        var atSaveAnswer2 = await MustOk(c3.RespondAsync(
            RespondReq(ScriptCaller, runId, part2AtWait, part2Wait.WaitId, "answer", AnsweredBy.User, answer: null)));
        tracker.RecordExecute(PostgresKillHarness.SamplePartFlowId, atSaveAnswer2, "save_answer");
        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, atSaveAnswer2, "save_answer", PassReceipt()))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var mainAtWrite2 = await ReportChildAsync(c3, runId, mainWaitingPart2, "ask_part", part2Id);
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, mainAtWrite2, "write");

        var mainStateAfterRound2 = await PostgresKillHarness.GetCatalogFlowStateAsync(db.ConnectionString, mainId);
        mainStateAfterRound2.WorkflowId.Should().Be(PostgresKillHarness.SampleMainFlowId);
        mainStateAfterRound2.CurrentStageId.Should().Be("write");
        mainStateAfterRound2.Results.Should().ContainKey("ask_part")
            .WhoseValue.Should().Be("answered", "round 2 must record part2's answered outcome, not round 1's nothing_open");

        (await MustOk(c3.NextStepAsync(
            NextReq(ScriptCaller, runId, mainAtWrite2, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().BeEquivalentTo(new[] { mainId, part1Id, turn1Id, part2Id, turn2Id });

        // Compare the first round's event counts.
        var part1EvsAfter = await c3.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = ScriptCaller, ElsaInstanceId = part1Id });
        part1EvsAfter.Ok.Should().BeTrue(part1EvsAfter.SafeSummary);
        part1EvsAfter.Value!.Events.Should().HaveCount(part1EventsBeforeRound2);

        var turn1EvsAfter = await c3.EventsAsync(new InternalCellEventsRequest { RunId = runId, Caller = ScriptCaller, ElsaInstanceId = turn1Id });
        turn1EvsAfter.Ok.Should().BeTrue(turn1EvsAfter.SafeSummary);
        turn1EvsAfter.Value!.Events.Should().HaveCount(turn1EventsBeforeRound2);

        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, part1Id, "nothing_open",
            new[] { "open_part", "draft_turn", "check_draft" }, new[] { turn1Id });
        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, part2Id, "answered",
            new[] { "open_part", "draft_turn", "check_draft", "save_answer" }, new[] { turn2Id },
            expectedResumes: new[] { (part2Wait.WaitId, "answer", AnsweredBy.User) });
        await AssertCompletedInstanceAsync(c3, db.ConnectionString, runId, mainId, "written",
            new[] { "prepare", "ask_part", "write", "ask_part", "write" }, new[] { part1Id, part2Id });

        tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(2);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "open_part").Should().Be(2);
        tracker.Count(PostgresKillHarness.SamplePartFlowId, "save_answer").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "get_prompt").Should().Be(2);
    }

    // ── Script 16: write -> again eleven times, then go_on grants ten more ──

    [Test]
    [Category("RealKillNestedScriptsB")]
    public async Task Script16_WriteAgainElevenTimes_AsksManyRoundsAndGoOnGrantsTenMoreFree()
    {
        await using var db = await _harness.CreateTestDbAsync("sc16_loop");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-sc16-loop";
        var tracker = new StepTracker();

        await using var server = RealCellServerProcess.Start(db.ConnectionString, key, resumeUnclaimed: false);
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);

        var atPrepare = await MustOk(client.StartAsync(StartMainReq(runId, "t-sc16")));
        tracker.RecordExecute(PostgresKillHarness.SampleMainFlowId, atPrepare, "prepare");
        var mainId = atPrepare.ElsaInstanceId;

        var mainWaitingPart = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atPrepare, "prepare", PassReceipt())));

        var seenPartIds = new HashSet<string>(StringComparer.Ordinal);
        var seenTurnIds = new HashSet<string>(StringComparer.Ordinal);

        // First 10 write -> again transitions loop back to ask_part without asking.
        for (var round = 1; round <= 10; round++)
        {
            var (partId, turnId, atWrite) = await RunOnePartRoundToWriteAsync(client, runId, mainWaitingPart, tracker);
            seenPartIds.Add(partId).Should().BeTrue($"round {round} must spawn a new sample-part");
            seenTurnIds.Add(turnId).Should().BeTrue($"round {round} must spawn a new sample-turn");

            mainWaitingPart = await MustOk(client.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("again"))));
            ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
        }

        // Eleventh write -> again hits loop cap and asks many_rounds (never ends by itself).
        var (part11Id, turn11Id, atWrite11) = await RunOnePartRoundToWriteAsync(client, runId, mainWaitingPart, tracker);
        seenPartIds.Add(part11Id).Should().BeTrue();
        seenTurnIds.Add(turn11Id).Should().BeTrue();

        var manyRounds1 = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite11, "write", ResultReceipt("again"))));
        var wait1 = ExpectNoTimeoutAsk(manyRounds1, "write", "many_rounds", "go_on", "stop");
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, mainId)).Should().Be("Running");

        // Choosing go_on resets part_again and starts sample-part again.
        mainWaitingPart = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, manyRounds1, wait1.WaitId, "go_on", AnsweredBy.User, answer: null)));
        ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);

        // Next 10 write -> again transitions (rounds 12..21) are free without asking.
        for (var round = 12; round <= 21; round++)
        {
            var (partId, turnId, atWrite) = await RunOnePartRoundToWriteAsync(client, runId, mainWaitingPart, tracker);
            seenPartIds.Add(partId).Should().BeTrue($"round {round} must spawn a new sample-part");
            seenTurnIds.Add(turnId).Should().BeTrue($"round {round} must spawn a new sample-turn");

            mainWaitingPart = await MustOk(client.NextStepAsync(
                NextReq(ScriptCaller, runId, atWrite, "write", ResultReceipt("again"))));
            ExpectSingleSpawn(mainWaitingPart, "ask_part", PostgresKillHarness.SamplePartFlowId, "open_part", tracker);
        }

        // Round 22's write -> again asks many_rounds a second time; run still has not ended by itself.
        var (part22Id, turn22Id, atWrite22) = await RunOnePartRoundToWriteAsync(client, runId, mainWaitingPart, tracker);
        seenPartIds.Add(part22Id).Should().BeTrue();
        seenTurnIds.Add(turn22Id).Should().BeTrue();

        var manyRounds2 = await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite22, "write", ResultReceipt("again"))));
        var wait2 = ExpectNoTimeoutAsk(manyRounds2, "write", "many_rounds", "go_on", "stop");
        wait2.WaitId.Should().NotBe(wait1.WaitId);
        (await PostgresKillHarness.GetInstanceStatusAsync(db.ConnectionString, mainId)).Should().Be("Running");

        // Go on once more and finish with write -> done so the full lifecycle completes cleanly.
        mainWaitingPart = await MustOk(client.RespondAsync(
            RespondReq(ScriptCaller, runId, manyRounds2, wait2.WaitId, "go_on", AnsweredBy.User, answer: null)));
        var (part23Id, turn23Id, atWrite23) = await RunOnePartRoundToWriteAsync(client, runId, mainWaitingPart, tracker);
        seenPartIds.Add(part23Id).Should().BeTrue();
        seenTurnIds.Add(turn23Id).Should().BeTrue();

        (await MustOk(client.NextStepAsync(
            NextReq(ScriptCaller, runId, atWrite23, "write", ResultReceipt("done")))))
            .Decision.Should().BeOfType<InternalCellDecision.Complete>();

        seenPartIds.Should().HaveCount(23);
        seenTurnIds.Should().HaveCount(23);
        var expectedAllIds = new[] { mainId }.Concat(seenPartIds).Concat(seenTurnIds).ToList();
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().HaveCount(47, "1 main + 23 parts + 23 turns")
            .And.BeEquivalentTo(expectedAllIds, "exact persisted instance set must match all 23 rounds");
        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, mainId))
            .Should().BeEquivalentTo(seenPartIds);
        foreach (var partId in seenPartIds)
        {
            var partChildren = await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, partId);
            partChildren.Should().ContainSingle().Which.Should().BeOneOf(seenTurnIds);
        }

        var expectedMainStages = new List<string> { "prepare" };
        for (var i = 0; i < 23; i++)
        {
            expectedMainStages.Add("ask_part");
            expectedMainStages.Add("write");
        }
        await AssertCompletedInstanceAsync(client, db.ConnectionString, runId, mainId, "written",
            expectedMainStages, seenPartIds,
            expectedResumes: new[]
            {
                (wait1.WaitId, "go_on", AnsweredBy.User),
                (wait2.WaitId, "go_on", AnsweredBy.User),
            });

        tracker.Count(PostgresKillHarness.SampleMainFlowId, "prepare").Should().Be(1);
        tracker.Count(PostgresKillHarness.SampleMainFlowId, "write").Should().Be(23);
    }
}
