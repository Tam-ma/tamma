using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real PostgreSQL 16 integration tests for <see cref="BrainCellOverdueTimerService"/> and
/// <see cref="BrainCellTakeover"/> using the production <see cref="PostgresRunClaimFence"/> and
/// both EF Core fencing interceptors via <see cref="BrainCellPostgresTests.BuildPgHostAsync"/>
/// (runs in CI's PostgreSQL 16 job when <c>TAMMA_PG_TEST_CONN</c> is set).
/// </summary>
[TestFixture]
[Category("Postgres")]
public class OverdueTimerTakeoverPostgresTests
{
    private static string RequireConnStr()
    {
        var conn = Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar);
        if (string.IsNullOrWhiteSpace(conn))
            Assert.Ignore($"{BrainCellPostgresTests.ConnEnvVar} is not set.");
        return conn!;
    }

    private static List<string> RetryCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static BrainFlowFile RetryFlow(string id, int pauseSeconds) => SampleSubFlows.File(id, $$"""
    {
      "retry_backoff_seconds": [{{pauseSeconds}}],
      "stages": [
        { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
          "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile TwoStepFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "step_one", "title": "Step one", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "step_two"}, "failed": "escalate" }
        },
        { "stage_id": "step_two", "title": "Step two", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile NoDeadlineGateFlow(string id) => SampleSubFlows.File(
        id,
        BrainCellRoutesTests.Flow("",
            BrainCellRoutesTests.Gate("ask", """ "timeout": "none" """),
            BrainCellRoutesTests.S("after")),
        contract: null);

    private static BrainFlowFile SubFlowParent(string id, string childId) => SampleSubFlows.File(id, $$"""
    {
      "stages": [
        { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "run_child"}, "failed": "escalate" }
        },
        { "stage_id": "run_child", "title": "Run child", "role": "architect", "kind": "work",
          "sub_flow": { "workflow_id": "{{childId}}", "version": "1.0.0", "inputs": {} },
          "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" }
        }
      ]
    }
    """, contract: null);

    private static BrainFlowFile SubFlowChild(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "child_one", "title": "Child one", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "child_two"}, "failed": "escalate" }
        },
        { "stage_id": "child_two", "title": "Child two", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: SampleSubFlows.NoInputs);

    private static Action<IServiceCollection> AddTakeoverService(TimeSpan sweepInterval, TimeSpan overdueGrace, int maxPerSweep = 50)
        => services => services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<BrainCellOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            NullLogger<BrainCellOverdueTimerService>.Instance,
            sp.GetRequiredService<WorkflowSeedReadiness>(),
            sp.GetRequiredService<BrainFlowStoreState>())
        {
            SweepInterval = sweepInterval,
            OverdueGrace = overdueGrace,
            MaxPerSweep = maxPerSweep,
        });

    [Test]
    public async Task Peer_resumes_overdue_timers_and_missing_delay_rows_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_timers", async connStr =>
        {
            var flow = RetryFlow("sample-pg-tk-retry", pauseSeconds: 1);
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([flow])).ToArray();
            var caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-tk");

            // Peer cell B is already running before cell A creates the runs (never restarted).
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(100)));
            try
            {
                // Verify the partial pending-claim index is created on Postgres.
                (await IndexExistsAsync(connStr, "idx_tamma_brain_run_claims_pending")).Should().BeTrue(
                    "pending-claim sweep relies on the partial pending index");
                string retryInst, humanInst, missingRowInst;
                var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Desktop, extraCatalogFlows: allFlows);
                try
                {
                    using var scope = spA.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

                    // (1) Retry pause
                    var rStart = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-tk-retry", Caller = caller, WorkflowId = "sample-pg-tk-retry",
                        Issue = new IssueContext { Title = "PG retry" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-r", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-tk-retry", Caller = caller, ElsaInstanceId = rStart.ElsaInstanceId,
                        BookmarkToken = rStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                    retryInst = rStart.ElsaInstanceId;

                    // (2) Person wait deadline
                    var hStart = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-tk-human", Caller = caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext
                        {
                            Title = "PG human", Summary = string.Empty,
                            Labels = ["plan-approval", "wait-timeout:1", "tamma:chore"], Language = "csharp",
                        },
                        ProtocolVersion = "v2",
                    }, default)).Value!;
                    (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-tk-human", Caller = caller, ElsaInstanceId = hStart.ElsaInstanceId,
                        BookmarkToken = hStart.BookmarkToken, StepSeq = 1, StageId = "plan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
                    }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
                    humanInst = hStart.ElsaInstanceId;

                    // (3) Suspended wait whose Elsa.Delay row is absent (no /continue, no restart)
                    var mStart = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-tk-missing", Caller = caller, WorkflowId = "sample-pg-tk-retry",
                        Issue = new IssueContext { Title = "PG missing row" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-m", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-tk-missing", Caller = caller, ElsaInstanceId = mStart.ElsaInstanceId,
                        BookmarkToken = mStart.BookmarkToken, StepSeq = 1, StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                    missingRowInst = mStart.ElsaInstanceId;
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
                }

                // Verify BEFORE takeover that retryInst & humanInst waits are still stored in Postgres.
                (await CountDelayBookmarksAsync(connStr, retryInst)).Should().Be(1, "retry delay row must still be stored");
                (await CountDelayBookmarksAsync(connStr, humanInst)).Should().Be(1, "person-wait delay row must still be stored");

                // Remove the Elsa.Delay row directly in Postgres while WorkflowState still holds the wait.
                await DeleteDelayBookmarksDirectAsync(connStr, missingRowInst);
                (await CountDelayBookmarksAsync(connStr, missingRowInst)).Should().Be(0);

                // Without calling /continue on missingRowInst or restarting cell B, wait for all three to complete/advance.
                await ElsaRuntimeHarness.UntilAsync(async () =>
                {
                    using var scope = spB.CreateScope();
                    var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var r = await store.FindAsync(new WorkflowInstanceFilter { Id = retryInst });
                    var h = await store.FindAsync(new WorkflowInstanceFilter { Id = humanInst });
                    var m = await store.FindAsync(new WorkflowInstanceFilter { Id = missingRowInst });
                    var rDir = ReadDirective(r);
                    var mDir = ReadDirective(m);
                    return rDir?.Kind == DesktopDirectiveKinds.Execute
                           && h?.Status == WorkflowStatus.Finished
                           && mDir?.Kind == DesktopDirectiveKinds.Execute;
                }, "peer cell B to take over retry, human deadline, and missing-delay-row run on Postgres", TimeSpan.FromSeconds(15));

                // Verify final persisted states, bookmarks, event counts, and claims.
                (await CountDelayBookmarksAsync(connStr, retryInst)).Should().Be(0);
                (await CountDelayBookmarksAsync(connStr, humanInst)).Should().Be(0);
                (await CountDelayBookmarksAsync(connStr, missingRowInst)).Should().Be(0);

                using (var scope = spB.CreateScope())
                {
                    var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var r = (await store.FindAsync(new WorkflowInstanceFilter { Id = retryInst }))!;
                    var h = (await store.FindAsync(new WorkflowInstanceFilter { Id = humanInst }))!;
                    var m = (await store.FindAsync(new WorkflowInstanceFilter { Id = missingRowInst }))!;
                    DesktopEventLedger.ReadEvents(r.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
                    DesktopEventLedger.ReadEvents(h.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
                    DesktopEventLedger.ReadEvents(m.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
                }

                (await ReadClaimedBookmarkAsync(connStr, retryInst)).Should().BeNull();
                (await ReadClaimedBookmarkAsync(connStr, humanInst)).Should().BeNull();
                (await ReadClaimedBookmarkAsync(connStr, missingRowInst)).Should().BeNull();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
            }
        });
    }

    [Test]
    public async Task Pending_stored_claims_at_step_no_deadline_question_and_child_finish_without_client_call_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_claims", async connStr =>
        {
            var twoStep = TwoStepFlow("sample-pg-claim-step");
            var gate = NoDeadlineGateFlow("sample-pg-claim-gate");
            var childFlow = SubFlowChild("sample-pg-claim-child");
            var parentFlow = SubFlowParent("sample-pg-claim-parent", "sample-pg-claim-child");
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([twoStep, gate, childFlow, parentFlow])).ToArray();
            var caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-claims");

            string stepInst, gateInst, childInst;
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: allFlows);
            try
            {
                using var scope = spA.CreateScope();
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

                // (1) Client step (no timer)
                var s1 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-cl-step", Caller = caller, WorkflowId = "sample-pg-claim-step",
                    Issue = new IssueContext { Title = "PG step claim" }, ProtocolVersion = "v2",
                    RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-s", Origin = RunOrigin.Chat },
                }, default)).Value!;
                stepInst = s1.ElsaInstanceId;
                bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("interrupted after claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-cl-step", Caller = caller, ElsaInstanceId = stepInst,
                    BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "step_one",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                }, default)).Should().ThrowAsync<InvalidOperationException>();
                bridge.AfterBookmarkClaimForTesting = null;

                // (2) Question without deadline (no timer)
                var g1 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-cl-gate", Caller = caller, WorkflowId = "sample-pg-claim-gate",
                    Issue = new IssueContext { Title = "PG gate claim" }, ProtocolVersion = "v2",
                    RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-g", Origin = RunOrigin.Chat },
                }, default)).Value!;
                gateInst = g1.ElsaInstanceId;
                var wait = g1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
                bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("interrupted after claim");
                await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = "run-pg-cl-gate", Caller = caller, ElsaInstanceId = gateInst,
                    BookmarkToken = g1.BookmarkToken, WaitId = wait.WaitId,
                    Choice = wait.Options![0].Id, AnsweredBy = AnsweredBy.User,
                }, default)).Should().ThrowAsync<InvalidOperationException>();
                bridge.AfterBookmarkClaimForTesting = null;

                // (3) Child run (no timer)
                var p1 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-cl-parent", Caller = caller, WorkflowId = "sample-pg-claim-parent",
                    Issue = new IssueContext { Title = "PG child claim" }, ProtocolVersion = "v2",
                    RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-p", Origin = RunOrigin.Chat },
                }, default)).Value!;
                var spawned = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-cl-parent", Caller = caller, ElsaInstanceId = p1.ElsaInstanceId,
                    BookmarkToken = p1.BookmarkToken, StepSeq = 1, StageId = "prep",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
                var child = spawned.Body.Children.Single();
                childInst = child.ElsaInstanceId;
                bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("interrupted after claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-cl-parent", Caller = caller, ElsaInstanceId = childInst,
                    BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "child_one",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                }, default)).Should().ThrowAsync<InvalidOperationException>();
                bridge.AfterBookmarkClaimForTesting = null;
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }

            // Confirm all three have pending stored claims in Postgres before cell B starts.
            (await ReadClaimedBookmarkAsync(connStr, stepInst)).Should().NotBeNullOrEmpty();
            (await ReadClaimedBookmarkAsync(connStr, gateInst)).Should().NotBeNullOrEmpty();
            (await ReadClaimedBookmarkAsync(connStr, childInst)).Should().NotBeNullOrEmpty();

            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(50)));
            try
            {
                // ZERO client calls on cell B: takeover sweep finishes all three stored claims cleanly.
                await ElsaRuntimeHarness.UntilAsync(async () =>
                {
                    using var scope = spB.CreateScope();
                    var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var s = await store.FindAsync(new WorkflowInstanceFilter { Id = stepInst });
                    var g = await store.FindAsync(new WorkflowInstanceFilter { Id = gateInst });
                    var c = await store.FindAsync(new WorkflowInstanceFilter { Id = childInst });
                    var sDir = ReadDirective(s);
                    var gDir = ReadDirective(g);
                    var cDir = ReadDirective(c);
                    return sDir?.StageId == "step_two" && gDir?.StageId == "after" && cDir?.StageId == "child_two";
                }, "peer cell B to finish pending stored claims at step, no-deadline gate, and child on Postgres", TimeSpan.FromSeconds(15));

                (await ReadClaimedBookmarkAsync(connStr, stepInst)).Should().BeNull();
                (await ReadClaimedBookmarkAsync(connStr, gateInst)).Should().BeNull();
                (await ReadClaimedBookmarkAsync(connStr, childInst)).Should().BeNull();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
            }
        });
    }

    [Test]
    public async Task Unsuitable_pool_and_concurrent_restart_behave_safely_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_elig", async connStr =>
        {
            var flow = RetryFlow("sample-pg-tk-elig", pauseSeconds: 1);
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([flow])).ToArray();
            var desktopCaller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-elig");

            string desktopInst;
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: allFlows);
            try
            {
                using var scope = spA.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-elig", Caller = desktopCaller, WorkflowId = "sample-pg-tk-elig",
                    Issue = new IssueContext { Title = "PG elig" }, ProtocolVersion = "v2",
                    RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-e", Origin = RunOrigin.Chat },
                    Capabilities = RetryCaps,
                }, default)).Value!;
                (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-elig", Caller = desktopCaller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                desktopInst = s.ElsaInstanceId;
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }

            var genBefore = await ReadClaimGenerationAsync(connStr, desktopInst);
            await Task.Delay(1200);

            // (1) A SaaS cell booting and sweeping on the same DB must NOT touch the Desktop run's claim, bookmarks, or state.
            var (spSaas, hostedSaas, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Saas,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMinutes(30), TimeSpan.FromMilliseconds(50)));
            try
            {
                var sweepSaas = spSaas.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
                (await sweepSaas.SweepOnceAsync(default)).Should().Be(0);
                await Task.Delay(300);

                (await ReadClaimGenerationAsync(connStr, desktopInst)).Should().Be(genBefore,
                    "unsuitable pool cell must never bump claim generation on Postgres");
                (await CountDelayBookmarksAsync(connStr, desktopInst)).Should().Be(1);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spSaas, hostedSaas);
            }

            // (2) Now start TWO Desktop cells simultaneously -> timer fires exactly once.
            var tB = BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50)));
            var tC = BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50)));
            var (spB, hostedB, _) = await tB;
            var (spC, hostedC, _) = await tC;
            try
            {
                await ElsaRuntimeHarness.UntilAsync(async () =>
                {
                    using var scope = spB.CreateScope();
                    var inst = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = desktopInst });
                    var dir = ReadDirective(inst);
                    return dir?.Kind == DesktopDirectiveKinds.Execute;
                }, "overdue timer to fire once after concurrent startup", TimeSpan.FromSeconds(15));

                using (var scope = spB.CreateScope())
                {
                    var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = desktopInst }))!;
                    DesktopEventLedger.ReadEvents(inst.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
                }
                (await CountDelayBookmarksAsync(connStr, desktopInst)).Should().Be(0);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spC, hostedC);
            }
        });
    }

    // ── PostgreSQL inspection helpers ───────────────────────────────────

    private static DesktopStepDirective? ReadDirective(Elsa.Workflows.Management.Entities.WorkflowInstance? inst)
        => inst is not null && inst.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
            ? DesktopStepMailbox.Read(raw)
            : null;

    private static async Task<long> CountDelayBookmarksAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*) FROM "Elsa"."Bookmarks"
            WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay';
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task DeleteDelayBookmarksDirectAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            DELETE FROM "Elsa"."Bookmarks"
            WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay';
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ReadClaimedBookmarkAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT claimed_bookmark_id FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var val = await cmd.ExecuteScalarAsync();
        return val is null or DBNull ? null : val.ToString();
    }

    private static async Task<long> ReadClaimGenerationAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT generation FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<bool> IndexExistsAsync(string connStr, string indexName)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT EXISTS(
                SELECT 1 FROM pg_indexes
                WHERE schemaname = 'Elsa' AND indexname = @name
            );
            """, conn);
        cmd.Parameters.AddWithValue("name", indexName);
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync());
    }
}
