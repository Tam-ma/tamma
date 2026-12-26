using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The declarative catalog flows: the steps the policy hands out, what it takes back, and whole runs through
/// <see cref="ElsaBrainCellBridgeService"/> on the real Elsa runtime. Which flow runs in which pool is in
/// <see cref="BrainCellFlowPoolTests"/>.
/// </summary>
[TestFixture]
public class BrainCellCatalogFlowTests
{
    private static readonly string[] LegacyRoles = { "planner", "implementer", "repairer", "triager" };

    // ── CT-2: Declarative policy emission, validation & zero leakage ────

    [Test]
    public void CT2_CatalogFlowPolicy_emits_canonical_steps_and_validates_receipts_and_proofs()
    {
        var spec = BuildReleaseSpec();
        var state = CatalogFlowPolicy.Initial("release", JsonSerializer.Serialize(spec));

        // Stage 0: bookkeeping (no provider turn, executed_role rejected if sent).
        var s0 = CatalogFlowPolicy.StepFor(state);
        s0.StageId.Should().Be("prepare");
        s0.Role.Should().Be(BrainRole.Orchestrator);
        s0.ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.TrackerAction("release.prepare"));
        s0.ReviewVote.Should().BeNull();

        // Bookkeeping rejects unexpected executed_role and retries cleanly.
        var badBookkeeping = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ExecutedRole = BrainRole.Developer }));
        badBookkeeping.CurrentStageId.Should().Be("prepare");
        badBookkeeping.Attempts["prepare"].Should().Be(1);

        // Valid bookkeeping receipt advances to stage 1 (devops work with skill & tests proof).
        state = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done }));
        var s1 = CatalogFlowPolicy.StepFor(state);
        s1.StageId.Should().Be("build");
        s1.Role.Should().Be(BrainRole.Devops);
        s1.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Should().BeEquivalentTo(new
        {
            Role = BrainRole.Devops,
            Tier = ModelTier.Balanced,
            Skill = "release-build",
            AllowedTools = new[] { "read", "grep", "bash" },
        });
        s1.ExactCalls.OfType<ExactCall.VerifyGate>().Single().RequiredChecks.Should().Equal("tests");

        // Wrong executed_role fails validation; missing tests_passed fails validation.
        var wrongRole = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, TestsPassed = true }));
        wrongRole.CurrentStageId.Should().Be("build");
        wrongRole.Attempts["build"].Should().Be(1);

        var missingProof = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Devops }));
        missingProof.CurrentStageId.Should().Be("build");
        missingProof.Attempts["build"].Should().Be(1);

        // Passing receipt advances to stage 2 (review_vote with skill).
        state = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Devops, TestsPassed = true }));
        var s2 = CatalogFlowPolicy.StepFor(state);
        s2.StageId.Should().Be("review");
        s2.Role.Should().Be(BrainRole.ProductOwner);
        s2.ReviewVote.Should().BeTrue();
        s2.OutputSchema.Should().Be(CatalogFlowPolicy.ReviewVoteOutputSchema);
        s2.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Skill.Should().Be("release-review");

        // review_approved = false routes back to on_revise_stage ("build") and increments ReviseRounds.
        var revised = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.ProductOwner, ReviewApproved = false }));
        revised.CurrentStageId.Should().Be("build");
        revised.ReviseRounds.Should().Be(1);
        CatalogFlowPolicy.StepFor(revised).Brief.Should().Contain("Revision round 1");

        // Zero free-text leakage in ReceiptJsonFor.
        var sanitized = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ExecutedRole = BrainRole.Devops,
            ReviewApproved = true,
            Notes = "SECRET_FREE_TEXT_SHOULD_NOT_PERSIST",
            Documents = new List<DocumentSummary>
            {
                new() { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 42, Summary = "SECRET_DOC_TEXT" },
            },
        });
        sanitized.Should().NotContain("SECRET_FREE_TEXT_SHOULD_NOT_PERSIST");
        sanitized.Should().NotContain("SECRET_DOC_TEXT");
        sanitized.Should().Contain("executed_role").And.Contain("devops");
    }

    [Test]
    public void CT2_Spec_validation_rejects_legacy_roles_and_invalid_graphs_and_validator_accepts_valid_flow()
    {
        foreach (var legacy in LegacyRoles)
        {
            var badSpec = new CatalogFlowSpec
            {
                Stages = new()
                {
                    new() { StageId = "s1", Title = "Bad", Role = legacy, Kind = CatalogStageKinds.Work },
                },
            };
            CatalogFlowPolicy.ValidateSpec(JsonSerializer.Serialize(badSpec))
                .Should().Contain(e => e.Contains("not one of the 15 canonical roles"));
        }

        var danglingRevise = new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "s1", Title = "Review", Role = "reviewer", Kind = CatalogStageKinds.ReviewVote, OnReviseStage = "missing" },
            },
        };
        CatalogFlowPolicy.ValidateSpec(JsonSerializer.Serialize(danglingRevise))
            .Should().Contain(e => e.Contains("does not match any stage_id"));

        // Generated flow JSON passes the full BrainFlowValidator (schema, activities, safety floors, Elsa load).
        var validJson = CatalogFlowPolicy.BuildFlowDefinitionJson("release", "Release", new[] { "saas" }, BuildReleaseSpec());
        var parsed = BrainFlowCatalog.Parse(validJson, "release/1.0.0.json");
        var problems = BrainFlowValidator.Validate(parsed, BrainFlowLoader.PrivateServices());
        problems.Select(p => $"{p.Rule}: {p.Detail}").Should().BeEmpty();

        // A flow with a legacy role in tamma:catalogSpec is rejected by BrainFlowValidator.
        var badJson = CatalogFlowPolicy.BuildFlowDefinitionJson("release", "Release", new[] { "saas" }, new CatalogFlowSpec
        {
            Stages = new() { new() { StageId = "s1", Title = "Plan", Role = "planner", Kind = CatalogStageKinds.Work } },
        });
        var badParsed = BrainFlowCatalog.Parse(badJson, "release/1.0.0.json");
        BrainFlowValidator.Validate(badParsed, BrainFlowLoader.PrivateServices())
            .Should().Contain(p => p.Rule == BrainFlowValidator.InvalidCatalogSpec);
    }

    // ── CT-6: Real Elsa runtime E2E through ElsaBrainCellBridgeService ──

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task CT6_Bridge_executes_declarative_catalog_flow_end_to_end_with_revise_loop_and_approval_gate()
    {
        var releaseFlow = BrainFlowCatalog.Parse(
            CatalogFlowPolicy.BuildFlowDefinitionJson("release", "Release", new[] { "saas" }, BuildReleaseSpec()),
            "release/1.0.0.json");
        var planFlow = BrainFlowCatalog.Parse(
            CatalogFlowPolicy.BuildFlowDefinitionJson("plan", "Plan", new[] { "desktop", "saas" }, BuildPlanSpec()),
            "plan/1.0.0.json");

        // 1. Desktop cell refuses Saas-only flow ('release'), allows Both flow ('plan').
        await using (var desktop = await BuildCellAsync(CellPool.Desktop, new[] { planFlow, releaseFlow }))
        {
            var refused = await desktop.Bridge(b => b.StartAsync(StartRequest("release", CellPool.Desktop), default));
            refused.Ok.Should().BeFalse();
            refused.StatusCode.Should().Be(422);
            refused.Error.Should().Be("CELL.UNSUPPORTED_IN_POOL");

            var startedPlan = await desktop.Bridge(b => b.StartAsync(StartRequest("plan", CellPool.Desktop), default));
            startedPlan.Ok.Should().BeTrue($"plan failed on desktop: {startedPlan.StatusCode} {startedPlan.Error}");
            var step = startedPlan.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
            step.StageId.Should().Be("draft");
            step.Role.Should().Be(BrainRole.Architect);
            step.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Skill.Should().Be("plan-authoring");
        }

        // 2. Saas cell executes 'release' E2E: bookkeeping -> work -> review_vote (revise once) -> approval gate -> publish -> complete.
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { releaseFlow, planFlow });

        // Saas cell refuses Desktop-only flow.
        var desktopOnlyRefused = await saas.Bridge(b => b.StartAsync(StartRequest("desktop-requirements", CellPool.Saas), default));
        desktopOnlyRefused.Ok.Should().BeFalse();
        desktopOnlyRefused.StatusCode.Should().Be(404);
        desktopOnlyRefused.Error.Should().Be("unknown_workflow");

        // Start 'release' with private issue text (must be redacted from cell state).
        var start = await saas.Bridge(b => b.StartAsync(StartRequest("release", CellPool.Saas, title: "SECRET_RELEASE_TITLE"), default));
        start.Ok.Should().BeTrue($"release start failed: {start.StatusCode} {start.Error}");
        var r = start.Value!;
        r.FlowId.Should().Be("release");
        r.FlowVersion.Should().Be("1.0.0");

        var storedState = await saas.ExportStateAsync(r.ElsaInstanceId);
        storedState.Properties[ElsaBrainCellBridgeService.PropIssueJson].ToString().Should().NotContain("SECRET_RELEASE_TITLE");

        // ActiveAsync surfaces running declarative catalog flows.
        var active = await saas.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(CellPool.Saas) }, default));
        active.Ok.Should().BeTrue();
        active.Value!.Runs.Should().ContainSingle(x => x.ElsaInstanceId == r.ElsaInstanceId && x.WorkflowId == "release");

        // Stage 0: prepare (bookkeeping).
        var prepStep = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        prepStep.StageId.Should().Be("prepare");
        r = await saas.NextAsync(r, "prepare", new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Notes = "SECRET_NOTE_0" });

        // Stage 1: build (devops work + skill + tests proof).
        var buildStep = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        buildStep.StageId.Should().Be("build");
        buildStep.Role.Should().Be(BrainRole.Devops);
        buildStep.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Skill.Should().Be("release-build");
        r = await saas.NextAsync(r, "build", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Devops, TestsPassed = true });

        // Stage 2: review (product_owner review_vote -> reject first to exercise revise loop).
        var reviewStep = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        reviewStep.StageId.Should().Be("review");
        reviewStep.Role.Should().Be(BrainRole.ProductOwner);
        reviewStep.ReviewVote.Should().BeTrue();
        reviewStep.OutputSchema.Should().Be("review_vote");
        r = await saas.NextAsync(r, "review", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.ProductOwner, ReviewApproved = false });

        // Back at build for revision round 1.
        var revisedBuild = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        revisedBuild.StageId.Should().Be("build");
        revisedBuild.Brief.Should().Contain("Revision round 1");
        r = await saas.NextAsync(r, "build", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Devops, TestsPassed = true });

        // Review passes on second round -> pauses on human approval gate for publish.
        r = await saas.NextAsync(r, "review", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.ProductOwner, ReviewApproved = true });
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.StageId.Should().Be("publish");
        wait.Kind.Should().Be(HumanWaitKind.ActionApproval);
        wait.ActionKey.Should().Be("release.publish");
        wait.Options.Select(o => o.Id).Should().Equal("approve", "decline");

        // Auto-answering a catalog human approval gate is refused fail-closed.
        var autoAttempt = await saas.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-release",
            Caller = Caller(CellPool.Saas),
            ElsaInstanceId = r.ElsaInstanceId,
            BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId,
            Choice = "approve",
            AnsweredBy = AnsweredBy.Auto,
        }, default));
        autoAttempt.Ok.Should().BeFalse();
        autoAttempt.StatusCode.Should().Be(400);
        autoAttempt.Error.Should().Be("approval_requires_user");

        // User approves -> publish step is emitted.
        r = await saas.RespondAsync(r, wait.WaitId, "approve", answer: "SECRET_HUMAN_NOTE");
        var publishStep = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        publishStep.StageId.Should().Be("publish");
        publishStep.Role.Should().Be(BrainRole.Devops);

        // Publish receipt with document proof -> Complete!
        r = await saas.NextAsync(r, "publish", new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ExecutedRole = BrainRole.Devops,
            Documents = new List<DocumentSummary>
            {
                new() { Kind = DocumentKind.Summary, Sha256 = new string('b', 64), ByteLen = 128, Summary = "SECRET_SUMMARY" },
            },
        });
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var finalState = await saas.ExportStateAsync(r.ElsaInstanceId);
        finalState.Status.Should().Be(WorkflowStatus.Finished);
        finalState.Output[DesktopStepMailbox.OutcomeOutput].Should().Be("completed");
        var serializedFinalState = JsonSerializer.Serialize(finalState.Properties);
        serializedFinalState.Should().NotContain("SECRET_RELEASE_TITLE");
        serializedFinalState.Should().NotContain("SECRET_NOTE_0");
        serializedFinalState.Should().NotContain("SECRET_HUMAN_NOTE");
        serializedFinalState.Should().NotContain("SECRET_SUMMARY");
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task CT6_Human_approval_decline_ends_NotDelivered_and_gate_stage_works_standalone()
    {
        var gateSpec = new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "confirm_rollback",
                    Title = "Confirm emergency rollback",
                    Role = "sre",
                    Kind = CatalogStageKinds.Gate,
                    HumanApprovalAction = "emergency.rollback",
                },
                new()
                {
                    StageId = "execute_rollback",
                    Title = "Execute rollback",
                    Role = "devops",
                    Kind = CatalogStageKinds.Work,
                    ProofKind = CatalogProofKinds.ActionDone,
                },
            },
        };
        var flow = BrainFlowCatalog.Parse(
            CatalogFlowPolicy.BuildFlowDefinitionJson("emergency-rollback", "Emergency Rollback", new[] { "saas" }, gateSpec),
            "emergency-rollback/1.0.0.json");

        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { flow });

        // Starting a flow whose first stage is a gate immediately suspends on AwaitHuman.
        var start = await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default));
        start.Ok.Should().BeTrue($"{start.StatusCode} {start.Error}");
        var wait = start.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.StageId.Should().Be("confirm_rollback");
        wait.ActionKey.Should().Be("emergency.rollback");

        // Declining ends NotDelivered cleanly without ever running execute_rollback.
        var declined = await saas.RespondAsync(start.Value!, wait.WaitId, "decline");
        declined.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        (await saas.ExportStateAsync(declined.ElsaInstanceId)).Output[DesktopStepMailbox.OutcomeOutput].Should().Be("not_delivered");
    }

    internal sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Shift { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
    }

    private static BrainFlowFile UndoFlow(string? undoApproval) => BrainFlowCatalog.Parse(
        CatalogFlowPolicy.BuildFlowDefinitionJson("emergency-rollback", "Emergency Rollback", new[] { "saas" }, new CatalogFlowSpec
        {
            Stages = new()
            {
                // "accept" is also a stage of the issue cycle, which has its own receipt rule.
                new() { StageId = "accept", Title = "Apply", Role = "devops", Kind = CatalogStageKinds.Work, MaxRetries = 0, OnFail = new() { Goto = "undo" } },
                new() { StageId = "undo", Title = "Undo", Role = "devops", Kind = CatalogStageKinds.Work, OnlyOnFail = true, HumanApprovalAction = undoApproval },
            },
        }),
        "emergency-rollback/1.0.0.json");

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_failed_stage_is_undone_and_a_denied_one_is_not()
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { UndoFlow(null) });

        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var undo = await saas.NextAsync(start, "accept", new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Devops });
        undo.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("undo");
        var end = await saas.NextAsync(undo, "undo", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Devops });
        end.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("failed_and_undone");

        var second = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var denied = await saas.NextAsync(second, "accept", new StepReceipt
        {
            Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Devops, ActionOutcome = ActionOutcome.Denied,
        });
        denied.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("blocked");
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_late_answer_to_an_expired_undo_approval_gets_the_result()
    {
        var clock = new ShiftedClock();
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { UndoFlow("emergency.undo") }, clock);

        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var paused = await saas.NextAsync(start, "accept", new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Devops });
        var wait = paused.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        clock.Shift = TimeSpan.FromDays(30);
        for (var i = 0; i < 2; i++)
        {
            var late = await saas.RespondAsync(paused, wait.WaitId, "approve");
            late.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("undo_failed");
        }
    }

    private static BrainFlowFile RoutedFlow(string id = "emergency-rollback", string pool = "saas") => BrainFlowCatalog.Parse(
        CatalogFlowPolicy.BuildFlowDefinitionJson(id, "Routed flow", new[] { pool }, JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "loops": {"redo": {"max": 1}}, "outcomes": {"declined": "escalate"},
              "stages": [
                { "stage_id": "sort", "title": "Sort", "role": "devops", "kind": "work", "max_retries": 0, "result": ["ready", "unclear"],
                  "routes": {"ready": "next", "unclear": {"goto": "sort", "loop": "redo"}, "failed": "ask"} },
                { "stage_id": "confirm", "title": "Confirm", "role": "devops", "kind": "gate", "choices": {"yes": "Go ahead", "stop": "Stop"},
                  "routes": {"yes": "next", "stop": {"end": "declined"}} },
                { "stage_id": "tidy", "title": "Tidy", "role": "devops", "kind": "work", "max_retries": 0, "finally": true } ] }
            """)!), $"{id}/1.0.0.json");

    private static StepReceipt Devops(string? result = null, ReceiptStatus status = ReceiptStatus.Succeeded)
        => new() { Status = status, ExecutedRole = BrainRole.Devops, Result = result };

    private static async Task<BrainCellResult<InternalCellDirectiveResponse>> TryRespondAsync(
        TestCell cell, InternalCellDirectiveResponse at, string waitId, string choice, AnsweredBy? by = AnsweredBy.User)
        => await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-catalog", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = waitId, Choice = choice, AnsweredBy = by,
        }, default));

    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    /// <summary>The version decides, not the id: these ids also have their own C# policy, for versions without a spec.</summary>
    [TestCaseSource(nameof(CodedIds))]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_version_with_a_catalog_spec_runs_as_one_under_a_coded_id(string id)
    {
        await using var cell = await BuildCellAsync(CellPool.Desktop, new[] { RoutedFlow(id, "desktop") });
        var started = await cell.Bridge(b => b.StartAsync(StartRequest(id, CellPool.Desktop), default));
        started.Ok.Should().BeTrue($"start failed: {started.StatusCode} {started.Error}");
        var start = started.Value!;

        // The result routes: "unclear" goes back once, "ready" goes on.
        var again = await cell.NextAsync(start, "sort", Devops("unclear"));
        again.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("sort");
        var gate = await cell.NextAsync(again, "sort", Devops("ready"));
        var wait = WaitOf(gate);
        wait.Options.Select(o => o.Id).Should().Equal("yes", "stop");

        // Its stages are its own, so the coded labels of the id do not show.
        var active = await cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(CellPool.Desktop), ThreadId = "thread-1" }, default));
        active.Value!.Runs.Should().ContainSingle().Which.StageLabel.Should().Be("Waiting for you");

        // The catalog's own answer rules hold too.
        (await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-catalog", Caller = Caller(CellPool.Desktop), ElsaInstanceId = gate.ElsaInstanceId, BookmarkToken = gate.BookmarkToken,
            WaitId = wait.WaitId, Choice = "yes", AnsweredBy = AnsweredBy.Auto,
        }, default))).Error.Should().Be("approval_requires_user");

        var tidy = await cell.RespondAsync(gate, wait.WaitId, "yes", "Private answer");
        (await cell.NextAsync(tidy, "tidy", Devops())).Decision.Should().BeOfType<InternalCellDecision.Complete>();

        JsonSerializer.Serialize(await cell.ExportStateAsync(start.ElsaInstanceId)).Should()
            .NotContain("Private answer").And.NotContain("Private summary").And.NotContain("private-label");
    }

    private static IEnumerable<string> CodedIds() => ElsaBrainCellBridgeService.RootWorkflows.Keys;

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_routed_flow_runs_through_the_bridge()
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { RoutedFlow() });
        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;

        // A malformed result is refused and leaves the run where it is.
        var refused = await saas.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-catalog", Caller = Caller(CellPool.Saas), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            StepSeq = 1, StageId = "sort", Receipt = Devops("Some private text"),
        }, default));
        (refused.StatusCode, refused.Error).Should().Be((400, "invalid_result"));

        var again = await saas.NextAsync(start, "sort", Devops("unclear"));
        again.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("sort");

        // Not declared: a failed attempt, and this stage asks when it fails.
        var asked = await saas.NextAsync(again, "sort", Devops("other"));
        var ask = WaitOf(asked);
        (ask.Kind, ask.ReasonCode).Should().Be((HumanWaitKind.Escalation, "result_not_declared"));
        ask.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        (await TryRespondAsync(saas, asked, ask.WaitId, "retry", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");

        var retried = (await TryRespondAsync(saas, asked, ask.WaitId, "retry")).Value!;
        (await TryRespondAsync(saas, asked, ask.WaitId, "retry")).Error.Should().Be("not_awaiting_human", "the answer was already used");

        var gate = await saas.NextAsync(retried, "sort", Devops("ready"));
        var wait = WaitOf(gate);
        wait.Options.Select(o => o.Label).Should().Equal("Go ahead", "Stop");
        (await TryRespondAsync(saas, gate, wait.WaitId, "yes", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        (await TryRespondAsync(saas, gate, wait.WaitId, "approve")).Error.Should().Be("invalid_choice");

        var tidy = (await TryRespondAsync(saas, gate, wait.WaitId, "stop")).Value!;
        tidy.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("tidy");
        var end = await saas.NextAsync(tidy, "tidy", Devops(status: ReceiptStatus.Failed));
        end.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("declined");

        // The answer that ended the run, sent again, gets the same ending.
        (await TryRespondAsync(saas, gate, wait.WaitId, "stop")).Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>();

        var state = JsonSerializer.Serialize(await saas.ExportStateAsync(start.ElsaInstanceId));
        state.Should().NotContain("private text").And.NotContain("\"other\"");
    }

    private static BrainFlowFile AnswerFlow(string stages) => BrainFlowCatalog.Parse(
        CatalogFlowPolicy.BuildFlowDefinitionJson("emergency-rollback", "Emergency Rollback", new[] { "saas" },
            JsonSerializer.Deserialize<CatalogFlowSpec>("""{"loops": {"redo": {"max": 1}}, "stages": [""" + stages + "]}")!), "emergency-rollback/1.0.0.json");

    /// <summary>An answer as it comes over the wire: <paramref name="answeredBy"/> is the field itself, or empty when it is left out.</summary>
    private static Task<BrainCellResult<InternalCellDirectiveResponse>> WireRespondAsync(
        TestCell cell, InternalCellDirectiveResponse at, string choice, string answeredBy)
    {
        var request = JsonSerializer.SerializeToNode(new InternalCellRespondRequest
        {
            RunId = "run-catalog", Caller = Caller(CellPool.Saas), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            WaitId = WaitOf(at).WaitId, Choice = choice,
        })!.AsObject();
        request.ContainsKey("answered_by").Should().BeFalse();
        if (answeredBy.Length > 0) request["answered_by"] = System.Text.Json.Nodes.JsonNode.Parse(answeredBy);
        return cell.Bridge(b => b.RespondAsync(BrainCellWire.Deserialize<InternalCellRespondRequest>(request.ToJsonString()), default));
    }

    [TestCase("")]
    [TestCase("null")]
    [TestCase("\"auto\"")]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task Only_an_explicit_person_answers_an_ask_or_picks_a_choice(string answeredBy)
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { AnswerFlow("""
            { "stage_id": "sort", "title": "Sort", "role": "devops", "kind": "work", "max_retries": 0, "routes": {"failed": "ask"} },
            { "stage_id": "confirm", "title": "Confirm", "role": "devops", "kind": "gate", "choices": {"back": "Back", "yes": "Yes"},
              "routes": {"back": {"goto": "sort", "loop": "redo", "reset": ["redo"]}, "yes": "next"} },
            { "stage_id": "plain", "title": "Plain", "role": "devops", "kind": "gate" }
            """) });
        async Task RefusedAsync(InternalCellDirectiveResponse at, string choice)
        {
            var answer = await WireRespondAsync(saas, at, choice, answeredBy);
            (answer.StatusCode, answer.Error).Should().Be((400, "approval_requires_user"), $"'{choice}' is for a person");
        }

        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var asked = await saas.NextAsync(start, "sort", Devops(status: ReceiptStatus.Failed));
        await RefusedAsync(asked, "retry");
        await RefusedAsync(asked, "abort");

        var retried = (await WireRespondAsync(saas, asked, "retry", "\"user\"")).Value!;
        var gate = await saas.NextAsync(retried, "sort", Devops());
        await RefusedAsync(gate, "back");
        await RefusedAsync(gate, "yes");

        var plain = (await WireRespondAsync(saas, gate, "yes", "\"user\"")).Value!;
        await RefusedAsync(plain, "approve");
        await RefusedAsync(plain, "decline");
        (await WireRespondAsync(saas, plain, "decline", "\"user\"")).Value!.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task The_Orchestrator_answers_a_marked_option_and_no_other()
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { AnswerFlow("""
            { "stage_id": "sort", "title": "Sort", "role": "devops", "kind": "work", "max_retries": 0,
              "routes": {"failed": {"ask": {"answers": "orchestrator", "timeout": "none", "choices": {"again": "retry", "stop": "escalate"}}}} }
            """) });
        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var asked = await saas.NextAsync(start, "sort", Devops(status: ReceiptStatus.Failed));
        BrainCellWire.Serialize(WaitOf(asked).Options).Should().Be(
            """[{"id":"again","label":"Again","orchestrator":true},{"id":"stop","label":"Stop"}]""");

        (await WireRespondAsync(saas, asked, "stop", "\"auto\"")).Error.Should().Be("approval_requires_user");
        (await WireRespondAsync(saas, asked, "again", "")).Error.Should().Be("approval_requires_user", "nobody said who answered");
        var again = (await WireRespondAsync(saas, asked, "again", "\"auto\"")).Value!;
        again.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be("sort");

        var second = await saas.NextAsync(again, "sort", Devops(status: ReceiptStatus.Failed));
        WaitOf(second).Options!.Should().NotContain(o => o.Orchestrator == true, "its one try is used");
        (await WireRespondAsync(saas, second, "again", "\"auto\"")).Error.Should().Be("approval_requires_user");
        (await WireRespondAsync(saas, second, "stop", "\"user\"")).Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_marked_option_is_taken_whatever_its_stage_and_name_are()
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { AnswerFlow("""
            { "stage_id": "accept", "title": "Accept", "role": "devops", "kind": "work", "max_retries": 0,
              "routes": {"failed": {"ask": {"answers": "orchestrator", "choices": {"accept": "retry"}}}} }
            """) });
        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var asked = await saas.NextAsync(start, "accept", Devops(status: ReceiptStatus.Failed));
        (await WireRespondAsync(saas, asked, "accept", "\"auto\"")).Ok.Should().BeTrue();
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task An_own_choice_called_decline_is_not_a_plain_no()
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { AnswerFlow("""
            { "stage_id": "confirm", "title": "Confirm", "role": "devops", "kind": "gate", "choices": {"approve": "Approve", "decline": "Decline"},
              "routes": {"approve": "halt", "decline": "next"} },
            { "stage_id": "apply", "title": "Apply", "role": "devops", "kind": "work", "max_retries": 0 }
            """) });
        var gate = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        (await WireRespondAsync(saas, gate, "decline", "\"auto\"")).Error.Should().Be("approval_requires_user");
        (await WireRespondAsync(saas, gate, "decline", "\"user\"")).Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    [TestCase("", "approve", false)]
    [TestCase("null", "decline", false)]
    [TestCase("\"auto\"", "decline", false)]
    [TestCase("\"auto\"", "approve", false)]
    [TestCase("\"user\"", "approve", true)]
    [TestCase("\"user\"", "decline", true)]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_flow_without_routes_takes_an_approval_or_a_decline_from_a_person_only(string answeredBy, string choice, bool taken)
    {
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { UndoFlow("emergency.undo") });
        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var gate = await saas.NextAsync(start, "accept", Devops(status: ReceiptStatus.Failed));
        (await WireRespondAsync(saas, gate, choice, answeredBy)).Ok.Should().Be(taken);
    }

    [Test]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task A_late_answer_to_an_expired_ask_gets_the_ending()
    {
        var clock = new ShiftedClock();
        var flow = BrainFlowCatalog.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson("emergency-rollback", "Emergency Rollback", new[] { "saas" }, new CatalogFlowSpec
        {
            Stages = new()
            {
                new() { StageId = "apply", Title = "Apply", Role = "devops", Kind = CatalogStageKinds.Work, MaxRetries = 0, TimeoutSeconds = 3600, Routes = new() { ["pass"] = CatalogRoute.Of(CatalogRouteKind.Next) } },
            },
        }), "emergency-rollback/1.0.0.json");
        await using var saas = await BuildCellAsync(CellPool.Saas, new[] { flow }, clock);

        var start = (await saas.Bridge(b => b.StartAsync(StartRequest("emergency-rollback", CellPool.Saas), default))).Value!;
        var asked = await saas.NextAsync(start, "apply", Devops(status: ReceiptStatus.Blocked));
        var wait = WaitOf(asked);
        wait.ExpiresAtMs.Should().BePositive();

        clock.Shift = TimeSpan.FromDays(30);
        for (var i = 0; i < 2; i++)
        {
            var late = (await TryRespondAsync(saas, asked, wait.WaitId, "retry")).Value!;
            late.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.WaitExpired);
        }
    }

    [Test]
    public void CT2_Bounded_revise_cap_step_budget_and_wait_expiry_terminate_cleanly()
    {
        var spec = new CatalogFlowSpec
        {
            MaxSteps = 4,
            MaxReviseRounds = 1,
            Stages = new()
            {
                new() { StageId = "work", Title = "Work", Role = "developer", Kind = CatalogStageKinds.Work, MaxRetries = 1 },
                new() { StageId = "review", Title = "Review", Role = "reviewer", Kind = CatalogStageKinds.ReviewVote, OnReviseStage = "work" },
                new() { StageId = "gate", Title = "Gate", Role = "devops", Kind = CatalogStageKinds.Gate, HumanApprovalAction = "prod.deploy" },
            },
        };

        // Revise cap reached -> Escalate("revise_cap_reached").
        var s = CatalogFlowPolicy.Initial("plan", JsonSerializer.Serialize(spec));
        s = CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }));
        s = CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Reviewer, ReviewApproved = false }));
        s.CurrentStageId.Should().Be("work");
        s.ReviseRounds.Should().Be(1);

        s = CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }));
        s = CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Reviewer, ReviewApproved = false }));
        s.IsTerminal.Should().BeTrue();
        CatalogFlowPolicy.TerminalDirective(s).Kind.Should().Be(DesktopDirectiveKinds.Escalate);
        CatalogFlowPolicy.TerminalDirective(s).ReasonCode.Should().Be("revise_cap_reached");

        // Wait expiry -> Halt("wait_expired").
        var gateState = CatalogFlowPolicy.Initial("plan", JsonSerializer.Serialize(spec)) with { StageIndex = 2 };
        var expired = CatalogFlowPolicy.ApplyHumanResponse(gateState, timedOut: true, choice: null, DesktopLoopSettle.ByUnknown);
        expired.IsTerminal.Should().BeTrue();
        CatalogFlowPolicy.TerminalDirective(expired).Kind.Should().Be(DesktopDirectiveKinds.Halt);
        CatalogFlowPolicy.TerminalDirective(expired).ReasonCode.Should().Be("wait_expired");

        // Step budget exhausted -> Halt("step_budget_exhausted").
        var tinyBudget = CatalogFlowPolicy.Initial("plan", JsonSerializer.Serialize(spec), maxStepsOverride: 1);
        tinyBudget = CatalogFlowPolicy.Advance(tinyBudget, WaitForDesktopStepActivity.OutcomeFailed,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer }));
        tinyBudget.IsTerminal.Should().BeTrue();
        CatalogFlowPolicy.TerminalDirective(tinyBudget).Kind.Should().Be(DesktopDirectiveKinds.Halt);
        CatalogFlowPolicy.TerminalDirective(tinyBudget).ReasonCode.Should().Be("step_budget_exhausted");
    }

    // ── Specs & Test Cell Harness ───────────────────────────────────────

    private static CatalogFlowSpec BuildReleaseSpec() => new()
    {
        MaxSteps = 20,
        MaxReviseRounds = 2,
        Stages = new()
        {
            new()
            {
                StageId = "prepare",
                Title = "Prepare release metadata",
                Role = "orchestrator",
                Kind = CatalogStageKinds.Bookkeeping,
                ActionKey = "release.prepare",
                ProofKind = CatalogProofKinds.ActionDone,
            },
            new()
            {
                StageId = "build",
                Title = "Build and verify release candidate",
                Role = "devops",
                Skill = "release-build",
                Kind = CatalogStageKinds.Work,
                AllowedTools = new() { "read", "grep", "bash" },
                ProofKind = CatalogProofKinds.TestsPassed,
                Brief = "Build and test the release candidate.",
            },
            new()
            {
                StageId = "review",
                Title = "Product owner release sign-off",
                Role = "product_owner",
                Skill = "release-review",
                Kind = CatalogStageKinds.ReviewVote,
                AllowedTools = new() { "read", "grep" },
                OnReviseStage = "build",
                Brief = "Verify release notes and readiness.",
            },
            new()
            {
                StageId = "publish",
                Title = "Publish production release",
                Role = "devops",
                Skill = "release-publish",
                Kind = CatalogStageKinds.Work,
                AllowedTools = new() { "read", "bash" },
                ProofKind = CatalogProofKinds.Document,
                HumanApprovalAction = "release.publish",
                HumanApprovalQuestion = "Approve publishing this release to production?",
            },
        },
    };

    private static CatalogFlowSpec BuildPlanSpec() => new()
    {
        Stages = new()
        {
            new()
            {
                StageId = "draft",
                Title = "Draft implementation plan",
                Role = "architect",
                Skill = "plan-authoring",
                Kind = CatalogStageKinds.Work,
                AllowedTools = new() { "read", "grep", "glob" },
                ProofKind = CatalogProofKinds.Document,
            },
            new()
            {
                StageId = "review",
                Title = "Review plan",
                Role = "reviewer",
                Kind = CatalogStageKinds.ReviewVote,
                OnReviseStage = "draft",
            },
        },
    };

    internal static InternalCaller Caller(CellPool pool)
        => new() { TenantId = "tenant-d15", SeatId = "seat-d15", SeatTier = SeatTier.Pro, Pool = pool };

    internal static InternalCellStartRequest StartRequest(string workflowId, CellPool pool, string title = "Catalog test") => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..10],
        Caller = Caller(pool),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = "Private summary", Labels = new() { "private-label" } },
        ProtocolVersion = "v3",
        Capabilities = new() { BrainCellCapabilities.FullV3 },
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", Origin = RunOrigin.Chat },
    };

    /// <summary>A prompt file for tests; its body is <c>Made-up text of {name} for {{target}}.</c></summary>
    internal static string MadeUpPrompt(string name) => $"---\nversion: 1\n---\nMade-up text of {name} for {{{{target}}}}.\n";

    internal static async Task<TestCell> BuildCellAsync(CellPool pool, IReadOnlyList<BrainFlowFile> flows, TimeProvider? clock = null, HttpMessageHandler? eventApi = null, Action<IServiceCollection>? change = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(
            pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
            if (eventApi is not null) elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        // With an API to send to, the run's events go out as in a real cell.
        if (eventApi is not null)
            services.AddSingleton(sp => new Tamma.Activities.LlmCall.TammaApiClient(new HttpClient(eventApi),
                NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build()));
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = pool,
            CellId = $"test-{pool.ToWire()}-cell",
            Key = new byte[32],
            PackVersion = "tamma-elsa@test",
            EnableFullV3 = true,
        });
        services.AddBrainFlowState(new BrainFlowStoreOptions());
        services.AddSingleton<BrainCellInstanceLocks>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddSingleton<ISeatErasureStore, InMemorySeatErasureStore>(services);
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        change?.Invoke(services);

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);

        var seeder = new WorkflowSeeder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IConfiguration>(),
            NullLogger<WorkflowSeeder>.Instance,
            provider.GetRequiredService<BrainCellOptions>(),
            provider.GetRequiredService<WorkflowSeedReadiness>());
        var prompts = flows.SelectMany(f => BrainPrompts.NamesIn(CatalogFlowPolicy.EffectiveSpecOf(f))).Distinct().ToDictionary(n => n, MadeUpPrompt);
        await seeder.SeedLocalFlowsAsync(SampleSubFlows.WithEngines(flows), provider.GetRequiredService<BrainFlowStoreState>(), default, prompts);
        provider.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        return new TestCell(provider, pool);
    }

    internal sealed class TestCell(ServiceProvider provider, CellPool pool) : IAsyncDisposable
    {
        public IServiceProvider Services => provider;

        public async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
        {
            using var scope = provider.CreateScope();
            return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
        }

        public async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
        {
            var res = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-catalog",
                Caller = Caller(pool),
                ElsaInstanceId = current.ElsaInstanceId,
                BookmarkToken = current.BookmarkToken,
                StepSeq = 1,
                StageId = stage,
                Receipt = receipt,
            }, default));
            res.Ok.Should().BeTrue($"next-step at '{stage}' failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }

        public async Task<InternalCellDirectiveResponse> RespondAsync(InternalCellDirectiveResponse current, string waitId, string choice, string? answer = null)
        {
            var res = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-catalog",
                Caller = Caller(pool),
                ElsaInstanceId = current.ElsaInstanceId,
                BookmarkToken = current.BookmarkToken,
                WaitId = waitId,
                Choice = choice,
                Answer = answer,
                AnsweredBy = AnsweredBy.User,
            }, default));
            res.Ok.Should().BeTrue($"respond failed: {res.StatusCode} {res.Error}");
            return res.Value!;
        }

        public async Task<Elsa.Workflows.State.WorkflowState> ExportStateAsync(string instanceId)
        {
            using var scope = provider.CreateScope();
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            return await client.ExportStateAsync();
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }
}
