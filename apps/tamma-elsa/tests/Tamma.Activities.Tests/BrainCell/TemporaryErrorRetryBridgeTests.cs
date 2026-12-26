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
                "failed": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } }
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
            }, default))).Value!;

            var retryWait = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
            retryWait.StageId.Should().Be("scan");
            retryWait.ReasonCode.Should().Be("rate_limit");
            retryWait.Attempt.Should().Be(1);
            retryWait.MaxAttempts.Should().Be(2);
            retryWait.RetryAtMs.Should().BeGreaterThan(0);
            waitBookmark = paused.BookmarkToken;
            retryAtMs = retryWait.RetryAtMs;

            // Visible on /active and /open.
            var active = (await Bridge(cell1, b => b.ActiveAsync(new InternalCellActiveRequest
            {
                Caller = Caller, DeviceId = "dev-1", ThreadId = "thread-retry",
            }, default))).Value!;
            active.Runs.Should().ContainSingle().Which.WaitingFor.Should().Be("retry_wait");
            active.Runs[0].StageLabel.Should().Be("Waiting to retry");
            active.Runs[0].Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

            var open = (await Bridge(cell1, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller }, default))).Value!;
            open.Runs.Should().ContainSingle();
            open.Runs[0].WaitingFor.Should().Be("retry_wait");
            open.Runs[0].WaitsForPerson.Should().BeFalse();
            open.Runs[0].ReasonCode.Should().Be("rate_limit");

            // Continue while waiting returns the same WaitRetry without restarting the timer.
            var cont = (await Bridge(cell1, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
            }, default))).Value!;
            cont.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.RetryAtMs.Should().Be(retryAtMs);

            // Duplicate / stale next-step while waiting is refused (no double work).
            var dup = await Bridge(cell1, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
                BookmarkToken = waitBookmark, StepSeq = 1, StageId = "scan",
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", ExecutedRole = BrainRole.Architect },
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
                RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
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
        }, default))).Value!;
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var events = (await Bridge(cell2, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-restart-retry", Caller = Caller, ElsaInstanceId = instanceId,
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
            RunId = "run-acct", Caller = Caller, WorkflowId = "sample-acct-limit",
            Issue = new IssueContext { Title = "Acct" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var escalated = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-acct", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "account_limit", ExecutedRole = BrainRole.Architect },
        }, default))).Value!;

        escalated.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
    }

    // ── Goal C & D: Risky action check + lasting error routing ──────────

    [Test]
    public async Task Risky_action_without_effect_check_is_not_repeated_and_requires_person()
    {
        var flow = CatalogFlow("sample-risky-commit", """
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

        // 1. Unverified network error on push -> NOT retried, goes straight to person with risky_action_unverified!
        var start1 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-push-unverified", Caller = Caller, WorkflowId = "sample-risky-commit",
            Issue = new IssueContext { Title = "Push" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var unverified = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-unverified", Caller = Caller, ElsaInstanceId = start1.ElsaInstanceId,
            BookmarkToken = start1.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network" },
        }, default))).Value!;
        var wait = unverified.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait.Options.Should().NotContain(o => o.Orchestrator);

        // 2. Verified not_applied on push -> safe to schedule backoff retry!
        var start2 = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-push-verified", Caller = Caller, WorkflowId = "sample-risky-commit",
            Issue = new IssueContext { Title = "Push 2" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryCaps,
        }, default))).Value!;

        var verified = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-push-verified", Caller = Caller, ElsaInstanceId = start2.ElsaInstanceId,
            BookmarkToken = start2.BookmarkToken, StepSeq = 1, StageId = "push_it",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "network", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
        }, default))).Value!;
        verified.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.ReasonCode.Should().Be("network");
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
        }, default))).Value!;

        var wait = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.ToolMissing);
    }

    // ── Flow data validation & engine version ───────────────────────────

    [Test]
    public void Flow_spec_retry_backoff_seconds_is_validated_and_requires_engine_26()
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
        CatalogFlowPolicy.RequiredEngine(valid).Should().Be(26);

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
        }, default))).Value!;
        paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Which.Retry.Attempt.Should().Be(1);

        // Wait for the 1s durable timer to fire and re-emit the step.
        InternalCellDirectiveResponse? ready = null;
        for (var i = 0; i < 60; i++)
        {
            var cont = (await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
            {
                RunId = "run-exhaust", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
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
        }, default))).Value!;

        var wait = exhausted.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }

    [Test]
    public async Task Coded_flow_with_temporary_error_retry_pauses_and_propagates_lasting_error_reason()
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
        }, default))).Value!;

        var retryWait = paused.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
        retryWait.ReasonCode.Should().Be("timeout");
        retryWait.Attempt.Should().Be(1);
        retryWait.MaxAttempts.Should().Be(5);

        // 2. Retry-After exceeding default total window (580s) stops at once and asks via AwaitHuman carrying the reason.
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
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "rate_limit", RetryAfterMs = 900_000 },
        }, default))).Value!;

        var wait = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
    }
}
