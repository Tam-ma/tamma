using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Wave 15A — the deterministic evaluator, orc, cycle policy and activity routing.</summary>
[TestFixture]
public class BrainCellDecisionTests
{
    // ── evaluate ────────────────────────────────────────────────────────

    private static readonly IssueContext ClearIssue = new()
    {
        Title = "Add a CSV export to the reports page",
        Summary = "Users must be able to download the current report as CSV. Expected: one button, all visible columns, UTF-8.",
    };

    [Test]
    public void Ambiguity_ClearIssue_Passes_AndProceedsAutonomously()
    {
        var r = BrainCellEvaluator.Evaluate(EvaluateKind.Ambiguity, AutonomyLevel.Autonomous, null, null, ClearIssue);
        r.Verdict.Should().Be(GateVerdict.Pass);
        r.Score.Should().Be(1f);
        r.ProceedAutonomously.Should().BeTrue();
        r.Findings.Should().BeEmpty();
        r.ProtocolVersion.Should().Be("v1");
    }

    [Test]
    public void Ambiguity_VagueIssue_Escalates_WithFindings()
    {
        var vague = new IssueContext { Title = "fix it", Summary = "" };
        var r = BrainCellEvaluator.Evaluate(EvaluateKind.Ambiguity, AutonomyLevel.Autonomous, vague, null, ClearIssue);
        r.Verdict.Should().Be(GateVerdict.Escalate);
        r.ProceedAutonomously.Should().BeFalse();
        r.Findings.Select(f => f.Code).Should().Contain(new[] { "title_too_short", "missing_summary", "vague_language" });
    }

    [Test]
    public void Supervised_NeverProceedsAutonomously()
        => BrainCellEvaluator.Evaluate(EvaluateKind.Ambiguity, AutonomyLevel.Supervised, null, null, ClearIssue)
            .ProceedAutonomously.Should().BeFalse();

