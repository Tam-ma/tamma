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

            // Part 1 Round 5: calling WITHOUT temporary_error_retry on an eligible run:
            // - start replay, continue, next-step, and respond/resume answer 422 client_update_required BEFORE changing anything;
            // - read-only /active, /open, and /events return 200 OK omitting retry_wait and step.retry_* events so another computer can read!
            var legacyStartReplay = await Bridge(cell1, b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = "run-restart-retry", Caller = Caller, WorkflowId = "sample-temp-retry",
                Issue = new IssueContext { Title = "Retry test" }, ProtocolVersion = "v2",
                RunContext = Context(), Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
            }, default));
            legacyStartReplay.StatusCode.Should().Be(422);
            legacyStartReplay.Error.Should().Be("client_update_required");

            var legacyActive = (await Bridge(cell1, b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = Caller, DeviceId = "dev-1", ThreadId = "thread-retry",
            }, default))).Value!;
            legacyActive.Runs.Should().ContainSingle();
            legacyActive.Runs[0].WaitingFor.Should().Be("step");
            legacyActive.Runs[0].Decision.Should().BeNull();

            var legacyOpen = (await Bridge(cell1, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
            {
                Caller = Caller,
            }, default))).Value!;
            legacyOpen.Runs.Should().ContainSingle();
            legacyOpen.Runs[0].WaitingFor.Should().Be("step");
            legacyOpen.Runs[0].ReasonCode.Should().BeNull();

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
            legacyEvents.StatusCode.Should().Be(200, "read-only /events must not answer 422 without capability");
            legacyEvents.Value!.Events.Should().NotContain(e =>
                e.Kind == DesktopRunEventKinds.RetryScheduled
                || e.Kind == DesktopRunEventKinds.RetryReady
                || e.Kind == DesktopRunEventKinds.RetryExhausted);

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

    // ── Round-7 Point 1: account_limit lives in WaitForDesktopStepActivity (policies never see it) ─

    [Test]
    public async Task Account_limit_in_step_activity_allows_one_auto_retry_is_visible_everywhere_handles_done_calls_and_subtasks_and_abort_hands_receipt_to_policy()
    {
        var childFlow = SampleSubFlows.File("sample-acct-child", """
        {
          "max_steps": 1,
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 0,
              "after": [{ "type": "git_action", "key": "push" }],
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var parentFlow = SampleSubFlows.File("sample-acct-parent", """
        {
          "stages": [
            { "stage_id": "run_child", "title": "Run child", "role": "developer", "kind": "work",
              "sub_flow": { "workflow_id": "sample-acct-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" }
            }
          ]
        }
        """, contract: null);
        var treeFlows = SampleSubFlows.WithEngines(new[] { childFlow, parentFlow });

        var rootFlow = CatalogFlow("sample-acct-limit-escalate", """
        {
          "max_steps": 1,
          "retry_backoff_seconds": [10, 30],
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), treeFlows.Append(rootFlow).ToArray());

        // 1. Root run on a non-reading push step with max_steps = 1 and routes.failed = "escalate".
        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct", Caller = Caller, WorkflowId = "sample-acct-limit-escalate",
            Issue = new IssueContext { Title = "Acct" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-root"), Capabilities = RetryCaps,
        }, default))).Value!;
        var originalBrief = start.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.Brief;

        // First account_limit -> held in WaitForDesktopStepActivity; 1 automatic retry allowed (orchestrator: true).
        var wait1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait1 = wait1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        wait1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("first account_limit allows 1 automatic retry");
        wait1.Options.Single(o => o.Id == "abort").Orchestrator.Should().BeFalse();

        // Visible like any other question on /active, /open, /continue, and /start replay!
        var active = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = "t-acct-root", Capabilities = RetryCaps,
        }, default))).Value!;
        active.Runs.Should().ContainSingle().Which.WaitingFor.Should().Be("human");
        active.Runs[0].Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        var open = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller, Capabilities = RetryCaps }, default))).Value!;
        open.Runs.Should().ContainSingle(r => r.RunId == "run-acct" && r.WaitsForPerson && r.ReasonCode == StepErrorClassifier.AccountLimit);

        var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        cont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(wait1.WaitId);

        var startReplay = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct", Caller = Caller, WorkflowId = "sample-acct-limit-escalate",
            Issue = new IssueContext { Title = "Acct" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-root"), Capabilities = RetryCaps,
        }, default))).Value!;
        startReplay.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(wait1.WaitId);

        // Automatic retry #1 succeeds, hands out EXACT same step (same stage, same brief, new token), never hits max_steps = 1!
        var autoRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait1Res.BookmarkToken, WaitId = wait1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        autoRetried.BookmarkToken.Should().NotBe(start.BookmarkToken);
        var retriedStep = autoRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        retriedStep.StageId.Should().Be("push_it");
        retriedStep.Brief.Should().Be(originalBrief);

        // Second account_limit on the same step -> person-only (orchestrator: false); auto retry is rejected 400!
        var wait2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = autoRetried.BookmarkToken, StepSeq = 2, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait2 = wait2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse("at most ONE automatic retry per step");

        var secondAuto = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        secondAuto.StatusCode.Should().Be(400);
        secondAuto.Error.Should().Be("approval_requires_user");

        // Person chooses abort -> delivers held receipt to policy, which takes its exact normal route (escalate / stage_failed)!
        var aborted = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        aborted.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("stage_failed");

        // 2. Subtask + done calls: account_limit on a child with a done call warns the person and forbids auto retry,
        //    and is visible on parent /active, /open, /continue, and /start replay!
        var parentStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-sub", Caller = Caller, WorkflowId = "sample-acct-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-sub"), Capabilities = RetryCaps,
        }, default))).Value!;
        var child = parentStart.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        var childWaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall> { new() { Id = "call-0", Status = "done" } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var childWait = childWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        childWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        childWait.Question.Should().Contain("already reported completed calls");
        childWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse("done calls forbid automatic retry");

        var subActive = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = "t-acct-sub", Capabilities = RetryCaps,
        }, default))).Value!;
        subActive.Runs.Should().ContainSingle();
        subActive.Runs[0].ChildStates!.Single().State.Should().Be(ChildRunState.WaitingForPerson);
        subActive.Runs[0].Children!.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        var subOpen = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller, Capabilities = RetryCaps }, default))).Value!;
        subOpen.Runs.Should().ContainSingle(r => r.RunId == "run-acct-sub" && r.WaitsForPerson && r.ReasonCode == StepErrorClassifier.AccountLimit);

        var subCont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        subCont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(childWait.WaitId);

        // Person retries child -> re-emits same step without touching max_steps = 1; then succeeds cleanly!
        var childRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = childWaitRes.BookmarkToken, WaitId = childWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        childRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("work");
    }

    // ── Round-5 Part 1: Non-safe steps NEVER auto-repeat on temporary errors; HTTP header capability works ─

    [Test]
    public async Task Non_safe_step_on_temporary_error_never_auto_repeats_and_passes_reason_code_and_retry_after()
    {
        var flow = CatalogFlow("sample-nonsafe-temp", """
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
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-nonsafe-http", Caller = Caller, WorkflowId = "sample-nonsafe-temp",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // Deliver via HTTP BrainCellEndpoints.NextStep with capability ONLY in X-Tamma-Client-Capabilities header!
        var body = BrainCellWire.Serialize(new InternalCellNextStepRequest
        {
            RunId = "run-nonsafe-http", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 15_000 },
        });
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Request.Headers[BrainCellWire.HeaderClientCapabilities] = "calls_and_fill, temporary_error_retry";
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(body);
        http.Items[BrainCellAuthFilter.TenantItem] = Caller.TenantId;
        using (var scope = cell.CreateScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            var httpRes = await BrainCellEndpoints.NextStep(http, bridge, new BrainCellOptions { Pool = CellPool.Desktop }, default);
            await httpRes.ExecuteAsync(http);
        }
        http.Response.StatusCode.Should().Be(200);
        var afterFail = BrainCellWire.Deserialize<InternalCellDirectiveResponse>(
            Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));

        // Must NOT schedule wait_retry and must follow today's exact failure route (reason_code is info only, not a route change)!
        var wait = afterFail.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            "non-safe push step must never auto-repeat on temporary error in Part 1").Subject.Wait;
        wait.ReasonCode.Should().Be("stage_failed");
        wait.Options.Select(o => o.Id).Should().Contain("retry").And.Contain("abort");
    }

    [Test]
    public async Task Late_result_for_already_reported_attempt_gets_409_retry_waiting_before_wakeup_and_409_stale_bookmark_after_wakeup()
    {
        var flow = CatalogFlow("sample-late-result", """
        {
          "retry_backoff_seconds": [1],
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
            RunId = "run-late-result", Caller = Caller, WorkflowId = "sample-late-result",
            Issue = new IssueContext { Title = "Late result" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        // 1. First report of attempt 1 is a temporary error -> enters wait_retry.
        var paused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-result", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var retryAtMs = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry.RetryAtMs;

        // 2. Late report for the SAME attempt BEFORE wake-up -> 409 retry_waiting, changes nothing!
        var beforeWake = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-result", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        beforeWake.StatusCode.Should().Be(409);
        beforeWake.Error.Should().Be("retry_waiting");

        // 3. Wait for timer wake-up -> Execute with a NEW bookmark.
        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 60; i++)
        {
            var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-late-result", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
            }, default))).Value!;
            if (cont.Decision is InternalCellDecision.Execute) { ready = cont; break; }
            await Task.Delay(50);
        }
        ready.Should().NotBeNull();
        ready!.BookmarkToken.Should().NotBe(start.BookmarkToken);

        // 4. Late report for the SAME old attempt AFTER wake-up -> 409 stale_bookmark, changes nothing!
        var afterWake = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-result", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        afterWake.StatusCode.Should().Be(409);
        afterWake.Error.Should().Be("stale_bookmark");

        // 5. Reporting the new attempt completes the run cleanly (retryAtMs was preserved throughout).
        retryAtMs.Should().BeGreaterThan(0);
        var done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-late-result", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = ready.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Step_reporting_done_is_never_retried_or_handed_out_again()
    {
        var flow = CatalogFlow("sample-done-never-lost", """
        {
          "retry_backoff_seconds": [1],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>()), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-done-once", Caller = Caller, WorkflowId = "sample-done-never-lost",
            Issue = new IssueContext { Title = "Done once" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-done-once", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var replay = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-done-once", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default));
        replay.StatusCode.Should().Be(409);
        replay.Error.Should().Be("instance_finished");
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

    // ── Round-6 Point 4: tool_missing and triage follow today's exact route ─

    [Test]
    public async Task Tool_missing_and_non_reading_reason_codes_follow_todays_exact_route_and_counters()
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
        wait.ReasonCode.Should().Be("stage_failed", "tool_missing does not alter the flow's normal failure route");

        // Triage (empty exact_calls): same receipt with reason_code: rate_limit follows its normal retry counter (Execute),
        // identical to a failed receipt without reason_code!
        var triageWith = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-with-rc", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Bug" }, ProtocolVersion = "v2",
            RunContext = Context("t-with"), Capabilities = RetryCaps,
        }, default))).Value!;
        var triageWithout = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-no-rc", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Bug" }, ProtocolVersion = "v2",
            RunContext = Context("t-no"), Capabilities = RetryCaps,
        }, default))).Value!;
        var stageId = triageWith.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId;

        var resWith = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-with-rc", Caller = Caller, ElsaInstanceId = triageWith.ElsaInstanceId,
            BookmarkToken = triageWith.BookmarkToken, StepSeq = 1, StageId = stageId,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 5000 },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var resWithout = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-no-rc", Caller = Caller, ElsaInstanceId = triageWithout.ElsaInstanceId,
            BookmarkToken = triageWithout.BookmarkToken, StepSeq = 1, StageId = stageId,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            Capabilities = RetryCaps,
        }, default))).Value!;

        resWith.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId
            .Should().Be(resWithout.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId);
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

        // Round-6 Point 3: StartAsync replay WITH capability preserves retry details on BOTH a parent with a waiting child
        // and a root run parked in retry_wait!
        var parentStartReplay = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-parent-retry", Caller = Caller, WorkflowId = "retry-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;
        var replayChild = parentStartReplay.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.ChildStates!.Single();
        replayChild.WaitingFor.Should().Be("retry_wait");
        replayChild.BookmarkToken.Should().Be(childPaused.BookmarkToken);
        replayChild.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var rootWaitStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-root-start-replay", Caller = Caller, WorkflowId = "sample-legacy-fixed",
            Issue = new IssueContext { Title = "Root replay" }, ProtocolVersion = "v2",
            RunContext = Context("t-root-replay"), Capabilities = RetryCaps,
        }, default))).Value!;
        var rootPaused = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-root-start-replay", Caller = Caller, ElsaInstanceId = rootWaitStart.ElsaInstanceId,
            BookmarkToken = rootWaitStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var rootRetryAt = rootPaused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry.RetryAtMs;
        var rootReplayed = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-root-start-replay", Caller = Caller, WorkflowId = "sample-legacy-fixed",
            Issue = new IssueContext { Title = "Root replay" }, ProtocolVersion = "v2",
            RunContext = Context("t-root-replay"), Capabilities = RetryCaps,
        }, default))).Value!;
        rootReplayed.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.RetryAtMs.Should().Be(rootRetryAt);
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
