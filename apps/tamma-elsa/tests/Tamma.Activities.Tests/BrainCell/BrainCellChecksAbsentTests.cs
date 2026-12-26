using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Absent project checks (<c>checks_absent</c> on receipts, <c>accepts_checks_absent</c> on steps),
/// engine 28.
/// </summary>
[TestFixture]
public class BrainCellChecksAbsentTests
{
    private static DesktopCycleState CycleAt(string stage, bool isChild = false)
        => DesktopCyclePolicy.Initial("{\"title\":\"Add widget\",\"labels\":[\"tamma:chore\"]}", isChild: isChild, protocolVersion: "v2")
            with { Stage = stage };

    private static JsonObject StepNode(string? stepJson) => JsonNode.Parse(stepJson!)!.AsObject();

    private static string[]? AcceptsOf(string? stepJson)
        => StepNode(stepJson)["accepts_checks_absent"]?.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    private static CatalogFlowState SendRaw(CatalogFlowState state, string receiptJson)
    {
        var stepJson = CatalogFlowPolicy.StepJsonFor(state)!;
        var parsed = BrainCellWire.Deserialize<StepReceipt>(receiptJson);
        var projected = CatalogFlowPolicy.ReceiptJsonFor(parsed);
        var required = W.RequiredFlagsFor(stepJson, state.WorkflowId);
        var outcome = W.OutcomeForReceipt(projected, required);
        return Stored(CatalogFlowPolicy.Advance(state, outcome, projected));
    }

    // ── accepts_checks_absent announcement ──────────────────────────────

    [TestCase(false)]
    [TestCase(true)]
    public void DesktopCycle_verify_announces_build_and_lint_and_other_stages_omit_it(bool isChild)
    {
        var verifyJson = DesktopCyclePolicy.StepJsonFor(CycleAt(DesktopCyclePolicy.Verify, isChild));
        AcceptsOf(verifyJson).Should().Equal("build", "lint");

        var stages = isChild
            ? new[] { DesktopCyclePolicy.Implement, DesktopCyclePolicy.Repair }
            : new[]
            {
                DesktopCyclePolicy.Plan, DesktopCyclePolicy.Implement, DesktopCyclePolicy.Repair,
                DesktopCyclePolicy.Sync, DesktopCyclePolicy.Review, DesktopCyclePolicy.Accept,
                DesktopCyclePolicy.Push, DesktopCyclePolicy.OpenPr, DesktopCyclePolicy.Merge,
            };
        foreach (var stage in stages)
        {
            var json = DesktopCyclePolicy.StepJsonFor(CycleAt(stage, isChild));
            json.Should().NotContain("accepts_checks_absent", $"stage '{stage}' asks for no absent-eligible check");
        }
    }

    [Test]
    public void Catalog_stages_announce_accepts_checks_absent_only_for_absent_eligible_checks()
    {
        var lintProof = Begin(null, "", S("v", """ "proof_kind": "lint_passed" """));
        AcceptsOf(CatalogFlowPolicy.StepJsonFor(lintProof)).Should().Equal("lint");

        var testsAndLint = Begin(null, "", S("v", """ "proof_kind": "tests_and_lint" """));
        AcceptsOf(CatalogFlowPolicy.StepJsonFor(testsAndLint)).Should().Equal("lint");

        var testsOnly = Begin(null, "", S("v", """ "proof_kind": "tests_passed" """));
        CatalogFlowPolicy.StepJsonFor(testsOnly).Should().NotContain("accepts_checks_absent");

        var callGate = Begin(null, "", S("v", """ "call": {"type": "verify_gate", "checks": ["build", "tests", "lint"]} """, "bookkeeping"));
        AcceptsOf(CatalogFlowPolicy.StepJsonFor(callGate)).Should().Equal("build", "lint");

        var afterGate = Begin(null, "", S("v", """ "after": [{"type": "verify_gate", "checks": ["tests", "lint"]}] """));
        AcceptsOf(CatalogFlowPolicy.StepJsonFor(afterGate)).Should().Equal("lint");

        var afterBuildOnly = Begin(null, "", S("v", """ "after": [{"type": "verify_gate", "checks": ["build", "tests"]}] """));
        AcceptsOf(CatalogFlowPolicy.StepJsonFor(afterBuildOnly)).Should().Equal("build");

        var afterTestsOnly = Begin(null, "", S("v", """ "after": [{"type": "verify_gate", "checks": ["tests"]}] """));
        CatalogFlowPolicy.StepJsonFor(afterTestsOnly).Should().NotContain("accepts_checks_absent");
    }

