using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// End-to-end bridge and HTTP endpoint tests for Part 2 (<c>check_before_repeat</c>, PR #917, Engine 28):
/// pre-step fixed targets, <c>expected_head_sha</c> proof matching, <c>after_calls</c> relative call index mapping,
/// unstripped evidence preservation, normal success checks after both proved <c>already_applied</c> and person
/// <c>confirm_done</c>, single automatic Orchestrator <c>check_again</c> round tracking, contradictory vs unclear
/// answers, independent capability gating (<c>check_before_repeat</c> vs <c>temporary_error_retry</c>), HTTP header
/// capability merge preserving <c>effect_check_result</c>, 422 before state change, read-only downgrade, and child
/// eligibility propagation.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class CheckBeforeRepeatBridgeTests
{
    private const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-cbr", SeatId = "seat-cbr", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread = "thread-cbr") => new()
    {
        DeviceId = "dev-cbr", ThreadId = thread, Origin = RunOrigin.Chat,
    };

    private static List<string> CheckOnlyCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.CheckBeforeRepeat,
    };

    private static List<string> RetryOnlyCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
    };

    private static List<string> BothCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
        BrainCellCapabilities.TemporaryErrorRetry,
        BrainCellCapabilities.CheckBeforeRepeat,
    };

    private static List<string> BaseCaps => new()
    {
        BrainCellCapabilities.CallsAndFill,
    };

    private static BrainFlowFile CatalogFlow(string id, string specJson)
        => SampleSubFlows.File(id, specJson, contract: null);

    private static async Task<ServiceProvider> StartCellAsync(
        OverdueWaitRestartTests.Stores disk,
        Action<IServiceCollection> scheduler,
        params BrainFlowFile[] extraFlows)
    {
        IServiceCollection services = new ServiceCollection();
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
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-cbr",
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

    private static async Task<T> Bridge<T>(IServiceProvider cell, Func<IBrainCellBridgeService, Task<T>> call)
    {
        using var scope = cell.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    // ── Point 1, 2 & 5: Pre-step targets, expected_head_sha, proved already_applied ──

    [Test]
    public async Task Pure_push_step_emits_check_effect_and_completes_only_when_proof_matches_fixed_target()
    {
        var flow = CatalogFlow("sample-cbr-push", """
        {
          "stages": [
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-push", Caller = Caller, WorkflowId = "sample-cbr-push",
            Issue = new IssueContext { Title = "Push branch" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        start.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // 1. Ambiguous timeout failure on push -> cell emits check_effect with pre-saved action.
        var check = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-push", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Timeout },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        var ce = check.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject;
        ce.Check.StageId.Should().Be("push");
        ce.Check.ReasonCode.Should().Be(StepErrorClassifier.Timeout);
        ce.Check.Actions.Should().ContainSingle();
        ce.Check.Actions[0].ActionKey.Should().Be("push");
        ce.Check.Actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
        ce.Check.Actions[0].CallIndex.Should().Be(0);

        // Sending a normal receipt to a check_effect bookmark is rejected (400 invalid_receipt).
        var wrongPayload = await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-push", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check.BookmarkToken, StepSeq = 2, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Capabilities = CheckOnlyCaps,
        }, default));
        wrongPayload.Ok.Should().BeFalse();
        wrongPayload.StatusCode.Should().Be(400);
        wrongPayload.Error.Should().Be("invalid_receipt");

        // 2. Desktop proves already_applied with valid push proof -> normal checks pass -> flow completes!
        var done = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-push", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check.BookmarkToken, StepSeq = 2, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new()
                    {
                        ActionId = ce.Check.Actions[0].ActionId,
                        EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                        Proof = new EffectCheckProof
                        {
                            Repository = "Tam-ma/tamma",
                            RemoteRef = "refs/heads/feat/x",
                            HeadSha = ShaA,
                        },
                    },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Verify step.effect_check_requested event with check_kind == "push".
        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-cbr-push", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        events.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.EffectCheckRequested && e.CheckKind == RiskyActionRetryGuard.CheckPush);
    }

    // ── Point 3, 4 & 5: after_calls relative index, unstripped evidence, normal checks on already_applied & confirm_done ──

    [Test]
    public async Task After_calls_relative_index_detects_done_and_confirm_done_still_runs_normal_success_checks()
    {
        // Work stage with provider_turn (idx 0) + after: [verify_gate (idx 1, call-0), git_action push (idx 2, call-1)].
        // Because provider_turn and verify_gate exist, proved already_applied must NOT invent success: it opens
        // action_already_applied (person-only confirm_done/abort). And when the person clicks confirm_done while
        // tests_passed was false on the raw receipt, normal success checks STILL run (never silently completing!).
        var flow = CatalogFlow("sample-cbr-after-checks", """
        {
          "stages": [
            { "stage_id": "ship", "title": "Ship", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"],
              "after": [
                { "type": "verify_gate", "checks": ["tests"] },
                { "type": "git_action", "key": "push" }
              ],
              "max_retries": 0,
              "routes": { "pass": "complete", "revise": "escalate", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var startRes = await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-after", Caller = Caller, WorkflowId = "sample-cbr-after-checks",
            Issue = new IssueContext { Title = "Ship" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default));
        startRes.Ok.Should().BeTrue($"start failed: {startRes.StatusCode} {startRes.Error} {startRes.Reason}");
        var start = startRes.Value!;

        // Original receipt already reported call-1 (the push!) as done, while tests_passed is FALSE!
        var waitRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-after", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "ship",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Failed,
                ExecutedRole = BrainRole.Developer,
                TestsPassed = false,
                ReasonCode = StepErrorClassifier.Timeout,
                Calls = new List<StepReceiptCall>
                {
                    new() { Id = "call-0", Status = "done" },
                    new() { Id = "call-1", Status = "done" },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        // Must immediately recognize call-1 (receipt_call_index = 1) was already done and ask the person (never repeat!).
        var wait = waitRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(StepErrorClassifier.ActionAlreadyApplied);
        wait.Options.Select(o => o.Id).Should().Equal("confirm_done", "abort");
        wait.Options.Should().OnlyContain(o => o.Orchestrator == false, "action_already_applied is strictly person-only");

        // Auto confirm_done MUST be rejected with 400 approval_requires_user.
        var autoConfirm = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-after", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = waitRes.BookmarkToken, WaitId = wait.WaitId,
            Choice = "confirm_done", AnsweredBy = AnsweredBy.Auto, Capabilities = CheckOnlyCaps,
        }, default));
        autoConfirm.Ok.Should().BeFalse();
        autoConfirm.StatusCode.Should().Be(400);
        autoConfirm.Error.Should().Be("approval_requires_user");

        // Person clicks confirm_done -> records step.effect_confirmed, preserves raw tests_passed: false,
        // so normal success checks STILL fail (escalates instead of falsely completing!).
        var afterConfirm = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-after", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = waitRes.BookmarkToken, WaitId = wait.WaitId,
            Choice = "confirm_done", AnsweredBy = AnsweredBy.User, Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        afterConfirm.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "confirm_done must not skip normal success checks when tests_passed was false");

        var events = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-cbr-after", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        events.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.EffectConfirmed && e.AnsweredBy == AnsweredBy.User);
    }

    // ── Point 6 & 7: Single auto Orchestrator round across check_again + contradictory straight to person ──

    [Test]
    public async Task Single_auto_check_again_round_is_consumed_and_contradictory_goes_straight_to_person()
    {
        var flow = CatalogFlow("sample-cbr-rounds", """
        {
          "stages": [
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // Case A: Unclear (unknown) -> 1 automatic check_again allowed -> second unknown becomes person-only!
        var startA = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, WorkflowId = "sample-cbr-rounds",
            Issue = new IssueContext { Title = "Rounds A" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        var check1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = startA.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Network },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var actionId = check1.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check.Actions[0].ActionId;

        var wait1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = check1.BookmarkToken, StepSeq = 2, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new() { ActionId = actionId, EffectStatus = RiskyActionRetryGuard.EffectUnknown },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var wait1 = wait1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait1.Options.Single(o => o.Id == "check_again").Orchestrator.Should().BeTrue("first unclear check allows 1 auto check_again");
        wait1.Options.Single(o => o.Id == "confirm_done").Orchestrator.Should().BeFalse();
        wait1.Options.Single(o => o.Id == "abort").Orchestrator.Should().BeFalse();

        // Orchestrator spends its 1 auto check_again round -> emits second check_effect.
        var check2 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = wait1Res.BookmarkToken, WaitId = wait1.WaitId,
            Choice = "check_again", AnsweredBy = AnsweredBy.Auto, Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        check2.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        // Desktop still cannot verify -> wait2 MUST be person-only!
        var wait2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = check2.BookmarkToken, StepSeq = 3, StageId = "push",
            EffectCheckResult = new EffectCheckResult { Status = RiskyActionRetryGuard.StatusFailed },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var wait2 = wait2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait2.Options.Should().OnlyContain(o => o.Orchestrator == false, "the single auto check_again round was already consumed");

        // Second automatic check_again MUST be refused (400 approval_requires_user).
        var secondAuto = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "check_again", AnsweredBy = AnsweredBy.Auto, Capabilities = CheckOnlyCaps,
        }, default));
        secondAuto.Ok.Should().BeFalse();
        secondAuto.StatusCode.Should().Be(400);
        secondAuto.Error.Should().Be("approval_requires_user");

        // Person abort ends cleanly without retrying or asking a second question.
        var aborted = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-round-a", Caller = Caller, ElsaInstanceId = startA.ElsaInstanceId,
            BookmarkToken = wait2Res.BookmarkToken, WaitId = wait2.WaitId,
            Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        aborted.Decision.Should().BeOfType<InternalCellDecision.Escalate>();

        // Case B: Contradictory check answer (already_applied with invalid/missing proof) -> straight to person-only!
        var startB = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-round-b", Caller = Caller, WorkflowId = "sample-cbr-rounds",
            Issue = new IssueContext { Title = "Rounds B" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var checkB = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-round-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = startB.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Network },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var actionIdB = checkB.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check.Actions[0].ActionId;

        var contraRes = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-round-b", Caller = Caller, ElsaInstanceId = startB.ElsaInstanceId,
            BookmarkToken = checkB.BookmarkToken, StepSeq = 2, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new()
                    {
                        ActionId = actionIdB,
                        EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                        Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", HeadSha = "not-a-sha" },
                    },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var contraWait = contraRes.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        contraWait.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        contraWait.Options.Should().OnlyContain(o => o.Orchestrator == false,
            "contradictory effect_check_result must go straight to a person with no automatic round");
    }

    // ── Point 8: Independent capabilities (check_before_repeat vs temporary_error_retry) + both together ──

    [Test]
    public async Task Capabilities_are_independent_and_combine_cleanly_for_check_then_backoff()
    {
        var flow = CatalogFlow("sample-cbr-combo", """
        {
          "retry_backoff_seconds": [1],
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        // 1. check_before_repeat ONLY (no temporary_error_retry): reading step does NOT wait_retry!
        var startCheckOnly = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-only", Caller = Caller, WorkflowId = "sample-cbr-combo",
            Issue = new IssueContext { Title = "Check only" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var scanFailCheckOnly = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-only", Caller = Caller, ElsaInstanceId = startCheckOnly.ElsaInstanceId,
            BookmarkToken = startCheckOnly.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Network },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        scanFailCheckOnly.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "without temporary_error_retry, a reading step must never emit wait_retry");

        // 2. temporary_error_retry ONLY (no check_before_repeat): risky push step does NOT emit check_effect!
        var startRetryOnly = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-retry-only", Caller = Caller, WorkflowId = "sample-cbr-combo",
            Issue = new IssueContext { Title = "Retry only" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = RetryOnlyCaps,
        }, default))).Value!;
        var pushStepRetryOnly = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-retry-only", Caller = Caller, ElsaInstanceId = startRetryOnly.ElsaInstanceId,
            BookmarkToken = startRetryOnly.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = RetryOnlyCaps,
        }, default))).Value!;
        var pushFailRetryOnly = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-retry-only", Caller = Caller, ElsaInstanceId = startRetryOnly.ElsaInstanceId,
            BookmarkToken = pushStepRetryOnly.BookmarkToken, StepSeq = 2, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Network },
            Capabilities = RetryOnlyCaps,
        }, default))).Value!;
        pushFailRetryOnly.Decision.Should().BeOfType<InternalCellDecision.Escalate>(
            "without check_before_repeat, a risky push step must never emit check_effect");

        // 3. BOTH capabilities: push fails with network -> check_effect -> Desktop proves not_applied -> wait_retry!
        var startBoth = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-both", Caller = Caller, WorkflowId = "sample-cbr-combo",
            Issue = new IssueContext { Title = "Both" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = BothCaps,
        }, default))).Value!;
        var pushStepBoth = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-both", Caller = Caller, ElsaInstanceId = startBoth.ElsaInstanceId,
            BookmarkToken = startBoth.BookmarkToken, StepSeq = 1, StageId = "scan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = BothCaps,
        }, default))).Value!;
        var checkBoth = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-both", Caller = Caller, ElsaInstanceId = startBoth.ElsaInstanceId,
            BookmarkToken = pushStepBoth.BookmarkToken, StepSeq = 2, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Network },
            Capabilities = BothCaps,
        }, default))).Value!;
        var actionBoth = checkBoth.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check.Actions[0].ActionId;

        var retryWaitBoth = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-both", Caller = Caller, ElsaInstanceId = startBoth.ElsaInstanceId,
            BookmarkToken = checkBoth.BookmarkToken, StepSeq = 3, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new() { ActionId = actionBoth, EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
                },
            },
            Capabilities = BothCaps,
        }, default))).Value!;
        retryWaitBoth.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>(
            "with both capabilities, proved not_applied on a temporary failure schedules durable backoff wait_retry");
    }

    // ── Point 8: HTTP X-Tamma-Client-Capabilities header preserves effect_check_result + 422 + read-only downgrade ──

    [Test]
    public async Task Http_header_merge_preserves_effect_check_result_and_missing_capability_returns_422_while_reads_downgrade()
    {
        var flow = CatalogFlow("sample-cbr-http", """
        {
          "stages": [
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-http", Caller = Caller, WorkflowId = "sample-cbr-http",
            Issue = new IssueContext { Title = "HTTP header test" }, ProtocolVersion = "v2",
            RunContext = Context("thread-http"), Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        var check = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-http", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Timeout },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var actionId = check.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check.Actions[0].ActionId;

        // Missing check_before_repeat on drive endpoints -> 422 client_update_required BEFORE any state change!
        var noCapContinue = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-cbr-http", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = BaseCaps,
        }, default));
        noCapContinue.StatusCode.Should().Be(422);
        noCapContinue.Error.Should().Be("client_update_required");

        var noCapResume = await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-http", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check.BookmarkToken, ResumeState = ResumeState.Interrupted, Capabilities = BaseCaps,
        }, default));
        noCapResume.StatusCode.Should().Be(422);
        noCapResume.Error.Should().Be("client_update_required");

        // Read-only endpoints NEVER return 422 without check_before_repeat; they downgrade cleanly!
        var activeWithout = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, ThreadId = "thread-http", Capabilities = BaseCaps,
        }, default))).Value!;
        activeWithout.Runs.Should().ContainSingle();
        activeWithout.Runs[0].WaitingFor.Should().Be("step");
        activeWithout.Runs[0].Decision.Should().BeNull();

        var activeWith = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, ThreadId = "thread-http", Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        activeWith.Runs[0].WaitingFor.Should().Be("check_effect");
        activeWith.Runs[0].Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        var openWithout = (await Bridge(cell, b => b.OpenRunsAsync(new InternalCellOpenRunsRequest
        {
            Caller = Caller, Capabilities = BaseCaps,
        }, default))).Value!;
        openWithout.Runs.Should().ContainSingle();
        openWithout.Runs[0].WaitingFor.Should().Be("step");

        var eventsWithout = (await Bridge(cell, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-cbr-http", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId, Capabilities = BaseCaps,
        }, default))).Value!;
        eventsWithout.Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.EffectCheckRequested);

        // Now send effect_check_result through the real HTTP endpoint with X-Tamma-Client-Capabilities header!
        var bodyBytes = Encoding.UTF8.GetBytes(BrainCellWire.Serialize(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-http",
            Caller = Caller,
            ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check.BookmarkToken,
            StepSeq = 2,
            StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new()
                    {
                        ActionId = actionId,
                        EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied,
                        Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/main", HeadSha = ShaA },
                    },
                },
            },
            Capabilities = BaseCaps, // check_before_repeat comes ONLY from the HTTP header!
        }));

        var http = new DefaultHttpContext();
        http.RequestServices = cell;
        http.Request.Headers[BrainCellWire.HeaderClientCapabilities] = BrainCellCapabilities.CheckBeforeRepeat;
        http.Items[BrainCellAuthFilter.BodyItem] = bodyBytes;
        http.Items[BrainCellAuthFilter.TenantItem] = Caller.TenantId;
        var respBody = new MemoryStream();
        http.Response.Body = respBody;

        using var scope = cell.CreateScope();
        var result = await BrainCellEndpoints.NextStep(
            http,
            scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(),
            cell.GetRequiredService<BrainCellOptions>(),
            default);
        await result.ExecuteAsync(http);

        http.Response.StatusCode.Should().Be(200, "WithHeaderCapabilities must preserve effect_check_result when merging header capabilities");
        respBody.Position = 0;
        var wireResp = BrainCellWire.Deserialize<InternalCellDirectiveResponse>(respBody.ToArray());
        wireResp.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    // ── Point 8: Child runs inherit check_before_repeat eligibility and requires_engine >= 28 ──

    [Test]
    public async Task Child_run_inherits_check_before_repeat_eligibility_and_engine_28()
    {
        var childFlow = SampleSubFlows.File("sample-cbr-child", """
        {
          "stages": [
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);
        var parentFlow = SampleSubFlows.File("sample-cbr-parent", """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 0,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "run_child", "title": "Run child", "role": "developer", "kind": "work",
              "sub_flow": { "workflow_id": "sample-cbr-child", "version": "1.0.0", "inputs": {} }, "max_retries": 0,
              "routes": { "completed": "complete", "escalated": "escalate", "halted": "halt" }
            }
          ]
        }
        """, contract: null);

        var treeFlows = SampleSubFlows.WithEngines(new[] { childFlow, parentFlow });
        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), treeFlows);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-parent", Caller = Caller, WorkflowId = "sample-cbr-parent",
            Issue = new IssueContext { Title = "Parent" }, ProtocolVersion = "v2",
            RunContext = Context("thread-cbr-parent"), Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        var spawn = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-parent", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "prep",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var child = spawn.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Should().ContainSingle().Subject;

        // Verify child inherited PropCheckBeforeRepeatEligible and requires_engine >= 28.
        var childInst = await cell.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
            new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = child.ElsaInstanceId });
        childInst.Should().NotBeNull();
        ElsaBrainCellBridgeService.PropString(childInst!.WorkflowState, ElsaBrainCellBridgeService.PropCheckBeforeRepeatEligible).Should().Be("true");
        ElsaBrainCellBridgeService.RequiresEngineOf(childInst.WorkflowState).Should().BeGreaterThanOrEqualTo(BrainEngine.EngineCheckBeforeRepeat);

        // Child push fails -> emits check_effect, and parent's /active shows child waiting_for: "check_effect"!
        var childCheck = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-parent", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Timeout },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        childCheck.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        var activeParent = (await Bridge(cell, b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, ThreadId = "thread-cbr-parent", Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        activeParent.Runs.Should().ContainSingle();
        activeParent.Runs[0].ChildStates.Should().ContainSingle();
        activeParent.Runs[0].ChildStates![0].WaitingFor.Should().Be("check_effect");
        activeParent.Runs[0].ChildStates![0].Decision.Should().BeOfType<InternalCellDecision.CheckEffect>();

        // Without check_before_repeat on the child -> 422 client_update_required!
        var childNoCap = await Bridge(cell, b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-cbr-parent", Caller = Caller, ElsaInstanceId = child.ElsaInstanceId, Capabilities = BaseCaps,
        }, default));
        childNoCap.StatusCode.Should().Be(422);
        childNoCap.Error.Should().Be("client_update_required");

        // Cancel stays allowed even without check_before_repeat!
        var cancel = await Bridge(cell, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-cbr-parent", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
        }, default));
        cancel.Ok.Should().BeTrue();
    }

    // ── Point 6: Auto round stays consumed across check_again -> not_applied -> re-emitted step failure ──

    [Test]
    public async Task Auto_check_again_round_stays_consumed_after_not_applied_reemit_until_person_or_success()
    {
        var flow = CatalogFlow("sample-cbr-reemit-round", """
        {
          "stages": [
            { "stage_id": "push", "title": "Push", "role": "orchestrator", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 0,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """);

        var disk = new OverdueWaitRestartTests.Stores();
        await using var cell = await StartCellAsync(disk, s => s.AddSingleFireScheduler(), flow);

        var start = (await Bridge(cell, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, WorkflowId = "sample-cbr-reemit-round",
            Issue = new IssueContext { Title = "Reemit round" }, ProtocolVersion = "v2",
            RunContext = Context(), Capabilities = CheckOnlyCaps,
        }, default))).Value!;

        // 1. Fail -> check_effect -> unknown -> wait1 (check_again has orchestrator: true).
        var check1 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Timeout },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var actionId = check1.Decision.Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check.Actions[0].ActionId;

        var wait1Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check1.BookmarkToken, StepSeq = 2, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new() { ActionId = actionId, EffectStatus = RiskyActionRetryGuard.EffectUnknown },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var wait1 = wait1Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.Options.Single(o => o.Id == "check_again").Orchestrator.Should().BeTrue();

        // 2. Orchestrator uses its 1 auto check_again -> check2 -> proved not_applied -> re-emits Execute!
        var check2 = (await Bridge(cell, b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = wait1Res.BookmarkToken, WaitId = wait1.WaitId,
            Choice = "check_again", AnsweredBy = AnsweredBy.Auto, Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var reemit = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check2.BookmarkToken, StepSeq = 3, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new() { ActionId = actionId, EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        reemit.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // 3. Re-emitted step fails again -> check3 -> unknown -> wait2 MUST STILL be person-only!
        var check3 = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = reemit.BookmarkToken, StepSeq = 4, StageId = "push",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = StepErrorClassifier.Timeout },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var wait2Res = (await Bridge(cell, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-cbr-reemit", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = check3.BookmarkToken, StepSeq = 5, StageId = "push",
            EffectCheckResult = new EffectCheckResult
            {
                Status = RiskyActionRetryGuard.StatusSucceeded,
                Actions = new List<EffectCheckActionResult>
                {
                    new() { ActionId = actionId, EffectStatus = RiskyActionRetryGuard.EffectUnknown },
                },
            },
            Capabilities = CheckOnlyCaps,
        }, default))).Value!;
        var wait2 = wait2Res.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        wait2.Options.Should().OnlyContain(o => o.Orchestrator == false,
            "the single automatic check_again round stays consumed across a not_applied re-emit until a person answers or the stage succeeds");
    }
}
