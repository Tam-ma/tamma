using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Verifies <c>action.outcome</c> attribution for steps whose requested outputs ask for
/// <c>action_outcome</c> without declaring an action call in <c>exact_calls</c>
/// (such as <c>desktop-issue-cycle</c>/<c>sync</c> and catalog <c>action_done</c> work stages),
/// alongside unchanged behaviour for declared calls, <c>after_calls</c>, repo-git flows,
/// and steps that do not ask for <c>action_outcome</c>.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class StepActionOutcomeAttributionTests
{
    private const string Tenant = "tenant-action-attr";
    private const string Seat = "seat-action-attr";

    private static InternalCaller Caller() => new()
    {
        TenantId = Tenant,
        SeatId = Seat,
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static async Task<ElsaRuntimeHarness.Host> BuildCodedHostAsync(
        IRunClaimFence? fence = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        if (fence is not null)
            services.AddSingleton(fence);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "desktop-cell-attr",
            Key = new byte[32],
            PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        var host = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(host);
        return host;
    }

    private static async Task<BrainCellResult<T>> BridgeAsync<T>(
        ElsaRuntimeHarness.Host host,
        Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = host.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private static async Task<InternalCellDirectiveResponse> StartCycleAsync(
        ElsaRuntimeHarness.Host host, string runId)
    {
        var started = await BridgeAsync(host, b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = Caller(),
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext
            {
                Title = "Sync action outcome test",
                Summary = "Exercise sync action outcome attribution.",
                Labels = new List<string> { "tamma:chore" },
            },
            ProtocolVersion = BrainCellProtocolVersion.V2,
            RunContext = new RunContext
            {
                DeviceId = "dev-attr",
                ThreadId = $"thread-{runId}",
                ProjectId = "prj-attr",
                Origin = RunOrigin.Chat,
            },
            Capabilities = new List<string> { BrainCellCapabilities.FileIssue },
        }, default));
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
        return started.Value!;
    }

    private static async Task<InternalCellDirectiveResponse> NextOkAsync(
        ElsaRuntimeHarness.Host host, string runId, InternalCellDirectiveResponse at, string stageId, StepReceipt receipt)
    {
        var next = await BridgeAsync(host, b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = at.ElsaInstanceId,
            BookmarkToken = at.BookmarkToken,
            StepSeq = 1,
            StageId = stageId,
            Receipt = receipt,
        }, default));
        next.Ok.Should().BeTrue($"next-step at '{stageId}' failed: {next.StatusCode} {next.Error}");
        return next.Value!;
    }

    private static async Task<List<RunEventDto>> EventsAsync(
        ElsaRuntimeHarness.Host host, string runId, string instanceId)
    {
        var evs = await BridgeAsync(host, b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = instanceId,
        }, default));
        evs.Ok.Should().BeTrue($"{evs.StatusCode} {evs.Error}");
        return evs.Value!.Events;
    }

    private static StepReceipt VerifyReceipt(ActionOutcome? outcome = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = true,
        LintPassed = true,
        ActionOutcome = outcome,
    };

    private static async Task SetRequestedByAsync(ElsaRuntimeHarness.Host host, string instanceId, string? stageId)
    {
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }, default))!;
        if (stageId is null)
            instance.WorkflowState.Properties.Remove(DesktopStepMailbox.StepRequestsActionOutcomeProperty);
        else
            instance.WorkflowState.Properties[DesktopStepMailbox.StepRequestsActionOutcomeProperty] = stageId;
        await store.SaveAsync(instance, default);
    }

    private static async Task<InternalCellDirectiveResponse> DriveCycleToVerifyAsync(
        ElsaRuntimeHarness.Host host, string runId)
    {
        var r = await StartCycleAsync(host, runId);
        r = await NextOkAsync(host, runId, r, DesktopCyclePolicy.Plan, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('a', 64), ByteLen = 10 } },
        });
        r = await NextOkAsync(host, runId, r, DesktopCyclePolicy.Implement, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ActionOutcome = ActionOutcome.Done,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Patch, Sha256 = new string('b', 64), ByteLen = 10 } },
        });
        r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Verify);
        return r;
    }

    private static async Task<InternalCellDirectiveResponse> DriveCycleToSyncAsync(
        ElsaRuntimeHarness.Host host, string runId)
    {
        var r = await DriveCycleToVerifyAsync(host, runId);
        r = await NextOkAsync(host, runId, r, DesktopCyclePolicy.Verify, VerifyReceipt());
        r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Sync);
        return r;
    }

    // ── Bridge tests: desktop-issue-cycle/sync ──────────────────────────

    [Test]
    public async Task Sync_done_records_one_action_outcome_under_sync_without_adding_stage_to_done_actions()
    {
        await using var host = await BuildCodedHostAsync();
        const string runId = "run-sync-done";
        var atSync = await DriveCycleToSyncAsync(host, runId);

        var afterSync = await NextOkAsync(host, runId, atSync, DesktopCyclePolicy.Sync, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ActionOutcome = ActionOutcome.Done,
            ActionKey = "push", // client-supplied key must not be trusted or collide with a declared call
            Changed = false,
        });
        afterSync.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Review);

        var events = await EventsAsync(host, runId, atSync.ElsaInstanceId);
        var syncOutcome = events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync).ToList();
        syncOutcome.Should().ContainSingle();
        syncOutcome[0].ActionOutcome.Should().Be("done");
        syncOutcome[0].ActionKey.Should().BeNull("a stage-level outcome with no declared call carries no action_key");

        var cancelled = await BridgeAsync(host, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = null,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
        cancelled.Value!.DoneActions.Should().Equal(new[] { "commit" },
            "only declared action calls appear in done_actions");
    }

    [Test]
    public async Task Sync_failed_and_missing_outcome_record_no_action_outcome_event()
    {
        await using var host = await BuildCodedHostAsync();
        const string runId = "run-sync-failed-missing";
        var atSync = await DriveCycleToSyncAsync(host, runId);

        // Failed sync without action_outcome stays on sync and records no action.outcome event.
        var afterFailed = await NextOkAsync(host, runId, atSync, DesktopCyclePolicy.Sync, new StepReceipt
        {
            Status = ReceiptStatus.Failed,
        });
        afterFailed.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Sync);
        (await EventsAsync(host, runId, atSync.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync)
            .Should().BeEmpty("a failed sync without a definite action_outcome records no event");

        // Succeeded sync with missing action_outcome moves on and records no action.outcome event.
        var afterMissing = await NextOkAsync(host, runId, afterFailed, DesktopCyclePolicy.Sync, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Changed = false,
        });
        afterMissing.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Review);
        (await EventsAsync(host, runId, atSync.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync)
            .Should().BeEmpty("a sync receipt without action_outcome records no event");
    }

    [Test]
    public async Task Sync_repeated_report_and_stored_claim_replay_record_exactly_one_event()
    {
        // (1) Normal completion followed by duplicate submission on the same bookmark.
        await using (var host = await BuildCodedHostAsync())
        {
            const string runId = "run-sync-repeat";
            var atSync = await DriveCycleToSyncAsync(host, runId);
            var receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Changed = false };

            var first = await NextOkAsync(host, runId, atSync, DesktopCyclePolicy.Sync, receipt);
            first.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Review);

            var duplicate = await BridgeAsync(host, b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = Caller(),
                ElsaInstanceId = atSync.ElsaInstanceId,
                BookmarkToken = atSync.BookmarkToken,
                StepSeq = 1,
                StageId = DesktopCyclePolicy.Sync,
                Receipt = receipt,
            }, default));
            duplicate.Ok.Should().BeFalse();
            duplicate.StatusCode.Should().Be(409);

            var events = await EventsAsync(host, runId, atSync.ElsaInstanceId);
            events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync)
                .Should().ContainSingle().Which.ActionOutcome.Should().Be("done");
        }

        // (2) Mid-resume interruption after bookmark claim, followed by replaying the exact same report.
        var fence = new InMemoryRunClaimFence();
        await using (var host = await BuildCodedHostAsync(fence))
        {
            const string runId = "run-sync-replay";
            var atSync = await DriveCycleToSyncAsync(host, runId);
            var receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Changed = false };

            using (var scope = host.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = Caller(),
                    ElsaInstanceId = atSync.ElsaInstanceId,
                    BookmarkToken = atSync.BookmarkToken,
                    StepSeq = 1,
                    StageId = DesktopCyclePolicy.Sync,
                    Receipt = receipt,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }

            var replayed = await NextOkAsync(host, runId, atSync, DesktopCyclePolicy.Sync, receipt);
            replayed.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Review);

            var events = await EventsAsync(host, runId, atSync.ElsaInstanceId);
            events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync)
                .Should().ContainSingle().Which.ActionOutcome.Should().Be("done");
        }
    }

    [Test]
    public async Task Sync_cancel_with_pending_claim_records_one_action_outcome_event()
    {
        var fence = new InMemoryRunClaimFence();
        await using var host = await BuildCodedHostAsync(fence);
        const string runId = "run-sync-cancel-claim";
        var atSync = await DriveCycleToSyncAsync(host, runId);
        var receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Changed = false };

        using (var scope = host.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = Caller(),
                ElsaInstanceId = atSync.ElsaInstanceId,
                BookmarkToken = atSync.BookmarkToken,
                StepSeq = 1,
                StageId = DesktopCyclePolicy.Sync,
                Receipt = receipt,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        var c1 = await BridgeAsync(host, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = null,
        }, default));
        c1.Ok.Should().BeTrue($"{c1.StatusCode} {c1.Error}");

        var c2 = await BridgeAsync(host, b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = null,
        }, default));
        c2.Ok.Should().BeTrue($"{c2.StatusCode} {c2.Error}");

        var events = await EventsAsync(host, runId, atSync.ElsaInstanceId);
        var syncOutcomes = events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync).ToList();
        syncOutcomes.Should().ContainSingle();
        syncOutcomes[0].ActionOutcome.Should().Be("done");
        syncOutcomes[0].ActionKey.Should().BeNull();
    }

    [Test]
    public async Task Unasked_action_outcome_on_step_without_declared_call_records_no_event()
    {
        await using var host = await BuildCodedHostAsync();
        const string runId = "run-plan-unasked";
        var atPlan = await StartCycleAsync(host, runId);
        atPlan.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Plan);

        var afterPlan = await NextOkAsync(host, runId, atPlan, DesktopCyclePolicy.Plan, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ActionOutcome = ActionOutcome.Done,
            ActionKey = "push",
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('a', 64), ByteLen = 10 } },
        });
        afterPlan.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Implement);

        var events = await EventsAsync(host, runId, atPlan.ElsaInstanceId);
        events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Plan)
            .Should().BeEmpty("plan neither declares an action call nor asks for action_outcome");
    }

    /// <summary>The recorded request counts only for the step it names.</summary>
    [TestCase(null, TestName = "Unasked_action_outcome_after_a_step_that_asked_records_no_event")]
    [TestCase(DesktopCyclePolicy.Implement, TestName = "Unasked_action_outcome_with_a_request_of_another_step_records_no_event")]
    public async Task Unasked_action_outcome_on_verify_records_no_event(string? requestedBy)
    {
        await using var host = await BuildCodedHostAsync();
        const string runId = "run-verify-unasked";
        var atVerify = await DriveCycleToVerifyAsync(host, runId);
        if (requestedBy is not null)
            await SetRequestedByAsync(host, atVerify.ElsaInstanceId, requestedBy);

        var atSync = await NextOkAsync(host, runId, atVerify, DesktopCyclePolicy.Verify, VerifyReceipt(ActionOutcome.Done));
        atSync.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Sync);

        (await EventsAsync(host, runId, atVerify.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Verify)
            .Should().BeEmpty("verify doesn't ask for action_outcome");
    }

    [Test]
    public async Task Sync_without_a_recorded_request_moves_on_without_an_event()
    {
        await using var host = await BuildCodedHostAsync();
        const string runId = "run-sync-no-request";
        var atSync = await DriveCycleToSyncAsync(host, runId);
        await SetRequestedByAsync(host, atSync.ElsaInstanceId, null);

        var next = await NextOkAsync(host, runId, atSync, DesktopCyclePolicy.Sync,
            new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Changed = false });
        next.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be(DesktopCyclePolicy.Review);

        (await EventsAsync(host, runId, atSync.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Sync)
            .Should().BeEmpty();
    }

    [Test]
    public async Task Cancel_with_pending_claim_ignores_the_request_of_another_step()
    {
        await using var host = await BuildCodedHostAsync(new InMemoryRunClaimFence());
        const string runId = "run-verify-cancel-claim";
        var atVerify = await DriveCycleToVerifyAsync(host, runId);
        await SetRequestedByAsync(host, atVerify.ElsaInstanceId, DesktopCyclePolicy.Implement);

        using (var scope = host.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("stop after claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId,
                Caller = Caller(),
                ElsaInstanceId = atVerify.ElsaInstanceId,
                BookmarkToken = atVerify.BookmarkToken,
                StepSeq = 1,
                StageId = DesktopCyclePolicy.Verify,
                Receipt = VerifyReceipt(ActionOutcome.Done),
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        var cancelled = await BridgeAsync(host, b => b.CancelAsync(
            new InternalCellCancelRequest { RunId = runId, Caller = Caller(), ElsaInstanceId = null }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");

        (await EventsAsync(host, runId, atVerify.ElsaInstanceId))
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == DesktopCyclePolicy.Verify)
            .Should().BeEmpty();
    }

    [Test]
    public async Task Catalog_stage_with_action_done_proof_and_no_declared_call_records_action_outcome()
    {
        var spec = new CatalogFlowSpec
        {
            MaxSteps = 6,
            Stages = new()
            {
                new()
                {
                    StageId = "custom_merge",
                    Title = "Run custom merge",
                    Role = "developer",
                    Kind = CatalogStageKinds.Work,
                    ProofKind = CatalogProofKinds.ActionDone,
                },
                new()
                {
                    StageId = "after_merge",
                    Title = "Check result",
                    Role = "reviewer",
                    Kind = CatalogStageKinds.Work,
                    ProofKind = CatalogProofKinds.Document,
                },
            },
        };
        var flow = BrainFlowCatalog.Parse(
            CatalogFlowPolicy.BuildFlowDefinitionJson("custom-action-done", "Custom Action Done", new[] { "desktop" }, spec),
            "custom-action-done/1.0.0.json");

        await using var cell = await BrainCellCatalogFlowTests.BuildCellAsync(CellPool.Desktop, new[] { flow });
        const string runId = "run-catalog-action-done";
        var started = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = Caller(),
            WorkflowId = "custom-action-done",
            Issue = new IssueContext { Title = "Catalog action done", Summary = "Test", Labels = new() },
            ProtocolVersion = BrainCellProtocolVersion.V3,
            Capabilities = new() { BrainCellCapabilities.FullV3 },
            RunContext = new RunContext { DeviceId = "dev-attr", ThreadId = "thread-cat", ProjectId = "prj-attr", Origin = RunOrigin.Chat },
        }, default));
        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
        var atCustom = started.Value!;
        atCustom.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("custom_merge");

        var afterCustom = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atCustom.ElsaInstanceId,
            BookmarkToken = atCustom.BookmarkToken,
            StepSeq = 1,
            StageId = "custom_merge",
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ExecutedRole = BrainRole.Developer,
                ActionOutcome = ActionOutcome.Done,
            },
        }, default));
        afterCustom.Ok.Should().BeTrue($"{afterCustom.StatusCode} {afterCustom.Error}");
        afterCustom.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.StageId.Should().Be("after_merge");

        var evs = await cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = Caller(),
            ElsaInstanceId = atCustom.ElsaInstanceId,
        }, default));
        evs.Ok.Should().BeTrue($"{evs.StatusCode} {evs.Error}");
        var customOutcomes = evs.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == "custom_merge").ToList();
        customOutcomes.Should().ContainSingle();
        customOutcomes[0].ActionOutcome.Should().Be("done");
        customOutcomes[0].ActionKey.Should().BeNull();
    }

    // ── Pure AttributeActionOutcomes unit tests ─────────────────────────

    private const string ProviderOnlyStepJson =
        """{"stage_id":"sync","role":"implementer","recommended_tier":"balanced","brief":"Sync","exact_calls":[{"type":"provider_turn","role":"implementer","tier":"balanced","allowed_tools":["read","bash"]}]}""";

    private const string ProviderOnlyNothingToDoStepJson =
        """{"stage_id":"sync","role":"implementer","recommended_tier":"balanced","brief":"Sync","accepts_action_outcomes":["nothing_to_do"],"exact_calls":[{"type":"provider_turn","role":"implementer","tier":"balanced","allowed_tools":["read","bash"]}]}""";

    [TestCase("done", WaitForDesktopStepActivity.OutcomeSucceeded, null)]
    [TestCase("denied", WaitForDesktopStepActivity.OutcomeDenied, null)]
    [TestCase("needs_approval", WaitForDesktopStepActivity.OutcomeNeedsApproval, null)]
    [TestCase("skipped", WaitForDesktopStepActivity.OutcomeFailed, null)]
    [TestCase("nothing_to_do", WaitForDesktopStepActivity.OutcomeFailed, DesktopActionOutcomes.ReasonNothingToCommit)]
    public void RequestsActionOutcome_without_declared_call_records_one_event_for_definite_outcomes(
        string actionOutcome, string routedOutcome, string? expectedReason)
    {
        var stepJson = actionOutcome == DesktopActionOutcomes.NothingToDo
            ? ProviderOnlyNothingToDoStepJson
            : ProviderOnlyStepJson;
        var receiptJson = $"{{\"status\":\"succeeded\",\"action_outcome\":\"{actionOutcome}\",\"action_key\":\"push\"}}";

        var attributed = WaitForDesktopStepActivity.AttributeActionOutcomes(
            receiptJson, routedOutcome, stepJson, DesktopCyclePolicy.RootWorkflowId, "sync", requestsActionOutcome: true);

        attributed.Should().ContainSingle();
        attributed[0].CallIndex.Should().Be(-1);
        attributed[0].ActionKey.Should().BeNull("client-supplied action_key must not be used for a step with no declared action call");
        attributed[0].ActionOutcome.Should().Be(actionOutcome);
        attributed[0].ReasonCode.Should().Be(expectedReason);
    }

    [TestCase("""{"status":"failed"}""", WaitForDesktopStepActivity.OutcomeFailed)]
    [TestCase("""{"status":"failed","action_outcome":"failed"}""", WaitForDesktopStepActivity.OutcomeFailed)]
    [TestCase("""{"status":"failed","action_outcome":"unknown"}""", WaitForDesktopStepActivity.OutcomeFailed)]
    [TestCase("""{"status":"failed","action_outcome":"pending"}""", WaitForDesktopStepActivity.OutcomeFailed)]
    [TestCase("""{"status":"succeeded"}""", WaitForDesktopStepActivity.OutcomeSucceeded)]
    public void RequestsActionOutcome_without_declared_call_ignores_non_definite_failed_and_missing_outcomes(
        string receiptJson, string routedOutcome)
    {
        var attributed = WaitForDesktopStepActivity.AttributeActionOutcomes(
            receiptJson, routedOutcome, ProviderOnlyStepJson, DesktopCyclePolicy.RootWorkflowId, "sync", requestsActionOutcome: true);

        attributed.Should().BeEmpty();
    }

    [Test]
    public void Unasked_outcome_without_declared_call_records_no_event()
    {
        var attributed = WaitForDesktopStepActivity.AttributeActionOutcomes(
            """{"status":"succeeded","action_outcome":"done","action_key":"push"}""",
            WaitForDesktopStepActivity.OutcomeSucceeded,
            ProviderOnlyStepJson,
            DesktopCyclePolicy.RootWorkflowId,
            "plan",
            requestsActionOutcome: false);

        attributed.Should().BeEmpty();
    }

    [Test]
    public void Existing_declared_call_after_calls_and_repo_git_attribution_unchanged()
    {
        // (1) Declared git_action still attributes under its declared call index and action key.
        const string pushStepJson =
            """{"stage_id":"push","exact_calls":[{"type":"git_action","action":"push"}]}""";
        var push = WaitForDesktopStepActivity.AttributeActionOutcomes(
            """{"status":"succeeded","action_outcome":"done"}""",
            WaitForDesktopStepActivity.OutcomeSucceeded,
            pushStepJson,
            DesktopCyclePolicy.RootWorkflowId,
            "push",
            requestsActionOutcome: true);
        push.Should().Equal(new[] { new WaitForDesktopStepActivity.AttributedActionOutcome(0, "push", "done") });

        // (2) after_calls ignores top-level action_outcome even when requestsActionOutcome is true.
        const string afterCallsStepJson =
            """{"stage_id":"deliver","after_calls":1,"exact_calls":[{"type":"provider_turn","role":"implementer","tier":"balanced","allowed_tools":["read"]},{"type":"git_action","action":"push"}]}""";
        var afterCallsTopLevel = WaitForDesktopStepActivity.AttributeActionOutcomes(
            """{"status":"succeeded","action_outcome":"done"}""",
            WaitForDesktopStepActivity.OutcomeSucceeded,
            afterCallsStepJson,
            "catalog-flow",
            "deliver",
            requestsActionOutcome: true);
        afterCallsTopLevel.Should().BeEmpty();

        // (3) Coded repo-git flow attribution stays unchanged.
        const string repoGitPushStepJson =
            """{"stage_id":"push","exact_calls":[{"type":"git_action","action":"git-commit-push.push"}]}""";
        var repoGit = WaitForDesktopStepActivity.AttributeActionOutcomes(
            """{"status":"succeeded","outcome":"pushed"}""",
            WaitForDesktopStepActivity.OutcomeSucceeded,
            repoGitPushStepJson,
            RepoGitPolicy.GitCommitPushId,
            RepoGitPolicy.Push,
            requestsActionOutcome: true);
        repoGit.Should().Equal(new[] { new WaitForDesktopStepActivity.AttributedActionOutcome(0, "git-commit-push.push", "done") });
    }

    // ── Ledger key collision & replay idempotency ───────────────────────

    [Test]
    public void LedgerEventId_is_stable_and_distinguishes_stage_outcomes_from_keyed_calls()
    {
        var stageId1 = DesktopEventLedger.LedgerEventId(
            "inst-1", "bm-1", "BRAIN.ACTION.OUTCOME", stageId: "sync", actionKey: null, actionOutcome: "done");
        var stageId2 = DesktopEventLedger.LedgerEventId(
            "inst-1", "bm-1", "BRAIN.ACTION.OUTCOME", stageId: "sync", actionKey: null, actionOutcome: "done");
        var declaredSyncKey = DesktopEventLedger.LedgerEventId(
            "inst-1", "bm-1", "BRAIN.ACTION.OUTCOME", stageId: "sync", actionKey: "sync", actionOutcome: "done");
        var declaredCommitKey = DesktopEventLedger.LedgerEventId(
            "inst-1", "bm-1", "BRAIN.ACTION.OUTCOME", stageId: "sync", actionKey: "commit", actionOutcome: "done");

        stageId1.Should().Be(stageId2, "replaying the same bookmark and receipt produces the exact same event id");
        stageId1.Should().NotBe(declaredSyncKey, "null actionKey cannot collide with a declared call key matching the stage name");
        stageId1.Should().NotBe(declaredCommitKey, "null actionKey cannot collide with a declared call key");
    }
}
