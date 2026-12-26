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
            timeoutRescheduleDelay: TimeSpan.FromMilliseconds(50),
            claimFence: sp.GetService<IRunClaimFence>()), elsaRuntime.Lifetime));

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
        await using var cell2 = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler>(sp => new SingleFireScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICronParser>(), TimeProvider.System,
            NullLogger<SingleFireScheduler>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(50) })), flow);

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

    // ── Round-8 Point 1: account_limit in step activity (split tests: reading auto-retry, non-reading/done, cancel/open actions, subtask, stop per flow) ─

    [Test]
    public async Task Account_limit_reading_step_allows_one_automatic_retry_and_is_visible_on_active_open_continue_and_start_replay()
    {
        var flow = CatalogFlow("sample-acct-reading", """
        {
          "max_steps": 1,
          "retry_backoff_seconds": [10, 30],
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
            RunId = "run-acct-read", Caller = Caller, WorkflowId = "sample-acct-reading",
            Issue = new IssueContext { Title = "Read" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-read"), Capabilities = RetryCaps,
        }, default))).Value!;
        var originalBrief = start.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.Brief;

        // First account_limit on a pure reading AI step -> held in WaitForDesktopStepActivity; 1 automatic retry allowed.
        var wait1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait1 = wait1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        wait1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("pure reading AI step allows 1 automatic retry");
        wait1.Options.Single(o => o.Id == "abort").Orchestrator.Should().BeFalse();

        // Visible like any other question on /active, /open, /continue, and /start replay.
        var active = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = "t-acct-read", Capabilities = RetryCaps,
        }, default))).Value!;
        active.Runs.Should().ContainSingle().Which.WaitingFor.Should().Be("human");
        active.Runs[0].Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        var open = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller, Capabilities = RetryCaps }, default))).Value!;
        open.Runs.Should().ContainSingle(r => r.RunId == "run-acct-read" && r.WaitsForPerson && r.ReasonCode == StepErrorClassifier.AccountLimit);

        var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        cont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(wait1.WaitId);

        var startReplay = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-read", Caller = Caller, WorkflowId = "sample-acct-reading",
            Issue = new IssueContext { Title = "Read" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-read"), Capabilities = RetryCaps,
        }, default))).Value!;
        startReplay.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(wait1.WaitId);

        // Automatic retry #1 hands out exact same step (same stage, same brief, new token) without touching max_steps = 1.
        var autoRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait1Res.BookmarkToken, WaitId = wait1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        autoRetried.BookmarkToken.Should().NotBe(start.BookmarkToken);
        var retriedStep = autoRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        retriedStep.StageId.Should().Be("scan");
        retriedStep.Brief.Should().Be(originalBrief);

        // Second account_limit on the same step -> person-only (orchestrator: false); auto retry gets 400.
        var wait2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = autoRetried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait2 = wait2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse("at most ONE automatic retry per step");

        var secondAuto = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        secondAuto.StatusCode.Should().Be(400);
        secondAuto.Error.Should().Be("approval_requires_user");

        // Person chooses abort -> ends with person abort (never retries, never asks a second question).
        var aborted = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-read", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        aborted.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonAborted);
    }

    [Test]
    public async Task Account_limit_non_reading_step_asks_person_at_once_with_warning_and_remembers_done_calls_across_attempts()
    {
        var pushFlow = CatalogFlow("sample-acct-push", """
        {
          "max_steps": 1,
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var editFlow = CatalogFlow("sample-acct-edit", """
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

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), pushFlow, editFlow);

        // 1. Non-reading push step: asks person AT ONCE (orchestrator: false) and warns the last action may already have happened.
        var pushStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-push", Caller = Caller, WorkflowId = "sample-acct-push",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-push"), Capabilities = RetryCaps,
        }, default))).Value!;

        var pushWaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-push", Caller = Caller, ElsaInstanceId = pushStart.ElsaInstanceId,
            BookmarkToken = pushStart.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var pushWait = pushWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        pushWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        pushWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse("non-reading push step must ask person at once");
        pushWait.Question.Should().Contain("may already have happened");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-push", Caller = Caller, ElsaInstanceId = pushStart.ElsaInstanceId,
            BookmarkToken = pushWaitRes.BookmarkToken, WaitId = pushWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        autoRefused.StatusCode.Should().Be(400);
        autoRefused.Error.Should().Be("approval_requires_user");

        // 2. Done calls remembered across attempts of the same step.
        var editStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-done-mem", Caller = Caller, WorkflowId = "sample-acct-edit",
            Issue = new IssueContext { Title = "Edit" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-done-mem"), Capabilities = RetryCaps,
        }, default))).Value!;

        var attempt1Wait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-done-mem", Caller = Caller, ElsaInstanceId = editStart.ElsaInstanceId,
            BookmarkToken = editStart.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall> { new() { Id = "call-0", Status = "done" } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = attempt1Wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Question.Should().Contain("already reported completed calls");
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse();

        var personRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-done-mem", Caller = Caller, ElsaInstanceId = editStart.ElsaInstanceId,
            BookmarkToken = attempt1Wait.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        personRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Attempt 2 hits account_limit WITHOUT Calls in receipt -> still remembers the earlier done call!
        var attempt2Wait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-done-mem", Caller = Caller, ElsaInstanceId = editStart.ElsaInstanceId,
            BookmarkToken = personRetried.BookmarkToken, StepSeq = 2, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = attempt2Wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.Question.Should().Contain("already reported completed calls", "done calls must be remembered across all attempts of the step");
        w2.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse();
    }

    [Test]
    public async Task Account_limit_held_done_action_is_recorded_once_and_visible_on_cancel_and_unconfirmed_action_is_open_action()
    {
        var pushFlow = CatalogFlow("sample-acct-actions", """
        {
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var childFlow = SampleSubFlows.File("sample-acct-child", """
        {
          "max_steps": 1,
          "stages": [
            { "stage_id": "push_child", "title": "Push child", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var parentFlow = SampleSubFlows.File("sample-acct-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "run_child", "title": "Run child", "role": "developer", "kind": "work",
              "sub_flow": { "workflow_id": "sample-acct-child", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" }
            }
          ]
        }
        """, contract: null);
        var treeFlows = SampleSubFlows.WithEngines(new[] { childFlow, parentFlow });

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), treeFlows.Append(pushFlow).ToArray());

        // 1. Held receipt with action_outcome: done -> cancel sees DoneActions ("push") and no OpenActions.
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-done-cancel", Caller = Caller, WorkflowId = "sample-acct-actions",
            Issue = new IssueContext { Title = "DoneCancel" }, ProtocolVersion = "v2",
            RunContext = Context("t-done-cancel"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-done-cancel", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ActionOutcome = ActionOutcome.Done, ActionKey = "push" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        w1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var cancelDone = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-acct-done-cancel", Caller = Caller,
        }, default))).Value!;
        cancelDone.DoneActions.Should().Contain("push");
        cancelDone.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.OpenActions.Should().BeNullOrEmpty();

        // 2. Held receipt with action_outcome: done followed by person abort -> recorded in events EXACTLY ONCE.
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-done-once", Caller = Caller, WorkflowId = "sample-acct-actions",
            Issue = new IssueContext { Title = "DoneOnce" }, ProtocolVersion = "v2",
            RunContext = Context("t-done-once"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-done-once", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ActionOutcome = ActionOutcome.Done, ActionKey = "push" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-done-once", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Ok.Should().BeTrue();
        var evs = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-acct-done-once", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        evs.Count(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done")
            .Should().Be(1, "held done action must be recorded once when held and never again on stop");

        // 3. Unconfirmed push held on account_limit -> cancel reports OpenActions ("push").
        var s3 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-open-cancel", Caller = Caller, WorkflowId = "sample-acct-actions",
            Issue = new IssueContext { Title = "OpenCancel" }, ProtocolVersion = "v2",
            RunContext = Context("t-open-cancel"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-open-cancel", Caller = Caller, ElsaInstanceId = s3.ElsaInstanceId,
            BookmarkToken = s3.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var cancelOpen = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-acct-open-cancel", Caller = Caller,
        }, default))).Value!;
        cancelOpen.DoneActions.Should().BeNullOrEmpty();
        cancelOpen.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Contain("push");

        // 4. Subtask: parent runs its own prep step, spawns child, child holds done action on account_limit ->
        //    visible on parent /active, /open, child /continue, AND root cancel sees child's DoneActions ("push")!
        var pStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-sub", Caller = Caller, WorkflowId = "sample-acct-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-sub"), Capabilities = RetryCaps,
        }, default))).Value!;
        var pSpawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var child = pSpawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        var childWaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "push_child",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ActionOutcome = ActionOutcome.Done, ActionKey = "push" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var childWait = childWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        childWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        childWait.Question.Should().Contain("already reported completed calls");
        childWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeFalse();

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

        var rootCancel = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-acct-sub", Caller = Caller,
        }, default))).Value!;
        rootCancel.DoneActions.Should().Contain("push", "cancelling root must report held done actions from subtasks");

        // 5. Subtask stop on account_limit -> child ends Escalate (aborted_by_person) without retrying or asking again.
        var p2Start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-sub-stop", Caller = Caller, WorkflowId = "sample-acct-parent",
            Issue = new IssueContext { Title = "ParentStop" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-sub-stop"), Capabilities = RetryCaps,
        }, default))).Value!;
        var p2Spawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-sub-stop", Caller = Caller, ElsaInstanceId = p2Start.ElsaInstanceId,
            BookmarkToken = p2Start.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var child2 = p2Spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        var child2WaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-sub-stop", Caller = Caller, ElsaInstanceId = child2.ElsaInstanceId,
            BookmarkToken = child2.BookmarkToken, StepSeq = 1, StageId = "push_child",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var child2Stopped = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-sub-stop", Caller = Caller, ElsaInstanceId = child2.ElsaInstanceId,
            BookmarkToken = child2WaitRes.BookmarkToken,
            WaitId = child2WaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        child2Stopped.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonAborted);
    }

    // ── Round-8 Point 2: Stop on account_limit never retries or asks a second question; runs cleanup ─

    [TestCase(DesktopCyclePolicy.RootWorkflowId, "plan", "user_aborted")]
    [TestCase(DesktopCodingPolicy.WorkflowId, "design", "user_aborted")]
    [TestCase(DesktopDebugPolicy.WorkflowId, "intake", "needs_person")]
    [TestCase(DesktopRequirementsPolicy.WorkflowId, "assess", "needs_person")]
    [TestCase(RepoGitPolicy.GitCommitPushId, "stage", "failed")]
    public async Task Account_limit_stop_never_repeats_step_or_asks_second_question_across_coded_and_repo_flows(
        string workflowId, string expectedStage, string expectedReason)
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = $"run-stop-{workflowId}", Caller = Caller, WorkflowId = workflowId,
            Issue = new IssueContext { Title = "Stop test" }, ProtocolVersion = "v2",
            RunContext = Context($"t-stop-{workflowId}"), Capabilities = RetryCaps,
        }, default))).Value!;
        var step = start.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(expectedStage);

        var held = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = $"run-stop-{workflowId}", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = expectedStage,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = held.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        // Person chooses abort while retry budget is still full -> must end immediately, never retry or ask again!
        var stopped = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = $"run-stop-{workflowId}", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = held.BookmarkToken, WaitId = wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        stopped.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(expectedReason);
    }

    [Test]
    public async Task Account_limit_stop_runs_triage_cleanup_and_cleanup_account_limit_does_not_ask_again()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        // 1. Stop at triage.mark -> runs labels.write -> triage.unmark -> complete (never re-runs triage.mark).
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-stop", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Triage stop" }, ProtocolVersion = "v2",
            RunContext = Context("t-triage-stop"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = DesktopTriagePolicy.Mark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var afterStop = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        afterStop.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be(DesktopTriagePolicy.WriteLabels);

        var afterLabels = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = afterStop.BookmarkToken, StepSeq = 2, StageId = DesktopTriagePolicy.WriteLabels,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default))).Value!;
        afterLabels.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be(DesktopTriagePolicy.Unmark);

        // 2. If cleanup step labels.write ALSO hits account_limit -> must NOT ask an account_limit question again!
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-stop-cleanup-fail", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Triage cleanup fail" }, ProtocolVersion = "v2",
            RunContext = Context("t-triage-stop-2"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop-cleanup-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = DesktopTriagePolicy.Mark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var labelsStep = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-triage-stop-cleanup-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;

        var cleanupFail = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop-cleanup-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = labelsStep.BookmarkToken, StepSeq = 2, StageId = DesktopTriagePolicy.WriteLabels,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cleanupFail.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "account_limit during labels.write cleanup must go straight to Unmark without retrying labels.write or asking again")
            .Which.Step.StageId.Should().Be(DesktopTriagePolicy.Unmark);

        // And if Unmark ALSO hits account_limit -> must escalate marker_not_removed immediately, never ask step_failed!
        var unmarkFail = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop-cleanup-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = cleanupFail.BookmarkToken, StepSeq = 3, StageId = DesktopTriagePolicy.Unmark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        unmarkFail.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("marker_not_removed");
    }

    [Test]
    public async Task Account_limit_stop_runs_catalog_undo_and_finally_and_cleanup_account_limit_does_not_ask_again()
    {
        var flow = CatalogFlow("sample-acct-undo-finally", """
        {
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 2,
              "routes": { "pass": "complete", "failed": { "goto": "undo_work" } }
            },
            { "stage_id": "undo_work", "title": "Undo", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "only_on_fail": true, "max_retries": 0
            },
            { "stage_id": "finish_up", "title": "Finally", "role": "architect", "kind": "work",
              "allowed_tools": ["read"], "finally": true, "max_retries": 0
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // 1. Stop at work (max_retries: 2) -> work is NOT repeated; undo_work runs -> finish_up runs -> Escalate (failed_and_undone).
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cat-stop-ok", Caller = Caller, WorkflowId = "sample-acct-undo-finally",
            Issue = new IssueContext { Title = "Undo OK" }, ProtocolVersion = "v2",
            RunContext = Context("t-cat-stop-ok"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-ok", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var undoStep = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cat-stop-ok", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        undoStep.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("undo_work");

        var finallyStep = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-ok", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = undoStep.BookmarkToken, StepSeq = 2, StageId = "undo_work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        finallyStep.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("finish_up");

        var ended1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-ok", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = finallyStep.BookmarkToken, StepSeq = 3, StageId = "finish_up",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ended1.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonFailedAndUndone);

        // 2. If undo_work and finish_up ALSO hit account_limit -> never ask again; ends Escalate (undo_failed).
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cat-stop-undo-fail", Caller = Caller, WorkflowId = "sample-acct-undo-finally",
            Issue = new IssueContext { Title = "Undo fail" }, ProtocolVersion = "v2",
            RunContext = Context("t-cat-stop-fail"), Capabilities = RetryCaps,
        }, default))).Value!;
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-undo-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var undo2 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cat-stop-undo-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        undo2.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("undo_work");

        var finally2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-undo-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = undo2.BookmarkToken, StepSeq = 2, StageId = "undo_work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        finally2.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("finish_up");

        var ended2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cat-stop-undo-fail", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = finally2.BookmarkToken, StepSeq = 3, StageId = "finish_up",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ended2.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);
    }

    // ── Round-8 Point 5: Without capability, account_limit & exhausted-retry reasons project to legacy codes ─

    [Test]
    public async Task Without_capability_reads_project_account_limit_and_retry_exhausted_reasons_to_legacy_codes()
    {
        var catFlow = CatalogFlow("sample-acct-proj", """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), catFlow);

        // Catalog run parked on account_limit
        var catStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-proj-cat", Caller = Caller, WorkflowId = "sample-acct-proj",
            Issue = new IssueContext { Title = "ProjCat" }, ProtocolVersion = "v2",
            RunContext = Context("t-proj-cat"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-proj-cat", Caller = Caller, ElsaInstanceId = catStart.ElsaInstanceId,
            BookmarkToken = catStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        // Coded run parked on account_limit
        var codedStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-proj-coded", Caller = Caller, WorkflowId = DesktopCodingPolicy.WorkflowId,
            Issue = new IssueContext { Title = "ProjCoded" }, ProtocolVersion = "v2",
            RunContext = Context("t-proj-coded"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-proj-coded", Caller = Caller, ElsaInstanceId = codedStart.ElsaInstanceId,
            BookmarkToken = codedStart.BookmarkToken, StepSeq = 1, StageId = DesktopCodingPolicy.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var legacyCaps = new List<string> { BrainCellCapabilities.CallsAndFill };

        var catActiveLegacy = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = "t-proj-cat", Capabilities = legacyCaps,
        }, default))).Value!;
        catActiveLegacy.Runs.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.ReasonCode.Should().Be("stage_failed");

        var codedActiveLegacy = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = "t-proj-coded", Capabilities = legacyCaps,
        }, default))).Value!;
        codedActiveLegacy.Runs.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.ReasonCode.Should().Be("step_failed");

        var openLegacy = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = Caller, Capabilities = legacyCaps,
        }, default))).Value!;
        openLegacy.Runs.Single(r => r.RunId == "run-proj-cat").ReasonCode.Should().Be("stage_failed");
        openLegacy.Runs.Single(r => r.RunId == "run-proj-coded").ReasonCode.Should().Be("step_failed");

        var catEventsLegacy = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-proj-cat", Caller = Caller, ElsaInstanceId = catStart.ElsaInstanceId, Capabilities = legacyCaps,
        }, default))).Value!.Events;
        catEventsLegacy.Should().NotContain(e => e.ReasonCode == StepErrorClassifier.AccountLimit);
        catEventsLegacy.Should().Contain(e => e.Kind == DesktopRunEventKinds.AwaitingHuman && e.ReasonCode == "stage_failed");

        var codedEventsLegacy = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-proj-coded", Caller = Caller, ElsaInstanceId = codedStart.ElsaInstanceId, Capabilities = legacyCaps,
        }, default))).Value!.Events;
        codedEventsLegacy.Should().NotContain(e => e.ReasonCode == StepErrorClassifier.AccountLimit);
        codedEventsLegacy.Should().Contain(e => e.Kind == DesktopRunEventKinds.AwaitingHuman && e.ReasonCode == "step_failed");

        // Capable client still sees account_limit on all three read endpoints.
        var catEventsCapable = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-proj-cat", Caller = Caller, ElsaInstanceId = catStart.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        catEventsCapable.Should().Contain(e => e.Kind == DesktopRunEventKinds.AwaitingHuman && e.ReasonCode == StepErrorClassifier.AccountLimit);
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
        await using var cell2 = await StartCellAsync(disk, s => s.Replace(ServiceDescriptor.Singleton<IScheduler>(sp => new SingleFireScheduler(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ICronParser>(), TimeProvider.System,
            NullLogger<SingleFireScheduler>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(50) })), flow);

        await ElsaRuntimeHarness.WaitForFinishedAsync(cell2, instanceId);

        var contRes = await Bridge(cell2, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-late-limit", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default));
        contRes.Ok.Should().BeTrue($"ContinueAsync returned {contRes.StatusCode} {contRes.Error} {contRes.Reason}");
        contRes.Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);

        var events = (await Bridge(cell2, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-late-limit", Caller = Caller, ElsaInstanceId = instanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.RetryReady,
            "past retry_time_limit_seconds must never hand out work");
        events.Should().Contain(e => e.Kind == DesktopRunEventKinds.RetryExhausted
            && e.ReasonCode == StepErrorClassifier.TemporaryErrorExhausted);
    }

    // ── Round-9 Point 1: Completed after push on held account_limit never auto-retries after person retry ─

    [Test]
    public async Task Account_limit_completed_after_push_is_not_retried_automatically_after_person_retry_fails_with_skipped_calls()
    {
        var flow = CatalogFlow("sample-r9-after-done", """
        {
          "stages": [
            { "stage_id": "deliver", "title": "Deliver", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 2,
              "after": [{ "type": "git_action", "key": "push" }],
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-after-done", Caller = Caller, WorkflowId = "sample-r9-after-done",
            Issue = new IssueContext { Title = "Deliver" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p1"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Attempt 1: after push completed (call-0: done), then hit account_limit.
        var held = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-after-done", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall> { new() { Id = "call-0", Status = "done" } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var wait = held.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Person retries the step.
        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r9-after-done", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = held.BookmarkToken, WaitId = wait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Attempt 2: fails with all calls skipped (no account_limit). Ordinary max_retries=2 MUST NOT auto-retry!
        var afterRetryFail = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-after-done", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall> { new() { Id = "call-0", Status = "skipped" } },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        afterRetryFail.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "earlier completed after push must enter CalledStages so max_retries cannot re-run the push automatically");
    }

    // ── Round-9 Point 3: Multi-call step tracks confirmed-done and still-open actions separately across attempts ─

    [Test]
    public async Task Account_limit_multi_call_tracks_confirmed_done_and_still_open_actions_separately_across_attempts()
    {
        var flow = CatalogFlow("sample-r9-multi-call", """
        {
          "stages": [
            { "stage_id": "deliver", "title": "Deliver", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 0,
              "after": [
                { "type": "git_action", "key": "push" },
                { "type": "git_action", "key": "open_pull_request" }
              ],
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // Run A: call-0 (push) done, call-1 (open_pull_request) unknown -> cancel sees push in DoneActions AND open_pull_request in OpenActions.
        var sA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-multi-a", Caller = Caller, WorkflowId = "sample-r9-multi-call",
            Issue = new IssueContext { Title = "MultiA" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p3-a"), Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-multi-a", Caller = Caller, ElsaInstanceId = sA.ElsaInstanceId,
            BookmarkToken = sA.BookmarkToken, StepSeq = 1, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "done" },
                    new() { Id = "call-1", Status = "unknown" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var cancelA = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-r9-multi-a", Caller = Caller,
        }, default))).Value!;
        cancelA.DoneActions.Should().Equal("push");
        cancelA.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal("open_pull_request");

        // Run B: Attempt 1 (push=done, pr=unknown), person retries, Attempt 2 (both skipped + account_limit) ->
        //        push stays in DoneActions (recorded once) and open_pull_request stays in OpenActions across attempts!
        var sB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller, WorkflowId = "sample-r9-multi-call",
            Issue = new IssueContext { Title = "MultiB" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p3-b"), Capabilities = RetryCaps,
        }, default))).Value!;
        var wB1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller, ElsaInstanceId = sB.ElsaInstanceId,
            BookmarkToken = sB.BookmarkToken, StepSeq = 1, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "done" },
                    new() { Id = "call-1", Status = "unknown" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var retB = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller, ElsaInstanceId = sB.ElsaInstanceId,
            BookmarkToken = wB1.BookmarkToken, WaitId = wB1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller, ElsaInstanceId = sB.ElsaInstanceId,
            BookmarkToken = retB.BookmarkToken, StepSeq = 2, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "skipped" },
                    new() { Id = "call-1", Status = "skipped" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var cancelB = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller,
        }, default))).Value!;
        cancelB.DoneActions.Should().Equal("push");
        cancelB.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal("open_pull_request");
        var evsB = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-r9-multi-b", Caller = Caller, ElsaInstanceId = sB.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        evsB.Count(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done")
            .Should().Be(1);

        // Run C: Attempt 1 (push=done, pr=unknown), person retries, Attempt 2 confirms pr=done ->
        //        DoneActions has both push & open_pull_request, and OpenActions is empty!
        var sC = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-multi-c", Caller = Caller, WorkflowId = "sample-r9-multi-call",
            Issue = new IssueContext { Title = "MultiC" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p3-c"), Capabilities = RetryCaps,
        }, default))).Value!;
        var wC1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-multi-c", Caller = Caller, ElsaInstanceId = sC.ElsaInstanceId,
            BookmarkToken = sC.BookmarkToken, StepSeq = 1, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "done" },
                    new() { Id = "call-1", Status = "unknown" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var retC = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r9-multi-c", Caller = Caller, ElsaInstanceId = sC.ElsaInstanceId,
            BookmarkToken = wC1.BookmarkToken, WaitId = wC1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-multi-c", Caller = Caller, ElsaInstanceId = sC.ElsaInstanceId,
            BookmarkToken = retC.BookmarkToken, StepSeq = 2, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "skipped" },
                    new() { Id = "call-1", Status = "done" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

        var cancelC = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-r9-multi-c", Caller = Caller,
        }, default))).Value!;
        cancelC.DoneActions.Should().Equal("open_pull_request", "push");
        cancelC.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().BeNullOrEmpty();
    }

    // ── Round-9 Point 4: Retry-After exceeding window without executed_role cannot bypass via role_mismatch ─

    [Test]
    public async Task Retry_after_exceeding_window_without_executed_role_cannot_bypass_window_via_role_mismatch_retry()
    {
        var flow = CatalogFlow("sample-r9-ra-norole", """
        {
          "retry_backoff_seconds": [10, 30],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 2,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-ra-norole", Caller = Caller, WorkflowId = "sample-r9-ra-norole",
            Issue = new IssueContext { Title = "NoRole" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p4"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Too-long retry_after_ms and ExecutedRole omitted -> MUST stop with retry_after_exceeds_window, NOT retry via role_mismatch!
        var res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-ra-norole", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 120_000 },
            Capabilities = RetryCaps,
        }, default))).Value!;
        res.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "Retry-After exceeding window must fail immediately instead of retrying via role_mismatch")
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
    }

    // ── Round-9 Point 5: Failed check with account_limit never opens automatic account_limit retry ─

    [Test]
    public async Task Failed_check_with_account_limit_reason_does_not_open_automatic_account_limit_retry()
    {
        var flow = CatalogFlow("sample-r9-check-acct", """
        {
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
            RunId = "run-r9-check-acct", Caller = Caller, WorkflowId = "sample-r9-check-acct",
            Issue = new IssueContext { Title = "CheckAcct" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-p5"), Capabilities = RetryCaps,
        }, default))).Value!;

        var res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-check-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ReasonCode = "account_limit",
                ExecutedRole = BrainRole.Architect, TestsPassed = false,
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        res.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "failed checks must take precedence over account_limit and never open an automatic account retry")
            .Which.Directive.ReasonCode.Should().Be("stage_failed");
    }

    // ── Round-9 #916 kill-recovery: completed/open action evidence & CalledStages survive mid-resume kill ─

    [Test]
    public async Task Account_limit_completed_and_open_action_evidence_and_called_stages_survive_mid_resume_kill_recovery()
    {
        var flow = CatalogFlow("sample-r9-kill-rec", """
        {
          "stages": [
            { "stage_id": "deliver", "title": "Deliver", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 2,
              "after": [
                { "type": "git_action", "key": "push" },
                { "type": "git_action", "key": "open_pull_request" }
              ],
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var fence = new InMemoryRunClaimFence();
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s =>
        {
            s.AddSingleFireScheduler();
            s.AddSingleton<IRunClaimFence>(fence);
        }, flow);

        var acctReceipt = new StepReceipt
        {
            Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer,
            Calls = new List<StepReceiptCall>
            {
                new() { Id = "call-0", Status = "done" },
                new() { Id = "call-1", Status = "unknown" },
            },
        };

        // Run 1: kill right after bookmark claim -> capability drop returns 422 BEFORE finishing claim ->
        //        same-request replay finishes claim -> cancel sees DoneActions=["push"] (once) and OpenActions=["open_pull_request"].
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-kill-1", Caller = Caller, WorkflowId = "sample-r9-kill-rec",
            Issue = new IssueContext { Title = "Kill1" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-kill-1"), Capabilities = RetryCaps,
        }, default))).Value!;

        var nextReq1 = new InternalCellNextStepRequest
        {
            RunId = "run-r9-kill-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = "deliver",
            Receipt = acctReceipt, Capabilities = RetryCaps,
        };
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill right after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(nextReq1, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeTrue("kill right after claim leaves stored input pending");

        // A call lacking temporary_error_retry MUST be rejected with 422 BEFORE finishing the stored claim!
        var dropCap = await Bridge(cell, b => b.NextStepAsync(nextReq1 with
        {
            Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default));
        (dropCap.Ok, dropCap.StatusCode, dropCap.Error).Should().Be((false, 422, "client_update_required"));
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeTrue("422 capability check must happen before finishing stored claim");

        // Replaying the exact same request with temporary_error_retry finishes the stored claim and returns the account_limit wait.
        var recovered1 = await Bridge(cell, b => b.NextStepAsync(nextReq1, default));
        recovered1.Ok.Should().BeTrue($"{recovered1.StatusCode} {recovered1.Error}");
        fence.HasStoredInput(s1.ElsaInstanceId).Should().BeFalse();
        var wait1 = recovered1.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        wait1.Options.Should().OnlyContain(o => !o.Orchestrator);

        var cancel1 = (await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-r9-kill-1", Caller = Caller,
        }, default))).Value!;
        cancel1.DoneActions.Should().Equal("push");
        cancel1.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal("open_pull_request");
        var evs1 = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-r9-kill-1", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        evs1.Count(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionKey == "push" && e.ActionOutcome == "done")
            .Should().Be(1);

        // Run 2: kill right after claim -> recover via /continue -> person retries -> Attempt 2 fails with skipped calls ->
        //        CalledStages preserved across kill recovery prevents max_retries=2 from re-running push automatically!
        var s2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r9-kill-2", Caller = Caller, WorkflowId = "sample-r9-kill-rec",
            Issue = new IssueContext { Title = "Kill2" }, ProtocolVersion = "v2",
            RunContext = Context("t-r9-kill-2"), Capabilities = RetryCaps,
        }, default))).Value!;

        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill right after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r9-kill-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
                BookmarkToken = s2.BookmarkToken, StepSeq = 1, StageId = "deliver",
                Receipt = acctReceipt, Capabilities = RetryCaps,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(s2.ElsaInstanceId).Should().BeTrue();

        var cont2 = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-r9-kill-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!;
        var wait2 = cont2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        var retried2 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r9-kill-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = cont2.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        retried2.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        var afterRetryFail2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r9-kill-2", Caller = Caller, ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = retried2.BookmarkToken, StepSeq = 2, StageId = "deliver",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "skipped" },
                    new() { Id = "call-1", Status = "skipped" },
                },
            },
            Capabilities = RetryCaps,
        }, default))).Value!;
        afterRetryFail2.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "completed-action evidence recovered after mid-resume kill must populate CalledStages and prevent automatic max_retries re-execution");
    }
}
