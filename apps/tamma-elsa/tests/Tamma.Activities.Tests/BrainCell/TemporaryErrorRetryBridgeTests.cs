using System.Text.Json;
using Elsa.Common.Services;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// End-to-end bridge and restart tests for temporary-error retry with durable backoff timers (Goals A–D):
/// capability gating for released Desktops, visible retry wait, cancellation, cell restart durability,
/// service <c>Retry-After</c> cutoff, account-limit pass-through, risky-action verification guard,
/// flow-data pause schedule validation, and lasting-error routing.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class TemporaryErrorRetryBridgeTests
{
    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread = "thread-retry") => new()
    {
        DeviceId = "dev-1", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static List<string> RetryCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static BrainFlowFile CatalogFlow(string id, string specJson)
        => SampleSubFlows.File(id, specJson, contract: null);

    private static async Task<ServiceProvider> StartCellAsync(
        OverdueWaitRestartTests.Stores disk,
        Action<IServiceCollection> scheduler,
        params BrainFlowFile[] extraFlows)
    {
        WaitForDesktopStepActivity.CallChangesLookup = (type, key) => CatalogCalls.Find(type, key)?.Changes;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(disk.Definitions);
        services.AddSingleton(disk.Instances);
        services.AddSingleton(disk.Bookmarks);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        scheduler(services);
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        var cell = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(cell);
        var allFlows = SampleFlowCell.Flows.Concat(extraFlows).ToArray();
        await SampleFlowCell.SeedAsync(cell, allFlows);
        return cell;
    }

    private sealed class NeverFires : IScheduler
    {
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default) => default;
        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys = null, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) => default;
    }

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> run)
    {
        using var scope = cell.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    // ── Capability gating: released Desktops see no change ──────────────

    [Test]
    public async Task Client_without_temporary_error_retry_capability_gets_todays_behaviour()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var started = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-legacy", Caller = Caller, WorkflowId = DesktopRequirementsPolicy.WorkflowId,
            Issue = new IssueContext { Title = "Legacy" }, ProtocolVersion = "v2", RunContext = Context(),
            // No temporary_error_retry capability
        }, default))).Value!;

        var refused = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit" },
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("invalid_reason_code");

        // Plain failed receipt retries synchronously as before (no WaitRetry).
        var normal = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
        }, default))).Value!;
        normal.Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    // ── Goal A: Durable timer, visibility, idempotency, restart survival ─

    [Test]
    public async Task Temporary_error_waits_on_durable_timer_is_visible_survives_restart_and_retries()
    {
        var flow = CatalogFlow("sample-temp-retry", """
        {
          "retry_backoff_seconds": [1, 2],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "verify": "complete", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        string instanceId;
        string waitBookmark;
        long retryAtMs;

        // Cell 1 parks the run on a durable Delay bookmark (NeverFires prevents firing before restart).
        await using (var cell1 = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow))
        {
            var start = (await Bridge(cell1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-restart-retry", Caller = Caller, WorkflowId = "sample-temp-retry",
                Issue = new IssueContext { Title = "Retry test" }, ProtocolVersion = "v2",
                RunContext = Context(), Capabilities = RetryCaps,
            }, default))).Value!;
            instanceId = start.ElsaInstanceId;

            var paused = (await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;

            var retryWait = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
            retryWait.StageId.Should().Be("scan");
            retryWait.ReasonCode.Should().Be("rate_limit");
            retryWait.Attempt.Should().Be(1);
            retryWait.MaxAttempts.Should().Be(2);
            retryWait.RetryAtMs.Should().BeGreaterThan(0);
            waitBookmark = paused.BookmarkToken;
            retryAtMs = retryWait.RetryAtMs;

            // Visible on /active and /open ONLY when caller sends temporary_error_retry on THIS call (Finding #6).
            var active = (await Bridge(cell1, b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = Caller, DeviceId = "dev-1", ThreadId = "thread-retry", Capabilities = RetryCaps,
            }, default))).Value!;
            active.Runs.Should().ContainSingle().Which.WaitingFor.Should().Be("retry_wait");
            active.Runs[0].StageLabel.Should().Be("Waiting to retry");
            active.Runs[0].Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

            var open = (await Bridge(cell1, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller, Capabilities = RetryCaps }, default))).Value!;
            open.Runs.Should().ContainSingle();
            open.Runs[0].WaitingFor.Should().Be("retry_wait");
            open.Runs[0].WaitsForPerson.Should().BeFalse();
            open.Runs[0].ReasonCode.Should().Be("rate_limit");

            // Rolled-back client/gateway without temporary_error_retry on THIS call sees NO wait_retry, NO retry_wait, NO retry_waiting, NO new events!
            var legacyActive = (await Bridge(cell1, b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = Caller, DeviceId = "dev-1", ThreadId = "thread-retry",
            }, default))).Value!;
            legacyActive.Runs.Should().ContainSingle();
            legacyActive.Runs[0].WaitingFor.Should().Be("step");
            legacyActive.Runs[0].Decision.Should().BeNull();

            var legacyOpen = (await Bridge(cell1, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller }, default))).Value!;
            legacyOpen.Runs.Should().ContainSingle().Which.WaitingFor.Should().Be("step");

            var legacyContinue = await Bridge(cell1, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            }, default));
            legacyContinue.StatusCode.Should().Be(409);
            legacyContinue.Error.Should().Be("no_pending_step");

            var legacyDup = await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waitBookmark, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            }, default));
            legacyDup.StatusCode.Should().Be(409);
            legacyDup.Error.Should().Be("no_pending_step");

            var legacyEvents = (await Bridge(cell1, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            }, default))).Value!.Events;
            legacyEvents.Select(e => e.Kind).Should().NotContain(DesktopRunEventKinds.RetryScheduled);

            // Continue WITH capability while waiting returns the same WaitRetry without restarting the timer.
            var cont = (await Bridge(cell1, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            cont.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.RetryAtMs.Should().Be(retryAtMs);

            // Duplicate / stale next-step WITH capability while waiting is refused with 409 retry_waiting.
            var dup = await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waitBookmark, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));
            dup.StatusCode.Should().Be(409);
            dup.Error.Should().Be("retry_waiting");
        }

        // Wait until the persisted timer is due, then start a brand-new cell over the same stores.
        await Task.Delay(1200);
        await using var cell2 = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // Wait for the durable timer to fire and re-emit the Execute directive.
        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 40; i++)
        {
            var cont = (await Bridge(cell2, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                ready = cont;
                break;
            }
            await Task.Delay(50);
        }

        ready.Should().NotBeNull("durable timer must fire after cell restart and re-emit the step");
        ready!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("scan");

        // Completing the retried step finishes the run.
        var done = (await Bridge(cell2, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = ready.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var events = (await Bridge(cell2, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Select(e => e.Kind).Should().Contain(DesktopRunEventKinds.RetryScheduled).And.Contain(DesktopRunEventKinds.RetryReady);
    }

    // ── Goal A: Cancellable while waiting ───────────────────────────────

    [Test]
    public async Task Run_waiting_to_retry_can_be_cancelled_and_timer_never_fires()
    {
        var flow = CatalogFlow("sample-cancel-retry", """
        {
          "retry_backoff_seconds": [60],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cancel-retry", Caller = Caller, WorkflowId = "sample-cancel-retry",
            Issue = new IssueContext { Title = "Cancel" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cancel-retry", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var cancelled = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cancel-retry", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
        }, default))).Value!;
        cancelled.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        disk.Bookmarks.List().Should().BeEmpty("cancelling removes the durable retry timer bookmark");
    }

    // ── Goal A: Retry-After > remaining window stops at once ────────────

    [Test]
    public async Task Service_retry_after_longer_than_remaining_time_stops_retrying_at_once()
    {
        var flow = CatalogFlow("sample-retry-after", """
        {
          "retry_backoff_seconds": [10, 30],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-ra", Caller = Caller, WorkflowId = "sample-retry-after",
            Issue = new IssueContext { Title = "RA" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // Total window is 40s; service asks to wait 120s -> stops retrying at once!
        var stopped = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-ra", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 120_000,
                ExecutedRole = BrainRole.Architect,
            },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var wait = stopped.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
        wait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("orchestrator is authorized on a non-risky stage");
    }

    // ── Goal B: Account limit does NOT pause ────────────────────────────

    [Test]
    public async Task Account_limit_is_never_paused_by_backoff()
    {
        var flow = CatalogFlow("sample-acct-limit", """
        {
          "retry_backoff_seconds": [10, 30],
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "timeout": "none", "choices": { "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct", Caller = Caller, WorkflowId = "sample-acct-limit",
            Issue = new IssueContext { Title = "Acct" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // Round-3 Point 9: account_limit on a risky stage must NEVER emit check_effect, wait_retry, OR AwaitHuman!
        var escalated = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;

        escalated.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
    }

    // ── Goal C & D: Risky action check + lasting error routing ──────────

    [Test]
    public async Task Risky_action_checks_Desktop_first_then_orchestrator_then_person_and_never_repeats_already_applied()
    {
        var flow = CatalogFlow("sample-risky-commit", """
        {
          "retry_backoff_seconds": [10, 30],
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "inspect": "next", "abort": "escalate" } } }
              }
            },
            { "stage_id": "inspect", "title": "Inspect remote", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow);

        // 1. Network error on push -> Cell asks Desktop check_effect with ordered actions[]!
        var start1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, WorkflowId = "sample-risky-commit",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var checkReq = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = start1.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var checkBody = checkReq.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check;
        checkBody.StageId.Should().Be("push_it");
        checkBody.ReasonCode.Should().Be("network");
        checkBody.Actions.Should().ContainSingle();
        checkBody.Actions[0].ActionId.Should().Be("action-0");
        checkBody.Actions[0].ActionKey.Should().Be("push");
        checkBody.Actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);

        // Sending a plain receipt without effect_check_result is rejected with 400!
        var missingResult = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkReq.BookmarkToken, StepSeq = 2, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default));
        missingResult.StatusCode.Should().Be(400);
        missingResult.Error.Should().Be("effect_check_result_required");

        // Failed check reporting not_applied STILL counts as unknown (Point 5), offering ONLY check_again, confirm_done, abort (NO retry)!
        var afterFailedCheck = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkReq.BookmarkToken, StepSeq = 2, StageId = "push_it",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusFailed,
                Actions = new() { new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = afterFailedCheck.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait.Options.Select(o => o.Id).Should().BeEquivalentTo(new[] { AutomaticAnswers.ChoiceCheckAgain, AutomaticAnswers.ChoiceConfirmDone, AutomaticAnswers.Abort });
        wait.Options.Single(o => o.Id == AutomaticAnswers.ChoiceCheckAgain).Orchestrator.Should().BeTrue();
        wait.Options.Single(o => o.Id == AutomaticAnswers.ChoiceConfirmDone).Orchestrator.Should().BeFalse();

        // Auto cannot pick confirm_done (400)!
        var autoConfirm = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = afterFailedCheck.BookmarkToken, WaitId = wait.WaitId,
            Choice = AutomaticAnswers.ChoiceConfirmDone, AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        autoConfirm.StatusCode.Should().Be(400);

        // Orchestrator picks check_again -> emits check_effect again (NEVER blind execute)!
        var checkAgain = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = afterFailedCheck.BookmarkToken, WaitId = wait.WaitId,
            Choice = AutomaticAnswers.ChoiceCheckAgain, AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        checkAgain.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        // Desktop now proves already_applied WITH valid push proof -> step counts as DONE, run completes, nobody asked (Point 5)!
        var provedDone = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-unknown", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkAgain.BookmarkToken, StepSeq = 3, StageId = "push_it",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new()
                {
                    new()
                    {
                        ActionId = "action-0",
                        EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                        Proof = new EffectCheckProof { RemoteRef = "refs/heads/feat/x", CommitId = "abcdef1234567" },
                    },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        provedDone.Decision.Should().BeOfType<InternalCellDecision.Complete>("already_applied with valid proof completes stage without asking anyone");

        // 2. Successful check proving not_applied -> safe to schedule backoff retry!
        var start2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-push-check-not-applied", Caller = Caller, WorkflowId = "sample-risky-commit",
            Issue = new IssueContext { Title = "Push 2" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var checkReq2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-not-applied", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = start2.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        checkReq2.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        var verified = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-not-applied", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = checkReq2.BookmarkToken, StepSeq = 2, StageId = "push_it",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new() { new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        verified.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.ReasonCode.Should().Be("network");

        // 3. Finding #5 + Round-3 Point 5 on DesktopCyclePolicy (open_pull_request + step_failed + already_applied):
        //    must NEVER hit the default retry branch AND offers ONLY check_again, confirm_done, abort (NO retry).
        var cycleAtOpenPr = DesktopCyclePolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.OpenPr };
        var cycleAfter = DesktopCyclePolicy.Advance(
            cycleAtOpenPr,
            WaitForDesktopStepActivity.OutcomeFailed,
            """{"status":"failed","reason_code":"step_failed","effect_status":"already_applied"}""",
            lastingErrorReason: StepErrorClassifier.ActionAlreadyApplied);
        cycleAfter.PendingWait.Should().NotBeNull("DesktopCyclePolicy must pause instead of retrying open_pull_request");
        cycleAfter.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.ActionAlreadyApplied);
        cycleAfter.PendingWait.Options.Select(o => o.Id).Should().NotContain("retry");
        cycleAfter.Attempts.GetValueOrDefault(DesktopCyclePolicy.OpenPr).Should().Be(0);

        // Person confirming done advances past open_pull_request to merge!
        var confirmed = DesktopCyclePolicy.ApplyHumanResponse(cycleAfter, false, AutomaticAnswers.ChoiceConfirmDone, null, DesktopLoopSettle.ByPerson);
        confirmed.Stage.Should().Be(DesktopCyclePolicy.Merge);
        confirmed.DeliveredViaPr.Should().BeTrue();
    }

    // ── Goal D: Missing tool carries reason without inventing install flow ─

    [Test]
    public async Task Missing_tool_carries_tool_missing_reason_to_lasting_error_route()
    {
        var flow = CatalogFlow("sample-missing-tool", """
        {
          "retry_backoff_seconds": [10],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-tool", Caller = Caller, WorkflowId = "sample-missing-tool",
            Issue = new IssueContext { Title = "Tool" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var asked = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-tool", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "tool_missing", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var wait = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.ToolMissing);
    }

    // ── Flow data validation & engine version ───────────────────────────

    [Test]
    public void Flow_spec_retry_backoff_seconds_is_validated_and_requires_engine_27()
    {
        var valid = """
        {
          "retry_backoff_seconds": [5, 15, 30],
          "stages": [
            { "stage_id": "s1", "title": "S1", "role": "architect", "kind": "work",
              "retry_backoff_seconds": [2, 4] }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(valid).Should().BeEmpty();
        CatalogFlowPolicy.RequiredEngine(valid).Should().Be(27);

        var bad = """
        {
          "retry_backoff_seconds": [0, 5000],
          "stages": [
            { "stage_id": "s1", "title": "S1", "role": "architect", "kind": "work" }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(bad).Should().NotBeEmpty();
    }

    // ── Header capabilities + full exhaustion + coded flow ──────────────

    [Test]
    public void Per_request_client_capabilities_header_merges_with_body_capabilities()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers[BrainCellWire.HeaderClientCapabilities] = "temporary_error_retry, marked_answers";

        var merged = BrainCellEndpoints.MergeHeaderCapabilities(http, new List<string> { "calls_and_fill", "marked_answers" });
        merged.Should().NotBeNull();
        merged!.Should().BeEquivalentTo(new[] { "calls_and_fill", "marked_answers", "temporary_error_retry" });

        var fromNull = BrainCellEndpoints.MergeHeaderCapabilities(http, null);
        fromNull.Should().BeEquivalentTo(new[] { "temporary_error_retry", "marked_answers" });
    }

    [Test]
    public async Task Exhausting_backoff_schedule_becomes_lasting_error_carrying_temporary_error()
    {
        var flow = CatalogFlow("sample-exhaust-retry", """
        {
          "retry_backoff_seconds": [1],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "verify": "complete", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-exhaust", Caller = Caller, WorkflowId = "sample-exhaust-retry",
            Issue = new IssueContext { Title = "Exhaust" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // 1st failure -> enters single 1s backoff wait.
        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "server_error", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.Attempt.Should().Be(1);

        // Wait for the 1s durable timer to fire and re-emit the step.
        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 60; i++)
        {
            var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute)
            {
                ready = cont;
                break;
            }
            await Task.Delay(50);
        }
        ready.Should().NotBeNull();

        // 2nd failure -> schedule exhausted -> counts as lasting error carrying temporary_error.
        var exhausted = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = ready!.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "server_error", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var wait = exhausted.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }

    // ── Finding #7: Long stage id (>= 26 chars) with TWO pauses ─────────

    [Test]
    public async Task Long_stage_id_with_two_backoff_pauses_fires_both_timers_uniquely()
    {
        const string longStage = "stage_with_a_very_long_identifier_over_thirty_chars";
        var flow = CatalogFlow("sample-long-stage-retry", $$"""
        {
          "retry_backoff_seconds": [1, 1, 5],
          "stages": [
            { "stage_id": "{{longStage}}", "title": "Long stage", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-long-stage", Caller = Caller, WorkflowId = "sample-long-stage-retry",
            Issue = new IssueContext { Title = "Long" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var cur = start;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-long-stage", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = (uint)attempt, StageId = longStage,
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.Attempt.Should().Be(attempt);

            InternalCellDirectiveResponse? ready = null;
            for (var i = 0; i < 60; i++)
            {
                var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-long-stage", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
                }, default))).Value!;
                if (cont.Decision is InternalCellDecision.Execute)
                {
                    ready = cont;
                    break;
                }
                await Task.Delay(50);
            }
            ready.Should().NotBeNull($"timer {attempt} must fire for long stage id '{longStage}'");
            cur = ready!;
        }

        // Complete after 2nd pause.
        var done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-long-stage", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = 3, StageId = longStage,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Coded_flow_with_temporary_error_retry_pauses_and_propagates_lasting_error_with_same_result_tracking()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()));

        // 1. Temporary error on desktop-requirements enters WaitRetry using default schedule [10,30,60,180,300].
        var start1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-req-temp", Caller = Caller, WorkflowId = DesktopRequirementsPolicy.WorkflowId,
            Issue = new IssueContext { Title = "Req temp" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-temp", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = start1.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout" },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var retryWait = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
        retryWait.ReasonCode.Should().Be("timeout");
        retryWait.Attempt.Should().Be(1);
        retryWait.MaxAttempts.Should().Be(5);

        // 2. Retry-After exceeding default total window (580s) stops at once and asks via AwaitHuman carrying the reason;
        //    repeating the same lasting error right after an automatic retry triggers same_result_after_answer (Finding #8)!
        var start2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-req-ra", Caller = Caller, WorkflowId = DesktopRequirementsPolicy.WorkflowId,
            Issue = new IssueContext { Title = "Req ra" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var asked = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-ra", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = start2.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 1_500_000 },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var wait = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);

        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-ra", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = asked.BookmarkToken, WaitId = wait.WaitId, Choice = DesktopRequirementsPolicy.ChoiceRetry,
            AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        var sameAgain = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-ra", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 1_500_000 },
            Capabilities = RetryCaps,
        }, default))).Value!;
        sameAgain.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode
            .Should().Be(DesktopRequirementsPolicy.SameResultAfterAnswer, "repeated lasting error must trigger same_result_after_answer");
    }

    // ── Round-3 Point 7: Fixed eligibility at start + resume gate + parent continue child tokens ─

    [Test]
    public async Task Eligibility_fixed_at_start_resume_gates_wait_retry_and_parent_continue_includes_waiting_child_tokens()
    {
        var legacyFlow = CatalogFlow("sample-legacy-fixed", """
        {
          "retry_backoff_seconds": [10],
          "retry_time_limit_seconds": 120,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var childFlow = SampleSubFlows.File("sample-retry-child", """
        {
          "retry_backoff_seconds": [10],
          "retry_time_limit_seconds": 120,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var parentFlow = SampleSubFlows.File("retry-parent", """
        {
          "stages": [
            { "stage_id": "run_child", "title": "Run child", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-retry-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            }
          ]
        }
        """, contract: null);
        var treeFlows = SampleSubFlows.WithEngines(new[] { childFlow, parentFlow });

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()),
            treeFlows.Append(legacyFlow).ToArray());

        // 1. Run started WITHOUT temporary_error_retry NEVER becomes eligible even if later calls declare it!
        var legacyStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-legacy-fixed", Caller = Caller, WorkflowId = "sample-legacy-fixed",
            Issue = new IssueContext { Title = "Legacy" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default))).Value!;
        var legacyNext = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy-fixed", Caller = Caller, ElsaInstanceId = legacyStart.ElsaInstanceId,
            BookmarkToken = legacyStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        legacyNext.StatusCode.Should().Be(400, "existing run started without temporary_error_retry never changes eligibility");

        // 2. Parent started WITH temporary_error_retry propagates eligibility + engine 27 to child;
        //    resume_state without capability refuses wait_retry; parent /continue passes child's token & decision!
        var parentStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-retry", Caller = Caller, WorkflowId = "retry-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;
        var spawned = parentStart.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        var child = spawned.Children.Single();

        var childPaused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        childPaused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // resume_state WITHOUT capability MUST NOT return wait_retry!
        var resumeNoCap = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = childPaused.BookmarkToken, ResumeState = ResumeState.Paused,
            Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default));
        resumeNoCap.StatusCode.Should().Be(409);
        resumeNoCap.Error.Should().Be("not_resumable");

        // Parent /continue WITH capability passes on the waiting child's waiting_for, bookmark_token, and wait_retry decision!
        var parentCont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = parentStart.ElsaInstanceId,
            Capabilities = RetryCaps,
        }, default))).Value!;
        var childState = parentCont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.ChildStates!.Single();
        childState.WaitingFor.Should().Be("retry_wait");
        childState.BookmarkToken.Should().Be(childPaused.BookmarkToken);
        childState.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
    }

    // ── Round-3 Point 8: Late restart past retry_time_limit_seconds stops instead of handing out work ─

    [Test]
    public async Task Late_restart_past_retry_time_limit_stops_instead_of_handing_out_work()
    {
        var flow = CatalogFlow("sample-late-restart", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 1,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        string instanceId;
        await using (var cell1 = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow))
        {
            var start = (await Bridge(cell1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-late-limit", Caller = Caller, WorkflowId = "sample-late-restart",
                Issue = new IssueContext { Title = "Late" }, ProtocolVersion = "v2",
                RunContext = Context(), Capabilities = RetryCaps,
            }, default))).Value!;
            instanceId = start.ElsaInstanceId;

            var paused = (await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-late-limit", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default))).Value!;
            paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();
        }

        // Wait past the 1s retry_time_limit_seconds while cell is down, then boot cell2:
        // OnRetryTimerAsync MUST check deadlineMs and escalate (temporary_error) instead of handing out Execute!
        await Task.Delay(1300);
        await using var cell2 = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        InternalCellDirectiveResponse? stopped = null;
        for (var i = 0; i < 60; i++)
        {
            var cont = (await Bridge(cell2, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-late-limit", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Escalate)
            {
                stopped = cont;
                break;
            }
            cont.Decision.Should().NotBeOfType<InternalCellDecision.Execute>("past retry_time_limit_seconds must never hand out work");
            await Task.Delay(50);
        }
        stopped.Should().NotBeNull();
        stopped!.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }
}
