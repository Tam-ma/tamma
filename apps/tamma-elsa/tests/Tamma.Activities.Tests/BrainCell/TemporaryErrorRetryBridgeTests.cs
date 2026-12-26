using System.Text;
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
using Microsoft.AspNetCore.Http;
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
/// End-to-end bridge, HTTP endpoint, and restart tests for temporary-error retry with durable backoff timers,
/// exact effect-check proofs, capability drop (<c>422 client_update_required</c>), <c>account_limit</c> wait routing,
/// pre-shortening receipt classification, and uniform open risky-doubt handling across all policies.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class TemporaryErrorRetryBridgeTests
{
    private const string ShaFull = "cccccccccccccccccccccccccccccccccccccccc";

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

        var elsaRuntime = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(elsaRuntime);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp => new DistributedLockingWorkflowRuntime(
            (IWorkflowRuntime)(elsaRuntime.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, elsaRuntime.ImplementationType!)),
            distributedLocks: null,
            sp.GetRequiredService<BrainCellInstanceLocks>(),
            workflowScheduler: sp.GetService<IWorkflowScheduler>(),
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50)), elsaRuntime.Lifetime));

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
        }, default))).Value!;

        var refused = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit" },
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("invalid_reason_code");

        var normal = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-legacy", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
        }, default))).Value!;
        normal.Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    // ── Goal A + Round-4 Point 6: Durable timer, visibility, 422 client_update_required on capability loss ─

    [Test]
    public async Task Temporary_error_waits_on_durable_timer_is_visible_enforces_422_on_lost_capability_survives_restart_and_retries()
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

        await using (var cell1 = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow))
        {
            var start = (await Bridge(cell1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-restart-retry", Caller = Caller, WorkflowId = "sample-temp-retry",
                Issue = new IssueContext { Title = "Retry test" }, ProtocolVersion = "v2",
                RunContext = Context(), Capabilities = RetryCaps,
            }, default))).Value!;
            instanceId = start.ElsaInstanceId;

            // Contract: retry_after_ms on non-temporary receipt is rejected with 400.
            var badRa = await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", RetryAfterMs = 5000, ExecutedRole = BrainRole.Architect },
                Capabilities = RetryCaps,
            }, default));
            badRa.StatusCode.Should().Be(400);
            badRa.Error.Should().Be("invalid_receipt");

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

            // Visible on /active and /open WITH capability.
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

            // Round-4 Point 6: calling WITHOUT temporary_error_retry on an eligible run answers 422 client_update_required
            // BEFORE changing anything, hides new decisions/choices on /active, and refuses old resume bookmarks!
            var legacyActive = (await Bridge(cell1, b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = Caller, DeviceId = "dev-1", ThreadId = "thread-retry",
            }, default))).Value!;
            legacyActive.Runs.Should().ContainSingle();
            legacyActive.Runs[0].WaitingFor.Should().Be("step");
            legacyActive.Runs[0].Decision.Should().BeNull();

            var legacyContinue = await Bridge(cell1, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            }, default));
            legacyContinue.StatusCode.Should().Be(422);
            legacyContinue.Error.Should().Be("client_update_required");

            var legacyNext = await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waitBookmark, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            }, default));
            legacyNext.StatusCode.Should().Be(422);
            legacyNext.Error.Should().Be("client_update_required");

            var legacyResume = await Bridge(cell1, b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waitBookmark, ResumeState = ResumeState.Suspended,
            }, default));
            legacyResume.StatusCode.Should().Be(422);
            legacyResume.Error.Should().Be("client_update_required");

            var legacyEvents = await Bridge(cell1, b => b.EventsAsync(new InternalCellEventsRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            }, default));
            legacyEvents.StatusCode.Should().Be(422);
            legacyEvents.Error.Should().Be("client_update_required");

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

        await Task.Delay(1200);
        await using var cell2 = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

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

    // ── Goal A + Point 6: Cancel stays possible even without capability ─

    [Test]
    public async Task Run_waiting_to_retry_can_be_cancelled_even_without_capability_and_timer_never_fires()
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

        // Cancel stays possible without temporary_error_retry capability!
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

    // ── Round-4 Point 8: account_limit waits as lasting error with retry ─

    [Test]
    public async Task Account_limit_is_never_paused_or_checked_and_waits_with_retry_as_choice()
    {
        var flow = CatalogFlow("sample-acct-limit", """
        {
          "retry_backoff_seconds": [10, 30],
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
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
            RunId = "run-acct", Caller = Caller, WorkflowId = "sample-acct-limit",
            Issue = new IssueContext { Title = "Acct" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // Round-4 Point 8: all usable accounts exhausted -> never pauses with backoff, never emits check_effect,
        // and does NOT end the run — waits with reason_code: account_limit and "retry" as a choice!
        var waiting = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;

        var wait = waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        wait.Options.Select(o => o.Id).Should().Contain("retry").And.Contain("abort");
    }

    // ── Round-4 Points 2, 3, 4, 5, 7 + Contract: HTTP effect_check_result + proofs + independent doubt ─

    [Test]
    public async Task Http_effect_check_with_header_capability_verifies_exact_proof_keeps_route_independent_doubt_and_emits_check_kind_event()
    {
        // Note: custom ask reason "custom_fail" + custom choices { retry, abort } MUST NOT overwrite risky_action_unverified (Point 5)!
        var flow = CatalogFlow("sample-risky-commit", """
        {
          "retry_backoff_seconds": [10, 30],
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "reason": "custom_fail", "answers": "orchestrator", "timeout": "none", "choices": { "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow);

        var start1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-push-check-http", Caller = Caller, WorkflowId = "sample-risky-commit",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var checkReq = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = start1.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var checkBody = checkReq.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check;
        checkBody.StageId.Should().Be("push_it");
        checkBody.ReasonCode.Should().Be("network");
        checkBody.Actions.Should().ContainSingle();
        checkBody.Actions[0].ActionId.Should().Be("call-0");
        checkBody.Actions[0].CallIndex.Should().Be(0);
        checkBody.Actions[0].ActionKey.Should().Be("push");
        checkBody.Actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);

        // Contract: step.effect_check_requested carries its own check_kind field (NOT reason_code)!
        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        var checkEvent = events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.EffectCheckRequested).Subject;
        checkEvent.CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
        checkEvent.ReasonCode.Should().BeNull();

        // Contract: sending BOTH receipt and effect_check_result is rejected with 400!
        var bothSent = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkReq.BookmarkToken, StepSeq = 2, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusFailed,
                Actions = new() { new() { ActionId = "call-0", EffectStatus = RiskyActionRetryGuard.EffectUnknown } },
            },
            Capabilities = RetryCaps,
        }, default));
        bothSent.StatusCode.Should().Be(400);

        // Round-4 Point 2 (BLOCKING): send effect_check_result through HTTP BrainCellEndpoints.NextStep WITH header capability!
        var failedBody = BrainCellWire.Serialize(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkReq.BookmarkToken, StepSeq = 2, StageId = "push_it",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusFailed,
                Actions = new() { new() { ActionId = "call-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
            },
            // Capabilities intentionally omitted from body and sent ONLY via X-Tamma-Client-Capabilities header!
        });
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Request.Headers[BrainCellWire.HeaderClientCapabilities] = "calls_and_fill, temporary_error_retry";
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(failedBody);
        http.Items[BrainCellAuthFilter.TenantItem] = Caller.TenantId;
        using (var scope = cell.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var httpRes = await BrainCellEndpoints.NextStep(http, bridge, new BrainCellOptions { Pool = CellPool.Desktop }, default);
            await httpRes.ExecuteAsync(http);
        }
        http.Response.StatusCode.Should().Be(200, "BrainCellEndpoints header merge must preserve effect_check_result");
        var afterFailedCheck = BrainCellWire.Deserialize<InternalCellDirectiveResponse>(
            Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));

        // Point 5: flow's custom ask reason "custom_fail" and choices {retry, abort} MUST NOT overwrite risky_action_unverified!
        var wait = afterFailedCheck.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait.Options.Select(o => o.Id).Should().BeEquivalentTo(new[] { AutomaticAnswers.ChoiceCheckAgain, AutomaticAnswers.ChoiceConfirmDone, AutomaticAnswers.Abort });
        wait.Options.Single(o => o.Id == AutomaticAnswers.ChoiceCheckAgain).Orchestrator.Should().BeTrue();
        wait.Options.Single(o => o.Id == AutomaticAnswers.ChoiceConfirmDone).Orchestrator.Should().BeFalse();

        // Auto cannot pick confirm_done (400)!
        var autoConfirm = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = afterFailedCheck.BookmarkToken, WaitId = wait.WaitId,
            Choice = AutomaticAnswers.ChoiceConfirmDone, AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        autoConfirm.StatusCode.Should().Be(400);

        // Orchestrator picks check_again -> emits check_effect again (preserving first receipt & deadline per Point 7)!
        var checkAgain = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = afterFailedCheck.BookmarkToken, WaitId = wait.WaitId,
            Choice = AutomaticAnswers.ChoiceCheckAgain, AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        checkAgain.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        // Desktop now proves already_applied WITH full 40-char SHA + repo + remote_ref -> completes without asking anyone!
        var provedDone = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-check-http", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = checkAgain.BookmarkToken, StepSeq = 3, StageId = "push_it",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new()
                {
                    new()
                    {
                        ActionId = "call-0",
                        EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                        Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x", HeadSha = ShaFull },
                    },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        provedDone.Decision.Should().BeOfType<InternalCellDecision.Complete>("pure bookkeeping push proved already_applied completes stage");
    }

    // ── Round-4 Point 5: Coded policies offer uniform check_again/confirm_done/abort & safe confirm_done ─

    [Test]
    public void All_coded_policies_offer_check_again_confirm_done_abort_and_cycle_confirm_done_never_skips_verify()
    {
        // Coding, Debug, Requirements, Triage, and Cycle ALL offer check_again / confirm_done / abort on RiskyActionUnverified!
        var codingWait = DesktopCodingPolicy.Advance(
            DesktopCodingPolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCodingPolicy.Green },
            WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""", lastingErrorReason: StepErrorClassifier.RiskyActionUnverified);
        codingWait.IsTerminal.Should().BeFalse();
        codingWait.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");
        DesktopCodingPolicy.ApplyHumanResponse(codingWait, false, "check_again", null, DesktopLoopSettle.ByPerson).ForceEffectCheck.Should().BeTrue();

        var debugWait = DesktopDebugPolicy.Advance(
            DesktopDebugPolicy.Initial(),
            WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""", lastingErrorReason: StepErrorClassifier.RiskyActionUnverified);
        debugWait.IsTerminal.Should().BeFalse();
        debugWait.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");
        DesktopDebugPolicy.ApplyHumanResponse(debugWait, false, "check_again", null, DesktopLoopSettle.ByPerson).ForceEffectCheck.Should().BeTrue();

        var reqWait = DesktopRequirementsPolicy.Advance(
            DesktopRequirementsPolicy.Initial(),
            WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""", lastingErrorReason: StepErrorClassifier.RiskyActionUnverified);
        reqWait.IsTerminal.Should().BeFalse();
        reqWait.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");
        DesktopRequirementsPolicy.ApplyHumanResponse(reqWait, false, "check_again", DesktopLoopSettle.ByPerson).ForceEffectCheck.Should().BeTrue();

        var triageWait = DesktopTriagePolicy.Advance(
            DesktopTriagePolicy.Initial("""{"title":"Bug"}""", "v2"),
            WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""", lastingErrorReason: StepErrorClassifier.RiskyActionUnverified);
        triageWait.IsTerminal.Should().BeFalse();
        triageWait.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");

        // Cycle on OpenPr: confirm_done records person confirmation and advances to Merge.
        var cycleAtOpenPr = DesktopCyclePolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.OpenPr };
        var cycleAfter = DesktopCyclePolicy.Advance(
            cycleAtOpenPr, WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""",
            lastingErrorReason: StepErrorClassifier.ActionAlreadyApplied);
        cycleAfter.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");
        var confirmedPr = DesktopCyclePolicy.ApplyHumanResponse(cycleAfter, false, AutomaticAnswers.ChoiceConfirmDone, null, DesktopLoopSettle.ByPerson);
        confirmedPr.Stage.Should().Be(DesktopCyclePolicy.Merge);
        confirmedPr.DeliveredViaPr.Should().BeTrue();
        confirmedPr.Said.Should().Contain(s => s.What.Contains("Person confirmed external action", StringComparison.Ordinal));

        // Cycle on Implement (direct non-fan-out stage): confirm_done MUST NOT skip Verify!
        var cycleAtImpl = DesktopCyclePolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with
        {
            Stage = DesktopCyclePolicy.Implement,
            DelegatesCoding = false,
        };
        var implWait = DesktopCyclePolicy.Advance(
            cycleAtImpl, WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed"}""",
            lastingErrorReason: StepErrorClassifier.RiskyActionUnverified);
        implWait.PendingWait.Should().NotBeNull();
        implWait.PendingWait!.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");
        var confirmedImpl = DesktopCyclePolicy.ApplyHumanResponse(implWait, false, AutomaticAnswers.ChoiceConfirmDone, null, DesktopLoopSettle.ByPerson);
        confirmedImpl.Stage.Should().Be(DesktopCyclePolicy.Verify, "confirm_done on Implement must still run normal Verify checks");
        confirmedImpl.Said.Should().Contain(s => s.What.Contains("Person confirmed external action", StringComparison.Ordinal));
    }

    // ── Round-4 Point 9: Classify BEFORE flows shorten evidence ─────────

    [Test]
    public async Task Pre_shortening_classification_catches_failed_check_even_when_requirements_strips_tests_passed()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()));

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-req-preshorten", Caller = Caller, WorkflowId = DesktopRequirementsPolicy.WorkflowId,
            Issue = new IssueContext { Title = "Req preshorten" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // DesktopRequirementsPolicy.ReceiptJsonFor strips tests_passed; pre-shortening classification in bridge
        // MUST see tests_passed: false and refuse to treat reason_code: timeout as a temporary backoff error!
        var res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-preshorten", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", TestsPassed = false },
            Capabilities = RetryCaps,
        }, default))).Value!;

        res.Decision.Should().NotBeOfType<InternalCellDecision.WaitRetry>(
            "tests_passed: false must be classified BEFORE DesktopRequirementsPolicy.ReceiptJsonFor strips it");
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
          "retry_time_limit_seconds": 300,
          "stages": [
            { "stage_id": "s1", "title": "S1", "role": "architect", "kind": "work",
              "retry_backoff_seconds": [2, 4], "retry_time_limit_seconds": 60 }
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

    // ── Exhaustion, long stage id, eligibility, late restart ────────────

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

        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "server_error", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.Attempt.Should().Be(1);

        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 60; i++)
        {
            var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute) { ready = cont; break; }
            await Task.Delay(50);
        }
        ready.Should().NotBeNull();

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
                if (cont.Decision is InternalCellDecision.Execute) { ready = cont; break; }
                await Task.Delay(50);
            }
            ready.Should().NotBeNull($"timer {attempt} must fire for long stage id '{longStage}'");
            cur = ready!;
        }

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
    public async Task Eligibility_fixed_at_start_lost_capability_returns_422_and_parent_continue_includes_waiting_child_tokens()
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
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "max_retries": 0,
              "routes": { "pass": "next", "failed": "escalate" }
            },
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

        // 1. Run started WITHOUT temporary_error_retry NEVER becomes eligible even if later calls declare it.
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
        //    resume_state without capability returns 422 client_update_required; parent /continue passes child's token & decision!
        var parentStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-retry", Caller = Caller, WorkflowId = "retry-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;
        var parentSpawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = parentStart.ElsaInstanceId,
            BookmarkToken = parentStart.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var spawned = parentSpawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        var child = spawned.Children.Single();

        var childPaused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        childPaused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var resumeNoCap = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-parent-retry", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = childPaused.BookmarkToken, ResumeState = ResumeState.Suspended,
            Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default));
        resumeNoCap.StatusCode.Should().Be(422);
        resumeNoCap.Error.Should().Be("client_update_required");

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

        await Task.Delay(1300);
        await using var cell2 = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        InternalCellDirectiveResponse? stopped = null;
        for (var i = 0; i < 60; i++)
        {
            var contRes = await Bridge(cell2, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-late-limit", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
            }, default));
            contRes.Ok.Should().BeTrue($"ContinueAsync returned {contRes.StatusCode} {contRes.Error} {contRes.Reason}");
            var cont = contRes.Value!;
            if (cont.Decision is InternalCellDecision.Escalate) { stopped = cont; break; }
            cont.Decision.Should().NotBeOfType<InternalCellDecision.Execute>("past retry_time_limit_seconds must never hand out work");
            await Task.Delay(50);
        }
        stopped.Should().NotBeNull();
        stopped!.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }
}
