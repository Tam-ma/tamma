using System.Net;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL tests exercising nested sample flows (<c>sample-task</c>,
/// <c>sample-task-inner</c>, and <c>sample-outer</c>) across signed flow list transitions delivered
/// through <see cref="LocalSignedFlowRelay"/>.
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillNestedFlowList")]
public class NestedFlowListRealKillTests
{
    private const long ListASeq = 1;
    private const long ListBSeq = 2;
    private const long ListCSeq = 3;

    private static readonly IReadOnlySet<string> ListBDisabled = new HashSet<string>(StringComparer.Ordinal)
    {
        PostgresKillHarness.SampleTaskFlowId,
        PostgresKillHarness.SampleTaskInnerFlowId,
    };

    private static readonly string[] OuterStages = { "outer_first", "run_inner", "outer_last" };
    private static readonly string[] InnerStages = { "task_first", "task_second" };

    private static readonly InternalCaller FlowListCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-flowlist",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private LocalSignedFlowRelay _relay = null!;
    private PostgresKillHarness _harness = null!;
    private string _testStoreServerDll = null!;
    private BrainFlowFile[] _allFlows = null!;
    private string _expectedInnerSha256 = null!;

    private static StepReceipt WorkReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        ExecutedRole = BrainRole.Developer,
    };

    private static InternalCellStartRequest StartReq(string runId, string workflowId, string threadId) => new()
    {
        RunId = runId,
        Caller = FlowListCaller,
        WorkflowId = workflowId,
        Issue = new IssueContext
        {
            Title = "Nested sample flow run",
            Summary = string.Empty,
            Labels = new(),
            Language = "csharp",
        },
        ProtocolVersion = "v3",
        RunContext = new RunContext
        {
            DeviceId = "dev-rk-flowlist-1",
            ThreadId = threadId,
            ProjectId = "proj-rk-flowlist-1",
            Origin = RunOrigin.Chat,
        },
        Capabilities = new() { BrainCellCapabilities.FullV3 },
    };

    private static InternalCellCatalogRequest CatalogReq() => new()
    {
        Caller = FlowListCaller,
        ProtocolVersion = "v3",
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

    private static async Task AssertActiveFlowListSeqAsync(SignedBridgeHttpClient client, long expectedSeq, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        long? lastHealthSeq = null;
        string? lastHealthFail = null;
        long? lastManifestSeq = null;
        string? lastManifestFail = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var health = await client.GetHealthAsync().ConfigureAwait(false);
            var manifest = await client.GetManifestAsync().ConfigureAwait(false);
            lastHealthSeq = health.FlowsSeq;
            lastHealthFail = health.FlowsLastFailure;
            lastManifestSeq = manifest.FlowStore?.Seq;
            lastManifestFail = manifest.FlowStore?.LastFailure;

            if (health.StatusCode == HttpStatusCode.OK
                && health.Ready
                && health.FlowsSeq == expectedSeq
                && health.FlowsLastFailure is null
                && manifest.FlowStore?.Seq == expectedSeq
                && manifest.FlowStore?.LastFailure is null)
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Timed out waiting for flow list seq {expectedSeq} (health seq={lastHealthSeq}, fail={lastHealthFail}; manifest seq={lastManifestSeq}, fail={lastManifestFail}).");
    }

    private async Task SwitchFlowListLiveAsync(
        SignedBridgeHttpClient client,
        LocalSignedFlowRelay.IndexFetchGate gate,
        long targetSeq,
        IReadOnlySet<string>? disabledFlowIds)
    {
        await gate.WaitForServerFetchAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        _relay.PublishList(targetSeq, _allFlows, disabledFlowIds);
        gate.Release();
        await AssertActiveFlowListSeqAsync(client, targetSeq).ConfigureAwait(false);
    }

    private FlowStoreRelayConfig StoreConfig() => _relay.CreateConfig(_testStoreServerDll);

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        PostgresKillHarness.RequireAdminConnectionString();
        _testStoreServerDll = RealCellServerProcess.ResolveTestStoreServerDllPath();
        var signingKey = LocalSignedFlowRelay.LoadSigningKey(_testStoreServerDll);
        _allFlows = PostgresKillHarness.BuildAllTestFlows();

        var innerFile = _allFlows.Single(f => f.FlowId == PostgresKillHarness.SampleTaskInnerFlowId);
        _expectedInnerSha256 = StoreText.Sha256Of(Encoding.UTF8.GetBytes(innerFile.Json));

        _relay = await LocalSignedFlowRelay.StartAsync(signingKey).ConfigureAwait(false);
        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);
        _harness = await PostgresKillHarness.CreateTestStoreTemplateAsync(_relay, _testStoreServerDll, ListASeq).ConfigureAwait(false);
    }

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null) await _harness.DisposeAsync().ConfigureAwait(false);
        if (_relay is not null) await _relay.DisposeAsync().ConfigureAwait(false);
    }

    // ── Script 1: switch list before child start, kill + restart, finish with pinned child ──

    [Test]
    public async Task Script01_SwitchFlowListBeforeChildStart_KillAndRestart_FinishesWithPinnedChild()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s1");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s1";

        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

        InternalCellDirectiveResponse atOuterFirst;
        PostgresKillHarness.PinnedSubflowSnapshot pinnedInner;

        using (var gate = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s1-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            atOuterFirst = await MustOk(client1.StartAsync(StartReq(runId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s1")));
            ExpectExecute(atOuterFirst, "outer_first");

            var outerMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, atOuterFirst.ElsaInstanceId);
            outerMeta.Should().NotBeNull();
            outerMeta!.PinnedSubflows.Should().ContainKey(PostgresKillHarness.SampleTaskInnerFlowId);
            pinnedInner = outerMeta.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
            pinnedInner.Version.Should().Be("1.0.0");
            pinnedInner.Sha256.Should().Be(_expectedInnerSha256);
            pinnedInner.DefinitionVersionId.Should().NotBeNullOrWhiteSpace();

            await SwitchFlowListLiveAsync(client1, gate, ListBSeq, ListBDisabled);

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s1-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        await AssertActiveFlowListSeqAsync(client2, ListBSeq);

        // Confirm list B is actively enforced on the restarted server before advancing the existing run.
        var freshRefused = await client2.StartAsync(StartReq("rk-flowlist-s1-fresh", PostgresKillHarness.SampleOuterFlowId, "t-fl-s1-fresh"));
        (freshRefused.StatusCode, freshRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var outerWaitingInner = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));

        var firstReplay = await client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt()));
        (firstReplay.StatusCode, firstReplay.ErrorCode).Should().Be((409, "stale_bookmark"));

        var spawnBody = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawnBody.StageId.Should().Be("run_inner");
        var innerSpawn = spawnBody.Children.Should().ContainSingle().Subject;
        innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        var atTaskFirst = AsChildEnvelope(innerSpawn, outerWaitingInner);
        ExpectExecute(atTaskFirst, "task_first");

        var childMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
        childMeta.Should().NotBeNull();
        childMeta!.DefinitionId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        childMeta.ParentInstanceId.Should().Be(atOuterFirst.ElsaInstanceId);
        childMeta.DefinitionVersionId.Should().Be(pinnedInner.DefinitionVersionId);
        childMeta.FlowVersion.Should().Be(pinnedInner.Version);
        childMeta.FlowSha256.Should().Be(pinnedInner.Sha256);

        var atTaskSecond = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atTaskFirst, "task_first", WorkReceipt())));
        ExpectExecute(atTaskSecond, "task_second");

        var innerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atTaskSecond, "task_second", WorkReceipt())));
        innerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, runId, outerWaitingInner, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = innerSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(atOuterLast, "outer_last");

        var outerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterLast, "outer_last", WorkReceipt())));
        outerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { atOuterFirst.ElsaInstanceId, innerSpawn.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, innerSpawn.ElsaInstanceId,
            InnerStages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script01] seq={ListASeq}->{ListBSeq}->{ListBSeq}; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; pinnedVer={pinnedInner.Version}; pinnedSha={pinnedInner.Sha256}; pinnedDefVerId={pinnedInner.DefinitionVersionId}; childVer={childMeta.FlowVersion}; childSha={childMeta.FlowSha256}; childDefVerId={childMeta.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second; freshRefused={freshRefused.StatusCode}:{freshRefused.ErrorCode}; firstReplay={firstReplay.StatusCode}:{firstReplay.ErrorCode}");
    }

    // ── Script 2: switch list, start child, kill before child's first step reported ──

    [Test]
    public async Task Script02_SwitchFlowListAfterChildStart_KillAndRestart_KeepsSingleChildAndFinishes()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s2");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s2";

        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

        InternalCellDirectiveResponse atOuterFirst;
        InternalCellDirectiveResponse outerWaitingInner;
        InternalChildSpawn innerSpawn;
        PostgresKillHarness.PinnedSubflowSnapshot pinnedInner;
        DateTimeOffset childCreatedAt;

        using (var gate = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s2-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            atOuterFirst = await MustOk(client1.StartAsync(StartReq(runId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s2")));
            ExpectExecute(atOuterFirst, "outer_first");

            var outerMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, atOuterFirst.ElsaInstanceId);
            outerMeta.Should().NotBeNull();
            pinnedInner = outerMeta!.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
            pinnedInner.Version.Should().Be("1.0.0");
            pinnedInner.Sha256.Should().Be(_expectedInnerSha256);

            await SwitchFlowListLiveAsync(client1, gate, ListBSeq, ListBDisabled);

            outerWaitingInner = await MustOk(client1.NextStepAsync(
                NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));
            var spawnBody = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
            spawnBody.StageId.Should().Be("run_inner");
            innerSpawn = spawnBody.Children.Should().ContainSingle().Subject;
            innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
            innerSpawn.Step.StageId.Should().Be("task_first");

            var childSnapBefore = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
            childSnapBefore.Should().NotBeNull();
            childCreatedAt = childSnapBefore!.CreatedAt;

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s2-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        await AssertActiveFlowListSeqAsync(client2, ListBSeq);

        // Confirm list B is actively enforced on the restarted server.
        var freshRefused = await client2.StartAsync(StartReq("rk-flowlist-s2-fresh", PostgresKillHarness.SampleOuterFlowId, "t-fl-s2-fresh"));
        (freshRefused.StatusCode, freshRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var outerCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FlowListCaller,
            ElsaInstanceId = atOuterFirst.ElsaInstanceId,
        }));
        outerCont.BookmarkToken.Should().Be(outerWaitingInner.BookmarkToken);
        var contBody = outerCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        contBody.StageId.Should().Be("run_inner");
        var contState = contBody.ChildStates.Should().ContainSingle().Subject;
        contState.ChildRunId.Should().Be(innerSpawn.ElsaInstanceId);
        contState.State.Should().Be(ChildRunState.Running);
        var contChild = contBody.Children.Should().ContainSingle().Subject;
        contChild.ElsaInstanceId.Should().Be(innerSpawn.ElsaInstanceId);
        contChild.BookmarkToken.Should().Be(innerSpawn.BookmarkToken);
        contChild.Step.StageId.Should().Be("task_first");

        var childCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FlowListCaller,
            ElsaInstanceId = innerSpawn.ElsaInstanceId,
        }));
        childCont.ElsaInstanceId.Should().Be(innerSpawn.ElsaInstanceId);
        childCont.BookmarkToken.Should().Be(innerSpawn.BookmarkToken);
        ExpectExecute(childCont, "task_first");

        (await PostgresKillHarness.GetChildInstanceIdsAsync(db.ConnectionString, atOuterFirst.ElsaInstanceId))
            .Should().Equal(new[] { innerSpawn.ElsaInstanceId });
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, innerSpawn.ElsaInstanceId))!.CreatedAt
            .Should().Be(childCreatedAt);
        var childMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
        childMeta.Should().NotBeNull();
        childMeta!.DefinitionVersionId.Should().Be(pinnedInner.DefinitionVersionId);
        childMeta.FlowVersion.Should().Be(pinnedInner.Version);
        childMeta.FlowSha256.Should().Be(pinnedInner.Sha256);

        var atTaskSecond = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, childCont, "task_first", WorkReceipt())));
        ExpectExecute(atTaskSecond, "task_second");
        var taskFirstReplay = await client2.NextStepAsync(
            NextReq(FlowListCaller, runId, childCont, "task_first", WorkReceipt()));
        (taskFirstReplay.StatusCode, taskFirstReplay.ErrorCode).Should().Be((409, "stale_bookmark"));

        var innerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atTaskSecond, "task_second", WorkReceipt())));
        innerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, runId, outerCont, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = innerSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(atOuterLast, "outer_last");

        var outerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterLast, "outer_last", WorkReceipt())));
        outerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { atOuterFirst.ElsaInstanceId, innerSpawn.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, innerSpawn.ElsaInstanceId,
            InnerStages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script02] seq={ListASeq}->{ListBSeq}->{ListBSeq}; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; childBm={innerSpawn.BookmarkToken}; pinnedVer={pinnedInner.Version}; pinnedSha={pinnedInner.Sha256}; pinnedDefVerId={pinnedInner.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second; freshRefused={freshRefused.StatusCode}:{freshRefused.ErrorCode}; taskFirstReplay={taskFirstReplay.StatusCode}:{taskFirstReplay.ErrorCode}");
    }

    // ── Script 3: list B active refuses sample-task and sample-outer with 409, 0 DB runs, catalog available=false ──

    [Test]
    public async Task Script03_DisabledFlowList_RefusesStartsAndMarksCatalogUnavailable()
    {
        // Control under list A: neither flow is refused and both are available in the catalog.
        await using (var dbA = await _harness.CreateTestDbAsync("fl_s3_a"))
        {
            var keyA = RealCellServerProcess.CreateTestCellKey();
            _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

            using var gateA = _relay.HoldNextIndexFetch();
            await using var serverA = RealCellServerProcess.Start(
                dbA.ConnectionString, keyA, resumeUnclaimed: false, cellId: "rk-fl-s3-a", flowStore: StoreConfig());
            await serverA.WaitReadyAsync();
            using var clientA = new SignedBridgeHttpClient(serverA);
            await AssertActiveFlowListSeqAsync(clientA, ListASeq);

            var catalogA = await clientA.CatalogAsync(CatalogReq());
            catalogA.Ok.Should().BeTrue(catalogA.SafeSummary);
            catalogA.Value!.Workflows.Single(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Available.Should().BeTrue();
            catalogA.Value.Workflows.Single(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Available.Should().BeTrue();
            catalogA.Value.Workflows.Should().NotContain(w => w.Id == PostgresKillHarness.SampleTaskInnerFlowId);

            var taskStartA = await MustOk(clientA.StartAsync(StartReq("rk-flowlist-s3-task-a", PostgresKillHarness.SampleTaskFlowId, "t-fl-s3-ta")));
            ExpectExecute(taskStartA, "task_first");
            var outerStartA = await MustOk(clientA.StartAsync(StartReq("rk-flowlist-s3-outer-a", PostgresKillHarness.SampleOuterFlowId, "t-fl-s3-oa")));
            ExpectExecute(outerStartA, "outer_first");

            (await PostgresKillHarness.GetAllInstanceIdsAsync(dbA.ConnectionString))
                .Should().BeEquivalentTo(new[] { taskStartA.ElsaInstanceId, outerStartA.ElsaInstanceId });

            gateA.Release();
            await serverA.SigTermAsync();
        }

        // Under list B on a clean database: both starts are refused with 409 WORKFLOW.NOT_AVAILABLE,
        // zero runs are persisted, and the catalog reports available=false for both.
        await using var dbB = await _harness.CreateTestDbAsync("fl_s3_b");
        var keyB = RealCellServerProcess.CreateTestCellKey();
        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

        using var gateB = _relay.HoldNextIndexFetch();
        await using var serverB = RealCellServerProcess.Start(
            dbB.ConnectionString, keyB, resumeUnclaimed: false, cellId: "rk-fl-s3-b", flowStore: StoreConfig());
        await serverB.WaitReadyAsync();
        using var clientB = new SignedBridgeHttpClient(serverB);
        await AssertActiveFlowListSeqAsync(clientB, ListASeq);

        await SwitchFlowListLiveAsync(clientB, gateB, ListBSeq, ListBDisabled);
        (await PostgresKillHarness.GetAllInstanceIdsAsync(dbB.ConnectionString)).Should().BeEmpty();

        var taskRefused = await clientB.StartAsync(StartReq("rk-flowlist-s3-task-b", PostgresKillHarness.SampleTaskFlowId, "t-fl-s3-tb"));
        (taskRefused.StatusCode, taskRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var outerRefused = await clientB.StartAsync(StartReq("rk-flowlist-s3-outer-b", PostgresKillHarness.SampleOuterFlowId, "t-fl-s3-ob"));
        (outerRefused.StatusCode, outerRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        (await PostgresKillHarness.GetAllInstanceIdsAsync(dbB.ConnectionString))
            .Should().BeEmpty("refused starts must not create workflow instances in PostgreSQL");

        var catalogB = await clientB.CatalogAsync(CatalogReq());
        catalogB.Ok.Should().BeTrue(catalogB.SafeSummary);
        var taskEntry = catalogB.Value!.Workflows.Should().ContainSingle(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Subject;
        var outerEntry = catalogB.Value.Workflows.Should().ContainSingle(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Subject;
        taskEntry.Available.Should().BeFalse();
        outerEntry.Available.Should().BeFalse();
        catalogB.Value.Workflows.Should().NotContain(w => w.Id == PostgresKillHarness.SampleTaskInnerFlowId);

        TestContext.Progress.WriteLine(
            $"[Script03] seq={ListASeq}->{ListBSeq}; listA(task=200 avail=True, outer=200 avail=True); listB(task={taskRefused.StatusCode}:{taskRefused.ErrorCode} avail={taskEntry.Available}, outer={outerRefused.StatusCode}:{outerRefused.ErrorCode} avail={outerEntry.Available}, dbRows=0)");
    }

    // ── Script 4: start replay under list B returns existing run; new run id is refused ──

    [Test]
    public async Task Script04_DisabledFlowList_ReplaysExistingStartAndRefusesNewRun()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s4");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string outerRunId = "rk-flowlist-s4-outer";
        const string taskRunId = "rk-flowlist-s4-task";

        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

        using var gate = _relay.HoldNextIndexFetch();
        await using var server = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s4", flowStore: StoreConfig());
        await server.WaitReadyAsync();
        using var client = new SignedBridgeHttpClient(server);
        await AssertActiveFlowListSeqAsync(client, ListASeq);

        var outerReq = StartReq(outerRunId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s4-outer");
        var taskReq = StartReq(taskRunId, PostgresKillHarness.SampleTaskFlowId, "t-fl-s4-task");

        var outerStarted = await MustOk(client.StartAsync(outerReq));
        ExpectExecute(outerStarted, "outer_first");
        var taskStarted = await MustOk(client.StartAsync(taskReq));
        ExpectExecute(taskStarted, "task_first");

        var initialIds = new[] { outerStarted.ElsaInstanceId, taskStarted.ElsaInstanceId };
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEquivalentTo(initialIds);

        await SwitchFlowListLiveAsync(client, gate, ListBSeq, ListBDisabled);

        // Same run ids under list B return the existing runs with no duplicates.
        var outerReplayed = await MustOk(client.StartAsync(outerReq));
        outerReplayed.ElsaInstanceId.Should().Be(outerStarted.ElsaInstanceId);
        outerReplayed.BookmarkToken.Should().Be(outerStarted.BookmarkToken);
        ExpectExecute(outerReplayed, "outer_first");

        var taskReplayed = await MustOk(client.StartAsync(taskReq));
        taskReplayed.ElsaInstanceId.Should().Be(taskStarted.ElsaInstanceId);
        taskReplayed.BookmarkToken.Should().Be(taskStarted.BookmarkToken);
        ExpectExecute(taskReplayed, "task_first");

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEquivalentTo(initialIds);

        // New run ids for the same flows under list B are refused.
        var outerNewRefused = await client.StartAsync(StartReq("rk-flowlist-s4-outer-new", PostgresKillHarness.SampleOuterFlowId, "t-fl-s4-on"));
        (outerNewRefused.StatusCode, outerNewRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var taskNewRefused = await client.StartAsync(StartReq("rk-flowlist-s4-task-new", PostgresKillHarness.SampleTaskFlowId, "t-fl-s4-tn"));
        (taskNewRefused.StatusCode, taskNewRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEquivalentTo(initialIds);

        TestContext.Progress.WriteLine(
            $"[Script04] seq={ListASeq}->{ListBSeq}; replayedOuter={outerReplayed.ElsaInstanceId} (200); replayedTask={taskReplayed.ElsaInstanceId} (200); newOuter={outerNewRefused.StatusCode}:{outerNewRefused.ErrorCode}; newTask={taskNewRefused.StatusCode}:{taskNewRefused.ErrorCode}; dbRows={initialIds.Length}");
    }

    // ── Script 5: higher list number with everything on allows new sample-outer run ──

    [Test]
    public async Task Script05_ReEnabledFlowList_AllowsNewOuterRunAndFinishes()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s5");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s5-enabled";

        _relay.PublishList(ListASeq, _allFlows, disabledFlowIds: null);

        // Step 1: Move to list B (seq 2) and confirm sample-outer is refused.
        using (var gateB = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s5-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            await SwitchFlowListLiveAsync(client1, gateB, ListBSeq, ListBDisabled);

            var refusedB = await client1.StartAsync(StartReq("rk-flowlist-s5-b1", PostgresKillHarness.SampleOuterFlowId, "t-fl-s5-b1"));
            (refusedB.StatusCode, refusedB.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));
            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEmpty();

            await server1.SigTermAsync();
        }

        // Step 2: Boot on kept list B (seq 2), confirm still refused, then switch live to list C (seq 3) with all flows on.
        using var gateC = _relay.HoldNextIndexFetch();
        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s5-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        await AssertActiveFlowListSeqAsync(client2, ListBSeq);

        var stillRefused = await client2.StartAsync(StartReq("rk-flowlist-s5-b2", PostgresKillHarness.SampleOuterFlowId, "t-fl-s5-b2"));
        (stillRefused.StatusCode, stillRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        await SwitchFlowListLiveAsync(client2, gateC, ListCSeq, disabledFlowIds: null);

        var catalogC = await client2.CatalogAsync(CatalogReq());
        catalogC.Ok.Should().BeTrue(catalogC.SafeSummary);
        catalogC.Value!.Workflows.Single(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Available.Should().BeTrue();
        catalogC.Value.Workflows.Single(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Available.Should().BeTrue();

        var atOuterFirst = await MustOk(client2.StartAsync(StartReq(runId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s5-c")));
        ExpectExecute(atOuterFirst, "outer_first");

        var outerWaitingInner = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));
        var innerSpawn = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().ContainSingle().Subject;
        innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        var atTaskFirst = AsChildEnvelope(innerSpawn, outerWaitingInner);
        ExpectExecute(atTaskFirst, "task_first");

        var atTaskSecond = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atTaskFirst, "task_first", WorkReceipt())));
        ExpectExecute(atTaskSecond, "task_second");

        var innerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atTaskSecond, "task_second", WorkReceipt())));
        innerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, runId, outerWaitingInner, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = innerSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(atOuterLast, "outer_last");

        var outerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterLast, "outer_last", WorkReceipt())));
        outerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var tree = new[] { atOuterFirst.ElsaInstanceId, innerSpawn.ElsaInstanceId };
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, innerSpawn.ElsaInstanceId,
            InnerStages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script05] seq={ListASeq}->{ListBSeq}->{ListCSeq}; duringB={stillRefused.StatusCode}:{stillRefused.ErrorCode}; underC=200; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second");
    }
}
