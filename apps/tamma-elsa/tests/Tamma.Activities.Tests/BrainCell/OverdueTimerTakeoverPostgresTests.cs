using Elsa.Scheduling;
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

    private static Action<IServiceCollection> AddTakeoverService(TimeSpan sweepInterval, TimeSpan overdueGrace, int batchSize = BrainCellOverdueTimerService.DefaultBatchSize)
        => services =>
        {
            services.AddSingleton<BrainCellTakeoverMetrics>();
            services.AddSingleton<IHostedService>(sp => new BrainCellOverdueTimerService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                NullLogger<BrainCellOverdueTimerService>.Instance,
                sp.GetRequiredService<WorkflowSeedReadiness>(),
                sp.GetRequiredService<BrainFlowStoreState>(),
                sp.GetRequiredService<BrainCellTakeoverMetrics>())
            {
                SweepInterval = sweepInterval,
                OverdueGrace = overdueGrace,
                BatchSize = batchSize,
            });
        };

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
                // Verify both partial indexes exist on Postgres (receipts by accepted_at, deadlines by due_at).
                (await IndexExistsAsync(connStr, PostgresRunClaimFence.ReceiptsIndexName)).Should().BeTrue(
                    "receipt reconciliation relies on the partial accepted_at index");
                (await IndexExistsAsync(connStr, PostgresRunClaimFence.DueIndexName)).Should().BeTrue(
                    "deadline reconciliation relies on the partial due_at index");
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

    [Test]
    public async Task Two_thousand_due_deadlines_fire_within_60_seconds_with_production_defaults_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_2000", async connStr =>
        {
            var flow = RetryFlow("sample-pg-2k", pauseSeconds: 300);
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([flow])).ToArray();
            var caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-2k");

            // One cell with production defaults for BatchSize (64), MaxConcurrency (8), OverdueGrace (15s), LockTimeout (1s), PerRunTimeout (15s).
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: services =>
                {
                    services.AddSingleton<BrainCellTakeoverMetrics>();
                    services.AddSingleton<IHostedService>(s => new BrainCellOverdueTimerService(
                        s.GetRequiredService<IServiceScopeFactory>(),
                        s.GetRequiredService<BrainCellOptions>(),
                        s.GetRequiredService<TimeProvider>(),
                        NullLogger<BrainCellOverdueTimerService>.Instance,
                        s.GetRequiredService<WorkflowSeedReadiness>(),
                        s.GetRequiredService<BrainFlowStoreState>(),
                        s.GetRequiredService<BrainCellTakeoverMetrics>())
                    {
                        SweepInterval = TimeSpan.FromMinutes(30),
                    });
                });
            try
            {
                // Create 1 template paused run in WaitRetry, then bulk-clone it to 2,000 due runs directly in Postgres
                // so test setup takes ~1 s and we measure the real sweep firing 2,000 real Elsa workflows.
                string templateId, templateDelayBmId;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-2k-template", Caller = caller, WorkflowId = "sample-pg-2k",
                        Issue = new IssueContext { Title = "Template 2k" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-2k-tpl", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-2k-template", Caller = caller, ElsaInstanceId = s.ElsaInstanceId,
                        BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                    templateId = s.ElsaInstanceId;
                    var tplInst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = templateId }))!;
                    templateDelayBmId = tplInst.WorkflowState.Bookmarks.Single(b => b.Name == "Elsa.Delay").Id;
                }

                // Clear the template's local timer so only the sweep drives all 2,000 runs.
                var scheduler = sp.GetRequiredService<IScheduler>();
                await scheduler.ClearScheduleAsync(templateDelayBmId);
                await scheduler.ClearScheduleAsync(new[] { templateId, templateDelayBmId });

                const int total = 2000;
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    // Read the exact column list from Elsa's schema so bulk-cloning stays schema-exact.
                    var columns = new List<string>();
                    await using (var colCmd = new NpgsqlCommand("""
                        SELECT column_name FROM information_schema.columns
                        WHERE table_schema = 'Elsa' AND table_name = 'WorkflowInstances'
                        ORDER BY ordinal_position;
                        """, conn))
                    await using (var reader = await colCmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync()) columns.Add(reader.GetString(0));
                    }

                    var pastIso = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O");
                    var colNames = string.Join(", ", columns.Select(c => $"\"{c}\""));
                    var selectExprs = string.Join(", ", columns.Select(c => c switch
                    {
                        "Id" => "'run2k-' || LPAD(g::text, 5, '0')",
                        "CorrelationId" => "'run-2k-' || g::text",
                        "Data" => "replace(replace(regexp_replace(w.\"Data\", '(\"[Rr]esumeAt\"[[:space:]]*:[[:space:]]*)\"[^\"]+\"', '\\1\"' || @pastIso || '\"', 'g'), @tpl, 'run2k-' || LPAD(g::text, 5, '0')), @tplBm, 'bm2k-' || LPAD(g::text, 5, '0'))",
                        _ => $"w.\"{c}\"",
                    }));

                    // Backdate template's due_at & ResumeAt past production 15 s OverdueGrace, then clone 1,999 more instances + claim rows.
                    await using var cloneCmd = new NpgsqlCommand($"""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = regexp_replace("Data", '("[Rr]esumeAt"[[:space:]]*:[[:space:]]*)"[^"]+"', '\1"' || @pastIso || '"', 'g')
                        WHERE "Id" = @tpl;

                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = NOW() - INTERVAL '2 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @tpl;

                        INSERT INTO "Elsa"."WorkflowInstances" ({colNames})
                        SELECT {selectExprs}
                        FROM "Elsa"."WorkflowInstances" w
                        CROSS JOIN generate_series(1, 1999) g
                        WHERE w."Id" = @tpl;

                        INSERT INTO "Elsa"."tamma_brain_run_claims"
                            (instance_id, generation, due_at, updated_at)
                        SELECT
                            'run2k-' || LPAD(g::text, 5, '0'),
                            1,
                            NOW() - INTERVAL '2 minutes',
                            NOW()
                        FROM generate_series(1, 1999) g;
                        """, conn);
                    cloneCmd.Parameters.AddWithValue("tpl", templateId);
                    cloneCmd.Parameters.AddWithValue("tplBm", templateDelayBmId);
                    cloneCmd.Parameters.AddWithValue("pastIso", pastIso);
                    await cloneCmd.ExecuteNonQueryAsync();
                }

                // Confirm the cloned template's DelayPayload.ResumeAt was backdated cleanly before timing the sweep.
                using (var checkScope = sp.CreateScope())
                {
                    var checkInst = (await checkScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = templateId }))!;
                    WorkflowDelayDeadline.EarliestDueAt(checkInst.WorkflowState)
                        .Should().NotBeNull()
                        .And.BeBefore(DateTimeOffset.UtcNow.AddMinutes(-1));
                }

                var sweep = sp.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var fired = await sweep.SweepOnceAsync(default);
                sw.Stop();

                fired.Should().Be(total, "all 2,000 due deadlines must fire in a single continuous sweep");
                sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60),
                    $"2,000 due deadlines with production defaults must complete within 60 s (took {sw.Elapsed.TotalSeconds:F1}s)");

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var remCmd = new NpgsqlCommand("""
                        SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE due_at IS NOT NULL;
                        """, conn);
                    Convert.ToInt64(await remCmd.ExecuteScalarAsync()).Should().Be(0,
                        "every fired deadline must clear due_at in the same save transaction");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Existing_claims_table_without_new_columns_upgrades_concurrently_then_runs_with_dml_only_role_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_upgrade", async connStr =>
        {
            // Pre-create ONLY the old 5-column claims table (no due_at, accepted_at, next_try_at, tries, no new indexes).
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await using var setup = new NpgsqlCommand("""
                    CREATE SCHEMA IF NOT EXISTS "Elsa";
                    CREATE TABLE "Elsa"."tamma_brain_run_claims" (
                        instance_id TEXT PRIMARY KEY,
                        generation  BIGINT NOT NULL DEFAULT 1,
                        claimed_bookmark_id TEXT NULL,
                        claimed_input_json TEXT NULL,
                        updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    INSERT INTO "Elsa"."tamma_brain_run_claims"
                        (instance_id, generation, claimed_bookmark_id, claimed_input_json, updated_at)
                    VALUES ('pre-upgrade-claim-1', 3, 'bm-old', '{"k":"v"}', NOW() - INTERVAL '5 minutes');
                    """, conn);
                await setup.ExecuteNonQueryAsync();
            }

            // Start two PostgresRunClaimFence instances concurrently -> advisory lock serializes upgrade cleanly.
            var fenceA = new PostgresRunClaimFence(connStr);
            var fenceB = new PostgresRunClaimFence(connStr);
            await Task.WhenAll(fenceA.EnsureSchemaAsync(), fenceB.EnsureSchemaAsync());
            fenceA.IsReady.Should().BeTrue();
            fenceB.IsReady.Should().BeTrue();
            (await IndexExistsAsync(connStr, PostgresRunClaimFence.ReceiptsIndexName)).Should().BeTrue();
            (await IndexExistsAsync(connStr, PostgresRunClaimFence.DueIndexName)).Should().BeTrue();

            // Backfill accepted_at on pre-existing pending claim row.
            await fenceA.BackfillAcceptedAtAsync(default);

            // Now create a restricted role with DML rights ONLY (SELECT, INSERT, UPDATE, DELETE — NO CREATE/ALTER).
            var roleName = "tamma_claims_dml_" + Guid.NewGuid().ToString("N")[..10];
            const string rolePass = "TammaClaimsDml123!";
            try
            {
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    var dbName = new NpgsqlConnectionStringBuilder(connStr).Database!;
                    await using var grant = new NpgsqlCommand($"""
                        CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePass}';
                        REVOKE ALL ON DATABASE "{dbName}" FROM "{roleName}";
                        GRANT CONNECT ON DATABASE "{dbName}" TO "{roleName}";
                        GRANT USAGE ON SCHEMA "Elsa" TO "{roleName}";
                        GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE "Elsa"."tamma_brain_run_claims" TO "{roleName}";
                        """, conn);
                    await grant.ExecuteNonQueryAsync();
                }

                var dmlConn = new NpgsqlConnectionStringBuilder(connStr)
                {
                    Username = roleName, Password = rolePass, Pooling = false,
                }.ConnectionString;

                var dmlFence = new PostgresRunClaimFence(dmlConn);
                await dmlFence.EnsureSchemaAsync();
                dmlFence.IsReady.Should().BeTrue("startup after upgrade must require DML rights only");

                var snap = await dmlFence.GetBacklogSnapshotAsync(DateTimeOffset.UtcNow, default);
                snap.UnsettledReceipts.Should().Be(1);
                snap.OldestReceiptAt.Should().NotBeNull();

                var claimed = await dmlFence.ClaimBatchDueReceiptsAsync(
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow.AddMinutes(1),
                    10,
                    excludeIds: null,
                    default);
                claimed.Should().ContainSingle().Which.Should().Be("pre-upgrade-claim-1");
            }
            finally
            {
                try
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    await using var drop = new NpgsqlCommand($"""
                        REVOKE ALL ON TABLE "Elsa"."tamma_brain_run_claims" FROM "{roleName}";
                        REVOKE ALL ON SCHEMA "Elsa" FROM "{roleName}";
                        DROP OWNED BY "{roleName}";
                        DROP ROLE IF EXISTS "{roleName}";
                        """, conn);
                    await drop.ExecuteNonQueryAsync();
                }
                catch { }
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
