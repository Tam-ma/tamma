using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A succeeded Desktop receipt passes only with the pass flags its step asks for (audit item 9).
/// The receipts below are the ones today's Desktop client sends: its verify gate reports
/// tests_passed and lint_passed for the checks it ran, a reviewer turn reports review_approved,
/// and a fan-in parent receipt carries only its status.
/// </summary>
[TestFixture]
public class DesktopReceiptFlagsTests
{
    private const string Ok = "{\"status\":\"succeeded\"}";
    private const string VerifyOk = "{\"status\":\"succeeded\",\"tests_passed\":true,\"lint_passed\":true}";
    private const string ReviewOk = "{\"status\":\"succeeded\",\"review_approved\":true}";

    private static DesktopCycleState CycleAt(string stage)
        => DesktopCyclePolicy.Initial("{\"title\":\"t\",\"labels\":[\"tamma:chore\"]}", isChild: false, protocolVersion: "v2") with { Stage = stage };

    private static IReadOnlyList<string> FlagsFor(string stage) => W.RequiredFlagsFor(DesktopCyclePolicy.StepJsonFor(CycleAt(stage)));

    // ── which flags each stage asks for ─────────────────────────────────

    [Test]
    public void Verify_AsksForTestsAndLint() => FlagsFor(DesktopCyclePolicy.Verify).Should().Equal(W.FlagTestsPassed, W.FlagLintPassed);

    [Test]
    public void Review_AsksForApproval() => FlagsFor(DesktopCyclePolicy.Review).Should().Equal(W.FlagReviewApproved);

    [TestCase(DesktopCyclePolicy.Plan)]
    [TestCase(DesktopCyclePolicy.Implement)]
    [TestCase(DesktopCyclePolicy.Repair)]
    [TestCase(DesktopCyclePolicy.Sync)]
    [TestCase(DesktopCyclePolicy.Accept)]
    [TestCase(DesktopCyclePolicy.Push)]
    [TestCase(DesktopCyclePolicy.OpenPr)]
    [TestCase(DesktopCyclePolicy.Merge)]
    public void StagesThatRunNoCheck_AskForNoFlag(string stage) => FlagsFor(stage).Should().BeEmpty();

    [Test]
    public void LintIsAskedOnlyWhenTheGateRunsIt()
    {
        const string step = """{"stage_id":"verify","exact_calls":[{"type":"verify_gate","gate_id":"verify","required_checks":["build","test"]}]}""";
        W.RequiredFlagsFor(step).Should().Equal(W.FlagTestsPassed);
        W.OutcomeForReceipt("{\"status\":\"succeeded\",\"tests_passed\":true}", W.RequiredFlagsFor(step)).Should().Be(W.OutcomeSucceeded);
    }

    [Test]
    public void TheCodingVerifyStep_AsksForTestsAndLintToo()
    {
        var coding = DesktopCodingPolicy.Initial("{\"title\":\"t\",\"labels\":[\"tamma:feature\"]}", isChild: true, protocolVersion: "v2")
            with { Stage = DesktopCodingPolicy.Verify };
        W.RequiredFlagsFor(BrainCellWire.Serialize(DesktopCodingPolicy.StepFor(coding)))
            .Should().Equal(W.FlagTestsPassed, W.FlagLintPassed);
    }

    // ── verify ──────────────────────────────────────────────────────────

    [TestCase("{\"status\":\"succeeded\"}")]
    [TestCase("{\"status\":\"succeeded\",\"lint_passed\":true}")]
    [TestCase("{\"status\":\"succeeded\",\"tests_passed\":true}")]
    [TestCase("{\"status\":\"succeeded\",\"tests_passed\":null,\"lint_passed\":true}")]
    public void Verify_WithAMissingFlag_IsNotAPass(string receipt)
        => W.OutcomeForReceipt(receipt, FlagsFor(DesktopCyclePolicy.Verify)).Should().Be(W.OutcomeFailed);

    [Test]
    public void Verify_WithFailingTests_IsARevision()
        => W.OutcomeForReceipt("{\"status\":\"succeeded\",\"tests_passed\":false}", FlagsFor(DesktopCyclePolicy.Verify))
            .Should().Be(W.OutcomeNeedsRevision);

    [Test]
    public void Verify_WithBothFlagsTrue_Passes()
        => W.OutcomeForReceipt(VerifyOk, FlagsFor(DesktopCyclePolicy.Verify)).Should().Be(W.OutcomeSucceeded);

    [Test]
    public void Verify_WithoutFlags_DoesNotReachSync()
    {
        var s = DesktopCyclePolicy.Advance(CycleAt(DesktopCyclePolicy.Verify),
            W.OutcomeForReceipt(Ok, FlagsFor(DesktopCyclePolicy.Verify)), Ok);
        s.Stage.Should().Be(DesktopCyclePolicy.Repair, "an unproven verify is not done");
    }

    // ── review ──────────────────────────────────────────────────────────

    [Test]
    public void Review_WithoutApproval_IsNotAPass()
    {
        W.OutcomeForReceipt(Ok, FlagsFor(DesktopCyclePolicy.Review)).Should().Be(W.OutcomeFailed);
        var s = DesktopCyclePolicy.Advance(CycleAt(DesktopCyclePolicy.Review), W.OutcomeForReceipt(Ok, FlagsFor(DesktopCyclePolicy.Review)), Ok);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement, "an unapproved review never reaches accept or delivery");
    }

    [Test]
    public void Review_Rejected_IsARevision()
        => W.OutcomeForReceipt("{\"status\":\"succeeded\",\"review_approved\":false}", FlagsFor(DesktopCyclePolicy.Review))
            .Should().Be(W.OutcomeNeedsRevision);

    [Test]
    public void Review_Approved_Passes()
        => W.OutcomeForReceipt(ReviewOk, FlagsFor(DesktopCyclePolicy.Review)).Should().Be(W.OutcomeSucceeded);

    // ── stages that run no check keep routing on status ─────────────────

    [TestCase(DesktopCyclePolicy.Plan)]
    [TestCase(DesktopCyclePolicy.Implement)]
    [TestCase(DesktopCyclePolicy.Sync)]
    public void StagesThatRunNoCheck_PassOnStatus(string stage)
        => W.OutcomeForReceipt(Ok, FlagsFor(stage)).Should().Be(W.OutcomeSucceeded);

    [Test]
    public void ANonSucceededStatus_IsUnchangedByTheFlags()
    {
        W.OutcomeForReceipt("{\"status\":\"blocked\"}", FlagsFor(DesktopCyclePolicy.Verify)).Should().Be(W.OutcomeBlocked);
        W.OutcomeForReceipt("{\"status\":\"needs_revision\"}", FlagsFor(DesktopCyclePolicy.Review)).Should().Be(W.OutcomeNeedsRevision);
    }

    // ── fan-in ──────────────────────────────────────────────────────────

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void FanIn_WithAnEmptyParentReceipt_IsNotAPass(string? receipt)
        => W.OutcomeForFanIn(receipt, new[] { new DesktopChildResult("a", "completed") }, new[] { "a" }).Should().Be(W.OutcomeFailed);

    [Test]
    public void FanIn_WithTheClientsStatusOnlyReceipt_Passes()
        => W.OutcomeForFanIn(Ok, new[] { new DesktopChildResult("a", "completed") }, new[] { "a" }).Should().Be(W.OutcomeSucceeded);
}