    [Test]
    public void Coding_and_debug_verify_steps_do_not_announce_accepts_checks_absent()
    {
        var coding = DesktopCodingPolicy.Initial("{\"title\":\"t\",\"labels\":[\"tamma:feature\"]}", isChild: true, protocolVersion: "v2")
            with { Stage = DesktopCodingPolicy.Verify };
        BrainCellWire.Serialize(DesktopCodingPolicy.StepFor(coding)).Should().NotContain("accepts_checks_absent");

        var debug = DesktopDebugPolicy.Initial() with { Stage = DesktopDebugPolicy.Verify };
        DesktopDebugPolicy.StepJsonFor(debug).Should().NotContain("accepts_checks_absent");
    }

    // ── desktop-issue-cycle and desktop-subtask verify rules ────────────

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_passes_when_lint_is_absent_and_tests_pass(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        var stepJson = DesktopCyclePolicy.StepJsonFor(state);
        var required = W.RequiredFlagsFor(stepJson, workflowId);

        foreach (var receipt in new[]
                 {
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"lint_passed":null,"checks_absent":["lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["lint","lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["build","lint"]}""",
                 })
        {
            var outcome = W.OutcomeForReceipt(receipt, required);
            outcome.Should().Be(W.OutcomeSucceeded, receipt);
            var next = DesktopCyclePolicy.Advance(state, outcome, receipt);
            next.Stage.Should().Be(isChild ? DesktopCyclePolicy.Complete : DesktopCyclePolicy.Sync, receipt);
        }
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_lint_false_with_absent_is_needs_revision(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        var required = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(state), workflowId);
        const string receipt = """{"status":"succeeded","tests_passed":true,"lint_passed":false,"checks_absent":["lint"]}""";

        var outcome = W.OutcomeForReceipt(receipt, required);
        outcome.Should().Be(W.OutcomeNeedsRevision);
        DesktopCyclePolicy.Advance(state, outcome, receipt).Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_lint_true_with_absent_contradiction_counts_as_failed(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        var required = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(state), workflowId);
        const string receipt = """{"status":"succeeded","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}""";

        var outcome = W.OutcomeForReceipt(receipt, required);
        outcome.Should().Be(W.OutcomeFailed);
        DesktopCyclePolicy.Advance(state, outcome, receipt).Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_tests_missing_with_everything_else_absent_still_fails(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        var required = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(state), workflowId);
        const string receipt = """{"status":"succeeded","checks_absent":["build","lint","typecheck"]}""";

        var outcome = W.OutcomeForReceipt(receipt, required);
        outcome.Should().Be(W.OutcomeFailed);
        DesktopCyclePolicy.Advance(state, outcome, receipt).Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [Test]
    public void Unaccepted_check_name_changes_nothing_and_leaves_check_missing()
    {
        // Step without accepts_checks_absent (e.g. step that does not accept lint as absent)
        const string stepWithoutAccepts = """{"stage_id":"verify","exact_calls":[{"type":"verify_gate","gate_id":"verify","required_checks":["build","test","lint"]}]}""";
        var required = W.RequiredFlagsFor(stepWithoutAccepts, DesktopCyclePolicy.RootWorkflowId);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""", required)
            .Should().Be(W.OutcomeFailed);

        // Step that accepts only build, not lint
        const string stepAcceptsBuildOnly = """{"stage_id":"verify","accepts_checks_absent":["build"],"exact_calls":[{"type":"verify_gate","gate_id":"verify","required_checks":["build","test","lint"]}]}""";
        var requiredBuildOnly = W.RequiredFlagsFor(stepAcceptsBuildOnly, DesktopCyclePolicy.RootWorkflowId);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""", requiredBuildOnly)
            .Should().Be(W.OutcomeFailed);
    }

    // ── catalog stages of each proof kind ───────────────────────────────

    [Test]
    public void Catalog_lint_passed_stage_handles_absent_contradiction_and_false()
    {
        var start = Begin(null, "", S("v", """ "proof_kind": "lint_passed", "max_retries": 0 """), S("done"));

        // Missing lint_passed + lint in checks_absent -> passes
        SendRaw(start, """{"status":"succeeded","executed_role":"developer","checks_absent":["lint"]}""")
            .CurrentStageId.Should().Be("done");

        // Duplicates ignored
        SendRaw(start, """{"status":"succeeded","executed_role":"developer","lint_passed":null,"checks_absent":["lint","lint"]}""")
            .CurrentStageId.Should().Be("done");

        // lint_passed: false + lint in checks_absent -> needs revision (not a pass)
        var rev = Begin(null, "", S("fix"), S("v", """ "proof_kind": "lint_passed", "on_revise_stage": "fix", "max_retries": 0 """));
        rev = SendRaw(rev, """{"status":"succeeded","executed_role":"developer"}""");
        SendRaw(rev, """{"status":"succeeded","executed_role":"developer","lint_passed":false,"checks_absent":["lint"]}""")
            .CurrentStageId.Should().Be("fix");

        // lint_passed: true + lint in checks_absent -> contradiction, fails
        Ended(SendRaw(start, """{"status":"succeeded","executed_role":"developer","lint_passed":true,"checks_absent":["lint"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");

        // Missing lint_passed without lint in checks_absent -> fails
        Ended(SendRaw(start, """{"status":"succeeded","executed_role":"developer","checks_absent":["build"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");
    }

    [Test]
    public void Catalog_tests_and_lint_stage_handles_absent_and_keeps_tests_strict()
    {
        var start = Begin(null, "", S("v", """ "proof_kind": "tests_and_lint", "max_retries": 0 """), S("done"));

        // tests_passed: true + lint absent -> passes
        SendRaw(start, """{"status":"succeeded","executed_role":"developer","checks_absent":["lint"],"tests_passed":true}""")
            .CurrentStageId.Should().Be("done");

        // tests missing with build/lint/typecheck absent -> fails
        Ended(SendRaw(start, """{"status":"succeeded","executed_role":"developer","checks_absent":["build","lint","typecheck"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");

        // lint_passed: true + lint absent -> contradiction, fails
        Ended(SendRaw(start, """{"status":"succeeded","executed_role":"developer","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");

        // lint_passed: false + lint absent -> needs revision
        var rev = Begin(null, "", S("fix"), S("v", """ "proof_kind": "tests_and_lint", "on_revise_stage": "fix", "max_retries": 0 """));
        rev = SendRaw(rev, """{"status":"succeeded","executed_role":"developer"}""");
        SendRaw(rev, """{"status":"succeeded","executed_role":"developer","tests_passed":true,"lint_passed":false,"checks_absent":["lint"]}""")
            .CurrentStageId.Should().Be("fix");
    }

    [Test]
    public void Catalog_tests_passed_stage_stays_strict_when_other_checks_are_absent()
    {
        var start = Begin(null, "", S("v", """ "proof_kind": "tests_passed", "max_retries": 0 """), S("done"));
        Ended(SendRaw(start, """{"status":"succeeded","executed_role":"developer","checks_absent":["build","lint","typecheck"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");
        SendRaw(start, """{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":["lint"]}""")
            .CurrentStageId.Should().Be("done");
    }

    [Test]
    public void Catalog_verify_gate_call_and_after_handle_absent_lint()
    {
        // Bookkeeping call verify_gate
        var bk = Begin(null, "", S("v", """ "call": {"type": "verify_gate", "checks": ["build", "tests", "lint"]}, "max_retries": 0 """, "bookkeeping"), S("done"));
        SendRaw(bk, """{"status":"succeeded","action_outcome":"done","tests_passed":true,"checks_absent":["build","lint"]}""")
            .CurrentStageId.Should().Be("done");
        Ended(SendRaw(bk, """{"status":"succeeded","action_outcome":"done","checks_absent":["build","lint","typecheck"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(SendRaw(bk, """{"status":"succeeded","action_outcome":"done","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");

        // Work stage with after verify_gate
        var after = Begin(null, "", S("v", """ "after": [{"type": "verify_gate", "checks": ["tests", "lint"]}], "max_retries": 0 """), S("done"));
        SendRaw(after, """{"status":"succeeded","executed_role":"developer","calls":[{"id":"call-0","status":"done"}],"tests_passed":true,"checks_absent":["lint"]}""")
            .CurrentStageId.Should().Be("done");
        Ended(SendRaw(after, """{"status":"succeeded","executed_role":"developer","calls":[{"id":"call-0","status":"done"}],"tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}"""),
            DesktopDirectiveKinds.Escalate, "stage_failed");
    }

    // ── coding and debug unchanged; missing-tool path unchanged ─────────

    [Test]
    public void Coding_and_debug_keep_their_existing_behaviour_even_with_checks_absent()
    {
        var codingStep = BrainCellWire.Serialize(DesktopCodingPolicy.StepFor(
            DesktopCodingPolicy.Initial("{\"title\":\"t\",\"labels\":[\"tamma:feature\"]}", isChild: true, protocolVersion: "v2")
                with { Stage = DesktopCodingPolicy.Verify }));
        var codingFlags = W.RequiredFlagsFor(codingStep, DesktopCodingPolicy.WorkflowId);

        // Coding still requires coding.checks lint n/a; checks_absent alone does not substitute for it
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""", codingFlags)
            .Should().Be(W.OutcomeFailed);
        // Existing coding n/a receipt still passes
        W.OutcomeForReceipt(
                """{"status":"succeeded","tests_passed":true,"coding":{"checks":[{"id":"tests","status":"done"},{"id":"lint","status":"n/a","evidence":"no confirmed lint command"}]}}""",
                codingFlags)
            .Should().Be(W.OutcomeSucceeded);

        var debugStep = DesktopDebugPolicy.StepJsonFor(DesktopDebugPolicy.Initial() with { Stage = DesktopDebugPolicy.Verify });
        var debugFlags = W.RequiredFlagsFor(debugStep, DesktopDebugPolicy.WorkflowId);
        // Debug still passes with missing lint_passed and fails on lint_passed: false
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true}""", debugFlags).Should().Be(W.OutcomeSucceeded);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"lint_passed":false,"checks_absent":["lint"]}""", debugFlags)
            .Should().Be(W.OutcomeNeedsRevision);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}""", debugFlags)
            .Should().Be(W.OutcomeSucceeded);
    }

    [Test]
    public void Missing_tool_classification_stays_unchanged_when_checks_absent_is_sent_for_another_check()
    {
        const string receipt = """{"status":"failed","reason_code":"tool_missing","checks_absent":["build"]}""";
        var classification = StepErrorClassifier.Classify(receipt);
        classification.Kind.Should().Be(StepErrorKind.MissingTool);
        classification.ReasonCode.Should().Be(StepErrorClassifier.ToolMissing);

        // desktop-coding refusal dispute for a missing tool keeps offering tool_missing when checks_absent names another check
        const string routes = """{"refusal_agreed":"same_stage","tool_missing":"flow:tool-availability"}""";
        var coding = DesktopCodingPolicy.Initial(
                "{\"title\":\"t\",\"labels\":[\"tamma:feature\"]}",
                isChild: false,
                protocolVersion: "v2",
                refusalRoutes: routes,
                refusalDisputeSupported: true,
                instanceId: "inst-1")
            with
            {
                Stage = DesktopCodingPolicy.Green,
                Refusal = new CodingRefusal
                {
                    Id = "rf-0000000000000001",
                    Code = DesktopRefusals.EvidenceMissing,
                    Stage = DesktopCodingPolicy.Green,
                    BackTo = DesktopCodingPolicy.Green,
                    Step = 3,
                    Subject = new string('b', 64),
                    MeasuredSeq = 1,
                    DisputeAllowed = true,
                    ReceiptJson = """{"status":"needs_revision"}""",
                },
            };
        var disputedReceipt = DesktopCodingPolicy.ReceiptJsonFor(coding.Stage, new StepReceipt
        {
            Status = ReceiptStatus.NeedsRevision,
            ChecksAbsent = new List<string> { "build" },
            Coding = new CodingReceipt { ChangeSha256 = new string('d', 64) },
            Dispute = new RefusalDispute
            {
                RefusalId = "rf-0000000000000001",
                DisputeId = "dp-0000000000000001",
                ClaimCode = DesktopRefusals.ToolMissing,
                EvidenceSha256 = new string('a', 64),
                EvidenceCount = 1,
            },
            Verification = new RefusalVerification
            {
                RefusalId = "rf-0000000000000001",
                DisputeId = "dp-0000000000000001",
                MeasuredSeq = 2,
                Verdict = DesktopRefusals.Upheld,
                EvidenceSha256 = new string('a', 64),
                Facts = new List<RefusalFact> { new() { Code = DesktopRefusals.CommandNotFound, ToolState = DesktopRefusals.StateAbsent } },
                AllowedOutcomes = new List<string> { DesktopRefusals.ToolMissing, DesktopRefusals.RefusalAgreed, DesktopRefusals.Unsettled },
            },
        });
        disputedReceipt.Should().NotBeNull();
        var next = DesktopCodingPolicy.Advance(coding, W.OutcomeNeedsRevision, disputedReceipt);
        next.PendingWait.Should().NotBeNull();
        next.PendingWait!.ReasonCode.Should().Be(DesktopCodingPolicy.RefusalDisputed);
        next.PendingWait.Options.Select(o => o.Id).Should().Contain(DesktopRefusals.ToolMissing);
    }

    // ── review brief sentence and replacement on second verify ──────────

    [Test]
    public void Issue_cycle_review_brief_names_multiple_absent_checks_in_one_sentence()
    {
        var s = CycleAt(DesktopCyclePolicy.Verify);
        var verifyFlags = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(s), DesktopCyclePolicy.RootWorkflowId);
        const string verifyReceipt = """{"status":"succeeded","tests_passed":true,"checks_absent":["build","lint","typecheck"]}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(verifyReceipt, verifyFlags), verifyReceipt);
        // Only build and lint were accepted by desktop-issue-cycle verify.
        s.ChecksAbsent.Should().Equal("build", "lint");

        const string syncOk = """{"status":"succeeded","changed":false}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(syncOk), syncOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Review);
        DesktopCyclePolicy.StepFor(s).Brief.Should().Contain("This project has no build or lint command.");
    }

    [Test]
    public void Issue_cycle_keeps_absent_checks_says_it_in_review_brief_and_replaces_on_second_verify()
    {
        var s = CycleAt(DesktopCyclePolicy.Verify);
        var verifyFlags = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(s), DesktopCyclePolicy.RootWorkflowId);

        // First verify: lint is absent
        const string firstVerify = """{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(firstVerify, verifyFlags), firstVerify);
        s = DesktopCyclePolicy.Deserialize(DesktopCyclePolicy.Serialize(s));
        s.Stage.Should().Be(DesktopCyclePolicy.Sync);

        // Sync unchanged -> Review
        const string syncOk = """{"status":"succeeded","changed":false}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(syncOk), syncOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Review);

        var reviewBrief = DesktopCyclePolicy.StepFor(s).Brief;
        reviewBrief.Should().Contain("This project has no lint command.");
        reviewBrief.Should().NotContain("lint passed");

        // Review requests changes -> Implement -> Verify (now with lint_passed: true, no checks_absent)
        const string reviewReject = """{"status":"succeeded","review_approved":false,"notes":"Add a linter."}""";
        var reviewFlags = W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(s), DesktopCyclePolicy.RootWorkflowId);
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(reviewReject, reviewFlags), reviewReject);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);

        const string implOk = """{"status":"succeeded","action_outcome":"done"}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(implOk), implOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Verify);

        const string secondVerify = """{"status":"succeeded","tests_passed":true,"lint_passed":true}""";
        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(secondVerify, verifyFlags), secondVerify);
        s = DesktopCyclePolicy.Deserialize(DesktopCyclePolicy.Serialize(s));
        s.Stage.Should().Be(DesktopCyclePolicy.Sync);

        s = DesktopCyclePolicy.Advance(s, W.OutcomeForReceipt(syncOk), syncOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Review);
        DesktopCyclePolicy.StepFor(s).Brief.Should().NotContain("This project has no");
    }

    // ── engine version ──────────────────────────────────────────────────

    [Test]
    public void Engine_version_is_raised_for_checks_absent()
        => BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(28);

    // ── bridge validation & end-to-end ──────────────────────────────────

    private static async Task<(int Status, string Body)> PostNextStepRawAsync(TestCell cell, InternalCellDirectiveResponse at, string stageId, string receiptJson, CellPool pool = CellPool.Desktop)
    {
        var caller = Caller(pool);
        var callerJson = BrainCellWire.Serialize(caller);
        var payload = $$"""
            {
              "run_id": "run",
              "caller": {{callerJson}},
              "elsa_instance_id": "{{at.ElsaInstanceId}}",
              "bookmark_token": "{{at.BookmarkToken}}",
              "step_seq": 1,
              "stage_id": "{{stageId}}",
              "receipt": {{receiptJson}}
            }
            """;
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(payload);
        http.Items[BrainCellAuthFilter.TenantItem] = caller.TenantId;
        using var scope = cell.Services.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        await (await BrainCellEndpoints.NextStep(http, bridge, new BrainCellOptions { Pool = pool }, default)).ExecuteAsync(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));
    }

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task Invalid_checks_absent_returns_400_with_invalid_checks_absent_and_keeps_step_open()
    {
        var flow = SampleSubFlows.File("verify-flow", Flow("", S("v", """ "proof_kind": "tests_and_lint" """), S("after")));
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { flow });
        var started = await cell.Bridge(b => b.StartAsync(StartRequest("verify-flow", CellPool.Saas), default));
        started.Ok.Should().BeTrue();
        var at = started.Value!;
        BrainCellWire.Serialize(at).Should().Contain("\"accepts_checks_absent\":[\"lint\"]");

        foreach (var bad in new[]
                 {
                     """["tests"]""",
                     """["test"]""",
                     """["lint","tests"]""",
                     """["unknown"]""",
                     """[""]""",
                     """["Lint"]""",
                     """[null]""",
                 })
        {
            var (status, body) = await PostNextStepRawAsync(cell, at, "v", $$"""{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":{{bad}}}""", CellPool.Saas);
            status.Should().Be(400, bad);
            body.Should().Contain("invalid_checks_absent", bad);
        }

        // Step stayed open and still accepts a valid receipt with lint absent.
        var (okStatus, okBody) = await PostNextStepRawAsync(cell, at, "v", """{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":["lint"]}""", CellPool.Saas);
        okStatus.Should().Be(200, okBody);
        okBody.Should().Contain("\"stage_id\":\"after\"");
    }
}
