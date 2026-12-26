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
        var issuedAccepts = DesktopChecksAbsent.ReadIssuedFromStep(stepJson);
        var acceptedAbsent = DesktopChecksAbsent.Evaluate(
            issuedAccepts, DesktopChecksAbsent.ReadFromReceipt(projected), lintPassed: null).AcceptedAbsent;
        var outcome = W.OutcomeForReceipt(projected, required, issuedAccepts);
        return Stored(CatalogFlowPolicy.Advance(state, outcome, projected, acceptedChecksAbsent: acceptedAbsent));
    }

    private static (string Outcome, DesktopCycleState Next) AdvanceCycle(DesktopCycleState state, string receiptJson)
    {
        var workflowId = state.IsChild ? DesktopCyclePolicy.ChildWorkflowId : DesktopCyclePolicy.RootWorkflowId;
        var stepJson = DesktopCyclePolicy.StepJsonFor(state);
        var required = W.RequiredFlagsFor(stepJson, workflowId);
        var issuedAccepts = DesktopChecksAbsent.ReadIssuedFromStep(stepJson);
        var acceptedAbsent = DesktopChecksAbsent.Evaluate(
            issuedAccepts, DesktopChecksAbsent.ReadFromReceipt(receiptJson), lintPassed: null).AcceptedAbsent;
        var outcome = W.OutcomeForReceipt(receiptJson, required, issuedAccepts);
        var next = DesktopCyclePolicy.Advance(state, outcome, receiptJson, acceptedChecksAbsent: acceptedAbsent);
        return (outcome, next);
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

    [Test]
    public void Helper_evaluates_absent_check_verdict_and_accepted_intersection()
    {
        // Single pure helper for issued accepts + reported absent + lint_passed.
        var absent = DesktopChecksAbsent.Evaluate(new[] { "build", "lint" }, new[] { "lint", "lint", "typecheck" }, null);
        absent.LintVerdict.Should().Be(AbsentLintVerdict.Absent);
        absent.AcceptedAbsent.Should().Equal("lint");

        var contradiction = DesktopChecksAbsent.Evaluate(new[] { "lint" }, new[] { "lint" }, true);
        contradiction.LintVerdict.Should().Be(AbsentLintVerdict.Contradiction);
        contradiction.AcceptedAbsent.Should().Equal("lint");

        var needsRevision = DesktopChecksAbsent.Evaluate(new[] { "lint" }, new[] { "lint" }, false);
        needsRevision.LintVerdict.Should().Be(AbsentLintVerdict.NeedsRevision);

        // No issued announcement (engine 27 step): no absence recorded, no contradiction.
        var unannounced = DesktopChecksAbsent.Evaluate(null, new[] { "lint" }, true);
        unannounced.LintVerdict.Should().Be(AbsentLintVerdict.Passed);
        unannounced.AcceptedAbsent.Should().BeNull();

        var unannouncedMissing = DesktopChecksAbsent.Evaluate(null, new[] { "lint" }, null);
        unannouncedMissing.LintVerdict.Should().Be(AbsentLintVerdict.Missing);
        unannouncedMissing.AcceptedAbsent.Should().BeNull();
    }

    // ── desktop-issue-cycle and desktop-subtask verify rules ────────────

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_passes_when_lint_is_absent_and_tests_pass(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);

        foreach (var receipt in new[]
                 {
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"lint_passed":null,"checks_absent":["lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["lint","lint"]}""",
                     """{"status":"succeeded","tests_passed":true,"checks_absent":["build","lint"]}""",
                 })
        {
            var (outcome, next) = AdvanceCycle(state, receipt);
            outcome.Should().Be(W.OutcomeSucceeded, receipt);
            next.Stage.Should().Be(isChild ? DesktopCyclePolicy.Complete : DesktopCyclePolicy.Sync, receipt);
        }
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_lint_false_with_absent_is_needs_revision(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        const string receipt = """{"status":"succeeded","tests_passed":true,"lint_passed":false,"checks_absent":["lint"]}""";

        var (outcome, next) = AdvanceCycle(state, receipt);
        outcome.Should().Be(W.OutcomeNeedsRevision);
        next.Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_lint_true_with_absent_contradiction_counts_as_failed(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        const string receipt = """{"status":"succeeded","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}""";

        var (outcome, next) = AdvanceCycle(state, receipt);
        outcome.Should().Be(W.OutcomeFailed);
        next.Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [TestCase(false, DesktopCyclePolicy.RootWorkflowId)]
    [TestCase(true, DesktopCyclePolicy.ChildWorkflowId)]
    public void DesktopCycle_verify_tests_missing_with_everything_else_absent_still_fails(bool isChild, string workflowId)
    {
        var state = CycleAt(DesktopCyclePolicy.Verify, isChild);
        const string receipt = """{"status":"succeeded","checks_absent":["build","lint","typecheck"]}""";

        var (outcome, next) = AdvanceCycle(state, receipt);
        outcome.Should().Be(W.OutcomeFailed);
        next.Stage.Should().Be(DesktopCyclePolicy.Repair);
    }

    [Test]
    public void Unaccepted_check_name_changes_nothing_and_leaves_check_missing()
    {
        // Step without accepts_checks_absent (e.g. step that does not accept lint as absent)
        const string stepWithoutAccepts = """{"stage_id":"verify","exact_calls":[{"type":"verify_gate","gate_id":"verify","required_checks":["build","test","lint"]}]}""";
        var required = W.RequiredFlagsFor(stepWithoutAccepts, DesktopCyclePolicy.RootWorkflowId);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""", required, DesktopChecksAbsent.ReadIssuedFromStep(stepWithoutAccepts))
            .Should().Be(W.OutcomeFailed);

        // Step that accepts only build, not lint
        const string stepAcceptsBuildOnly = """{"stage_id":"verify","accepts_checks_absent":["build"],"exact_calls":[{"type":"verify_gate","gate_id":"verify","required_checks":["build","test","lint"]}]}""";
        var requiredBuildOnly = W.RequiredFlagsFor(stepAcceptsBuildOnly, DesktopCyclePolicy.RootWorkflowId);
        W.OutcomeForReceipt("""{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""", requiredBuildOnly, DesktopChecksAbsent.ReadIssuedFromStep(stepAcceptsBuildOnly))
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
        const string verifyReceipt = """{"status":"succeeded","tests_passed":true,"checks_absent":["build","lint","typecheck"]}""";
        (_, s) = AdvanceCycle(s, verifyReceipt);
        // Only build and lint were accepted by desktop-issue-cycle verify.
        s.ChecksAbsent.Should().Equal("build", "lint");

        const string syncOk = """{"status":"succeeded","changed":false}""";
        (_, s) = AdvanceCycle(s, syncOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Review);
        DesktopCyclePolicy.StepFor(s).Brief.Should().Contain("This project has no build or lint command.");
    }

    [Test]
    public void Issue_cycle_review_brief_reflects_the_latest_verification()
    {
        var s = CycleAt(DesktopCyclePolicy.Verify);

        // First verify: lint is absent
        const string firstVerify = """{"status":"succeeded","tests_passed":true,"checks_absent":["lint"]}""";
        (_, s) = AdvanceCycle(s, firstVerify);
        s = DesktopCyclePolicy.Deserialize(DesktopCyclePolicy.Serialize(s));
        s.Stage.Should().Be(DesktopCyclePolicy.Sync);

        // Sync unchanged -> Review
        const string syncOk = """{"status":"succeeded","changed":false}""";
        (_, s) = AdvanceCycle(s, syncOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Review);

        var reviewBrief = DesktopCyclePolicy.StepFor(s).Brief;
        reviewBrief.Should().Contain("This project has no lint command.");
        reviewBrief.Should().NotContain("lint passed");

        // Review requests changes -> Implement -> Verify (now with lint_passed: true, no checks_absent)
        const string reviewReject = """{"status":"succeeded","review_approved":false,"notes":"Add a linter."}""";
        (_, s) = AdvanceCycle(s, reviewReject);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);

        const string implOk = """{"status":"succeeded","action_outcome":"done"}""";
        (_, s) = AdvanceCycle(s, implOk);
        s.Stage.Should().Be(DesktopCyclePolicy.Verify);

        const string secondVerify = """{"status":"succeeded","tests_passed":true,"lint_passed":true}""";
        (_, s) = AdvanceCycle(s, secondVerify);
        s = DesktopCyclePolicy.Deserialize(DesktopCyclePolicy.Serialize(s));
        s.Stage.Should().Be(DesktopCyclePolicy.Sync);

        (_, s) = AdvanceCycle(s, syncOk);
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

    private static async Task<(int Status, string Body)> PostEvaluateRawAsync(TestCell cell, InternalCellDirectiveResponse at, string receiptJson, CellPool pool = CellPool.Desktop)
    {
        var caller = Caller(pool);
        var callerJson = BrainCellWire.Serialize(caller);
        var payload = $$"""
            {
              "run_id": "run",
              "caller": {{callerJson}},
              "elsa_instance_id": "{{at.ElsaInstanceId}}",
              "bookmark_token": "{{at.BookmarkToken}}",
              "kind": "gate",
              "autonomy": "guided",
              "receipt": {{receiptJson}}
            }
            """;
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Items[BrainCellAuthFilter.BodyItem] = Encoding.UTF8.GetBytes(payload);
        http.Items[BrainCellAuthFilter.TenantItem] = caller.TenantId;
        using var scope = cell.Services.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        await (await BrainCellEndpoints.Evaluate(http, bridge, new BrainCellOptions { Pool = pool }, default)).ExecuteAsync(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));
    }

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task Bookmark_saved_by_engine_28_keeps_plain_engine_27_required_flags()
    {
        // RequiredFlagsFor keeps plain engine-27 flags with no synthetic token.
        var verifyJson = DesktopCyclePolicy.StepJsonFor(CycleAt(DesktopCyclePolicy.Verify));
        W.RequiredFlagsFor(verifyJson, DesktopCyclePolicy.RootWorkflowId)
            .Should().Equal(W.FlagTestsPassed, W.FlagLintPassed);

        var flow = SampleSubFlows.File("verify-flags", Flow("", S("v", """ "call": {"type": "verify_gate", "checks": ["build", "tests", "lint"]} """, "bookkeeping"), S("after")));
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { flow });
        var startReq = StartRequest("verify-flags", CellPool.Saas);
        startReq.Capabilities!.Add(BrainCellCapabilities.CallsAndFill);
        var started = await cell.Bridge(b => b.StartAsync(startReq, default));
        started.Ok.Should().BeTrue(started.Error);
        var runtime = cell.Services.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync(started.Value!.ElsaInstanceId);
        var state = await client.ExportStateAsync();
        var stateJson = JsonSerializer.Serialize(state);
        stateJson.Should().Contain("tests_passed,lint_passed");
        stateJson.Should().NotContain("lint_passed|absent");
    }

    [Test, Category(ElsaRuntimeHarness.Category)]
    public async Task Step_issued_without_announcement_behaves_unchanged_in_cycle_and_catalog()
    {
        // A step suspended by engine 27 (no accepts_checks_absent in its directive StepJson)
        // resumed on engine 28 keeps engine 27 behaviour: no absence recorded, no contradiction, no note.
        var flow = SampleSubFlows.File("verify-e27", Flow("", S("v", """ "proof_kind": "tests_and_lint", "max_retries": 0 """), S("after")));
        await using var cell = await BuildCellAsync(CellPool.Saas, new[] { flow });
        var started = await cell.Bridge(b => b.StartAsync(StartRequest("verify-e27", CellPool.Saas), default));
        started.Ok.Should().BeTrue();
        var at = started.Value!;

        // Rewrite the persisted directive's StepJson to strip accepts_checks_absent (as engine 27 wrote it).
        var runtime = cell.Services.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync(at.ElsaInstanceId);
        var state = await client.ExportStateAsync();
        var dir = DesktopStepMailbox.Read(state.Properties[DesktopStepMailbox.DirectiveProperty])!;
        var strippedStep = JsonNode.Parse(dir.StepJson!)!.AsObject();
        strippedStep.Remove("accepts_checks_absent");
        state.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir with { StepJson = strippedStep.ToJsonString() });
        await client.ImportStateAsync(state);

        // With lint_passed: true and checks_absent: ["lint"], an engine-27 step sees NO contradiction and passes.
        var (status, body) = await PostNextStepRawAsync(cell, at, "v",
            """{"status":"succeeded","executed_role":"developer","tests_passed":true,"lint_passed":true,"checks_absent":["lint"]}""",
            CellPool.Saas);
        status.Should().Be(200, body);
        body.Should().Contain("\"stage_id\":\"after\"", body);

        // Same for desktop-issue-cycle: engine-27 verify step with lint_passed: true + checks_absent: ["lint"]
        // passes without contradiction, records no absence, and adds no note to the review brief.
        await using var desktop = await BuildCellAsync(CellPool.Desktop, BrainFlows.SampleFlowCell.Flows);
        var startReq = StartRequest(DesktopCyclePolicy.RootWorkflowId, CellPool.Desktop);
        startReq.Issue.Labels.Add("tamma:chore");
        var dStart = await desktop.Bridge(b => b.StartAsync(startReq, default));
        dStart.Ok.Should().BeTrue(dStart.Error);
        var atImpl = await desktop.NextAsync(dStart.Value!, DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var atVerify = await desktop.NextAsync(atImpl, DesktopCyclePolicy.Implement, new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done });

        var dRuntime = desktop.Services.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>();
        var dClient = await dRuntime.CreateClientAsync(atVerify.ElsaInstanceId);
        var dState = await dClient.ExportStateAsync();
        var dDir = DesktopStepMailbox.Read(dState.Properties[DesktopStepMailbox.DirectiveProperty])!;
        var dStripped = JsonNode.Parse(dDir.StepJson!)!.AsObject();
        dStripped.Remove("accepts_checks_absent");
        dState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dDir with { StepJson = dStripped.ToJsonString() });
        await dClient.ImportStateAsync(dState);

        var atSync = await desktop.NextAsync(atVerify, DesktopCyclePolicy.Verify,
            new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true, ChecksAbsent = new List<string> { "lint" } });
        atSync.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(DesktopCyclePolicy.Sync);
        var atReview = await desktop.NextAsync(atSync, DesktopCyclePolicy.Sync,
            new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
        var reviewStep = atReview.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step;
        reviewStep.StageId.Should().Be(DesktopCyclePolicy.Review);
        reviewStep.Brief.Should().NotContain("This project has no");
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

        var seventeen = "[" + string.Join(",", Enumerable.Repeat("\"lint\"", 17)) + "]";
        var sixteen = "[" + string.Join(",", Enumerable.Repeat("\"lint\"", 16)) + "]";

        foreach (var bad in new[]
                 {
                     """["tests"]""",
                     """["test"]""",
                     """["lint","tests"]""",
                     """["unknown"]""",
                     """[""]""",
                     """["Lint"]""",
                     """[null]""",
                     """ "lint" """,
                     """{}""",
                     """[1]""",
                     """[{"lint":null}]""",
                     seventeen,
                 })
        {
            var receipt = $$"""{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":{{bad}}}""";
            var (status, body) = await PostNextStepRawAsync(cell, at, "v", receipt, CellPool.Saas);
            status.Should().Be(400, $"next-step {bad}");
            body.Should().Contain("invalid_checks_absent", $"next-step {bad}");

            var (evalStatus, evalBody) = await PostEvaluateRawAsync(cell, at, receipt, CellPool.Saas);
            evalStatus.Should().Be(400, $"evaluate {bad}");
            evalBody.Should().Contain("invalid_checks_absent", $"evaluate {bad}");
        }

        // /evaluate scores and verdicts are unchanged by checks_absent.
        var (baseEvalStatus, baseEvalBody) = await PostEvaluateRawAsync(cell, at,
            """{"status":"succeeded","executed_role":"developer","tests_passed":true}""", CellPool.Saas);
        baseEvalStatus.Should().Be(200);
        var (absentEvalStatus, absentEvalBody) = await PostEvaluateRawAsync(cell, at,
            """{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":["lint"]}""", CellPool.Saas);
        absentEvalStatus.Should().Be(200);
        absentEvalBody.Should().Be(baseEvalBody);

        // null for the whole field counts as absent; 16 entries pass validation on evaluate too.
        var (nullEvalStatus, _) = await PostEvaluateRawAsync(cell, at,
            """{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":null}""", CellPool.Saas);
        nullEvalStatus.Should().Be(200);
        var (sixteenEvalStatus, _) = await PostEvaluateRawAsync(cell, at,
            $$"""{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":{{sixteen}}}""", CellPool.Saas);
        sixteenEvalStatus.Should().Be(200);

        // Step stayed open and accepts 16 duplicate entries.
        var (okStatus, okBody) = await PostNextStepRawAsync(cell, at, "v",
            $$"""{"status":"succeeded","executed_role":"developer","tests_passed":true,"checks_absent":{{sixteen}}}""", CellPool.Saas);
        okStatus.Should().Be(200, okBody);
        okBody.Should().Contain("\"stage_id\":\"after\"");
    }
}
