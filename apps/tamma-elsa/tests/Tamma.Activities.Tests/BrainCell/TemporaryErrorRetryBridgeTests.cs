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

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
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
    public async Task Account_limit_on_non_reading_steps_follows_todays_ordinary_failure_path()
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
          "max_steps": 2,
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "max_retries": 1,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), pushFlow, editFlow);

        // 1. Non-reading push step -> ordinary catalog failure (Escalate stage_failed), never account_limit wait.
        var pushStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-push", Caller = Caller, WorkflowId = "sample-acct-push",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-push"), Capabilities = RetryCaps,
        }, default))).Value!;
        var pushRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-push", Caller = Caller, ElsaInstanceId = pushStart.ElsaInstanceId,
            BookmarkToken = pushStart.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        pushRes.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("stage_failed");

        // 2. Non-reading edit step with max_retries=1 -> ordinary max_retries Execute, then Escalate stage_failed.
        var editStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-edit", Caller = Caller, WorkflowId = "sample-acct-edit",
            Issue = new IssueContext { Title = "Edit" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-edit"), Capabilities = RetryCaps,
        }, default))).Value!;
        var editRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-edit", Caller = Caller, ElsaInstanceId = editStart.ElsaInstanceId,
            BookmarkToken = editStart.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        editRes.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be("work");

        // 3. Repo.git stage -> ordinary failure (never account_limit wait).
        var repoStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-acct-repo", Caller = Caller, WorkflowId = RepoGitPolicy.GitCommitPushId,
            Issue = new IssueContext { Title = "Repo" }, ProtocolVersion = "v2",
            RunContext = Context("t-acct-repo"), Capabilities = RetryCaps,
        }, default))).Value!;
        var repoRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct-repo", Caller = Caller, ElsaInstanceId = repoStart.ElsaInstanceId,
            BookmarkToken = repoStart.BookmarkToken, StepSeq = 1, StageId = "stage",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        repoRes.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("failed");
    }

    [Test]
    public async Task Account_limit_on_reading_subtask_step_is_visible_and_abort_ends_subtask_cleanly()
    {
        var childFlow = SampleSubFlows.File("sample-acct-child", """
        {
          "max_steps": 1,
          "stages": [
            { "stage_id": "scan_child", "title": "Scan child", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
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
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), treeFlows.ToArray());

        // Subtask reading step hits account_limit -> visible on parent /active, /open, child /continue;
        // person abort ends child Escalate (aborted_by_person) without retrying or asking again.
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
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "scan_child",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var childWait = childWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        childWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        childWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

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

        var childStopped = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-acct-sub", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = childWaitRes.BookmarkToken, WaitId = childWait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        childStopped.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonAborted);
    }

    // ── Round-8 Point 2: Stop on account_limit never retries or asks a second question; runs cleanup ─

    [TestCase(DesktopCyclePolicy.RootWorkflowId, "plan", "user_aborted")]
    [TestCase(DesktopCodingPolicy.WorkflowId, "design", "user_aborted")]
    [TestCase(DesktopDebugPolicy.WorkflowId, "intake", "needs_person")]
    [TestCase(DesktopRequirementsPolicy.WorkflowId, "assess", "needs_person")]
    public async Task Account_limit_stop_never_repeats_step_or_asks_second_question_across_coded_flows(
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
    public async Task Account_limit_stop_runs_triage_cleanup_and_non_reading_cleanup_takes_ordinary_failure_path()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        // 1. Stop at reading stage `context` -> runs labels.write -> triage.unmark (never re-runs context).
        var s1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-stop", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Triage stop" }, ProtocolVersion = "v2",
            RunContext = Context("t-triage-stop"), Capabilities = RetryCaps,
        }, default))).Value!;
        var ctx1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, StepSeq = 1, StageId = DesktopTriagePolicy.Mark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ctx1.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Context);

        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = ctx1.BookmarkToken, StepSeq = 2, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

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
            BookmarkToken = afterStop.BookmarkToken, StepSeq = 3, StageId = DesktopTriagePolicy.WriteLabels,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default))).Value!;
        afterLabels.Decision.Should().BeOfType<InternalCellDecision.Execute>()
            .Which.Step.StageId.Should().Be(DesktopTriagePolicy.Unmark);

        // 2. Non-reading cleanup stage labels.write hitting account_limit follows ordinary Triage failure path (never account_limit wait).
        var labelsFail = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-triage-stop", Caller = Caller, ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = afterLabels.BookmarkToken, StepSeq = 4, StageId = DesktopTriagePolicy.Unmark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        labelsFail.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "non-reading triage.unmark on account_limit follows today's ordinary retry path, never an account_limit wait")
            .Which.Step.StageId.Should().Be(DesktopTriagePolicy.Unmark);
    }

    [Test]
    public async Task Account_limit_stop_runs_catalog_undo_and_finally_and_non_reading_cleanup_takes_ordinary_failure_path()
    {
        var flow = CatalogFlow("sample-acct-undo-finally", """
        {
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 2,
              "routes": { "pass": "complete", "failed": { "goto": "undo_work" } }
            },
            { "stage_id": "undo_work", "title": "Undo", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "only_on_fail": true, "max_retries": 0
            },
            { "stage_id": "finish_up", "title": "Finally", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "finally": true, "max_retries": 0
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // 1. Stop at reading stage work (max_retries: 2) -> work is NOT repeated; undo_work runs -> finish_up runs -> Escalate (failed_and_undone).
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
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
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
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ended1.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonFailedAndUndone);

        // 2. Non-reading undo_work and finish_up hitting account_limit take ordinary failure path -> Escalate (undo_failed).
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
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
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
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Developer },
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

    // ── Round-10 Point 2: Without capability, reading stage with missing executed_role keeps ordinary retry ─

    [Test]
    public async Task Reading_stage_without_capability_and_missing_executed_role_keeps_ordinary_retry()
    {
        var flow = CatalogFlow("sample-r10-no-cap-role", """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep"], "max_retries": 2,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var legacyCaps = new List<string> { BrainCellCapabilities.CallsAndFill };
        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r10-no-cap-role", Caller = Caller, WorkflowId = "sample-r10-no-cap-role",
            Issue = new IssueContext { Title = "NoCapRole" }, ProtocolVersion = "v2",
            RunContext = Context("t-r10-p2"), Capabilities = legacyCaps,
        }, default))).Value!;

        // Succeeded receipt with omitted ExecutedRole without temporary_error_retry must follow main's ordinary role_mismatch retry.
        var res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-no-cap-role", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = legacyCaps,
        }, default))).Value!;
        res.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "without temporary_error_retry, a succeeded receipt with missing executed_role must keep main's ordinary role_mismatch retry")
            .Which.Step.StageId.Should().Be("scan");
    }

    // ── Round-10 Point 4: Kill recovery preserves original receipt acceptance time for retry window ─

    [Test]
    public async Task Kill_after_first_temporary_failure_claim_preserves_original_retry_window_and_matches_replay()
    {
        var flow = CatalogFlow("sample-r10-kill-window", """
        {
          "retry_backoff_seconds": [10],
          "retry_time_limit_seconds": 12,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(t0);
        var fence = new InMemoryRunClaimFence();
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IScheduler, NeverFires>());
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            s.AddSingleton<IRunClaimFence>(fence);
        }, flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r10-kill-win", Caller = Caller, WorkflowId = "sample-r10-kill-window",
            Issue = new IssueContext { Title = "KillWin" }, ProtocolVersion = "v2",
            RunContext = Context("t-r10-p4"), Capabilities = RetryCaps,
        }, default))).Value!;

        var failReq = new InternalCellNextStepRequest
        {
            RunId = "run-r10-kill-win", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        };

        // First failure accepted at t0, then cell dies before saving retry_wait.
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill right after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(failReq, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(start.ElsaInstanceId).Should().BeTrue();

        // A call lacking temporary_error_retry MUST be rejected with 422 BEFORE finishing the stored claim!
        var dropCap = await Bridge(cell, b => b.NextStepAsync(failReq with
        {
            Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default));
        (dropCap.Ok, dropCap.StatusCode, dropCap.Error).Should().Be((false, 422, "client_update_required"));
        fence.HasStoredInput(start.ElsaInstanceId).Should().BeTrue("422 capability check must happen before finishing stored claim");

        // Advance clock by 5s (still inside the 12s window from t0): retry_at_ms must stay anchored to t0 + 10s, NOT restarted to t0 + 15s!
        clock.Advance(TimeSpan.FromSeconds(5));
        var replayed = await Bridge(cell, b => b.NextStepAsync(failReq, default));
        replayed.Ok.Should().BeTrue($"replay of identical request after kill must match stored claim (got {replayed.StatusCode} {replayed.Error})");
        replayed.Value!.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>(
            "5s outage inside 12s window still schedules the retry anchored to t0")
            .Which.Retry.RetryAtMs.Should().Be(t0.ToUnixTimeMilliseconds() + 10_000,
                "backoff timer must be anchored to original acceptance time t0, not recovery time t0+5s");

        // Second run: kill at t1, then advance clock past the entire 12s retry window (13s outage) -> MUST stop immediately, never restart a 12s window!
        var t1 = clock.GetUtcNow();
        var start2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r10-kill-win-expired", Caller = Caller, WorkflowId = "sample-r10-kill-window",
            Issue = new IssueContext { Title = "KillWinExpired" }, ProtocolVersion = "v2",
            RunContext = Context("t-r10-p4-exp"), Capabilities = RetryCaps,
        }, default))).Value!;

        var failReq2 = new InternalCellNextStepRequest
        {
            RunId = "run-r10-kill-win-expired", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = start2.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "timeout", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        };
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill right after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(failReq2, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(start2.ElsaInstanceId).Should().BeTrue();

        clock.Advance(TimeSpan.FromSeconds(13));
        var replayedExpired = await Bridge(cell, b => b.NextStepAsync(failReq2, default));
        replayedExpired.Ok.Should().BeTrue($"replay after 13s outage must match stored claim (got {replayedExpired.StatusCode} {replayedExpired.Error})");
        replayedExpired.Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "outage past retry_time_limit_seconds from t1 must exhaust immediately instead of restarting the retry window")
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }

    // ── Round-10 Point 5: Changing failure reasons allow at most one automatic retry per unresolved step ─

    [Test]
    public async Task Changing_temporary_retry_failure_reasons_allow_at_most_one_automatic_retry_until_person_or_success()
    {
        var flow = CatalogFlow("sample-r10-auto-cap", """
        {
          "retry_backoff_seconds": [1],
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

        var markedRetryCaps = new List<string>
        {
            BrainCellCapabilities.CallsAndFill,
            BrainCellCapabilities.MarkedAnswers,
            BrainCellCapabilities.TemporaryErrorRetry,
        };

        // 1. Triage (coded flow): retry_after_exceeds_window -> auto retry -> account_limit -> MUST be person-only;
        //    person retry resets -> next failure allows 1 auto retry again.
        var tStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "TriageCap" }, ProtocolVersion = "v2",
            RunContext = Context("t-r10-p5-triage"), Capabilities = markedRetryCaps,
        }, default))).Value!;
        var tMarkStage = tStart.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId;
        var tCtx = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tStart.BookmarkToken, StepSeq = 1, StageId = tMarkStage,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        tCtx.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Context);

        // First failure: retry_after_exceeds_window -> 1 automatic retry allowed.
        var tWait1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tCtx.BookmarkToken, StepSeq = 2, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999 },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var tw1 = tWait1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        tw1.ReasonCode.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
        tw1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var tRetry1 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tWait1.BookmarkToken, WaitId = tw1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = markedRetryCaps,
        }, default))).Value!;
        tRetry1.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Second failure with DIFFERENT reason (account_limit): automatic retry budget is ALREADY used -> person-only!
        var tWait2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tRetry1.BookmarkToken, StepSeq = 3, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var tw2 = tWait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        tw2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        tw2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "automatic retry already used on retry_after_exceeds_window must prevent another automatic retry on account_limit");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tWait2.BookmarkToken, WaitId = tw2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = markedRetryCaps,
        }, default));
        (autoRefused.Ok, autoRefused.StatusCode, autoRefused.Error).Should().Be((false, 400, "approval_requires_user"));

        // Person's answer resets the automatic retry budget.
        var tPersonRetry = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tWait2.BookmarkToken, WaitId = tw2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = markedRetryCaps,
        }, default))).Value!;
        var tWait3 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-triage-cap", Caller = Caller, ElsaInstanceId = tStart.ElsaInstanceId,
            BookmarkToken = tPersonRetry.BookmarkToken, StepSeq = 4, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999 },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        tWait3.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait
            .Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("person answer must reset the automatic retry budget");

        // 2. Catalog flow: account_limit -> auto retry -> retry_after_exceeds_window -> MUST be person-only!
        var cStart = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r10-cat-cap", Caller = Caller, WorkflowId = "sample-r10-auto-cap",
            Issue = new IssueContext { Title = "CatCap" }, ProtocolVersion = "v2",
            RunContext = Context("t-r10-p5-cat"), Capabilities = markedRetryCaps,
        }, default))).Value!;
        var cWait1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-cat-cap", Caller = Caller, ElsaInstanceId = cStart.ElsaInstanceId,
            BookmarkToken = cStart.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var cw1 = cWait1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cw1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        var cRetry1 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r10-cat-cap", Caller = Caller, ElsaInstanceId = cStart.ElsaInstanceId,
            BookmarkToken = cWait1.BookmarkToken, WaitId = cw1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = markedRetryCaps,
        }, default))).Value!;
        var cWait2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r10-cat-cap", Caller = Caller, ElsaInstanceId = cStart.ElsaInstanceId,
            BookmarkToken = cRetry1.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var cw2 = cWait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cw2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "automatic retry already used on account_limit must prevent another automatic retry on retry_after_exceeds_window");

        // 3. Coded flow pure policy alternation: temporary_error -> auto retry -> retry_after_exceeds_window -> MUST be PersonOnly!
        var t0State = DesktopTriagePolicy.Initial(DesktopTriagePolicy.SafeIssueJson(new IssueContext { Title = "Alt" }), "v2") with
        {
            Stage = DesktopTriagePolicy.Context,
            KeepCountsOnAutoRetry = true,
        };
        var p1 = DesktopTriagePolicy.Advance(t0State, WaitForDesktopStepActivity.OutcomeFailed, null, StepErrorClassifier.TemporaryErrorExhausted);
        p1.PendingWait!.PersonOnly.Should().BeFalse();
        p1.PendingWait.AutomaticRound.Should().BeTrue();
        var p1Auto = DesktopTriagePolicy.ApplyHumanResponse(p1, timedOut: false, choice: "retry", by: DesktopLoopSettle.ByOrchestrator);
        var p2 = DesktopTriagePolicy.Advance(p1Auto, WaitForDesktopStepActivity.OutcomeFailed, null, StepErrorClassifier.RetryAfterExceedsWindow);
        p2.PendingWait!.PersonOnly.Should().BeTrue("changing lasting reason after an automatic retry must become PersonOnly");
        p2.PendingWait.AutomaticRound.Should().BeFalse();
    }

    // ── Round-11 Point 1: Catalog custom ask.reason on used-up retry still spends the 1 automatic retry ─

    [Test]
    public async Task Catalog_custom_ask_reason_on_used_up_retry_still_spends_the_single_auto_retry_before_account_limit()
    {
        var flow = CatalogFlow("sample-r11-custom-reason", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "reason": "provider_unavailable", "answers": "orchestrator", "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r11-p1", Caller = Caller, WorkflowId = "sample-r11-custom-reason",
            Issue = new IssueContext { Title = "CustomReason" }, ProtocolVersion = "v2",
            RunContext = Context("t-r11-p1"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Used-up temporary retry asks with custom reason "provider_unavailable" -> Orchestrator takes the 1 automatic retry.
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.ReasonCode.Should().Be("provider_unavailable");
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r11-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Subsequent account_limit on the same step MUST be person-only because the real cause of w1 spent the 1 automatic retry.
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "automatic retry spent on custom-reason wait from a used-up retry must prevent another automatic retry on account_limit");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r11-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        (autoRefused.Ok, autoRefused.StatusCode, autoRefused.Error).Should().Be((false, 400, "approval_requires_user"));
    }

    // ── Round-11 Point 2: Existing catalog ask reasons ("account_limit", "temporary_error") unchanged without capability ─

    [TestCase("account_limit")]
    [TestCase("temporary_error")]
    public async Task Catalog_own_account_limit_or_temporary_error_ask_reason_is_unchanged_without_capability(string ownReason)
    {
        var flowId = $"sample-r11-own-{ownReason.Replace('_', '-')}";
        var flow = CatalogFlow(flowId, $$"""
        {
          "outcomes": { "{{ownReason}}": "escalate" },
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "reason": "{{ownReason}}", "timeout": "none", "choices": { "retry": "retry", "abort": { "end": "{{ownReason}}" } } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var legacyCaps = new List<string> { BrainCellCapabilities.CallsAndFill };
        var runId = $"run-r11-p2-{ownReason}";
        var threadId = $"t-r11-p2-{ownReason}";
        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = flowId,
            Issue = new IssueContext { Title = "OwnReason" }, ProtocolVersion = "v2",
            RunContext = Context(threadId), Capabilities = legacyCaps,
        }, default))).Value!;

        var nextRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Architect },
            Capabilities = legacyCaps,
        }, default))).Value!;
        nextRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode
            .Should().Be(ownReason, "ordinary run without capability must never translate a flow's own ask reason");

        var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = legacyCaps,
        }, default))).Value!;
        cont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode.Should().Be(ownReason);

        var active = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = threadId, Capabilities = legacyCaps,
        }, default))).Value!;
        active.Runs.Should().ContainSingle().Which.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.ReasonCode.Should().Be(ownReason);

        var open = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = Caller, Capabilities = legacyCaps,
        }, default))).Value!;
        open.Runs.Should().ContainSingle(r => r.RunId == runId).Which.ReasonCode.Should().Be(ownReason);

        var ended = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = cont.BookmarkToken,
            WaitId = cont.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = legacyCaps,
        }, default))).Value!;
        ended.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be(ownReason);

        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = legacyCaps,
        }, default))).Value!.Events;
        events.Should().Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.ReasonCode == ownReason,
            "ordinary run without capability must not translate a flow's own reason in /events either");
    }

    // ── Round-11 Point 3: Cycle child_escalated must not remember an earlier child_not_completed ─

    [Test]
    public void Cycle_child_escalated_after_earlier_child_not_completed_does_not_remember_prior_result()
    {
        var issueJson = BrainCellWire.Serialize(new IssueContext { Title = "Child escalated" });
        var state = DesktopCyclePolicy.Initial(issueJson, isChild: false, protocolVersion: "v2") with
        {
            Stage = DesktopCyclePolicy.Implement,
            KeepCountsOnAutoRetry = true,
            LastResultCode = "implement|child_not_completed",
            PendingWait = new PendingHumanWait
            {
                WaitId = "wait-implement-1",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = "child_escalated",
                Question = "A part stopped.",
                Options = new[]
                {
                    new DesktopWaitOption("retry", "Continue with my answer"),
                    new DesktopWaitOption("abort", "Stop this work"),
                },
                TimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
                OriginalReasonCode = "child_escalated",
            },
        };

        var afterRetry = DesktopCyclePolicy.ApplyHumanResponse(state, timedOut: false, choice: "retry", answer: "Try again", by: DesktopLoopSettle.ByPerson);
        afterRetry.AnsweredResultCode.Should().BeNull(
            "child_escalated must not remember an earlier child_not_completed result as AnsweredResultCode");
    }

    // ── Round-11 Point 4: Cycle accept stage offers retry (back to accept) on used-up temp retry ─

    [Test]
    public void Cycle_accept_used_up_temporary_retry_offers_retry_back_to_accept_while_normal_accept_keeps_revise()
    {
        var issueJson = BrainCellWire.Serialize(new IssueContext { Title = "Accept retry" });
        var baseAccept = DesktopCyclePolicy.Initial(issueJson, isChild: false, protocolVersion: "v2") with
        {
            Stage = DesktopCyclePolicy.Accept,
            KeepCountsOnAutoRetry = true,
        };

        // 1. Technical failure (used-up temporary retry) on accept -> offers retry & abort, and retry stays on Accept!
        var techFailed = DesktopCyclePolicy.Advance(
            baseAccept, WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.TemporaryErrorExhausted);
        techFailed.PendingWait.Should().NotBeNull();
        techFailed.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
        techFailed.PendingWait.Options.Select(o => o.Id).Should().Equal(new[] { "retry", "abort" },
            "used-up temporary retry on accept must offer retry back to accept, not revise back to implement");

        var retried = DesktopCyclePolicy.ApplyHumanResponse(
            techFailed, timedOut: false, choice: "retry", answer: null, by: DesktopLoopSettle.ByPerson);
        retried.Stage.Should().Be(DesktopCyclePolicy.Accept, "retry after technical failure on accept must return to accept, not implement");

        // 2. Normal acceptance failure (blocked / gaps, no lastingErrorReason) keeps revise & abort!
        var normalBlocked = DesktopCyclePolicy.Advance(baseAccept, WaitForDesktopStepActivity.OutcomeBlocked, null);
        normalBlocked.PendingWait.Should().NotBeNull();
        normalBlocked.PendingWait!.Options.Select(o => o.Id).Should().Equal(new[] { "revise", "abort" },
            "normal acceptance question must keep revise and abort unchanged");
    }

    // ── Round-11 Small Item 1: Reading undo and finally stages never hold or ask on account_limit ─

    [Test]
    public async Task Reading_undo_and_finally_stages_never_hold_or_ask_on_account_limit()
    {
        var flow = CatalogFlow("sample-r11-reading-cleanup", """
        {
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": { "goto": "undo_read" } }
            },
            { "stage_id": "undo_read", "title": "Undo Read", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "only_on_fail": true, "max_retries": 0
            },
            { "stage_id": "finally_read", "title": "Finally Read", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "finally": true, "max_retries": 0
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r11-read-cleanup", Caller = Caller, WorkflowId = "sample-r11-reading-cleanup",
            Issue = new IssueContext { Title = "ReadCleanup" }, ProtocolVersion = "v2",
            RunContext = Context("t-r11-cleanup"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Abort work on account_limit -> enters pure-reading undo_read.
        var workWait = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-read-cleanup", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var undoStep = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r11-read-cleanup", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = workWait.BookmarkToken,
            WaitId = workWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        undoStep.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("undo_read");

        // Pure-reading undo_read hits account_limit -> MUST NOT hold or ask; goes straight to finally_read!
        var finallyStep = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-read-cleanup", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = undoStep.BookmarkToken, StepSeq = 2, StageId = "undo_read",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        finallyStep.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "reading undo stage must never hold or ask on account_limit")
            .Which.Step.StageId.Should().Be("finally_read");

        // Pure-reading finally_read hits account_limit -> MUST NOT hold or ask; ends Escalate (undo_failed)!
        var ended = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-read-cleanup", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = finallyStep.BookmarkToken, StepSeq = 3, StageId = "finally_read",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ended.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "reading finally stage must never hold or ask on account_limit")
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);
    }

    // ── Round-11 Small Item 2: Ordinary same_result_after_answer and temp-retry auto-round stay separate ─

    [Test]
    public async Task Ordinary_same_result_after_answer_and_temp_retry_auto_round_do_not_consume_each_other()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var markedRetryCaps = new List<string>
        {
            BrainCellCapabilities.CallsAndFill,
            BrainCellCapabilities.MarkedAnswers,
            BrainCellCapabilities.TemporaryErrorRetry,
        };

        // Start Triage and advance to reading stage `context`.
        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r11-sep", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "Sep" }, ProtocolVersion = "v2",
            RunContext = Context("t-r11-sep"), Capabilities = markedRetryCaps,
        }, default))).Value!;
        var ctx = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = DesktopTriagePolicy.Mark,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        ctx.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Context);

        // Trigger ordinary step_failed -> person retries -> ordinary step_failed again -> ordinary same_result_after_answer (Orchestrator = true).
        var cur = ctx;
        uint seq = 1;
        while (cur.Decision is InternalCellDecision.Execute)
        {
            cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopTriagePolicy.Context,
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed" },
                Capabilities = markedRetryCaps,
            }, default))).Value!;
        }
        var stepFailedWait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        stepFailedWait.ReasonCode.Should().Be("step_failed");

        // Person retries step_failed -> next step_failed produces ordinary same_result_after_answer with Orchestrator = true.
        var afterPersonRetry = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = stepFailedWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = markedRetryCaps,
        }, default))).Value!;
        var sameResWaitResp = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = afterPersonRetry.BookmarkToken, StepSeq = ++seq, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed" },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var sameResWait = sameResWaitResp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        sameResWait.ReasonCode.Should().Be(DesktopCyclePolicy.SameResultAfterAnswer);
        sameResWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        // Orchestrator spends the ordinary same_result_after_answer round.
        var afterAutoSameRes = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = sameResWaitResp.BookmarkToken, WaitId = sameResWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = markedRetryCaps,
        }, default))).Value!;
        afterAutoSameRes.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Now hit account_limit on the same stage -> MUST STILL offer its 1 automatic retry (not consumed by ordinary same_result_after_answer)!
        var acctWaitResp = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r11-sep", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = afterAutoSameRes.BookmarkToken, StepSeq = ++seq, StageId = DesktopTriagePolicy.Context,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = markedRetryCaps,
        }, default))).Value!;
        var acctWait = acctWaitResp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "ordinary same_result_after_answer automatic round must not consume the temporary-retry/account_limit automatic round");
    }

    // ── Round-12 Point 1: Catalog choice named "escalate" mapped to "retry" still spends the 1 automatic retry ─

    [Test]
    public async Task Catalog_choice_named_escalate_mapped_to_retry_still_spends_the_single_auto_retry()
    {
        var flow = CatalogFlow("sample-r12-escalate-retry", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "escalate": "retry", "abort": "escalate" } } }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r12-p1", Caller = Caller, WorkflowId = "sample-r12-escalate-retry",
            Issue = new IssueContext { Title = "EscalateRetry" }, ProtocolVersion = "v2",
            RunContext = Context("t-r12-p1"), Capabilities = RetryCaps,
        }, default))).Value!;

        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "escalate").Orchestrator.Should().BeTrue();

        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r12-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "escalate", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Subsequent account_limit MUST be person-only because the resolved route of "escalate" retried the step.
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "an automatic choice whose resolved route retries the step must spend the 1 automatic retry even when named 'escalate'");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r12-p1", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        (autoRefused.Ok, autoRefused.StatusCode, autoRefused.Error).Should().Be((false, 400, "approval_requires_user"));
    }

    // ── Round-12 Point 2: Catalog succeeded step asking with own reason "temporary_error" has no real cause ─

    [Test]
    public async Task Catalog_succeeded_step_asking_with_own_temporary_error_reason_does_not_spend_auto_retry()
    {
        var flow = CatalogFlow("sample-r12-pass-own-temp", """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": { "ask": { "reason": "temporary_error", "answers": "orchestrator", "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } },
                "failed": "escalate"
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r12-p2", Caller = Caller, WorkflowId = "sample-r12-pass-own-temp",
            Issue = new IssueContext { Title = "PassOwnTemp" }, ProtocolVersion = "v2",
            RunContext = Context("t-r12-p2"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Succeeded step asks with flow's own display reason "temporary_error" (no underlying failure cause).
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-p2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.ReasonCode.Should().Be("temporary_error");
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r12-p2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Now hit account_limit -> MUST STILL offer its 1 automatic retry because w1 had no real retry failure cause!
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-p2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "a succeeded step whose flow asks with its own reason 'temporary_error' has no failure cause and must not spend the automatic retry");
    }

    // ── Round-12 Cleanup network failure: reading undo/finally never pauses on temporary network failure ─

    [Test]
    public async Task Reading_cleanup_stage_on_temporary_network_failure_never_pauses_and_takes_todays_path()
    {
        var flow = CatalogFlow("sample-r12-cleanup-net", """
        {
          "retry_backoff_seconds": [10],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "work", "title": "Work", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": { "goto": "undo_read" } }
            },
            { "stage_id": "undo_read", "title": "Undo Read", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "only_on_fail": true, "max_retries": 0
            },
            { "stage_id": "finally_read", "title": "Finally Read", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "finally": true, "max_retries": 0
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r12-cleanup-net", Caller = Caller, WorkflowId = "sample-r12-cleanup-net",
            Issue = new IssueContext { Title = "CleanupNet" }, ProtocolVersion = "v2",
            RunContext = Context("t-r12-cleanup-net"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Fail work with lasting step_failed -> enters reading undo_read.
        var undoStep = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-cleanup-net", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "work",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        undoStep.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("undo_read");

        // Reading undo_read hits temporary "network" failure -> NO paused retry; goes straight to finally_read!
        var finallyStep = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-cleanup-net", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = undoStep.BookmarkToken, StepSeq = 2, StageId = "undo_read",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        finallyStep.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "reading undo stage on temporary network failure must not pause in wait_retry")
            .Which.Step.StageId.Should().Be("finally_read");

        // Reading finally_read hits temporary "network" failure -> NO paused retry; ends straight in Escalate (undo_failed)!
        var ended = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r12-cleanup-net", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = finallyStep.BookmarkToken, StepSeq = 3, StageId = "finally_read",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        ended.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "reading finally stage on temporary network failure must not pause in wait_retry")
            .Which.Directive.ReasonCode.Should().Be(CatalogFlowPolicy.ReasonUndoFailed);

        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-r12-cleanup-net", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.RetryScheduled);
    }

    // ── Round-13: Nested catalog questions carry real cause until work resumes or a person answers ─

    [Test]
    public async Task Catalog_nested_questions_two_deep_carry_real_cause_so_auto_retry_spends_single_auto_round()
    {
        var flow = CatalogFlow("sample-r13-nested-2", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": {
                  "ask": {
                    "answers": "orchestrator",
                    "timeout": "none",
                    "choices": {
                      "narrow": {
                        "ask": {
                          "answers": "orchestrator",
                          "timeout": "none",
                          "choices": { "retry": "retry", "abort": "escalate" }
                        }
                      },
                      "abort": "escalate"
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, WorkflowId = "sample-r13-nested-2",
            Issue = new IssueContext { Title = "Nested2" }, ProtocolVersion = "v2",
            RunContext = Context("t-r13-n2"), Capabilities = RetryCaps,
        }, default))).Value!;

        // 1. Temporary failure exceeds window -> opens first question.
        var q1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var q1 = q1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        q1.Options.Single(o => o.Id == "narrow").Orchestrator.Should().BeTrue();

        // 2. Automatic answer opens second question (work has not resumed yet).
        var q2Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = q1Res.BookmarkToken, WaitId = q1.WaitId,
            Choice = "narrow", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var q2 = q2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        q2.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        // 3. Automatic retry on second question resumes work and MUST spend the single auto round.
        var retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = q2Res.BookmarkToken, WaitId = q2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("scan");

        // 4. Subsequent account_limit MUST ask the person only.
        var acctRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var acctWait = acctRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctWait.Options.Should().OnlyContain(o => !o.Orchestrator,
            "the real temporary-failure cause must carry from Q1 to Q2 so Q2's automatic retry spends the single auto round");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-2", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = acctRes.BookmarkToken, WaitId = acctWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        (autoRefused.Ok, autoRefused.StatusCode, autoRefused.Error).Should().Be((false, 400, "approval_requires_user"));
    }

    [Test]
    public async Task Catalog_nested_questions_three_deep_carry_real_cause_and_person_on_second_restores_auto_retry()
    {
        var flow = CatalogFlow("sample-r13-nested-3", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "failed": {
                  "ask": {
                    "answers": "orchestrator",
                    "timeout": "none",
                    "choices": {
                      "step2": {
                        "ask": {
                          "answers": "orchestrator",
                          "timeout": "none",
                          "choices": {
                            "step3": {
                              "ask": {
                                "answers": "orchestrator",
                                "timeout": "none",
                                "choices": { "retry": "retry", "abort": "escalate" }
                              }
                            },
                            "abort": "escalate"
                          }
                        }
                      },
                      "abort": "escalate"
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // Case A: 3 automatic answers in a row (Q1 -> Q2 -> Q3 -> retry) -> account_limit asks person only.
        var startA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, WorkflowId = "sample-r13-nested-3",
            Issue = new IssueContext { Title = "Nested3A" }, ProtocolVersion = "v2",
            RunContext = Context("t-r13-n3a"), Capabilities = RetryCaps,
        }, default))).Value!;

        var aQ1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aQ1 = aQ1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var aQ2Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = aQ1Res.BookmarkToken, WaitId = aQ1.WaitId,
            Choice = "step2", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var aQ2 = aQ2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var aQ3Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = aQ2Res.BookmarkToken, WaitId = aQ2.WaitId,
            Choice = "step3", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var aQ3 = aQ3Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var aRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = aQ3Res.BookmarkToken, WaitId = aQ3.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        aRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        var aAcctRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-3a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = aRetried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aAcct = aAcctRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        aAcct.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        aAcct.Options.Should().OnlyContain(o => !o.Orchestrator,
            "the real cause must carry across all three nested questions until work resumes");

        // Case B: Person answers Q2 (to open Q3), then auto picks retry on Q3 -> automatic retry is available again on account_limit.
        var startB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, WorkflowId = "sample-r13-nested-3",
            Issue = new IssueContext { Title = "Nested3B" }, ProtocolVersion = "v2",
            RunContext = Context("t-r13-n3b"), Capabilities = RetryCaps,
        }, default))).Value!;

        var bQ1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = startB.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bQ1 = bQ1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var bQ2Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = bQ1Res.BookmarkToken, WaitId = bQ1.WaitId,
            Choice = "step2", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var bQ2 = bQ2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Person answers Q2 -> drops the carried temporary-failure cause.
        var bQ3Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = bQ2Res.BookmarkToken, WaitId = bQ2.WaitId,
            Choice = "step3", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        var bQ3 = bQ3Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Automatic retry on Q3 resumes work without carrying the cleared temporary-failure cause.
        var bRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = bQ3Res.BookmarkToken, WaitId = bQ3.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        bRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Subsequent account_limit MUST have the automatic retry available again.
        var bAcctRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = bRetried.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bAcct = bAcctRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        bAcct.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        bAcct.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "a person answering the second question clears the carried cause so automatic retry is available again");

        var bAutoRetry = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-nested-3b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = bAcctRes.BookmarkToken, WaitId = bAcct.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        bAutoRetry.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("scan");
    }

    // ── Round-13 Recovery: automatic answer claimed, cell killed before policy step -> retry counts exactly once ─

    [Test]
    public async Task Kill_after_automatic_retry_answer_claim_counts_retry_exactly_once_after_recovery()
    {
        var flow = CatalogFlow("sample-r13-kill-auto-ans", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 2,
              "routes": {
                "pass": "complete",
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } }
              }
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

        // Case A: recovery via replaying the identical RespondAsync after kill before policy step.
        var startA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, WorkflowId = "sample-r13-kill-auto-ans",
            Issue = new IssueContext { Title = "KillAutoA" }, ProtocolVersion = "v2",
            RunContext = Context("t-r13-ka"), Capabilities = RetryCaps,
        }, default))).Value!;

        var waitARes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var waitA = waitARes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        waitA.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var autoAnsReqA = new InternalCellRespondRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = waitARes.BookmarkToken, WaitId = waitA.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        };

        // Accept and claim the automatic answer, then kill the cell before WaitForHumanResponseActivity/AdvanceCatalogFlow runs.
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill before policy step");
            await FluentActions.Awaiting(() => bridge.RespondAsync(autoAnsReqA, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(startA.ElsaInstanceId).Should().BeTrue();

        // Recovery via replay of the identical RespondAsync runs the policy step once and returns Execute(scan).
        var recoveredA = await Bridge(cell, b => b.RespondAsync(autoAnsReqA, default));
        recoveredA.Ok.Should().BeTrue($"recovery replay failed: {recoveredA.StatusCode} {recoveredA.Error}");
        recoveredA.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("scan");

        var eventsA = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        eventsA.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(1, "recovered answer must resume once");
        eventsA.Count(e => e.Kind == DesktopRunEventKinds.AwaitingHuman).Should().Be(1, "only the original wait was opened");

        // Another replay of the already-finished answer gets 409 and changes nothing.
        var dupA = await Bridge(cell, b => b.RespondAsync(autoAnsReqA, default));
        (dupA.Ok, dupA.StatusCode, dupA.Error).Should().Be((false, 409, "not_awaiting_human"));

        // Proves temp-retry auto round was spent (counted >= 1): account_limit must be person-only.
        var acctARes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = recoveredA.Value.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var acctA = acctARes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctA.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctA.Options.Should().OnlyContain(o => !o.Orchestrator);

        // Person retries account_limit (does not touch Attempts); then verify Attempts["scan"] == 1 (not 0 and not 2):
        // With max_retries: 2, one ordinary step_failed takes Attempts 1 -> 2 (retries), the next takes 2 -> 3 (asks).
        var afterPersonA = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = acctARes.BookmarkToken, WaitId = acctA.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        var attempt2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = afterPersonA.BookmarkToken, StepSeq = 3, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        attempt2.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            "recovered automatic retry must have counted once (Attempts=1), so attempt 2 still fits max_retries=2");
        var attempt3 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = attempt2.BookmarkToken, StepSeq = 4, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        attempt3.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            "recovered automatic retry must have counted once (not zero), so attempt 3 exceeds max_retries=2");

        // Case B: recovery via ContinueAsync after kill before policy step also counts exactly once.
        var startB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r13-kill-b", Caller = Caller, WorkflowId = "sample-r13-kill-auto-ans",
            Issue = new IssueContext { Title = "KillAutoB" }, ProtocolVersion = "v2",
            RunContext = Context("t-r13-kb"), Capabilities = RetryCaps,
        }, default))).Value!;

        var waitBRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = startB.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var waitB = waitBRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var autoAnsReqB = new InternalCellRespondRequest
        {
            RunId = "run-r13-kill-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = waitBRes.BookmarkToken, WaitId = waitB.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        };
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill before policy step");
            await FluentActions.Awaiting(() => bridge.RespondAsync(autoAnsReqB, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(startB.ElsaInstanceId).Should().BeTrue();

        var contB = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-r13-kill-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId, Capabilities = RetryCaps,
        }, default));
        contB.Ok.Should().BeTrue($"continue recovery failed: {contB.StatusCode} {contB.Error}");
        contB.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("scan");

        var acctBRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r13-kill-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = contB.Value.BookmarkToken, StepSeq = 2, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var acctB = acctBRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctB.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctB.Options.Should().OnlyContain(o => !o.Orchestrator,
            "continue recovery of the claimed automatic answer must also spend the single automatic retry once");
    }

    // ── Round-14: Per-run set of unresolved stages with spent automatic retry ─

    [Test]
    public async Task Catalog_A_to_B_nested_retry_to_A_keeps_A_spent_across_stage_set()
    {
        var flow = CatalogFlow("sample-r14-aba", """
        {
          "retry_backoff_seconds": [1],
          "retry_time_limit_seconds": 60,
          "loops": { "recheck": { "max": 2 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": { "goto": "stage_b" } }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": {
                "pass": "complete",
                "blocked": { "goto": "stage_a", "loop": "recheck" },
                "failed": {
                  "ask": {
                    "answers": "orchestrator",
                    "timeout": "none",
                    "choices": {
                      "narrow": {
                        "ask": {
                          "answers": "orchestrator",
                          "timeout": "none",
                          "choices": { "retry": "retry", "abort": "escalate" }
                        }
                      },
                      "abort": "escalate"
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r14-aba", Caller = Caller, WorkflowId = "sample-r14-aba",
            Issue = new IssueContext { Title = "ABA" }, ProtocolVersion = "v2",
            RunContext = Context("t-r14-aba"), Capabilities = RetryCaps,
        }, default))).Value!;

        // 1. Reading stage A hits account_limit and is retried automatically.
        var aWait1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aWait1 = aWait1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        aWait1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var aRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = aWait1Res.BookmarkToken, WaitId = aWait1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        aRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        // 2. A then fails ordinarily and routes to reading stage B.
        var atB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = aRetried.BookmarkToken, StepSeq = 2, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        atB.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");

        // 3. B exceeds its retry window; two nested automatic questions lead to a retry (recording B must NOT overwrite A).
        var bQ1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = atB.BookmarkToken, StepSeq = 3, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 999_999_999, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bQ1 = bQ1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var bQ2Res = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = bQ1Res.BookmarkToken, WaitId = bQ1.WaitId,
            Choice = "narrow", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var bQ2 = bQ2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var bRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = bQ2Res.BookmarkToken, WaitId = bQ2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        bRetried.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");

        // 4. B reports blocked and bounded goto leads back to A.
        var backAtA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = bRetried.BookmarkToken, StepSeq = 4, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        backAtA.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        // 5. A hits account_limit again -> MUST ask person only because neither A succeeded nor a person answered!
        var aWait2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = backAtA.BookmarkToken, StepSeq = 5, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aWait2 = aWait2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        aWait2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        aWait2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "stage A already spent its automatic retry and never succeeded; recording stage B must not overwrite stage A");

        var autoRefused = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-aba", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = aWait2Res.BookmarkToken, WaitId = aWait2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default));
        (autoRefused.Ok, autoRefused.StatusCode, autoRefused.Error).Should().Be((false, 400, "approval_requires_user"));
    }

    [Test]
    public async Task Catalog_stage_set_clears_only_succeeded_stage_and_person_answer_restores_auto_retry()
    {
        var flow = CatalogFlow("sample-r14-clear", """
        {
          "loops": { "recheck": { "max": 4 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": { "goto": "stage_b" } }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": { "goto": "stage_a", "loop": "recheck", "else": "complete" }, "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r14-clear", Caller = Caller, WorkflowId = "sample-r14-clear",
            Issue = new IssueContext { Title = "ClearRules" }, ProtocolVersion = "v2",
            RunContext = Context("t-r14-clr"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        uint seq = 0;

        // 1. A hits account_limit -> auto retries A (A enters unresolved set).
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. A fails ordinarily -> goes to B; B SUCCEEDS -> loops back to A.
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");

        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        // 3. Success of B alone MUST NOT give A a new automatic retry!
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "success of stage B alone must not remove stage A from the unresolved set");

        // 4. A person's answer DOES restore automatic retry for A.
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;

        var w3Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w3 = w3Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w3.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "a person's answer must restore automatic retry");

        // 5. Auto retry spends A again; then A SUCCEEDS -> removes A from set -> B succeeds -> back to A -> A can auto retry again!
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w3Res.BookmarkToken, WaitId = w3.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");

        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        var w4Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-clear", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w4 = w4Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w4.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "success of stage A must remove stage A so a later visit to A gets a fresh automatic retry");
    }

    [Test]
    public async Task Legacy_single_stage_auto_round_property_is_read_as_set_of_one_and_kept_when_another_stage_is_added()
    {
        var flow = CatalogFlow("sample-r14-legacy", """
        {
          "loops": { "recheck": { "max": 2 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": { "goto": "stage_b" } }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "blocked": { "goto": "stage_a", "loop": "recheck" }, "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, WorkflowId = "sample-r14-legacy",
            Issue = new IssueContext { Title = "Legacy" }, ProtocolVersion = "v2",
            RunContext = Context("t-r14-leg"), Capabilities = RetryCaps,
        }, default))).Value!;

        // Inject the pre-Round-14 plain single-string format directly into the persisted workflow state.
        using (var scope = cell.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var inst = (await store.FindAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = start.ElsaInstanceId }))!;
            inst.WorkflowState.Properties[DesktopStepRetryState.RetryAutoRoundStageProperty] = "stage_a";
            await store.SaveAsync(inst);
        }

        // Fail A ordinarily to move to B; B hits account_limit and auto retries (adding B while keeping legacy A!).
        var atB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bWaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = atB.BookmarkToken, StepSeq = 2, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bWait = bWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        bWait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("stage_b was not in the legacy set { stage_a }");

        var bRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = bWaitRes.BookmarkToken, WaitId = bWait.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        var backAtA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = bRetried.BookmarkToken, StepSeq = 3, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;

        // A must STILL be person-only: legacy "stage_a" was read as a set of one and preserved when stage_b was added!
        var aWaitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-legacy", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = backAtA.BookmarkToken, StepSeq = 4, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        aWaitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Should().OnlyContain(o => !o.Orchestrator,
                "legacy single-string property must be read as a set of one and preserved when another stage is marked");
    }

    [Test]
    public async Task ForEach_subflow_parts_and_parent_do_not_mix_temp_retry_stage_sets()
    {
        var childFlow = SampleSubFlows.File("sample-r14-each-child", """
        {
          "stages": [
            { "stage_id": "first", "title": "Child First", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var parentFlow = CatalogFlow("sample-r14-each-parent", """
        {
          "stages": [
            { "stage_id": "first", "title": "Parent First", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": { "goto": "list" } }
            },
            { "stage_id": "list", "title": "List", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "parts", "title": "Parts", "role": "architect", "kind": "work",
              "sub_flow": { "workflow_id": "sample-r14-each-child", "version": "1.0.0", "inputs": {} },
              "for_each": { "from_stage": "list", "max": 4, "mode": "parallel" },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "after_parts", "title": "After Parts", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var eachCaps = new List<string>
        {
            BrainCellCapabilities.TemporaryErrorRetry,
            BrainCellCapabilities.CallsAndFill,
            BrainCellCapabilities.ForEach,
            BrainCellCapabilities.ForEachFlows,
        };
        var treeFlows = SampleSubFlows.WithEngines(new[] { childFlow, parentFlow });
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), treeFlows.ToArray());

        var pStartRes = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r14-each", Caller = Caller, WorkflowId = "sample-r14-each-parent",
            Issue = new IssueContext { Title = "EachChildSets" }, ProtocolVersion = "v2",
            RunContext = Context("t-r14-each"), Capabilities = eachCaps,
        }, default));
        pStartRes.Ok.Should().BeTrue($"start sample-r14-each-parent failed: {pStartRes.StatusCode} {pStartRes.Error}");
        var pStart = pStartRes.Value!;

        // 1. Parent spends auto retry on stage "first", then fails ordinarily to "list".
        var pW1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pStart.BookmarkToken, StepSeq = 1, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var pW1 = pW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        pW1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();

        var pRetried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pW1Res.BookmarkToken, WaitId = pW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = eachCaps,
        }, default))).Value!;
        var pAtList = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pRetried.BookmarkToken, StepSeq = 2, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "step_failed", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;

        // 2. Parent "list" succeeds with Targets=2 -> spawns 2 parallel each_child runs, both with stage "first".
        var pSpawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pAtList.BookmarkToken, StepSeq = 3, StageId = "list",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect, Targets = 2 },
            Capabilities = eachCaps,
        }, default))).Value!;
        var children = pSpawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);
        var c0 = children[0];
        var c1 = children[1];

        // 3. Child 0 gets its own auto retry on "first" (parent's set must not leak into child 0).
        var c0W1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c0.ElsaInstanceId,
            BookmarkToken = c0.BookmarkToken, StepSeq = 1, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var c0W1 = c0W1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        c0W1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("parent's spent 'first' must not affect child 0");
        var c0Retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c0.ElsaInstanceId,
            BookmarkToken = c0W1Res.BookmarkToken, WaitId = c0W1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = eachCaps,
        }, default))).Value!;

        // 4. Child 1 ALSO gets its own auto retry on "first" (child 0's set must not mix with child 1).
        var c1W1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1.BookmarkToken, StepSeq = 1, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var c1W1 = c1W1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        c1W1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue("child 0's spent 'first' must not affect child 1");
        var c1Retried = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1W1Res.BookmarkToken, WaitId = c1W1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = eachCaps,
        }, default))).Value!;

        // 5. Child 0 hits account_limit again (person-only), person retries, Child 0 succeeds.
        var c0W2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c0.ElsaInstanceId,
            BookmarkToken = c0Retried.BookmarkToken, StepSeq = 2, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var c0W2 = c0W2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        c0W2.Options.Should().OnlyContain(o => !o.Orchestrator);
        var c0AfterPerson = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c0.ElsaInstanceId,
            BookmarkToken = c0W2Res.BookmarkToken, WaitId = c0W2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = eachCaps,
        }, default))).Value!;
        var c0Done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c0.ElsaInstanceId,
            BookmarkToken = c0AfterPerson.BookmarkToken, StepSeq = 3, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        c0Done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // 6. Child 1 hits account_limit again -> MUST STILL be person-only (child 0's person answer/success didn't clear child 1!).
        var c1W2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1Retried.BookmarkToken, StepSeq = 2, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var c1W2 = c1W2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        c1W2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "child 0's person answer and success on 'first' must not clear child 1's set");
        var c1AfterPerson = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1W2Res.BookmarkToken, WaitId = c1W2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = eachCaps,
        }, default))).Value!;
        var c1Done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = c1.ElsaInstanceId,
            BookmarkToken = c1AfterPerson.BookmarkToken, StepSeq = 3, StageId = "first",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        c1Done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // 7. Parent fans in both parts -> moves to after_parts; verify parent's set STILL has "first" (neither "list"
        // succeeding nor child 0/1 answering/succeeding on "first" cleared parent's "first"), while "after_parts" gets its own auto retry.
        var pAfterParts = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pSpawn.BookmarkToken, StepSeq = 4, StageId = "parts",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Items = new List<StepReceiptItem>
                {
                    new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Succeeded },
                    new() { Id = CatalogTargets.IdOf(1), Status = CatalogTargets.Succeeded },
                },
            },
            Children = new List<InternalChildResult>
            {
                new() { ElsaInstanceId = c0.ElsaInstanceId, Outcome = ChildOutcome.Completed },
                new() { ElsaInstanceId = c1.ElsaInstanceId, Outcome = ChildOutcome.Completed },
            },
            Capabilities = eachCaps,
        }, default))).Value!;
        pAfterParts.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("after_parts");

        var pAfterW1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pAfterParts.BookmarkToken, StepSeq = 5, StageId = "after_parts",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = eachCaps,
        }, default))).Value!;
        var pAfterW1 = pAfterW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        pAfterW1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
            "after_parts is a distinct stage and gets its own automatic retry");

        await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-each", Caller = Caller, ElsaInstanceId = pStart.ElsaInstanceId,
            BookmarkToken = pAfterW1Res.BookmarkToken, WaitId = pAfterW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = eachCaps,
        }, default));

        using (var scope = cell.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var parentInst = (await store.FindAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = pStart.ElsaInstanceId }))!;
            DesktopStepRetryState.ReadTempRetryAutoRoundStages(parentInst.WorkflowState.Properties)
                .Should().BeEquivalentTo(new[] { "first", "after_parts" },
                    "parent retains its own unresolved stages independently of child runs and succeeded 'list'");
        }
    }

    [Test]
    public async Task Coded_debug_root_cause_review_to_hypothesize_to_root_cause_review_keeps_review_spent()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r14-dbg", Caller = Caller, WorkflowId = DesktopDebugPolicy.WorkflowId,
            Issue = new IssueContext { Title = "DebugABA" }, ProtocolVersion = "v2",
            RunContext = Context("t-r14-dbg"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        uint seq = 0;

        async Task<InternalCellDirectiveResponse> Send(string stage, StepReceipt receipt)
        {
            var res = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r14-dbg", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = stage,
                Receipt = receipt, Capabilities = RetryCaps,
            }, default));
            res.Ok.Should().BeTrue($"stage '{stage}' failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }
        Task<InternalCellDirectiveResponse> SendJson(string stage, string receiptJson)
            => Send(stage, BrainCellWire.Deserialize<StepReceipt>(receiptJson)!);

        // Advance intake -> gather -> reproduce -> hypothesize -> experiment -> root_cause -> root_cause_review.
        cur = await SendJson(DesktopDebugPolicy.Intake, DesktopDebugPolicyTests.Intake(DesktopDebugPolicy.VerdictReady, DesktopDebugPolicy.EnvTargetRuntime));
        cur = await SendJson(DesktopDebugPolicy.Gather, DesktopDebugPolicyTests.Gathered(DesktopDebugPolicy.EvidenceEnough));
        cur = await SendJson(DesktopDebugPolicy.Reproduce, DesktopDebugPolicyTests.Repro(true));
        cur = await SendJson(DesktopDebugPolicy.Hypothesize, DesktopDebugPolicyTests.Hypotheses("h1", "h2"));
        cur = await SendJson(DesktopDebugPolicy.Experiment, DesktopDebugPolicyTests.Results(("h1", DesktopDebugPolicy.RuledOutResult), ("h2", DesktopDebugPolicy.Confirmed)));
        cur = await SendJson(DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicyTests.RootCauseDoc());
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.RootCauseReview);

        // 1. Reading stage A (root_cause_review) hits account_limit -> auto retry spends root_cause_review.
        var rcrW1Res = await Send(DesktopDebugPolicy.RootCauseReview, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var rcrW1 = rcrW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        rcrW1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-dbg", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = rcrW1Res.BookmarkToken, WaitId = rcrW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. root_cause_review rejects (NeedsRevision, not Succeeded) -> routes back to reading stage B (hypothesize).
        cur = await SendJson(DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicyTests.Approved(false));
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.Hypothesize);

        // 3. Reading stage B (hypothesize) hits account_limit -> auto retry (must NOT overwrite root_cause_review).
        var hypW1Res = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var hypW1 = hypW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        hypW1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r14-dbg", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = hypW1Res.BookmarkToken, WaitId = hypW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 4. hypothesize, experiment, root_cause all succeed -> back to root_cause_review (which itself NEVER succeeded).
        cur = await SendJson(DesktopDebugPolicy.Hypothesize, DesktopDebugPolicyTests.Hypotheses("h3"));
        cur = await SendJson(DesktopDebugPolicy.Experiment, DesktopDebugPolicyTests.Results(("h3", DesktopDebugPolicy.Confirmed)));
        cur = await SendJson(DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicyTests.RootCauseDoc());
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.RootCauseReview);

        // 5. root_cause_review hits account_limit again -> MUST still be person-only!
        var rcrW2Res = await Send(DesktopDebugPolicy.RootCauseReview, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        rcrW2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Should().OnlyContain(o => !o.Orchestrator,
                "neither hypothesize spending its auto retry nor other stages succeeding may clear unresolved root_cause_review");
    }

    // ── Round-15: Remove stage from auto-retry set ONLY after policy accepts the succeeded result ─

    [Test]
    public async Task Catalog_rejected_succeeded_receipt_role_mismatch_does_not_restore_auto_retry_while_accepted_success_does()
    {
        // Case A: max_retries=1 -> role_mismatch retries same stage; must NOT clear stage from unresolved set.
        var retryFlow = CatalogFlow("sample-r15-role-retry", """
        {
          "loops": { "recheck": { "max": 2 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 1,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": { "goto": "stage_a", "loop": "recheck", "else": "complete" }, "failed": "escalate" }
            }
          ]
        }
        """);

        // Case B: max_retries=0 with failed -> goto stage_b -> blocked -> goto stage_a:
        // even though role_mismatch moves to stage_b, the policy REJECTED stage_a, so stage_a must NOT be cleared!
        var routeFlow = CatalogFlow("sample-r15-role-goto", """
        {
          "loops": { "recheck": { "max": 2 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "failed": { "goto": "stage_b" } }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "complete", "blocked": { "goto": "stage_a", "loop": "recheck" }, "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), retryFlow, routeFlow);

        // --- Case A ---
        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, WorkflowId = "sample-r15-role-retry",
            Issue = new IssueContext { Title = "RoleMismatchRetry" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-ca"), Capabilities = RetryCaps,
        }, default))).Value!;
        var idA = cur.ElsaInstanceId;
        uint seqA = 0;

        // 1. stage_a spends its automatic account_limit retry.
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. stage_a reports succeeded WITHOUT executed_role -> policy rejects as role_mismatch and retries stage_a.
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        // 3. Next account_limit MUST be person-only (rejected succeeded receipt must NOT restore allowance).
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded receipt rejected by the policy as role_mismatch must not give back the automatic retry allowance");

        // 4. Now person retries, auto spends again, and a TRULY accepted succeeded receipt (with ExecutedRole) DOES give it back!
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        var w3Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w3 = w3Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = w3Res.BookmarkToken, WaitId = w3.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // Truly accepted success on stage_a -> moves to stage_b -> stage_b succeeds -> loops back to stage_a.
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        var w4Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-a", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seqA, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        w4Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
                "a truly accepted succeeded receipt on stage_a must restore stage_a's automatic retry");

        // --- Case B: role_mismatch with max_retries=0 routing via failed -> stage_b -> stage_a ---
        var curB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, WorkflowId = "sample-r15-role-goto",
            Issue = new IssueContext { Title = "RoleMismatchGoto" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-cb"), Capabilities = RetryCaps,
        }, default))).Value!;
        var idB = curB.ElsaInstanceId;
        var bw1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 1, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bw1 = bw1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        curB = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = bw1Res.BookmarkToken, WaitId = bw1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;
        // Succeeded without executed_role -> role_mismatch -> routes.failed -> stage_b (NOT an accepted success!).
        curB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 2, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null },
            Capabilities = RetryCaps,
        }, default))).Value!;
        curB.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");
        curB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 3, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        curB.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");
        var bw2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cat-b", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 4, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        bw2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Should().OnlyContain(o => !o.Orchestrator,
                "even when role_mismatch routes via failed to another stage, stage_a was rejected and must stay spent");
    }

    [Test]
    public async Task Debug_rejected_succeeded_receipt_missing_evidence_does_not_restore_auto_retry_while_accepted_success_does()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-dbg", Caller = Caller, WorkflowId = DesktopDebugPolicy.WorkflowId,
            Issue = new IssueContext { Title = "DebugMissingEvidence" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-dbg"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        uint seq = 0;

        async Task<InternalCellDirectiveResponse> Send(string stage, StepReceipt receipt)
        {
            var res = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r15-dbg", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = stage,
                Receipt = receipt, Capabilities = RetryCaps,
            }, default));
            res.Ok.Should().BeTrue($"stage '{stage}' failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }
        Task<InternalCellDirectiveResponse> SendJson(string stage, string receiptJson)
            => Send(stage, BrainCellWire.Deserialize<StepReceipt>(receiptJson)!);

        // Advance intake -> gather -> reproduce -> hypothesize.
        cur = await SendJson(DesktopDebugPolicy.Intake, DesktopDebugPolicyTests.Intake(DesktopDebugPolicy.VerdictReady, DesktopDebugPolicy.EnvTargetRuntime));
        cur = await SendJson(DesktopDebugPolicy.Gather, DesktopDebugPolicyTests.Gathered(DesktopDebugPolicy.EvidenceEnough));
        cur = await SendJson(DesktopDebugPolicy.Reproduce, DesktopDebugPolicyTests.Repro(true));
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.Hypothesize);

        // 1. Reading stage hypothesize spends its automatic account_limit retry.
        var w1Res = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-dbg", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. hypothesize reports succeeded WITHOUT debug evidence -> MissingEvidence rejects and retries hypothesize.
        cur = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.Hypothesize);

        // 3. Next account_limit MUST be person-only (missing-evidence rejection must not clear hypothesize!).
        var w2Res = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded receipt rejected by DesktopDebugPolicy MissingEvidence must not restore the automatic retry");

        // 4. Person retries, auto spends again, then a TRULY accepted hypothesize moves on -> experiment -> root_cause
        //    -> root_cause_review rejects -> loops back to hypothesize -> automatic retry IS available again!
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-dbg", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        var w3Res = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w3 = w3Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-dbg", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w3Res.BookmarkToken, WaitId = w3.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        cur = await SendJson(DesktopDebugPolicy.Hypothesize, DesktopDebugPolicyTests.Hypotheses("h1"));
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.Experiment);
        cur = await SendJson(DesktopDebugPolicy.Experiment, DesktopDebugPolicyTests.Results(("h1", DesktopDebugPolicy.Confirmed)));
        cur = await SendJson(DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicyTests.RootCauseDoc());
        cur = await SendJson(DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicyTests.Approved(false));
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopDebugPolicy.Hypothesize);

        var w4Res = await Send(DesktopDebugPolicy.Hypothesize, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        w4Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
                "a truly accepted hypothesize receipt must remove hypothesize so a later round gets its automatic retry back");
    }

    [Test]
    public async Task Kill_between_accepting_succeeded_receipt_and_saving_state_preserves_counts_and_stage_set()
    {
        var flow = CatalogFlow("sample-r15-kill-succ", """
        {
          "loops": { "recheck": { "max": 2 } },
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 2,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": { "goto": "stage_a", "loop": "recheck", "else": "complete" }, "failed": "escalate" }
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

        // Case A: rejected succeeded receipt (missing executed_role) claimed and killed before state save ->
        // after recovery, retry counts once (Attempts=1 of max_retries=2) and stage_a stays spent.
        var curA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-ka", Caller = Caller, WorkflowId = "sample-r15-kill-succ",
            Issue = new IssueContext { Title = "KillRejectedSucc" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-ka"), Capabilities = RetryCaps,
        }, default))).Value!;
        var idA = curA.ElsaInstanceId;
        var aW1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = curA.BookmarkToken, StepSeq = 1, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aW1 = aW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        curA = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = aW1Res.BookmarkToken, WaitId = aW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        var badSuccReq = new InternalCellNextStepRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = curA.BookmarkToken, StepSeq = 2, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null },
            Capabilities = RetryCaps,
        };
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill before save");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(badSuccReq, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(idA).Should().BeTrue();

        var recA = await Bridge(cell, b => b.NextStepAsync(badSuccReq, default));
        recA.Ok.Should().BeTrue($"recovery replay failed: {recA.StatusCode} {recA.Error}");
        recA.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        // stage_a MUST still be spent on account_limit after recovery of the rejected succeeded receipt.
        var aW2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = recA.Value.BookmarkToken, StepSeq = 3, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var aW2 = aW2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        aW2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "recovered rejected succeeded receipt must not clear stage_a");

        // Person retries account_limit, then verify Attempts["stage_a"] == 1 (1 more bad receipt retries -> 2 <= max_retries=2, next escalates -> 3 > 2).
        var afterPersonA = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = aW2Res.BookmarkToken, WaitId = aW2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        var att2 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = afterPersonA.BookmarkToken, StepSeq = 4, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null },
            Capabilities = RetryCaps,
        }, default))).Value!;
        att2.Decision.Should().BeOfType<InternalCellDecision.Execute>("recovered rejection must have counted once (Attempts=1), so attempt 2 fits max_retries=2");
        var att3 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-ka", Caller = Caller, ElsaInstanceId = idA,
            BookmarkToken = att2.BookmarkToken, StepSeq = 5, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null },
            Capabilities = RetryCaps,
        }, default))).Value!;
        att3.Decision.Should().BeOfType<InternalCellDecision.Escalate>("recovered rejection must have counted once (not zero), so attempt 3 exceeds max_retries=2");

        // Case B: truly accepted succeeded receipt claimed and killed before state save ->
        // after recovery, transition runs once (stage.changed=1, duplicate gets 409 stale_bookmark), and stage_a gets its auto retry back!
        var curB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-kb", Caller = Caller, WorkflowId = "sample-r15-kill-succ",
            Issue = new IssueContext { Title = "KillAcceptedSucc" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-kb"), Capabilities = RetryCaps,
        }, default))).Value!;
        var idB = curB.ElsaInstanceId;
        var bW1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 1, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var bW1 = bW1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        curB = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = bW1Res.BookmarkToken, WaitId = bW1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        var goodSuccReq = new InternalCellNextStepRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = curB.BookmarkToken, StepSeq = 2, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        };
        using (var scope = cell.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("simulated kill before save");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(goodSuccReq, default))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(idB).Should().BeTrue();

        var recB = await Bridge(cell, b => b.NextStepAsync(goodSuccReq, default));
        recB.Ok.Should().BeTrue($"recovery replay failed: {recB.StatusCode} {recB.Error}");
        recB.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_b");

        var dupB = await Bridge(cell, b => b.NextStepAsync(goodSuccReq, default));
        (dupB.Ok, dupB.StatusCode, dupB.Error).Should().Be((false, 409, "stale_bookmark"));

        var eventsB = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB, Capabilities = RetryCaps,
        }, default))).Value!.Events;
        eventsB.Count(e => e.Kind == DesktopRunEventKinds.StageChanged && e.FromStage == "stage_a" && e.ToStage == "stage_b").Should().Be(1,
            "kill before save must advance stage_a -> stage_b exactly once");

        // stage_b succeeds -> loops back to stage_a -> stage_a MUST have its automatic retry restored!
        var backAtA = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = recB.Value.BookmarkToken, StepSeq = 3, StageId = "stage_b",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        backAtA.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("stage_a");

        var bW2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-kb", Caller = Caller, ElsaInstanceId = idB,
            BookmarkToken = backAtA.BookmarkToken, StepSeq = 4, StageId = "stage_a",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
            Capabilities = RetryCaps,
        }, default))).Value!;
        bW2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
                "recovered truly accepted success on stage_a must restore stage_a's automatic retry");
    }

    [Test]
    public async Task Coding_rejected_succeeded_receipt_missing_evidence_does_not_restore_auto_retry()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-cod", Caller = Caller, WorkflowId = DesktopCodingPolicy.WorkflowId,
            Issue = new IssueContext { Title = "CodingRejectedSuccess" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-cod"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopCodingPolicy.Design);
        uint seq = 0;

        // 1. Reading stage design spends its automatic account_limit retry.
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cod", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopCodingPolicy.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cod", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. design reports succeeded WITHOUT required coding.checks evidence -> EvidenceGaps rejects and stays on design.
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cod", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopCodingPolicy.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopCodingPolicy.Design);

        // 3. Next account_limit MUST be person-only.
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-cod", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopCodingPolicy.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded receipt rejected by DesktopCodingPolicy EvidenceGaps must not restore the automatic retry");
    }

    [Test]
    public async Task Cycle_rejected_succeeded_receipt_unmet_acceptance_does_not_restore_auto_retry()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cycleCaps = new List<string>(RetryCaps) { BrainCellCapabilities.Acceptance };
        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-cyc", Caller = Caller, WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "CycleRejectedSuccess" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-cyc"), Capabilities = cycleCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        uint seq = 0;

        async Task<InternalCellDirectiveResponse> Send(string stage, StepReceipt receipt)
        {
            var res = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r15-cyc", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = stage,
                Receipt = receipt, Capabilities = cycleCaps,
            }, default));
            res.Ok.Should().BeTrue($"cycle stage '{stage}' failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }

        async Task<InternalCellDirectiveResponse> CompleteCodingChildAndFanIn(InternalCellDirectiveResponse spawnRes)
        {
            var spawn = spawnRes.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
            var child = spawn.Children.Single();
            var childId = child.ElsaInstanceId;
            var childToken = child.BookmarkToken;
            uint cseq = 0;

            CodingReceipt ChecksFor(string st) => new()
            {
                Checks = DesktopCodingPolicy.RequiredChecks(st)
                    .Select(id => new CodingCheck { Id = id, Status = "done", Evidence = "verified in local test run" }).ToList(),
            };
            const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var doc = new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = sha, ByteLen = 64 };
            var planDoc = new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = sha, ByteLen = 64 };

            async Task<InternalCellDirectiveResponse> StepChild(string st, StepReceipt r)
            {
                var res = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"child-{childId}", Caller = Caller, ElsaInstanceId = childId,
                    BookmarkToken = childToken, StepSeq = ++cseq, StageId = st,
                    Receipt = r, Capabilities = cycleCaps,
                }, default));
                res.Ok.Should().BeTrue($"coding child stage '{st}' failed: {res.StatusCode} {res.Error}");
                childToken = res.Value!.BookmarkToken;
                return res.Value;
            }

            await StepChild(DesktopCodingPolicy.Design, new StepReceipt { Status = ReceiptStatus.Succeeded, Documents = new() { planDoc }, Coding = ChecksFor(DesktopCodingPolicy.Design) });
            var redCoding = ChecksFor(DesktopCodingPolicy.Red);
            await StepChild(DesktopCodingPolicy.Red, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Documents = new() { doc },
                Coding = new CodingReceipt { Checks = redCoding.Checks, TestsWritten = 1, TestsFailed = 1, FailReason = "assertion", RedTestsSha256 = sha },
            });
            var greenCoding = ChecksFor(DesktopCodingPolicy.Green);
            await StepChild(DesktopCodingPolicy.Green, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, TestsPassed = true,
                Coding = new CodingReceipt { Checks = greenCoding.Checks, RedTestsSha256 = sha },
            });
            var refCoding = ChecksFor(DesktopCodingPolicy.Refactor);
            await StepChild(DesktopCodingPolicy.Refactor, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, TestsPassed = true,
                Coding = new CodingReceipt { Checks = refCoding.Checks, RedTestsSha256 = sha },
            });
            await StepChild(DesktopCodingPolicy.Verify, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true, Coding = ChecksFor(DesktopCodingPolicy.Verify),
            });
            var done = await StepChild(DesktopCodingPolicy.SelfReview, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = true, ReviewApproved = true, Coding = ChecksFor(DesktopCodingPolicy.SelfReview),
            });
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

            var fanIn = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r15-cyc", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = spawnRes.BookmarkToken, StepSeq = ++seq, StageId = DesktopCyclePolicy.Implement,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
                Children = new() { new InternalChildResult { ElsaInstanceId = childId, Outcome = ChildOutcome.Completed } },
                Capabilities = cycleCaps,
            }, default));
            fanIn.Ok.Should().BeTrue($"fan-in failed: {fanIn.StatusCode} {fanIn.Error}");
            return fanIn.Value!;
        }

        // Advance plan -> implement (coding child) -> verify -> sync -> review -> accept.
        cur = await Send(DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur = await CompleteCodingChildAndFanIn(cur);
        cur = await Send(DesktopCyclePolicy.Verify, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true });
        cur = await Send(DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
        cur = await Send(DesktopCyclePolicy.Review, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopCyclePolicy.Accept);

        // 1. Reading stage accept spends its automatic account_limit retry.
        var w1Res = await Send(DesktopCyclePolicy.Accept, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-cyc", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = cycleCaps,
        }, default))).Value!;

        // 2. accept reports succeeded WITH unmet criteria -> policy turns it into OutcomeNeedsRevision -> implement (IsRevision = true).
        cur = await Send(DesktopCyclePolicy.Accept, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Acceptance = new AcceptanceCounts { Criteria = 2, Met = 1, Unmet = 1, Untested = 0 },
        });
        cur = await CompleteCodingChildAndFanIn(cur);
        cur = await Send(DesktopCyclePolicy.Verify, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true });
        cur = await Send(DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
        cur = await Send(DesktopCyclePolicy.Review, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopCyclePolicy.Accept);

        var w2Res = await Send(DesktopCyclePolicy.Accept, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded accept receipt with unmet criteria must not restore accept's automatic retry");
    }

    [Test]
    public async Task Requirements_rejected_succeeded_receipt_missing_verdict_does_not_restore_auto_retry()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-req", Caller = Caller, WorkflowId = DesktopRequirementsPolicy.WorkflowId,
            Issue = new IssueContext { Title = "RequirementsRejectedSuccess" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-req"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopRequirementsPolicy.Assess);
        uint seq = 0;

        // 1. Reading stage assess spends its automatic account_limit retry.
        var w1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-req", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-req", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. assess reports succeeded WITHOUT verdict -> verdict_missing retries assess.
        cur = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-req", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = RetryCaps,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopRequirementsPolicy.Assess);

        // 3. Next account_limit MUST be person-only.
        var w2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-r15-req", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = DesktopRequirementsPolicy.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" },
            Capabilities = RetryCaps,
        }, default))).Value!;
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded assess receipt rejected as verdict_missing must not restore assess's automatic retry");
    }

    [Test]
    public async Task Triage_rejected_succeeded_receipt_missing_clarity_does_not_restore_auto_retry_while_accepted_draft_does()
    {
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler());

        var cur = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-r15-tri", Caller = Caller, WorkflowId = DesktopTriagePolicy.WorkflowId,
            Issue = new IssueContext { Title = "TriageRejectedSuccess" }, ProtocolVersion = "v2",
            RunContext = Context("t-r15-tri"), Capabilities = RetryCaps,
        }, default))).Value!;
        var instanceId = cur.ElsaInstanceId;
        uint seq = 0;

        async Task<InternalCellDirectiveResponse> Send(string stage, StepReceipt receipt)
        {
            var res = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-r15-tri", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = stage,
                Receipt = receipt, Capabilities = RetryCaps,
            }, default));
            res.Ok.Should().BeTrue($"triage stage '{stage}' failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }

        // Advance triage.mark -> context.gather -> ambiguity.score.
        cur = await Send(DesktopTriagePolicy.Mark, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur = await Send(DesktopTriagePolicy.Context, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Score);

        // 1. Reading stage ambiguity.score spends its automatic account_limit retry.
        var w1Res = await Send(DesktopTriagePolicy.Score, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w1 = w1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-tri", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w1Res.BookmarkToken, WaitId = w1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // 2. ambiguity.score reports succeeded WITHOUT triage.clarity -> rejected, stays on ambiguity.score.
        cur = await Send(DesktopTriagePolicy.Score, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Score);

        // 3. Next account_limit MUST be person-only.
        var w2Res = await Send(DesktopTriagePolicy.Score, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var w2 = w2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        w2.Options.Should().OnlyContain(o => !o.Orchestrator,
            "a succeeded score receipt rejected for missing clarity must not restore its automatic retry");

        // 4. Person retries, advance cleanly to decision.draft, spend draft's auto retry, accept draft,
        //    have panel reject back to draft -> draft HAS its automatic retry restored!
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-tri", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = w2Res.BookmarkToken, WaitId = w2.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.User, Capabilities = RetryCaps,
        }, default))).Value!;
        cur = await Send(DesktopTriagePolicy.Score, new StepReceipt { Status = ReceiptStatus.Succeeded, Triage = new TriageReceipt { Clarity = "clear" } });
        cur = await Send(DesktopTriagePolicy.Criteria, new StepReceipt { Status = ReceiptStatus.Succeeded });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Draft);

        var dw1Res = await Send(DesktopTriagePolicy.Draft, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        var dw1 = dw1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        dw1.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue();
        cur = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-r15-tri", Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = dw1Res.BookmarkToken, WaitId = dw1.WaitId,
            Choice = "retry", AnsweredBy = AnsweredBy.Auto, Capabilities = RetryCaps,
        }, default))).Value!;

        // Accepted decision.draft moves to the review panel; all seats reject -> back to decision.draft.
        cur = await Send(DesktopTriagePolicy.Draft, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Triage = new TriageReceipt { Kind = "backend-bug", Priority = "p2", Automation = "auto" },
        });
        while (cur.Decision is InternalCellDecision.Execute exec && exec.Step.StageId.StartsWith("decision.review.", StringComparison.Ordinal))
            cur = await Send(exec.Step.StageId, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = false });
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopTriagePolicy.Draft);

        var dw2Res = await Send(DesktopTriagePolicy.Draft, new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit" });
        dw2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Single(o => o.Id == "retry").Orchestrator.Should().BeTrue(
                "a truly accepted decision.draft receipt must restore draft's automatic retry on the next round");
    }
}
