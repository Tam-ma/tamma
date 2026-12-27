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
    private static readonly string[] InnerV100Stages = { "task_first", "task_second" };
    private static readonly string[] InnerV110Stages = { "task_v2_first", "task_v2_extra", "task_v2_last" };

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
    private BrainFlowFile[] _listAFlows = null!;
    private BrainFlowFile[] _listBAndCFlows = null!;
    private string _expectedInnerV100Sha256 = null!;
    private string _expectedInnerV110Sha256 = null!;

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

    private static async Task<BrainReleaseManifest> AssertActiveFlowListSeqAsync(
        SignedBridgeHttpClient client, long expectedSeq, TimeSpan? timeout = null)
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
                return manifest;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Timed out waiting for flow list seq {expectedSeq} (health seq={lastHealthSeq}, fail={lastHealthFail}; manifest seq={lastManifestSeq}, fail={lastManifestFail}).");
    }

    private void AssertManifestHasBothInnerVersions(BrainReleaseManifest manifest)
    {
        var innerEntries = manifest.Flows
            .Where(f => f.FlowId == PostgresKillHarness.SampleTaskInnerFlowId)
            .OrderBy(f => f.Version, StringComparer.Ordinal)
            .ToList();
        innerEntries.Select(f => f.Version).Should().Equal(new[] { "1.0.0", "1.1.0" },
            "manifest should list both sample-task-inner@1.0.0 and sample-task-inner@1.1.0");
        innerEntries.Single(f => f.Version == "1.0.0").Sha256.Should().Be(_expectedInnerV100Sha256);
        innerEntries.Single(f => f.Version == "1.1.0").Sha256.Should().Be(_expectedInnerV110Sha256);
    }

    private async Task<BrainReleaseManifest> SwitchFlowListLiveAsync(
        SignedBridgeHttpClient client,
        LocalSignedFlowRelay.IndexFetchGate gate,
        long targetSeq,
        IReadOnlyList<BrainFlowFile> targetFlows,
        IReadOnlySet<string>? disabledFlowIds)
    {
        await gate.WaitForServerFetchAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        _relay.PublishList(targetSeq, targetFlows, disabledFlowIds);
        await gate.ReleaseAndWaitServedAsync().ConfigureAwait(false);
        return await AssertActiveFlowListSeqAsync(client, targetSeq).ConfigureAwait(false);
    }

    private FlowStoreRelayConfig StoreConfig() => _relay.CreateConfig(_testStoreServerDll);

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        PostgresKillHarness.RequireAdminConnectionString();
        _testStoreServerDll = RealCellServerProcess.ResolveTestStoreServerDllPath();
        var signingKey = LocalSignedFlowRelay.LoadSigningKey(_testStoreServerDll);
        _listAFlows = PostgresKillHarness.BuildAllTestFlows();
        _listBAndCFlows = PostgresKillHarness.BuildFlowListWithInnerV110(_listAFlows);

        var innerV100 = _listAFlows.Single(f => f.FlowId == PostgresKillHarness.SampleTaskInnerFlowId && f.Version == FlowSemVer.Parse("1.0.0"));
        var innerV110 = _listBAndCFlows.Single(f => f.FlowId == PostgresKillHarness.SampleTaskInnerFlowId && f.Version == FlowSemVer.Parse("1.1.0"));
        _expectedInnerV100Sha256 = StoreText.Sha256Of(Encoding.UTF8.GetBytes(innerV100.Json));
        _expectedInnerV110Sha256 = StoreText.Sha256Of(Encoding.UTF8.GetBytes(innerV110.Json));
        _expectedInnerV110Sha256.Should().NotBe(_expectedInnerV100Sha256);

        _relay = await LocalSignedFlowRelay.StartAsync(signingKey).ConfigureAwait(false);
        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);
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

    // ── Script 1: switch list (adding child 1.1.0 + disabling) before child start, kill + restart, finish with pinned 1.0.0 child ──

    [Test]
    public async Task Script01_SwitchFlowListBeforeChildStart_KillAndRestart_FinishesWithPinnedChild()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s1");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s1";

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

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
            pinnedInner.Sha256.Should().Be(_expectedInnerV100Sha256);
            pinnedInner.DefinitionVersionId.Should().NotBeNullOrWhiteSpace();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { atOuterFirst.ElsaInstanceId }, "only the outer run should exist before the list switch");

            var manifestB1 = await SwitchFlowListLiveAsync(client1, gate, ListBSeq, _listBAndCFlows, ListBDisabled);
            AssertManifestHasBothInnerVersions(manifestB1);

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { atOuterFirst.ElsaInstanceId }, "only the outer run should exist right after the list switch");

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s1-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        var manifestB2 = await AssertActiveFlowListSeqAsync(client2, ListBSeq);
        AssertManifestHasBothInnerVersions(manifestB2);

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { atOuterFirst.ElsaInstanceId }, "only the outer run should exist after restart before reporting outer_first");

        // Confirm list B is actively enforced on the restarted server before advancing the existing run.
        var freshRefused = await client2.StartAsync(StartReq("rk-flowlist-s1-fresh", PostgresKillHarness.SampleOuterFlowId, "t-fl-s1-fresh"));
        (freshRefused.StatusCode, freshRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { atOuterFirst.ElsaInstanceId }, "refused fresh start must leave only the outer run before reporting outer_first");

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
        childMeta.FlowVersion.Should().Be("1.0.0");
        childMeta.FlowSha256.Should().Be(_expectedInnerV100Sha256);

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
            InnerV100Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script01] seq={ListASeq}->{ListBSeq}->{ListBSeq}; manifestInner=1.0.0+1.1.0; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; pinnedVer={pinnedInner.Version}; pinnedSha={pinnedInner.Sha256}; pinnedDefVerId={pinnedInner.DefinitionVersionId}; childVer={childMeta.FlowVersion}; childSha={childMeta.FlowSha256}; childDefVerId={childMeta.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second; freshRefused={freshRefused.StatusCode}:{freshRefused.ErrorCode}; firstReplay={firstReplay.StatusCode}:{firstReplay.ErrorCode}");
    }

    // ── Script 2: switch list before child start, child starts on pinned 1.0.0, kill before child's first step reported ──

    [Test]
    public async Task Script02_SwitchFlowListBeforeChildStart_KillAfterChildStart_KeepsSingleChildAndFinishes()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s2");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s2";

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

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
            pinnedInner.Sha256.Should().Be(_expectedInnerV100Sha256);

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { atOuterFirst.ElsaInstanceId });

            var manifestB1 = await SwitchFlowListLiveAsync(client1, gate, ListBSeq, _listBAndCFlows, ListBDisabled);
            AssertManifestHasBothInnerVersions(manifestB1);

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { atOuterFirst.ElsaInstanceId });

            outerWaitingInner = await MustOk(client1.NextStepAsync(
                NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));
            var spawnBody = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
            spawnBody.StageId.Should().Be("run_inner");
            innerSpawn = spawnBody.Children.Should().ContainSingle().Subject;
            innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
            innerSpawn.Step.StageId.Should().Be("task_first");

            var childMetaBefore = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
            childMetaBefore.Should().NotBeNull();
            childMetaBefore!.DefinitionVersionId.Should().Be(pinnedInner.DefinitionVersionId);
            childMetaBefore.FlowVersion.Should().Be("1.0.0");
            childMetaBefore.FlowSha256.Should().Be(_expectedInnerV100Sha256);

            var childSnapBefore = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
            childSnapBefore.Should().NotBeNull();
            childCreatedAt = childSnapBefore!.CreatedAt;

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s2-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        var manifestB2 = await AssertActiveFlowListSeqAsync(client2, ListBSeq);
        AssertManifestHasBothInnerVersions(manifestB2);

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
        childMeta.FlowVersion.Should().Be("1.0.0");
        childMeta.FlowSha256.Should().Be(_expectedInnerV100Sha256);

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
            InnerV100Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script02] seq={ListASeq}->{ListBSeq}->{ListBSeq}; manifestInner=1.0.0+1.1.0; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; childBm={innerSpawn.BookmarkToken}; pinnedVer={pinnedInner.Version}; pinnedSha={pinnedInner.Sha256}; pinnedDefVerId={pinnedInner.DefinitionVersionId}; childVer={childMeta.FlowVersion}; childSha={childMeta.FlowSha256}; childDefVerId={childMeta.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second; freshRefused={freshRefused.StatusCode}:{freshRefused.ErrorCode}; taskFirstReplay={taskFirstReplay.StatusCode}:{taskFirstReplay.ErrorCode}");
    }

    // ── Script 3: list B active refuses sample-task and sample-outer with 409, 0 DB runs, catalog available=false ──

    [Test]
    public async Task Script03_DisabledFlowList_RefusesStartsAndMarksCatalogUnavailable()
    {
        // Control under list A: neither flow is refused and both are available in the catalog.
        await using (var dbA = await _harness.CreateTestDbAsync("fl_s3_a"))
        {
            var keyA = RealCellServerProcess.CreateTestCellKey();
            _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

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
        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

        using var gateB = _relay.HoldNextIndexFetch();
        await using var serverB = RealCellServerProcess.Start(
            dbB.ConnectionString, keyB, resumeUnclaimed: false, cellId: "rk-fl-s3-b", flowStore: StoreConfig());
        await serverB.WaitReadyAsync();
        using var clientB = new SignedBridgeHttpClient(serverB);
        await AssertActiveFlowListSeqAsync(clientB, ListASeq);

        var manifestB = await SwitchFlowListLiveAsync(clientB, gateB, ListBSeq, _listBAndCFlows, ListBDisabled);
        AssertManifestHasBothInnerVersions(manifestB);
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

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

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

        var outerEventsBefore = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = outerRunId,
            Caller = FlowListCaller,
            ElsaInstanceId = outerStarted.ElsaInstanceId,
        });
        outerEventsBefore.Ok.Should().BeTrue(outerEventsBefore.SafeSummary);
        outerEventsBefore.Value!.HistoryIncomplete.Should().NotBe(true);

        var taskEventsBefore = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = taskRunId,
            Caller = FlowListCaller,
            ElsaInstanceId = taskStarted.ElsaInstanceId,
        });
        taskEventsBefore.Ok.Should().BeTrue(taskEventsBefore.SafeSummary);
        taskEventsBefore.Value!.HistoryIncomplete.Should().NotBe(true);

        var manifestB = await SwitchFlowListLiveAsync(client, gate, ListBSeq, _listBAndCFlows, ListBDisabled);
        AssertManifestHasBothInnerVersions(manifestB);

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

        var outerEventsAfter = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = outerRunId,
            Caller = FlowListCaller,
            ElsaInstanceId = outerStarted.ElsaInstanceId,
        });
        outerEventsAfter.Ok.Should().BeTrue(outerEventsAfter.SafeSummary);
        outerEventsAfter.Value!.HistoryIncomplete.Should().NotBe(true);
        outerEventsAfter.Value.Events.Should().BeEquivalentTo(outerEventsBefore.Value.Events, opt => opt.WithStrictOrdering());
        outerEventsAfter.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunStarted).Should().Be(1);
        outerEventsAfter.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.StageChanged).Should().Be(1);

        var taskEventsAfter = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = taskRunId,
            Caller = FlowListCaller,
            ElsaInstanceId = taskStarted.ElsaInstanceId,
        });
        taskEventsAfter.Ok.Should().BeTrue(taskEventsAfter.SafeSummary);
        taskEventsAfter.Value!.HistoryIncomplete.Should().NotBe(true);
        taskEventsAfter.Value.Events.Should().BeEquivalentTo(taskEventsBefore.Value.Events, opt => opt.WithStrictOrdering());
        taskEventsAfter.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.RunStarted).Should().Be(1);
        taskEventsAfter.Value.Events.Count(e => e.Kind == DesktopRunEventKinds.StageChanged).Should().Be(1);

        TestContext.Progress.WriteLine(
            $"[Script04] seq={ListASeq}->{ListBSeq}; replayedOuter={outerReplayed.ElsaInstanceId} (200); replayedTask={taskReplayed.ElsaInstanceId} (200); newOuter={outerNewRefused.StatusCode}:{outerNewRefused.ErrorCode}; newTask={taskNewRefused.StatusCode}:{taskNewRefused.ErrorCode}; dbRows={initialIds.Length}");
    }

    // ── Script 5: higher list number with everything on allows new sample-outer run on child 1.1.0 ──

    [Test]
    public async Task Script05_ReEnabledFlowList_AllowsNewOuterRunAndFinishes()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s5");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s5-enabled";

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

        // Step 1: Move to list B (seq 2, adding child 1.1.0 + disabling) and confirm sample-outer is refused.
        using (var gateB = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s5-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            var manifestB1 = await SwitchFlowListLiveAsync(client1, gateB, ListBSeq, _listBAndCFlows, ListBDisabled);
            AssertManifestHasBothInnerVersions(manifestB1);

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
        var manifestB2 = await AssertActiveFlowListSeqAsync(client2, ListBSeq);
        AssertManifestHasBothInnerVersions(manifestB2);

        var stillRefused = await client2.StartAsync(StartReq("rk-flowlist-s5-b2", PostgresKillHarness.SampleOuterFlowId, "t-fl-s5-b2"));
        (stillRefused.StatusCode, stillRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var manifestC = await SwitchFlowListLiveAsync(client2, gateC, ListCSeq, _listBAndCFlows, disabledFlowIds: null);
        AssertManifestHasBothInnerVersions(manifestC);

        var catalogC = await client2.CatalogAsync(CatalogReq());
        catalogC.Ok.Should().BeTrue(catalogC.SafeSummary);
        catalogC.Value!.Workflows.Single(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Available.Should().BeTrue();
        catalogC.Value.Workflows.Single(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Available.Should().BeTrue();

        // sample-outer@1.0.0 declares sub_flow version range "^1.0.0" and list C's index pins
        // calls["sample-task-inner"] = "1.1.0". By BrainFlowSubflows.PinOf, a new run resolves the
        // index's pin matching that range, so this new run must pin and execute sample-task-inner@1.1.0
        // (task_v2_first -> task_v2_extra -> task_v2_last).
        var atOuterFirst = await MustOk(client2.StartAsync(StartReq(runId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s5-c")));
        ExpectExecute(atOuterFirst, "outer_first");

        var outerMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, atOuterFirst.ElsaInstanceId);
        outerMeta.Should().NotBeNull();
        var pinnedInner = outerMeta!.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
        pinnedInner.Version.Should().Be("1.1.0");
        pinnedInner.Sha256.Should().Be(_expectedInnerV110Sha256);

        var outerWaitingInner = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));
        var innerSpawn = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().ContainSingle().Subject;
        innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        var atV2First = AsChildEnvelope(innerSpawn, outerWaitingInner);
        ExpectExecute(atV2First, "task_v2_first");

        var childMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
        childMeta.Should().NotBeNull();
        childMeta!.DefinitionVersionId.Should().Be(pinnedInner.DefinitionVersionId);
        childMeta.FlowVersion.Should().Be("1.1.0");
        childMeta.FlowSha256.Should().Be(_expectedInnerV110Sha256);

        var atV2Extra = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atV2First, "task_v2_first", WorkReceipt())));
        ExpectExecute(atV2Extra, "task_v2_extra");

        var atV2Last = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atV2Extra, "task_v2_extra", WorkReceipt())));
        ExpectExecute(atV2Last, "task_v2_last");

        var innerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atV2Last, "task_v2_last", WorkReceipt())));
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
            InnerV110Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script05] seq={ListASeq}->{ListBSeq}->{ListCSeq}; duringB={stillRefused.StatusCode}:{stillRefused.ErrorCode}; underC=200; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; childVer={childMeta.FlowVersion}; childSha={childMeta.FlowSha256}; childDefVerId={childMeta.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_v2_first->task_v2_extra->task_v2_last");
    }

    // ── Script 6: child starts and first step is reported under list A, THEN list switches to B, kill + restart, finishes ──

    [Test]
    public async Task Script06_ChildStartedAndFirstStepReported_ThenSwitchFlowList_KillAndRestart_Finishes()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s6");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string runId = "rk-flowlist-s6";

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

        InternalCellDirectiveResponse atOuterFirst;
        InternalCellDirectiveResponse outerWaitingInner;
        InternalChildSpawn innerSpawn;
        InternalCellDirectiveResponse atTaskSecond;
        PostgresKillHarness.PinnedSubflowSnapshot pinnedInner;
        DateTimeOffset childCreatedAt;

        using (var gate = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s6-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            atOuterFirst = await MustOk(client1.StartAsync(StartReq(runId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s6")));
            ExpectExecute(atOuterFirst, "outer_first");

            var outerMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, atOuterFirst.ElsaInstanceId);
            outerMeta.Should().NotBeNull();
            pinnedInner = outerMeta!.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
            pinnedInner.Version.Should().Be("1.0.0");
            pinnedInner.Sha256.Should().Be(_expectedInnerV100Sha256);

            // Child starts under list A and its first step (task_first) is reported BEFORE switching to list B.
            outerWaitingInner = await MustOk(client1.NextStepAsync(
                NextReq(FlowListCaller, runId, atOuterFirst, "outer_first", WorkReceipt())));
            var spawnBody = outerWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
            spawnBody.StageId.Should().Be("run_inner");
            innerSpawn = spawnBody.Children.Should().ContainSingle().Subject;
            innerSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
            var atTaskFirst = AsChildEnvelope(innerSpawn, outerWaitingInner);
            ExpectExecute(atTaskFirst, "task_first");

            atTaskSecond = await MustOk(client1.NextStepAsync(
                NextReq(FlowListCaller, runId, atTaskFirst, "task_first", WorkReceipt())));
            ExpectExecute(atTaskSecond, "task_second");

            var childSnapBefore = await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
            childSnapBefore.Should().NotBeNull();
            childCreatedAt = childSnapBefore!.CreatedAt;

            var treeBefore = new[] { atOuterFirst.ElsaInstanceId, innerSpawn.ElsaInstanceId };
            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEquivalentTo(treeBefore);

            // Switch to list B (adding child 1.1.0 + disabling) AFTER child started and task_first was reported.
            var manifestB1 = await SwitchFlowListLiveAsync(client1, gate, ListBSeq, _listBAndCFlows, ListBDisabled);
            AssertManifestHasBothInnerVersions(manifestB1);

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s6-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        var manifestB2 = await AssertActiveFlowListSeqAsync(client2, ListBSeq);
        AssertManifestHasBothInnerVersions(manifestB2);

        var freshRefused = await client2.StartAsync(StartReq("rk-flowlist-s6-fresh", PostgresKillHarness.SampleOuterFlowId, "t-fl-s6-fresh"));
        (freshRefused.StatusCode, freshRefused.ErrorCode).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));

        var tree = new[] { atOuterFirst.ElsaInstanceId, innerSpawn.ElsaInstanceId };
        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString)).Should().BeEquivalentTo(tree);
        (await PostgresKillHarness.GetInstanceSnapshotAsync(db.ConnectionString, innerSpawn.ElsaInstanceId))!.CreatedAt
            .Should().Be(childCreatedAt);

        var childMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, innerSpawn.ElsaInstanceId);
        childMeta.Should().NotBeNull();
        childMeta!.DefinitionVersionId.Should().Be(pinnedInner.DefinitionVersionId);
        childMeta.FlowVersion.Should().Be("1.0.0");
        childMeta.FlowSha256.Should().Be(_expectedInnerV100Sha256);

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
        contChild.BookmarkToken.Should().Be(atTaskSecond.BookmarkToken);
        contChild.Step.StageId.Should().Be("task_second");

        var childCont = await MustOk(client2.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId,
            Caller = FlowListCaller,
            ElsaInstanceId = innerSpawn.ElsaInstanceId,
        }));
        childCont.ElsaInstanceId.Should().Be(innerSpawn.ElsaInstanceId);
        childCont.BookmarkToken.Should().Be(atTaskSecond.BookmarkToken);
        ExpectExecute(childCont, "task_second");

        // Replaying task_first's already-consumed bookmark is refused.
        var taskFirstReplay = await client2.NextStepAsync(
            NextReq(FlowListCaller, runId, AsChildEnvelope(innerSpawn, outerWaitingInner), "task_first", WorkReceipt()));
        (taskFirstReplay.StatusCode, taskFirstReplay.ErrorCode).Should().Be((409, "stale_bookmark"));

        var innerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, childCont, "task_second", WorkReceipt())));
        innerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var atOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, runId, outerCont, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = innerSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(atOuterLast, "outer_last");

        var outerComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, runId, atOuterLast, "outer_last", WorkReceipt())));
        outerComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, innerSpawn.ElsaInstanceId,
            InnerV100Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, runId, atOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: tree);

        TestContext.Progress.WriteLine(
            $"[Script06] seq={ListASeq}->{ListBSeq}->{ListBSeq}; manifestInner=1.0.0+1.1.0; outer={atOuterFirst.ElsaInstanceId}; child={innerSpawn.ElsaInstanceId}; taskSecondBm={atTaskSecond.BookmarkToken}; childVer={childMeta.FlowVersion}; childSha={childMeta.FlowSha256}; childDefVerId={childMeta.DefinitionVersionId}; outerSteps=outer_first->run_inner->outer_last; childSteps=task_first->task_second; freshRefused={freshRefused.StatusCode}:{freshRefused.ErrorCode}; taskFirstReplay={taskFirstReplay.StatusCode}:{taskFirstReplay.ErrorCode}");
    }

    // ── Script 7: outer open under list A, switch to enabled list C (child 1.1.0 enabled), kill + restart; open run uses 1.0.0, new run uses 1.1.0 ──

    [Test]
    public async Task Script07_SwitchToEnabledFlowListWithNewerChild_KillAndRestart_OpenRunUsesPinnedChildAndNewRunUsesNewer()
    {
        await using var db = await _harness.CreateTestDbAsync("fl_s7");
        var key = RealCellServerProcess.CreateTestCellKey();
        const string openRunId = "rk-flowlist-s7-open";
        const string freshRunId = "rk-flowlist-s7-fresh";

        _relay.PublishList(ListASeq, _listAFlows, disabledFlowIds: null);

        InternalCellDirectiveResponse openAtOuterFirst;
        PostgresKillHarness.PinnedSubflowSnapshot openPinnedInner;

        using (var gate = _relay.HoldNextIndexFetch())
        await using (var server1 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s7-a", flowStore: StoreConfig()))
        {
            await server1.WaitReadyAsync();
            using var client1 = new SignedBridgeHttpClient(server1);
            await AssertActiveFlowListSeqAsync(client1, ListASeq);

            openAtOuterFirst = await MustOk(client1.StartAsync(StartReq(openRunId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s7-open")));
            ExpectExecute(openAtOuterFirst, "outer_first");

            var openOuterMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, openAtOuterFirst.ElsaInstanceId);
            openOuterMeta.Should().NotBeNull();
            openPinnedInner = openOuterMeta!.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
            openPinnedInner.Version.Should().Be("1.0.0");
            openPinnedInner.Sha256.Should().Be(_expectedInnerV100Sha256);
            openPinnedInner.DefinitionVersionId.Should().NotBeNullOrWhiteSpace();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { openAtOuterFirst.ElsaInstanceId });

            // Switch live to list C (seq 3): sample-task-inner@1.1.0 is added and all flows remain enabled.
            var manifestC1 = await SwitchFlowListLiveAsync(client1, gate, ListCSeq, _listBAndCFlows, disabledFlowIds: null);
            AssertManifestHasBothInnerVersions(manifestC1);

            var catalogC1 = await client1.CatalogAsync(CatalogReq());
            catalogC1.Ok.Should().BeTrue(catalogC1.SafeSummary);
            catalogC1.Value!.Workflows.Single(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Available.Should().BeTrue();
            catalogC1.Value.Workflows.Single(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Available.Should().BeTrue();

            (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
                .Should().Equal(new[] { openAtOuterFirst.ElsaInstanceId });

            await server1.SigKillAsync();
        }

        await using var server2 = RealCellServerProcess.Start(
            db.ConnectionString, key, resumeUnclaimed: false, cellId: "rk-fl-s7-b", flowStore: StoreConfig());
        await server2.WaitReadyAsync();
        using var client2 = new SignedBridgeHttpClient(server2);
        var manifestC2 = await AssertActiveFlowListSeqAsync(client2, ListCSeq);
        AssertManifestHasBothInnerVersions(manifestC2);

        var catalogC2 = await client2.CatalogAsync(CatalogReq());
        catalogC2.Ok.Should().BeTrue(catalogC2.SafeSummary);
        catalogC2.Value!.Workflows.Single(w => w.Id == PostgresKillHarness.SampleTaskFlowId).Available.Should().BeTrue();
        catalogC2.Value.Workflows.Single(w => w.Id == PostgresKillHarness.SampleOuterFlowId).Available.Should().BeTrue();

        (await PostgresKillHarness.GetAllInstanceIdsAsync(db.ConnectionString))
            .Should().Equal(new[] { openAtOuterFirst.ElsaInstanceId });

        // Open run started under list A must still start and finish its pinned child 1.0.0.
        var openWaitingInner = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, openRunId, openAtOuterFirst, "outer_first", WorkReceipt())));
        var openFirstReplay = await client2.NextStepAsync(
            NextReq(FlowListCaller, openRunId, openAtOuterFirst, "outer_first", WorkReceipt()));
        (openFirstReplay.StatusCode, openFirstReplay.ErrorCode).Should().Be((409, "stale_bookmark"));

        var openChildSpawn = openWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().ContainSingle().Subject;
        openChildSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        var openAtTaskFirst = AsChildEnvelope(openChildSpawn, openWaitingInner);
        ExpectExecute(openAtTaskFirst, "task_first");

        var openChildMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, openChildSpawn.ElsaInstanceId);
        openChildMeta.Should().NotBeNull();
        openChildMeta!.DefinitionVersionId.Should().Be(openPinnedInner.DefinitionVersionId);
        openChildMeta.FlowVersion.Should().Be("1.0.0");
        openChildMeta.FlowSha256.Should().Be(_expectedInnerV100Sha256);

        var openAtTaskSecond = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, openRunId, openAtTaskFirst, "task_first", WorkReceipt())));
        ExpectExecute(openAtTaskSecond, "task_second");
        var openChildComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, openRunId, openAtTaskSecond, "task_second", WorkReceipt())));
        openChildComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var openAtOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, openRunId, openWaitingInner, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = openChildSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(openAtOuterLast, "outer_last");
        var openOuterComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, openRunId, openAtOuterLast, "outer_last", WorkReceipt())));
        openOuterComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // A fresh outer run started under enabled list C must pin and execute sample-task-inner@1.1.0.
        var freshAtOuterFirst = await MustOk(client2.StartAsync(StartReq(freshRunId, PostgresKillHarness.SampleOuterFlowId, "t-fl-s7-fresh")));
        ExpectExecute(freshAtOuterFirst, "outer_first");

        var freshOuterMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, freshAtOuterFirst.ElsaInstanceId);
        freshOuterMeta.Should().NotBeNull();
        var freshPinnedInner = freshOuterMeta!.PinnedSubflows[PostgresKillHarness.SampleTaskInnerFlowId];
        freshPinnedInner.Version.Should().Be("1.1.0");
        freshPinnedInner.Sha256.Should().Be(_expectedInnerV110Sha256);
        freshPinnedInner.DefinitionVersionId.Should().NotBe(openPinnedInner.DefinitionVersionId);

        var freshWaitingInner = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, freshRunId, freshAtOuterFirst, "outer_first", WorkReceipt())));
        var freshChildSpawn = freshWaitingInner.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children.Should().ContainSingle().Subject;
        freshChildSpawn.WorkflowId.Should().Be(PostgresKillHarness.SampleTaskInnerFlowId);
        var freshAtV2First = AsChildEnvelope(freshChildSpawn, freshWaitingInner);
        ExpectExecute(freshAtV2First, "task_v2_first");

        var freshChildMeta = await PostgresKillHarness.GetInstanceFlowMetadataAsync(db.ConnectionString, freshChildSpawn.ElsaInstanceId);
        freshChildMeta.Should().NotBeNull();
        freshChildMeta!.DefinitionVersionId.Should().Be(freshPinnedInner.DefinitionVersionId);
        freshChildMeta.FlowVersion.Should().Be("1.1.0");
        freshChildMeta.FlowSha256.Should().Be(_expectedInnerV110Sha256);

        var freshAtV2Extra = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, freshRunId, freshAtV2First, "task_v2_first", WorkReceipt())));
        ExpectExecute(freshAtV2Extra, "task_v2_extra");
        var freshAtV2Last = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, freshRunId, freshAtV2Extra, "task_v2_extra", WorkReceipt())));
        ExpectExecute(freshAtV2Last, "task_v2_last");
        var freshChildComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, freshRunId, freshAtV2Last, "task_v2_last", WorkReceipt())));
        freshChildComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var freshAtOuterLast = await MustOk(client2.NextStepAsync(NextReq(
            FlowListCaller, freshRunId, freshWaitingInner, "run_inner", WorkReceipt(),
            new() { new InternalChildResult { ElsaInstanceId = freshChildSpawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } })));
        ExpectExecute(freshAtOuterLast, "outer_last");
        var freshOuterComplete = await MustOk(client2.NextStepAsync(
            NextReq(FlowListCaller, freshRunId, freshAtOuterLast, "outer_last", WorkReceipt())));
        freshOuterComplete.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var allFour = new[]
        {
            openAtOuterFirst.ElsaInstanceId,
            openChildSpawn.ElsaInstanceId,
            freshAtOuterFirst.ElsaInstanceId,
            freshChildSpawn.ElsaInstanceId,
        };
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, openRunId, openChildSpawn.ElsaInstanceId,
            InnerV100Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, openRunId, openAtOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, freshRunId, freshChildSpawn.ElsaInstanceId,
            InnerV110Stages, expectedHumanResumes: 0, expectedChildren: 0);
        await AssertFinishedCleanlyAsync(
            client2, db.ConnectionString, FlowListCaller, freshRunId, freshAtOuterFirst.ElsaInstanceId,
            OuterStages, expectedHumanResumes: 0, expectedChildren: 1, expectedAllInstancesInDb: allFour);

        TestContext.Progress.WriteLine(
            $"[Script07] seq={ListASeq}->{ListCSeq}->{ListCSeq}; openOuter={openAtOuterFirst.ElsaInstanceId} child={openChildSpawn.ElsaInstanceId} ({openChildMeta.FlowVersion}/{openChildMeta.DefinitionVersionId}/{openChildMeta.FlowSha256}); freshOuter={freshAtOuterFirst.ElsaInstanceId} child={freshChildSpawn.ElsaInstanceId} ({freshChildMeta.FlowVersion}/{freshChildMeta.DefinitionVersionId}/{freshChildMeta.FlowSha256})");
    }
}
