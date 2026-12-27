using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    public async Task Pending_receipts_at_step_no_deadline_question_and_child_finish_without_client_call_on_Postgres()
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

            // Confirm all three have pending receipts in Postgres before cell B starts.
            (await ReadClaimedBookmarkAsync(connStr, stepInst)).Should().NotBeNullOrEmpty();
            (await ReadClaimedBookmarkAsync(connStr, gateInst)).Should().NotBeNullOrEmpty();
            (await ReadClaimedBookmarkAsync(connStr, childInst)).Should().NotBeNullOrEmpty();

            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(50)));
            try
            {
                // ZERO client calls on cell B: takeover sweep finishes all three pending receipts cleanly.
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
                }, "peer cell B to settle pending receipts at step, no-deadline gate, and child on Postgres", TimeSpan.FromSeconds(15));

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
    public async Task Ten_thousand_due_deadlines_fire_within_five_minutes_with_production_defaults_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_10000", async connStr =>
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

                const int total = 10_000;
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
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
                    var cloneIdExpr = "'tbr-' || LPAD(g::text, 32, '0')";
                    var selectExprs = string.Join(", ", columns.Select(c => c switch
                    {
                        "Id" => cloneIdExpr,
                        "CorrelationId" => "'run-10k-' || g::text",
                        "Data" => $"replace(replace(regexp_replace(w.\"Data\", '(\"[Rr]esumeAt\"[[:space:]]*:[[:space:]]*)\"[^\"]+\"', '\\1\"' || @pastIso || '\"', 'g'), @tpl, {cloneIdExpr}), @tplBm, 'bm10k-' || LPAD(g::text, 5, '0'))",
                        _ => $"w.\"{c}\"",
                    }));

                    await using var cloneCmd = new NpgsqlCommand($"""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = regexp_replace("Data", '("[Rr]esumeAt"[[:space:]]*:[[:space:]]*)"[^"]+"', '\1"' || @pastIso || '"', 'g')
                        WHERE "Id" = @tpl;

                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = NOW() - INTERVAL '2 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @tpl;

                        INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at, erased_at)
                        SELECT
                            {cloneIdExpr},
                            {cloneIdExpr},
                            o.pool,
                            o.tenant_id,
                            o.seat_id,
                            o.seat_hash,
                            o.created_at,
                            NULL
                        FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" o
                        CROSS JOIN generate_series(1, 9999) g
                        WHERE o.instance_id = @tpl;

                        INSERT INTO "Elsa"."WorkflowInstances" ({colNames})
                        SELECT {selectExprs}
                        FROM "Elsa"."WorkflowInstances" w
                        CROSS JOIN generate_series(1, 9999) g
                        WHERE w."Id" = @tpl;

                        INSERT INTO "Elsa"."tamma_brain_run_claims"
                            (instance_id, generation, due_at, updated_at)
                        SELECT
                            {cloneIdExpr},
                            1,
                            NOW() - INTERVAL '2 minutes',
                            NOW()
                        FROM generate_series(1, 9999) g;
                        """, conn);
                    cloneCmd.Parameters.AddWithValue("tpl", templateId);
                    cloneCmd.Parameters.AddWithValue("tplBm", templateDelayBmId);
                    cloneCmd.Parameters.AddWithValue("pastIso", pastIso);
                    await cloneCmd.ExecuteNonQueryAsync();
                }

                using (var checkScope = sp.CreateScope())
                {
                    var sampleCloneId = "tbr-" + "1".PadLeft(32, '0');
                    foreach (var checkId in new[] { templateId, sampleCloneId })
                    {
                        var checkInst = (await checkScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                            .FindAsync(new WorkflowInstanceFilter { Id = checkId }))!;
                        WorkflowDelayDeadline.EarliestDueAt(checkInst.WorkflowState)
                            .Should().NotBeNull($"run '{checkId}' must extract a real Brain delay deadline")
                            .And.BeBefore(DateTimeOffset.UtcNow.AddMinutes(-1));
                    }
                }

                var sweep = sp.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var fired = await sweep.SweepOnceAsync(default);
                sw.Stop();

                fired.Should().Be(total, "all 10,000 due deadlines must fire in a single continuous sweep");
                sw.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(5),
                    $"10,000 due deadlines with production defaults must complete within 5 minutes (took {sw.Elapsed.TotalSeconds:F1}s)");

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var remCmd = new NpgsqlCommand("""
                        SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE due_at IS NOT NULL;
                        """, conn);
                    Convert.ToInt64(await remCmd.ExecuteScalarAsync()).Should().Be(0,
                        "every fired deadline must clear due_at in the same save transaction");

                    // Verify actual post-resume state for EVERY single one of the 10,000 runs (template + 9,999 clones).
                    await using var stateCmd = new NpgsqlCommand("""
                        SELECT COUNT(*)
                        FROM "Elsa"."WorkflowInstances"
                        WHERE "Id" LIKE 'tbr-%'
                          AND "Status" = 'Running'
                          AND "Data" NOT LIKE '%Elsa.Delay%'
                          AND (("Data"::jsonb->'properties'->>'Tamma:BrainCell:Directive')::jsonb->>'kind') = 'execute';
                        """, conn);
                    Convert.ToInt64(await stateCmd.ExecuteScalarAsync()).Should().Be(total,
                        "every single one of the 10,000 prefixed runs must advance from wait_retry to execute");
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
            var rolePass = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            Exception? testError = null;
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

                var snap = await dmlFence.GetBacklogSnapshotAsync(default);
                snap.UnsettledReceipts.Should().Be(1);
                snap.OldestReceiptAt.Should().NotBeNull();

                var claimed = await dmlFence.ClaimBatchDueReceiptsAsync(
                    TimeSpan.FromMinutes(1),
                    TimeSpan.FromMinutes(1),
                    10,
                    excludeIds: null,
                    default);
                claimed.Select(x => x.InstanceId).Should().ContainSingle().Which.Should().Be("pre-upgrade-claim-1");
            }
            catch (Exception ex)
            {
                testError = ex;
                throw;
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
                catch (Exception cleanupEx)
                {
                    TestContext.Progress.WriteLine($"Cleanup of test role '{roleName}' failed: {cleanupEx}");
                    if (testError is null) throw;
                }
            }
        });
    }

    [Test]
    public async Task First_step_timed_question_on_root_and_child_syncs_due_at_and_peer_finishes_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_first_step", async connStr =>
        {
            var timedRoot = SampleSubFlows.File("sample-pg-first-gate",
                BrainCellRoutesTests.Flow("",
                    BrainCellRoutesTests.Gate("ask", """ "timeout_seconds": 1 """),
                    BrainCellRoutesTests.S("after")),
                contract: null);
            var childStep = SubFlowChild("sample-pg-first-child");
            var parentFlow = SubFlowParent("sample-pg-first-parent", "sample-pg-first-child");
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([timedRoot, childStep, parentFlow])).ToArray();
            var caller = new InternalCaller { TenantId = "tenant-pg", SeatId = "seat-pg", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)));
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(100)));
            try
            {
                string rootId, childId;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var rootStart = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-first-root", Caller = caller, WorkflowId = "sample-pg-first-gate",
                        Issue = new IssueContext { Title = "PG first-step root" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-first-r", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    rootId = rootStart.ElsaInstanceId;
                    (await ReadDueAtAsync(connStr, rootId)).Should().NotBeNull("root first-step due_at must exist immediately after start");

                    var pStart = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-first-parent", Caller = caller, WorkflowId = "sample-pg-first-parent",
                        Issue = new IssueContext { Title = "PG first-step parent" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-first-p", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    var defs = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
                    var gateDef = (await defs.FindAsync(new WorkflowDefinitionFilter { DefinitionId = "sample-pg-first-gate" }))!;
                    var oldChildDef = (await defs.FindAsync(new WorkflowDefinitionFilter { DefinitionId = "sample-pg-first-child" }))!;
                    await using (var conn = new NpgsqlConnection(connStr))
                    {
                        await conn.OpenAsync();
                        await using var pinCmd = new NpgsqlCommand("""
                            UPDATE "Elsa"."WorkflowInstances"
                            SET "Data" = replace("Data", @oldId, @newId)
                            WHERE "Id" = @pid;
                            """, conn);
                        pinCmd.Parameters.AddWithValue("oldId", oldChildDef.Id);
                        pinCmd.Parameters.AddWithValue("newId", gateDef.Id);
                        pinCmd.Parameters.AddWithValue("pid", pStart.ElsaInstanceId);
                        await pinCmd.ExecuteNonQueryAsync();
                    }

                    var spawned = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-first-parent", Caller = caller, ElsaInstanceId = pStart.ElsaInstanceId,
                        BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "prep",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject;
                    childId = spawned.Body.ChildStates!.Single().ChildRunId;
                    (await ReadDueAtAsync(connStr, childId)).Should().NotBeNull("child first-step due_at must exist immediately after spawn");
                }

                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
                hostedA = null!;

                // CatalogFlowPolicy clamps gate timeout_seconds to >= 60 s; shift both due timestamps
                // into the past so peer cell B's takeover sweep exercises expiry immediately.
                var past = DateTimeOffset.UtcNow.AddSeconds(-5);
                using (var shiftScope = spB.CreateScope())
                {
                    var store = shiftScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    foreach (var targetId in new[] { rootId, childId })
                    {
                        var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = targetId }))!;
                        var oldDelay = inst.WorkflowState.Bookmarks.Single(b => b.Name == WorkflowDelayDeadline.DelayBookmarkName);
                        inst.WorkflowState.Bookmarks.Remove(oldDelay);
                        inst.WorkflowState.Bookmarks.Add(oldDelay with { Payload = new Elsa.Scheduling.Bookmarks.DelayPayload(past) });
                        await store.SaveAsync(inst);
                    }
                }
                await using (var shiftConn = new NpgsqlConnection(connStr))
                {
                    await shiftConn.OpenAsync();
                    await using var shiftCmd = new NpgsqlCommand("""
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = @past
                        WHERE instance_id = ANY(@ids);
                        """, shiftConn);
                    shiftCmd.Parameters.AddWithValue("past", past.UtcDateTime);
                    shiftCmd.Parameters.AddWithValue("ids", new[] { rootId, childId });
                    await shiftCmd.ExecuteNonQueryAsync();
                }

                await ElsaRuntimeHarness.UntilAsync(async () =>
                {
                    using var scope = spB.CreateScope();
                    var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var r = await store.FindAsync(new WorkflowInstanceFilter { Id = rootId });
                    var c = await store.FindAsync(new WorkflowInstanceFilter { Id = childId });
                    return r is { Status: WorkflowStatus.Finished } && c is { Status: WorkflowStatus.Finished };
                }, "peer cell B to expire first-step timed questions on both root and child", TimeSpan.FromSeconds(15));
            }
            finally
            {
                if (hostedA is not null) await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
            }
        });
    }

    [Test]
    public async Task Damaged_delay_bookmark_metadata_on_same_run_fires_once_without_new_row_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_damaged_bm", async connStr =>
        {
            var flow = RetryFlow("sample-pg-damaged", pauseSeconds: 1);
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([flow])).ToArray();
            var caller = new InternalCaller { TenantId = "tenant-pg", SeatId = "seat-pg", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

            string instanceId;
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)));
            try
            {
                using var scope = spA.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-damaged", Caller = caller, WorkflowId = "sample-pg-damaged",
                    Issue = new IssueContext { Title = "Damaged metadata" }, ProtocolVersion = "v2",
                    RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-damaged", Origin = RunOrigin.Chat },
                    Capabilities = RetryCaps,
                }, default)).Value!;
                (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-damaged", Caller = caller, ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                    Capabilities = RetryCaps,
                }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                instanceId = s.ElsaInstanceId;
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await using var corruptCmd = new NpgsqlCommand("""
                    UPDATE "Elsa"."Bookmarks"
                    SET "SerializedMetadata" = '{broken-json'
                    WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay';

                    INSERT INTO "Elsa"."Bookmarks" ("Id", "Name", "ActivityTypeName", "Hash", "WorkflowInstanceId", "ActivityInstanceId", "CreatedAt")
                    VALUES ('bm-other-keep', 'Custom.Keep', 'Custom.Keep', 'hash-keep', @id, 'act-keep', NOW());
                    """, conn);
                corruptCmd.Parameters.AddWithValue("id", instanceId);
                await corruptCmd.ExecuteNonQueryAsync();
            }

            await Task.Delay(1200);

            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMinutes(30), TimeSpan.FromMilliseconds(50)));
            try
            {
                var sweepB = spB.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
                (await sweepB.SweepOnceAsync(default)).Should().Be(1);

                using (var scope = spB.CreateScope())
                {
                    var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
                    ReadDirective(inst)!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
                    DesktopEventLedger.ReadEvents(inst.WorkflowState).Count(e => e.Kind == DesktopRunEventKinds.RetryReady).Should().Be(1);
                }

                (await CountDelayBookmarksAsync(connStr, instanceId)).Should().Be(0, "consumed delay row must be deleted and no new delay row created");
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var keepCmd = new NpgsqlCommand("""
                        SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "Id" = 'bm-other-keep';
                        """, conn);
                    Convert.ToInt64(await keepCmd.ExecuteScalarAsync()).Should().Be(1, "other bookmark rows must remain untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
            }
        });
    }

    [Test]
    public async Task Small_lock_pool_serves_live_requests_concurrently_with_sweep_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_small_pool", async connStr =>
        {
            var flow = RetryFlow("sample-pg-pool", pauseSeconds: 1);
            var stepFlow = TwoStepFlow("sample-pg-pool-live");
            var allFlows = SampleSubFlows.WithEngines(SampleFlowCell.Flows.Concat([flow, stepFlow])).ToArray();
            var caller = new InternalCaller { TenantId = "tenant-pg", SeatId = "seat-pg", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: AddTakeoverService(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)));
            try
            {
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    for (var i = 0; i < 6; i++)
                    {
                        var s = (await bridge.StartAsync(new InternalCellStartRequest
                        {
                            RunId = $"run-pool-due-{i}", Caller = caller, WorkflowId = "sample-pg-pool",
                            Issue = new IssueContext { Title = $"Due {i}" }, ProtocolVersion = "v2",
                            RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = $"th-pool-{i}", Origin = RunOrigin.Chat },
                            Capabilities = RetryCaps,
                        }, default)).Value!;
                        (await bridge.NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = $"run-pool-due-{i}", Caller = caller, ElsaInstanceId = s.ElsaInstanceId,
                            BookmarkToken = s.BookmarkToken, StepSeq = 1, StageId = "scan",
                            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                            Capabilities = RetryCaps,
                        }, default)).Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                    }
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }

            await Task.Delay(1200);

            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraCatalogFlows: allFlows,
                customize: services =>
                {
                    services.AddSingleton<Medallion.Threading.IDistributedLockProvider>(
                        new PostgresAdvisoryDistributedLockProvider(connStr, PostgresAdvisoryDistributedLockProvider.MinLockPoolSize));
                });
            try
            {
                using var sweep = new BrainCellOverdueTimerService(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<TimeProvider>(),
                    NullLogger<BrainCellOverdueTimerService>.Instance,
                    sp.GetRequiredService<WorkflowSeedReadiness>(),
                    sp.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>())
                {
                    SweepInterval = TimeSpan.FromMinutes(30),
                    OverdueGrace = TimeSpan.FromMilliseconds(50),
                };
                var sweepTask = sweep.SweepOnceAsync(default);

                var liveTasks = Enumerable.Range(0, 4).Select(async n =>
                {
                    using var liveScope = sp.CreateScope();
                    var br = liveScope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = await br.StartAsync(new InternalCellStartRequest
                    {
                        RunId = $"run-pool-live-{n}", Caller = caller, WorkflowId = "sample-pg-pool-live",
                        Issue = new IssueContext { Title = $"Live {n}" }, ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = $"th-live-{n}", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default);
                    st.Ok.Should().BeTrue();
                    var nxt = await br.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = $"run-pool-live-{n}", Caller = caller, ElsaInstanceId = st.Value!.ElsaInstanceId,
                        BookmarkToken = st.Value.BookmarkToken, StepSeq = 1, StageId = "step_one",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default);
                    nxt.Ok.Should().BeTrue();
                });

                await Task.WhenAll(liveTasks);
                (await sweepTask).Should().Be(6);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Postgres_clock_prevents_early_deadline_claim_and_stale_worker_cannot_overwrite_newer_lease()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_pg_clock", async connStr =>
        {
            // Run Elsa EF Core migrations first so "Elsa"."Bookmarks" and "Elsa"."WorkflowInstances" exist.
            var (bootSp, bootHosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            await BrainCellPostgresTests.StopPgHostAsync(bootSp, bootHosted);

            var acq = (await fence.AcquireAsync("inst-pg-clock", createIfMissing: true, default))!;
            acq.DatabaseUtcNow.Should().NotBeNull("AcquireAsync must return database NOW() in the same statement");
            var dbNow = await fence.GetCurrentTimeAsync(default);

            // Future deadline according to PostgreSQL NOW(): must not be claimed.
            await fence.SyncDueAtAsync("inst-pg-clock", acq.Generation, dbNow.AddSeconds(120), default);
            (await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 10, null, default))
                .Should().BeEmpty("future deadline must not be claimed based on DB clock");

            // Overdue deadline: first claim sets a 1-second lease; immediate re-claim returns empty.
            await fence.SyncDueAtAsync("inst-pg-clock", acq.Generation, dbNow.AddSeconds(-30), default);
            var claim1 = await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 10, null, default);
            claim1.Should().ContainSingle(x => x.InstanceId == "inst-pg-clock");
            var lease1 = claim1[0].LeaseUntil;

            (await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 10, null, default))
                .Should().BeEmpty("active lease must prevent immediate re-claim");

            // Wait for lease1 to expire, then acquire lease2.
            await Task.Delay(1200);
            var claim2 = await fence.ClaimBatchDueDeadlinesAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 10, null, default);
            claim2.Should().ContainSingle(x => x.InstanceId == "inst-pg-clock");
            var lease2 = claim2[0].LeaseUntil;
            lease2.Should().BeAfter(lease1);

            // Stale worker calling RecordSweepBackoffAsync with lease1 must not overwrite lease2 or bump tries.
            await fence.RecordSweepBackoffAsync("inst-pg-clock", lease1, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10), default);

            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using (var checkCmd = new NpgsqlCommand("""
                SELECT tries, next_try_at FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = 'inst-pg-clock';
                """, conn))
            await using (var reader = await checkCmd.ExecuteReaderAsync())
            {
                (await reader.ReadAsync()).Should().BeTrue();
                reader.GetInt32(0).Should().Be(0, "stale worker backoff must not increment tries");
                reader.GetFieldValue<DateTimeOffset>(1).Should().BeCloseTo(lease2, TimeSpan.FromMilliseconds(5),
                    "stale worker backoff must not overwrite the newer lease");
            }

            // Atomic acceptance-time stamping inside TryClaimBookmarkAsync on PostgreSQL:
            // hold the claim row lock, let time pass, then release so the timestamp proves it comes
            // from inside the claim transaction after acquiring FOR UPDATE, and replay reuses it.
            var acqStamp = (await fence.AcquireAsync("inst-pg-stamp", createIfMissing: true, default))!;
            await using (var insBm = new NpgsqlCommand("""
                INSERT INTO "Elsa"."Bookmarks" ("Id", "Name", "ActivityTypeName", "Hash", "WorkflowInstanceId", "ActivityInstanceId", "CreatedAt")
                VALUES ('bm-pg-stamp', 'tamma-brain-human-wait', 'tamma-brain-human-wait', 'hash-stamp', 'inst-pg-stamp', 'act-stamp', NOW());
                """, conn))
                await insBm.ExecuteNonQueryAsync();

            DateTimeOffset releaseTime;
            BookmarkClaimResult firstClaim;
            await using (var holdConn = new NpgsqlConnection(connStr))
            {
                await holdConn.OpenAsync();
                await using var holdTx = await holdConn.BeginTransactionAsync();
                await using (var holdCmd = new NpgsqlCommand("""
                    SELECT 1 FROM "Elsa"."tamma_brain_run_claims"
                    WHERE instance_id = 'inst-pg-stamp'
                    FOR UPDATE;
                    """, holdConn, holdTx))
                    await holdCmd.ExecuteScalarAsync();

                var claimTask = fence.TryClaimBookmarkAsync(
                    "inst-pg-stamp", acqStamp.Generation, "bm-pg-stamp",
                    "{\"brainCellHumanChoice\":\"approve\"}",
                    allowUnclaimedRecovery: false, deleteBookmarkFallback: null, default,
                    acceptedAtInputKey: DesktopStepMailbox.InputHumanAcceptedAtMs);

                // Let database wall time advance while the row lock holds TryClaimBookmarkAsync inside its transaction.
                await Task.Delay(350);
                claimTask.IsCompleted.Should().BeFalse("TryClaimBookmarkAsync must wait for the row lock");
                releaseTime = await ReadClockTimestampAsync(conn);
                await holdTx.CommitAsync();

                firstClaim = await claimTask;
            }

            firstClaim.Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);
            firstClaim.StoredInputJson.Should().NotBeNull();
            var stampedInput = ClaimInputCodec.Deserialize(firstClaim.StoredInputJson!);
            stampedInput.Should().ContainKey(DesktopStepMailbox.InputHumanAcceptedAtMs);
            var stampedMs = long.Parse(stampedInput[DesktopStepMailbox.InputHumanAcceptedAtMs].ToString()!, System.Globalization.CultureInfo.InvariantCulture);
            DateTimeOffset.FromUnixTimeMilliseconds(stampedMs).Should().BeOnOrAfter(releaseTime.AddMilliseconds(-5),
                "acceptance time must be taken inside the claim transaction after acquiring the row lock");

            await using (var readAcc = new NpgsqlCommand("""
                SELECT accepted_at FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = 'inst-pg-stamp';
                """, conn))
            await using (var accReader = await readAcc.ExecuteReaderAsync())
            {
                (await accReader.ReadAsync()).Should().BeTrue();
                var acceptedAt = accReader.GetFieldValue<DateTimeOffset>(0);
                acceptedAt.ToUnixTimeMilliseconds().Should().Be(stampedMs,
                    "accepted_at column and recorded receipt timestamp must come from the exact same DB transaction");
            }

            await Task.Delay(50);
            var replayClaim = await fence.TryClaimBookmarkAsync(
                "inst-pg-stamp", acqStamp.Generation, "bm-pg-stamp",
                "{\"brainCellHumanChoice\":\"approve\"}",
                allowUnclaimedRecovery: false, deleteBookmarkFallback: null, default,
                acceptedAtInputKey: DesktopStepMailbox.InputHumanAcceptedAtMs);
            replayClaim.Outcome.Should().Be(BookmarkClaimOutcome.ReplayedStoredClaim);
            replayClaim.StoredInputJson.Should().Be(firstClaim.StoredInputJson,
                "replay must reuse the original recorded payload and acceptance time");

            // Missing-instance claim with an accepted input: AcquireAsync does not renew updated_at,
            // ClearMissingInstanceClaimAsync clears receipt/deadline columns without renewing updated_at,
            // receipt sweep no longer picks it, and pruning deletes it once past retention.
            await using (var backdate = new NpgsqlCommand("""
                UPDATE "Elsa"."tamma_brain_run_claims"
                SET updated_at = NOW() - INTERVAL '8 days',
                    accepted_at = NOW() - INTERVAL '1 hour'
                WHERE instance_id = 'inst-pg-stamp';
                """, conn))
                await backdate.ExecuteNonQueryAsync();

            var updatedBefore = await ReadUpdatedAtAsync(conn, "inst-pg-stamp");
            var missingAcq = (await fence.AcquireAsync("inst-pg-stamp", createIfMissing: false, default))!;
            await fence.ClearMissingInstanceClaimAsync("inst-pg-stamp", missingAcq.Generation, default);
            var updatedAfter = await ReadUpdatedAtAsync(conn, "inst-pg-stamp");
            updatedAfter.Should().BeCloseTo(updatedBefore, TimeSpan.FromMilliseconds(5),
                "touching or clearing a missing-instance claim must not renew updated_at");
            (await fence.ClaimBatchDueReceiptsAsync(TimeSpan.Zero, TimeSpan.FromSeconds(60), 10, null, default))
                .Should().NotContain(x => x.InstanceId == "inst-pg-stamp");
            var pruned = await fence.PruneExpiredTombstonesAsync((await fence.GetCurrentTimeAsync(default)).AddDays(-7), default);
            pruned.Should().BeGreaterThanOrEqualTo(1, "aged missing-instance claim must be pruned cleanly");
        });
    }

    // ── PostgreSQL inspection helpers ───────────────────────────────────

    private static async Task<DateTimeOffset> ReadClockTimestampAsync(NpgsqlConnection conn)
    {
        await using var cmd = new NpgsqlCommand("SELECT clock_timestamp();", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static async Task<DateTimeOffset> ReadUpdatedAtAsync(NpgsqlConnection conn, string instanceId)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT updated_at FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static async Task<DateTimeOffset?> ReadDueAtAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT due_at FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync() || reader.IsDBNull(0)) return null;
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static DesktopStepDirective? ReadDirective(Elsa.Workflows.Management.Entities.WorkflowInstance? inst)
        => inst is not null && inst.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
            ? DesktopStepMailbox.Read(raw)
            : null;

    [Test]
    public async Task Erased_brain_run_missing_instance_timer_stops_quietly_and_external_import_is_refused_on_postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "takeover_erased_timer", async connStr =>
        {
            var flow = RetryFlow("pg-erased-timer-flow", pauseSeconds: 60);
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: [flow]);
            try
            {
                var caller = new InternalCaller
                {
                    TenantId = "tenant-pg-erased",
                    SeatId = "seat-pg-erased",
                    SeatTier = SeatTier.Pro,
                    Pool = CellPool.Desktop,
                };
                InternalCellDirectiveResponse paused;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var start = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "pg-run-erased-timer",
                        Caller = caller,
                        WorkflowId = "pg-erased-timer-flow",
                        Issue = new IssueContext { Title = "Erased timer" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = "th-pg-erased", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;

                    paused = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "pg-run-erased-timer",
                        Caller = caller,
                        ElsaInstanceId = start.ElsaInstanceId,
                        BookmarkToken = start.BookmarkToken,
                        StepSeq = 1,
                        StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                }

                var instanceId = paused.ElsaInstanceId;
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();

                // External import of a prefixed Brain run is refused at the shared boundary on Postgres.
                using (var scope = sp.CreateScope())
                {
                    var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                    var exported = (await rt.ExportWorkflowStateAsync(instanceId, default))!;
                    await FluentActions.Awaiting(() => rt.ImportWorkflowStateAsync(exported, default))
                        .Should().ThrowAsync<InvalidOperationException>();
                    var client = await rt.CreateClientAsync(instanceId, default);
                    await FluentActions.Awaiting(() => client.ImportStateAsync(exported, default))
                        .Should().ThrowAsync<InvalidOperationException>();
                }

                // Erase the seat so the instance row is deleted while the owner tombstone remains marked erased.
                using (var scope = sp.CreateScope())
                {
                    var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
                    var erased = await eraser.EraseAsync(caller, default);
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                }
                (await seatStore.IsInstanceErasedAsync(instanceId, default)).Should().BeTrue();

                // Firing a resume for the erased missing instance through DistributedLockingWorkflowRuntime
                // throws WorkflowInstanceNotFoundException (quiet stop) instead of MissingWorkflowInstanceStateException.
                using (var scope = sp.CreateScope())
                {
                    var rt = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                    var client = await rt.CreateClientAsync(instanceId, default);
                    await FluentActions.Awaiting(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest
                    {
                        BookmarkId = "bm-erased-delay",
                    }, default)).Should().ThrowAsync<Elsa.Workflows.Runtime.Exceptions.WorkflowInstanceNotFoundException>();
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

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

    private static readonly InternalCaller Caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-takeover");

    private static Task<(ServiceProvider Provider, List<IHostedService> Hosted, PostgresRunClaimFence Fence)> BuildTakeoverHostAsync(
        string connStr,
        string cellId = "cell-pg-takeover",
        BrainFlowFile[]? extraFlows = null,
        int? maxLockPoolSize = null,
        TimeSpan? overdueGrace = null)
    {
        var flows = SampleSubFlows.WithEngines(
            extraFlows is { Length: > 0 } ? SampleFlowCell.Flows.Concat(extraFlows) : SampleFlowCell.Flows).ToArray();
        return BrainCellPostgresTests.BuildPgHostAsync(
            connStr,
            CellPool.Desktop,
            extraCatalogFlows: flows,
            maxLockPoolSize: maxLockPoolSize,
            customize: AddTakeoverService(TimeSpan.FromMinutes(30), overdueGrace ?? TimeSpan.FromMilliseconds(50)));
    }

    [Test]
    public async Task Unprefixed_legacy_brain_runs_block_readiness_on_Postgres_without_modifying_rows()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "legacy_unprefixed", async connStr =>
        {
            var (sp, hosted, _) = await BuildTakeoverHostAsync(connStr, cellId: "cell-legacy-pg");
            try
            {
                var rootId = Guid.NewGuid().ToString("N")[..16];
                var fanOutChildId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"{rootId}:bm-fan:fanout:0")))[..32].ToLowerInvariant();
                var subFlowChildId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"{rootId}:bm-sub")))[..32].ToLowerInvariant();
                const string ordinaryId = "ordinary-pg-wf-1";

                using (var scope = sp.CreateScope())
                {
                    var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    WorkflowInstance MakeLegacy(string id, string defId, string? parentId)
                    {
                        var props = new Dictionary<string, object>
                        {
                            [ElsaBrainCellBridgeService.PropTenant] = "tenant-pg-legacy",
                            [ElsaBrainCellBridgeService.PropSeat] = "seat-pg-legacy",
                            [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                        };
                        if (parentId is not null)
                            props[ElsaBrainCellBridgeService.PropParentInstance] = parentId;
                        return new WorkflowInstance
                        {
                            Id = id,
                            DefinitionId = defId,
                            DefinitionVersionId = defId + ":1",
                            Version = 1,
                            ParentWorkflowInstanceId = parentId,
                            Status = WorkflowStatus.Running,
                            SubStatus = WorkflowSubStatus.Suspended,
                            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
                            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
                            WorkflowState = new Elsa.Workflows.State.WorkflowState
                            {
                                Id = id,
                                DefinitionId = defId,
                                DefinitionVersionId = defId + ":1",
                                Status = WorkflowStatus.Running,
                                SubStatus = WorkflowSubStatus.Suspended,
                                Properties = props,
                            },
                        };
                    }

                    await store.SaveAsync(MakeLegacy(rootId, DesktopCyclePolicy.RootWorkflowId, null));
                    await store.SaveAsync(MakeLegacy(fanOutChildId, DesktopCyclePolicy.ChildWorkflowId, rootId));
                    await store.SaveAsync(MakeLegacy(subFlowChildId, "sample-legacy-sub", rootId));
                    await store.SaveAsync(new WorkflowInstance
                    {
                        Id = ordinaryId,
                        DefinitionId = "plain-pg-non-brain",
                        DefinitionVersionId = "plain-pg-non-brain:1",
                        Version = 1,
                        Status = WorkflowStatus.Running,
                        SubStatus = WorkflowSubStatus.Suspended,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState
                        {
                            Id = ordinaryId,
                            DefinitionId = "plain-pg-non-brain",
                            DefinitionVersionId = "plain-pg-non-brain:1",
                            Status = WorkflowStatus.Running,
                            SubStatus = WorkflowSubStatus.Suspended,
                        },
                    });
                }

                var entries = new System.Collections.Concurrent.ConcurrentBag<(LogLevel Level, string Message)>();
                var readiness = new WorkflowSeedReadiness();
                var seeder = new WorkflowSeeder(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<IConfiguration>(),
                    new PgCaptureLogger<WorkflowSeeder>(entries),
                    sp.GetRequiredService<BrainCellOptions>(),
                    readiness,
                    sp.GetRequiredService<IDistributedLockProvider>(),
                    claimFence: sp.GetRequiredService<IRunClaimFence>(),
                    seatErasureStore: sp.GetRequiredService<ISeatErasureStore>());

                await seeder.RunSeedLoopAsync(maxAttempts: 5, retryDelay: TimeSpan.FromMilliseconds(5), CancellationToken.None);

                readiness.IsReady.Should().BeFalse();
                readiness.HasFailed.Should().BeTrue();
                readiness.FailureReason.Should().Be(WorkflowSeeder.UnprefixedBrainRunsReason);

                var errors = entries.Where(e => e.Level == LogLevel.Error).ToList();
                errors.Should().ContainSingle();
                errors[0].Message.Should().Contain("3");
                errors[0].Message.Should().NotContain(rootId);
                errors[0].Message.Should().NotContain(fanOutChildId);
                errors[0].Message.Should().NotContain(subFlowChildId);
                errors[0].Message.Should().NotContain("tenant-pg-legacy");
                errors[0].Message.Should().NotContain("seat-pg-legacy");

                await using var conn = new NpgsqlConnection(connStr);
                await conn.OpenAsync();
                await using var countCmd = new NpgsqlCommand("""SELECT COUNT(*) FROM "Elsa"."WorkflowInstances";""", conn);
                Convert.ToInt64(await countCmd.ExecuteScalarAsync()).Should().Be(4, "no rows may be modified or deleted");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Interrupted_seat_erase_between_owner_tombstone_and_claim_delete_does_not_block_healthy_work_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "erased_sweep_unblocked", async connStr =>
        {
            var retryFlow = RetryFlow("sample-pg-erased-retry", pauseSeconds: 2);
            var twoStep = TwoStepFlow("sample-pg-erased-step");
            var (sp, hosted, _) = await BuildTakeoverHostAsync(
                connStr, cellId: "cell-erase-int", extraFlows: [retryFlow, twoStep], overdueGrace: TimeSpan.FromMilliseconds(50));
            try
            {
                var seatA = new InternalCaller { TenantId = "tenant-pg", SeatId = "seat-erased-a", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
                var seatB = new InternalCaller { TenantId = "tenant-pg", SeatId = "seat-healthy-b", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

                async Task<InternalCellDirectiveResponse> StartPausedRetryAsync(InternalCaller caller, string runId)
                {
                    using var scope = sp.CreateScope();
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId, Caller = caller, WorkflowId = "sample-pg-erased-retry",
                        Issue = new IssueContext { Title = runId }, ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-" + runId, Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    var paused = (await b.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runId, Caller = caller, ElsaInstanceId = st.ElsaInstanceId,
                        BookmarkToken = st.BookmarkToken, StepSeq = 1, StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
                    return paused;
                }

                async Task<InternalCellDirectiveResponse> StartPendingReceiptAsync(InternalCaller caller, string runId)
                {
                    using var scope = sp.CreateScope();
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId, Caller = caller, WorkflowId = "sample-pg-erased-step",
                        Issue = new IssueContext { Title = runId }, ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-" + runId, Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    var fence = sp.GetRequiredService<PostgresRunClaimFence>();
                    var acq = (await fence.AcquireAsync(st.ElsaInstanceId, createIfMissing: false, default))!;
                    var receiptJson = System.Text.Json.JsonSerializer.Serialize(
                        new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect });
                    var inputJson = ClaimInputCodec.Serialize(new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputReceipt] = receiptJson,
                    });
                    var claim = await fence.TryClaimBookmarkAsync(
                        st.ElsaInstanceId, acq.Generation, st.BookmarkToken!, inputJson,
                        allowUnclaimedRecovery: false, deleteBookmarkFallback: null, default);
                    claim.Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);
                    return st;
                }

                var erasedDue = await StartPausedRetryAsync(seatA, "run-erased-due");
                var erasedPending = await StartPendingReceiptAsync(seatA, "run-erased-pending");
                var healthyDue = await StartPausedRetryAsync(seatB, "run-healthy-due");
                var healthyPending = await StartPendingReceiptAsync(seatB, "run-healthy-pending");

                // Place seat A's rows EARLIER in index order than seat B's healthy rows, and clear accepted_at
                // on both pending rows to exercise BackfillAcceptedAtAsync too.
                var pastOlderIso = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
                var pastNewerIso = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O");
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var setupCmd = new NpgsqlCommand("""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = regexp_replace("Data", '("[Rr]esumeAt"[[:space:]]*:[[:space:]]*)"[^"]+"', '\1"' || @olderIso || '"', 'g')
                        WHERE "Id" = @erasedDue;
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = regexp_replace("Data", '("[Rr]esumeAt"[[:space:]]*:[[:space:]]*)"[^"]+"', '\1"' || @newerIso || '"', 'g')
                        WHERE "Id" = @healthyDue;
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = NOW() - INTERVAL '10 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @erasedDue;
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = NOW() - INTERVAL '2 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @healthyDue;
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET accepted_at = NULL, updated_at = NOW() - INTERVAL '10 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @erasedPending;
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET accepted_at = NULL, updated_at = NOW() - INTERVAL '2 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = @healthyPending;
                        """, conn);
                    setupCmd.Parameters.AddWithValue("olderIso", pastOlderIso);
                    setupCmd.Parameters.AddWithValue("newerIso", pastNewerIso);
                    setupCmd.Parameters.AddWithValue("erasedDue", erasedDue.ElsaInstanceId);
                    setupCmd.Parameters.AddWithValue("healthyDue", healthyDue.ElsaInstanceId);
                    setupCmd.Parameters.AddWithValue("erasedPending", erasedPending.ElsaInstanceId);
                    setupCmd.Parameters.AddWithValue("healthyPending", healthyPending.ElsaInstanceId);
                    await setupCmd.ExecuteNonQueryAsync();
                }

                // Simulate interrupted erase: commit owner tombstones for seat A, then STOP before deleting claims.
                var seatStore = sp.GetRequiredService<PostgresSeatErasureStore>();
                var markedIds = await seatStore.MarkSeatOwnersErasedAndListIdsAsync(
                    CellPool.Desktop.ToWire(), seatA.TenantId, seatA.SeatId, TimeSpan.FromSeconds(5), default);
                markedIds.Should().Contain(erasedDue.ElsaInstanceId).And.Contain(erasedPending.ElsaInstanceId);

                // Also inject a missing-owner claim row (no row in tamma_brain_run_owners at all) ahead of healthyDue
                // by temporarily disabling the user trigger on claims (simulating an unowned row).
                var missingOwnerId = $"{SeatErasureKeys.BrainInstanceIdPrefix}{Guid.NewGuid():N}";
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var unownedCmd = new NpgsqlCommand("""
                        ALTER TABLE "Elsa"."tamma_brain_run_claims" DISABLE TRIGGER USER;
                        INSERT INTO "Elsa"."tamma_brain_run_claims"
                            (instance_id, generation, due_at, claimed_bookmark_id, claimed_input_json, accepted_at, updated_at)
                        VALUES
                            (@id, 1, NOW() - INTERVAL '15 minutes', 'bm-missing', '{"x":1}', NULL, NOW() - INTERVAL '15 minutes');
                        ALTER TABLE "Elsa"."tamma_brain_run_claims" ENABLE TRIGGER USER;
                        """, conn);
                    unownedCmd.Parameters.AddWithValue("id", missingOwnerId);
                    await unownedCmd.ExecuteNonQueryAsync();
                }

                var pgFence = sp.GetRequiredService<PostgresRunClaimFence>();
                // BackfillAcceptedAtAsync must skip positively erased rows and not let the missing-owner row stop healthyPending.
                await pgFence.BackfillAcceptedAtAsync(default);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var chk = new NpgsqlCommand("""
                        SELECT accepted_at IS NOT NULL FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id;
                        """, conn);
                    chk.Parameters.AddWithValue("id", healthyPending.ElsaInstanceId);
                    Convert.ToBoolean(await chk.ExecuteScalarAsync()).Should().BeTrue(
                        "healthy pending claim behind erased and missing-owner rows must still get accepted_at backfilled");
                }

                // Sweep must execute BOTH healthyDue and healthyPending despite the erased and missing-owner rows ahead of them.
                var sweep = sp.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();
                var handled = await sweep.SweepOnceAsync(default);
                handled.Should().Be(2, "both healthy due timer and healthy pending receipt behind erased/missing-owner rows must run");

                using (var verifyScope = sp.CreateScope())
                {
                    var store = verifyScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var dueInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = healthyDue.ElsaInstanceId }))!;
                    DesktopStepMailbox.Read(dueInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                        .Kind.Should().Be(DesktopDirectiveKinds.Execute);
                    var pendInst = (await store.FindAsync(new WorkflowInstanceFilter { Id = healthyPending.ElsaInstanceId }))!;
                    DesktopStepMailbox.Read(pendInst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                        .StageId.Should().Be("step_two");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task AcquireAsync_returns_post_lock_clock_timestamp_under_row_lock_contention_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "acquire_clock_contention", async connStr =>
        {
            var twoStep = TwoStepFlow("sample-pg-acq-clock");
            var (sp, hosted, _) = await BuildTakeoverHostAsync(connStr, cellId: "cell-acq-clock", extraFlows: [twoStep]);
            try
            {
                string instId;
                using (var scope = sp.CreateScope())
                {
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    instId = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-acq-clock", Caller = Caller, WorkflowId = "sample-pg-acq-clock",
                        Issue = new IssueContext { Title = "Clock contention" }, ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-acq", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!.ElsaInstanceId;
                }

                var fence = sp.GetRequiredService<PostgresRunClaimFence>();
                var lockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var blocker = Task.Run(async () =>
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    await using var tx = await conn.BeginTransactionAsync();
                    await using (var cmd = new NpgsqlCommand("""
                        SELECT generation FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id FOR UPDATE;
                        """, conn, tx))
                    {
                        cmd.Parameters.AddWithValue("id", instId);
                        await cmd.ExecuteScalarAsync();
                    }
                    lockHeld.TrySetResult();
                    await releaseLock.Task;
                    await tx.CommitAsync();
                });

                await lockHeld.Task;
                var beforeAcquire = await fence.GetCurrentTimeAsync(default);
                var acquireTask = fence.AcquireAsync(instId, createIfMissing: false, default);
                await Task.Delay(TimeSpan.FromMilliseconds(1200));
                var beforeRelease = await fence.GetCurrentTimeAsync(default);
                releaseLock.TrySetResult();

                var acq = await acquireTask;
                await blocker;
                acq.Should().NotBeNull();
                acq!.DatabaseUtcNow.Should().NotBeNull();
                acq.DatabaseUtcNow!.Value.Should().BeOnOrAfter(beforeRelease.AddMilliseconds(-150),
                    "AcquireAsync must return post-lock clock_timestamp(), not transaction-start NOW()");
                (acq.DatabaseUtcNow.Value - beforeAcquire).Should().BeGreaterOrEqualTo(TimeSpan.FromMilliseconds(900));
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Simultaneous_wide_trees_with_sweep_workers_and_live_requests_do_not_deadlock_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "wide_trees_pool_admit", async connStr =>
        {
            var retryFlow = RetryFlow("sample-pg-pool-retry", pauseSeconds: 2);
            var liveFlow = TwoStepFlow("sample-pg-pool-live");
            var (sp, hosted, _) = await BuildTakeoverHostAsync(
                connStr, cellId: "cell-wide-pg",
                extraFlows: [retryFlow, liveFlow],
                maxLockPoolSize: PostgresAdvisoryDistributedLockProvider.MinLockPoolSize,
                overdueGrace: TimeSpan.FromMilliseconds(50));
            try
            {
                // 1. Create 3 multi-child trees (each with 4 fan-out children = 5 locks per tree).
                var treeRunIds = new List<string>();
                for (var t = 0; t < 3; t++)
                {
                    var runId = $"run-pg-tree-{t}";
                    using var scope = sp.CreateScope();
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId, Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = $"PG wide tree {t}", Summary = string.Empty, Labels = new() { "fanout:4" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = $"th-pg-t-{t}", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    var spawned = (await b.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runId, Caller = Caller, ElsaInstanceId = st.ElsaInstanceId,
                        BookmarkToken = st.BookmarkToken, StepSeq = 1, StageId = "plan",
                        Receipt = new StepReceipt
                        {
                            Status = ReceiptStatus.Succeeded,
                            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
                        },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().HaveCount(4);
                    treeRunIds.Add(runId);
                }

                // 2. Create 4 overdue retry runs for background sweep workers.
                var pastIso = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O");
                var sweepIds = new List<string>();
                for (var r = 0; r < 4; r++)
                {
                    var runId = $"run-pg-sweep-{r}";
                    using var scope = sp.CreateScope();
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId, Caller = Caller, WorkflowId = "sample-pg-pool-retry",
                        Issue = new IssueContext { Title = $"PG sweep {r}" }, ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = $"th-pg-s-{r}", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    await b.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runId, Caller = Caller, ElsaInstanceId = st.ElsaInstanceId,
                        BookmarkToken = st.BookmarkToken, StepSeq = 1, StageId = "scan",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                        Capabilities = RetryCaps,
                    }, default);
                    sweepIds.Add(st.ElsaInstanceId);
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var dueCmd = new NpgsqlCommand("""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = regexp_replace("Data", '("[Rr]esumeAt"[[:space:]]*:[[:space:]]*)"[^"]+"', '\1"' || @pastIso || '"', 'g')
                        WHERE "Id" = ANY(@ids);
                        UPDATE "Elsa"."tamma_brain_run_claims"
                        SET due_at = NOW() - INTERVAL '2 minutes', next_try_at = NULL, tries = 0
                        WHERE instance_id = ANY(@ids);
                        """, conn);
                    dueCmd.Parameters.AddWithValue("pastIso", pastIso);
                    dueCmd.Parameters.AddWithValue("ids", sweepIds.ToArray());
                    await dueCmd.ExecuteNonQueryAsync();
                }

                // 3. Create 4 live runs.
                var liveStarts = new List<(string RunId, InternalCellDirectiveResponse Dir)>();
                for (var l = 0; l < 4; l++)
                {
                    var runId = $"run-pg-live-{l}";
                    using var scope = sp.CreateScope();
                    var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var st = (await b.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId, Caller = Caller, WorkflowId = "sample-pg-pool-live",
                        Issue = new IssueContext { Title = $"PG live {l}" }, ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = $"th-pg-l-{l}", Origin = RunOrigin.Chat },
                        Capabilities = RetryCaps,
                    }, default)).Value!;
                    liveStarts.Add((runId, st));
                }

                var sweep = sp.GetServices<IHostedService>().OfType<BrainCellOverdueTimerService>().Single();

                var cancelTasks = treeRunIds.Select(id => Task.Run(async () =>
                {
                    using var scope = sp.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .CancelAsync(new InternalCellCancelRequest { RunId = id, Caller = Caller }, default);
                })).ToArray();

                var sweepTask = sweep.SweepOnceAsync(default);

                var liveTasks = liveStarts.Select(x => Task.Run(async () =>
                {
                    using var scope = sp.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = x.RunId, Caller = Caller, ElsaInstanceId = x.Dir.ElsaInstanceId,
                            BookmarkToken = x.Dir.BookmarkToken, StepSeq = 1, StageId = "step_one",
                            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                            Capabilities = RetryCaps,
                        }, default);
                })).ToArray();

                await Task.WhenAll(cancelTasks.Cast<Task>().Concat(liveTasks).Append(sweepTask));

                foreach (var c in cancelTasks) (await c).Ok.Should().BeTrue("wide tree cancel must complete without deadlock");
                foreach (var l in liveTasks) (await l).Ok.Should().BeTrue("live requests must not be starved");
                (await sweepTask).Should().Be(4, "all overdue sweep items must complete alongside wide trees and live requests");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    private sealed class PgCaptureLogger<T>(System.Collections.Concurrent.ConcurrentBag<(LogLevel Level, string Message)> entries) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Add((logLevel, formatter(state, exception)));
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