    [Test]
    public void Gate_FailingTests_Revises()
    {
        var r = BrainCellEvaluator.Evaluate(EvaluateKind.Gate, AutonomyLevel.Autonomous, null,
            new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, Documents = { Doc(DocumentKind.TestReport) } },
            ClearIssue);
        r.Verdict.Should().Be(GateVerdict.Revise);
        r.Findings.Select(f => f.Code).Should().Contain("tests_failed");
    }

    [Test]
    public void Gate_CleanReceipt_Passes()
        => BrainCellEvaluator.Evaluate(EvaluateKind.Gate, AutonomyLevel.Guided, null,
                new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true, Documents = { Doc(DocumentKind.TestReport) } },
                ClearIssue)
            .Should().Match<EvaluateResponse>(r => r.Verdict == GateVerdict.Pass && r.ProceedAutonomously);

    [Test]
    public void Gate_BlockedReceipt_Escalates()
        => BrainCellEvaluator.Evaluate(EvaluateKind.Gate, AutonomyLevel.Autonomous, null,
                new StepReceipt { Status = ReceiptStatus.Blocked }, ClearIssue)
            .Verdict.Should().Be(GateVerdict.Escalate);

    [Test]
    public void PlanCritique_WithoutAPlanDocument_Escalates()
        => BrainCellEvaluator.Evaluate(EvaluateKind.PlanCritique, AutonomyLevel.Autonomous, null,
                new StepReceipt { Status = ReceiptStatus.Succeeded, Documents = { Doc(DocumentKind.Patch) } }, ClearIssue)
            .Should().Match<EvaluateResponse>(r => r.Verdict == GateVerdict.Escalate && r.Findings.Any(f => f.Code == "missing_plan"));

    [Test]
    public void PlanCritique_SummarisedPlan_Passes()
        => BrainCellEvaluator.Evaluate(EvaluateKind.PlanCritique, AutonomyLevel.Autonomous, null,
                new StepReceipt { Status = ReceiptStatus.Succeeded, Documents = { Doc(DocumentKind.Plan) } }, ClearIssue)
            .Verdict.Should().Be(GateVerdict.Pass);

    [Test]
    public void Evaluate_IsDeterministic()
    {
        var a = BrainCellWire.Serialize(BrainCellEvaluator.Evaluate(EvaluateKind.Ambiguity, AutonomyLevel.Guided, null, null, ClearIssue));
        var b = BrainCellWire.Serialize(BrainCellEvaluator.Evaluate(EvaluateKind.Ambiguity, AutonomyLevel.Guided, null, null, ClearIssue));
        a.Should().Be(b);
    }

    // ── orc ─────────────────────────────────────────────────────────────

    [Test]
    public void Orc_Review_AvoidsThePreviousProvider_CrossProviderReview()
    {
        var r = BrainCellOrc.Decide("review", BrainRole.Reviewer, ModelTier.Frontier,
            new List<ProviderOffer> { Offer("anthropic", ModelTier.Frontier, 1f), Offer("openai", ModelTier.Frontier, 2f) },
            budget: null, previousProvider: "anthropic");

        r.Selection!.Provider.Should().Be("openai");
        r.Fallbacks.Should().NotContain(f => f.Provider == "anthropic");
        r.RationaleCode.Should().Be("cross_provider_review");
    }

    [Test]
    public void Orc_Review_WithOnlyThePreviousProvider_SaysSo()
    {
        var r = BrainCellOrc.Decide("review", BrainRole.Reviewer, ModelTier.Frontier,
            new List<ProviderOffer> { Offer("anthropic", ModelTier.Frontier, 1f) }, null, "Anthropic");
        r.Selection!.Provider.Should().Be("anthropic");
        r.RationaleCode.Should().Be("cross_provider_unavailable");
    }

    [Test]
    public void Orc_NonReview_KeepsTheCheapestProvider_EvenIfItWasPrevious()
        => BrainCellOrc.Decide("implement", BrainRole.Implementer, ModelTier.Balanced,
                new List<ProviderOffer> { Offer("anthropic", ModelTier.Balanced, 1f), Offer("openai", ModelTier.Balanced, 2f) },
                null, "anthropic")
            .Selection!.Provider.Should().Be("anthropic");

    [Test]
    public void Orc_Budget_MovesTheTier_AndSkipsUnhealthyProviders()
    {
        var providers = new List<ProviderOffer>
        {
            new() { Provider = "cheap", Healthy = false, Models = Offer("cheap", ModelTier.Balanced, 0.5f).Models },
            Offer("ok", ModelTier.Balanced, 1f),
            Offer("big", ModelTier.Frontier, 3f),
        };
        var economy = BrainCellOrc.Decide("plan", BrainRole.Planner, ModelTier.Frontier, providers, BudgetHint.Economy, null);
        economy.Tier.Should().Be(ModelTier.Balanced);
        economy.Selection!.Provider.Should().Be("ok", "unhealthy providers are never selected");

        var premium = BrainCellOrc.Decide("implement", BrainRole.Implementer, ModelTier.Balanced, providers, BudgetHint.Premium, null);
        premium.Tier.Should().Be(ModelTier.Frontier);
        premium.Selection!.Provider.Should().Be("big");
    }

    [Test]
    public void Orc_NoProviderAtTheTier_FallsBackToTheNearestTier()
    {
        var r = BrainCellOrc.Decide("verify", BrainRole.Tester, ModelTier.Fast,
            new List<ProviderOffer> { Offer("p", ModelTier.Balanced, 1f) }, null, null);
        r.Selection!.Tier.Should().Be(ModelTier.Balanced);
        r.RationaleCode.Should().Be("tier_fallback");
    }

    [Test]
    public void Orc_NoProviders_ReturnsNoSelection()
    {
        var r = BrainCellOrc.Decide("plan", BrainRole.Planner, ModelTier.Frontier, new List<ProviderOffer>(), null, null);
        r.Selection.Should().BeNull();
        r.RationaleCode.Should().Be("no_eligible_provider");
        BrainCellWire.Serialize(r).Should().NotContain("\"selection\"", "None is omitted like serde");
    }

    // ── cycle policy ────────────────────────────────────────────────────

    [TestCase(new string[0], 0)]
    [TestCase(new[] { "bug" }, 0)]
    [TestCase(new[] { "fanout" }, 2)]
    [TestCase(new[] { "Epic" }, 2)]
    [TestCase(new[] { "fanout:5" }, 5)]
    [TestCase(new[] { "fanout:99" }, 8)]
    [TestCase(new[] { "fanout:1" }, 2)]
    public void FanOutWidth_IsOptInByLabel(string[] labels, int width)
        => DesktopCyclePolicy.FanOutWidthFor(labels).Should().Be(width);

    [Test]
    public void VerifyAndRepair_ShareOneBudget_SoTheLoopEnds()
    {
        var s = DesktopCyclePolicy.Initial("{\"title\":\"t\"}", isChild: true) with { Stage = DesktopCyclePolicy.Verify };
        var stages = new List<string>();
        for (var i = 0; i < 20 && !s.IsTerminal; i++)
        {
            s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, null);
            if (s.Stage == DesktopCyclePolicy.Repair)
                s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, null);
            stages.Add(s.Stage);
        }
        s.Stage.Should().Be(DesktopCyclePolicy.Escalate);
        s.ReasonCode.Should().Be("retries_exhausted");
        DesktopCyclePolicy.TerminalDirective(s).StageId.Should().Be("verify");
    }

    [Test]
    public void FailedOutcome_PausesForDecision_AndEscalatesAsStepFailed_OnAbort()
    {
        var s = DesktopCyclePolicy.Initial("{\"title\":\"t\"}", isChild: false);
        for (var i = 0; i <= DesktopCyclePolicy.MaxRetriesFor("plan"); i++)
            s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeFailed, null);
        s.PendingWait.Should().NotBeNull();
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.OriginalReasonCode.Should().Be("step_failed");

        var aborted = DesktopCyclePolicy.ApplyHumanResponse(s, timedOut: false, choice: "abort", answer: null);
        aborted.Stage.Should().Be(DesktopCyclePolicy.Escalate);
        aborted.ReasonCode.Should().Be("step_failed");
    }

    [Test]
    public void StepBudget_Halts()
    {
        var s = DesktopCyclePolicy.Initial("{\"title\":\"t\"}", isChild: false) with { Steps = DesktopCyclePolicy.MaxSteps };
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Halt);
        DesktopCyclePolicy.TerminalDirective(s).Kind.Should().Be(DesktopDirectiveKinds.Halt);
        DesktopCyclePolicy.ChildOutcomeOf(s).Should().Be("halted");
    }

    [Test]
    public void ChildCycle_SkipsPlanAndReview()
    {
        var s = DesktopCyclePolicy.Initial("{\"title\":\"part 1\"}", isChild: true);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);
        DesktopCyclePolicy.FanOutJsonFor(s).Should().BeNull("children never fan out again");
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Complete);
    }

    [Test]
    public void EveryStep_StaysInsideTheGatewayBounds()
    {
        var s = DesktopCyclePolicy.Initial(
            BrainCellWire.Serialize(new IssueContext { Title = new string('t', 256), Summary = new string('s', 4_000) }), isChild: false);
        foreach (var stage in new[] { "plan", "implement", "verify", "repair", "review", "push", "open_pr", "merge" })
        {
            var step = DesktopCyclePolicy.StepFor(s with { Stage = stage, IsRevision = true, LastNotes = new string('n', 2_000) });
            step.Brief.Length.Should().BeLessThanOrEqualTo(32_000);
            step.AcceptanceChecks.Count.Should().BeLessThanOrEqualTo(32);
            step.ExactCalls.Count.Should().BeLessThanOrEqualTo(16);
            step.MaxRetries.Should().BeLessThanOrEqualTo(10);
            BrainCellOptions.IsValidCellId(step.StageId).Should().BeTrue("stage ids must pass is_valid_id");
        }
    }

    // ── activity routing ────────────────────────────────────────────────

    [TestCase("{\"status\":\"succeeded\"}", "Succeeded")]
    [TestCase("{\"status\":\"succeeded\",\"tests_passed\":true}", "Succeeded")]
    [TestCase("{\"status\":\"succeeded\",\"tests_passed\":false}", "NeedsRevision")]
    [TestCase("{\"status\":\"succeeded\",\"lint_passed\":false}", "NeedsRevision")]
    [TestCase("{\"status\":\"succeeded\",\"review_approved\":false}", "NeedsRevision")]
    [TestCase("{\"status\":\"needs_revision\"}", "NeedsRevision")]
    [TestCase("{\"status\":\"failed\"}", "Failed")]
    [TestCase("{\"status\":\"blocked\"}", "Blocked")]
    [TestCase("{\"status\":\"succeeded\",\"action_outcome\":\"done\",\"action_key\":\"push\"}", "Succeeded")]
    [TestCase("{\"status\":\"blocked\",\"action_outcome\":\"needs_approval\",\"action_key\":\"merge\"}", "NeedsApproval")]
    [TestCase("{\"status\":\"blocked\",\"action_outcome\":\"denied\",\"action_key\":\"merge\"}", "Denied")]
    [TestCase("{\"status\":\"weird\"}", "Failed")]
    [TestCase("not json", "Failed")]
    [TestCase("", "Failed")]
    public void ReceiptRouting_IsFailClosed(string receipt, string outcome)
        => WaitForDesktopStepActivity.OutcomeForReceipt(receipt).Should().Be(outcome);

    [Test]
    public void FanInRouting_RequiresEveryExpectedChildCompleted()
    {
        var expected = new[] { "a", "b" };
        var ok = new[] { new DesktopChildResult("b", "completed"), new DesktopChildResult("a", "completed") };
        WaitForDesktopStepActivity.OutcomeForFanIn(null, ok, expected).Should().Be("Succeeded");
        WaitForDesktopStepActivity.OutcomeForFanIn(null, ok.Take(1).ToList(), expected).Should().Be("Failed");
        WaitForDesktopStepActivity.OutcomeForFanIn(null,
            new[] { new DesktopChildResult("a", "completed"), new DesktopChildResult("b", "halted") }, expected).Should().Be("Blocked");
        WaitForDesktopStepActivity.OutcomeForFanIn(null,
            new[] { new DesktopChildResult("a", "completed"), new DesktopChildResult("b", "escalated") }, expected).Should().Be("Failed");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static DocumentSummary Doc(DocumentKind kind)
        => new() { Kind = kind, Sha256 = new string('a', 64), ByteLen = 42, Summary = "summary" };

    private static ProviderOffer Offer(string provider, ModelTier tier, float cost)
        => new() { Provider = provider, Models = new() { new ModelOffer { ModelId = $"{provider}-{tier}".ToLowerInvariant(), Tier = tier, CostWeight = cost } } };
}

[TestFixture]
public class BrainCellInstanceLocksTests
{
    [Test]
    public async Task Locks_SerialisePerInstance_AndAreRemovedWhenReleased()
    {
        var locks = new BrainCellInstanceLocks();
        var first = await locks.AcquireAsync("i1", CancellationToken.None);
        var second = locks.AcquireAsync("i1", CancellationToken.None);
        var other = await locks.AcquireAsync("i2", CancellationToken.None);

        second.IsCompleted.Should().BeFalse("the same instance is serialised");
        locks.Count.Should().Be(2);

        first.Dispose();
        (await second).Dispose();
        other.Dispose();
        locks.Count.Should().Be(0, "unused entries are dropped");
    }

    [Test]
    public async Task CancelledWait_DoesNotLeakAnEntry()
    {
        var locks = new BrainCellInstanceLocks();
        var held = await locks.AcquireAsync("i1", CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var waiting = locks.AcquireAsync("i1", cts.Token);
        cts.Cancel();
        var act = async () => await waiting;
        await act.Should().ThrowAsync<OperationCanceledException>();
        held.Dispose();
        locks.Count.Should().Be(0);
    }
}
