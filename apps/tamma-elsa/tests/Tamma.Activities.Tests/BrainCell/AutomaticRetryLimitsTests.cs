using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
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
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using L = Tamma.ElsaServer.BrainCell.DesktopLoopSettle;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using R = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;
using T = Tamma.ElsaServer.BrainCell.DesktopTriagePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Issue #910 (rules 1–4):
/// <list type="number">
///   <item><c>same_result_after_answer</c> is for the person only in coding, debug, requirements and triage too.</item>
///   <item>Requirements notices the same result right after an answer and asks the person.</item>
///   <item>An automatic retry keeps the counts for every client; only the person's retry resets them. Changing results can be retried again; the same result goes to the person.</item>
///   <item>Runs started before this change keep their old behaviour.</item>
/// </list>
/// </summary>
[TestFixture]
public class AutomaticRetryLimitsTests
{
    private static string Failed(string notes = "boom") => "{\"status\":\"failed\",\"notes\":\"" + notes + "\"}";

    // ── Rule 1: OnlyAPersonAnswers & HandOver (no 400 to released Desktops) ──

    [TestCase(P.RootWorkflowId)]
    [TestCase(P.ChildWorkflowId)]
    [TestCase(C.WorkflowId)]
    [TestCase(D.WorkflowId)]
    [TestCase(R.WorkflowId)]
    [TestCase(T.WorkflowId)]
    public void Same_result_after_answer_is_not_rejected_with_hard_400_via_OnlyAPersonAnswers(string workflowId)
    {
        // Released Desktops v0.1.70-v0.1.76 get stuck on HTTP 400; PersonOnly waits are handed over instead.
        P.OnlyAPersonAnswers(workflowId, P.SameResultAfterAnswer).Should().BeFalse();
    }

    [Test]
    public void Same_result_after_person_answer_allows_one_orchestrator_retry_then_person_and_different_result_resets()
    {
        var asked = ReqFailAssessUntilAsked(R.Initial());
        var afterPerson = R.ApplyHumanResponse(asked, false, R.ChoiceRetry, L.ByPerson);
        afterPerson.Attempts.Should().BeEmpty();
        afterPerson.SameResultAutoAnswered.Should().BeNull();

        // Same result after person's answer -> Orchestrator may answer once (AutomaticRound = true, PersonOnly = false).
        var same1 = R.Advance(afterPerson, W.OutcomeFailed, Failed("still broken"));
        same1.PendingWait!.ReasonCode.Should().Be(R.SameResultAfterAnswer);
        same1.PendingWait.PersonOnly.Should().BeFalse();
        same1.PendingWait.AutomaticRound.Should().BeTrue();

        // Orchestrator answers once -> counts kept, SameResultAutoAnswered recorded.
        var autoOnce = R.ApplyHumanResponse(same1, false, R.ChoiceRetry, L.ByOrchestrator);
        autoOnce.SameResultAutoAnswered.Should().Be($"{R.Assess}|step_failed");

        // Same result again after Orchestrator's one answer -> PersonOnly = true, AutomaticRound = false.
        var same2 = R.Advance(autoOnce, W.OutcomeFailed, Failed("still broken again"));
        same2.PendingWait!.ReasonCode.Should().Be(R.SameResultAfterAnswer);
        same2.PendingWait.PersonOnly.Should().BeTrue();
        same2.PendingWait.AutomaticRound.Should().BeFalse();

        // Automatic answer on PersonOnly hands the wait over to the person (same wait_id, HandedOver = true).
        var handed = R.ApplyHumanResponse(same2, false, R.ChoiceRetry, L.ByOrchestrator);
        handed.PendingWait.Should().NotBeNull();
        handed.PendingWait!.WaitId.Should().Be(same2.PendingWait.WaitId);
        handed.PendingWait.PersonOnly.Should().BeTrue();
        handed.PendingWait.HandedOver.Should().BeTrue();

        // A different result clears the tracking and starts over.
        var different = R.Advance(autoOnce, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        different.SameResultAutoAnswered.Should().BeNull();
        different.AnsweredResultCode.Should().BeNull();
    }

    [Test]
    public void Blocked_results_are_tracked_across_all_coded_flows_and_never_loop_endlessly()
    {
        // Requirements
        var r1 = R.Advance(R.Initial(), W.OutcomeBlocked, null);
        r1.PendingWait!.ReasonCode.Should().Be("blocked");
        var rAuto = R.ApplyHumanResponse(r1, false, R.ChoiceRetry, L.ByOrchestrator);
        var r2 = R.Advance(rAuto, W.OutcomeBlocked, null);
        r2.PendingWait!.ReasonCode.Should().Be("blocked");
        r2.PendingWait.PersonOnly.Should().BeTrue();
        r2.PendingWait.AutomaticRound.Should().BeFalse();

        // Coding
        var c1 = C.Advance(CodingAtDesign(), W.OutcomeBlocked, null);
        c1.PendingWait!.ReasonCode.Should().Be("blocked");
        c1.PendingWait.AutomaticRound.Should().BeTrue();
        var cAuto = C.ApplyHumanResponse(c1, false, "retry", null, L.ByOrchestrator);
        var c2 = C.Advance(cAuto, W.OutcomeBlocked, null);
        c2.PendingWait!.ReasonCode.Should().Be("blocked");
        c2.PendingWait.PersonOnly.Should().BeTrue();
        c2.PendingWait.AutomaticRound.Should().BeFalse();

        // Debug
        var d1 = D.Advance(DebugAtGather(), W.OutcomeBlocked, null);
        d1.PendingWait!.ReasonCode.Should().Be("blocked");
        d1.PendingWait.AutomaticRound.Should().BeTrue();
        var dAuto = D.ApplyHumanResponse(d1, false, D.ChoiceRetry, null, L.ByOrchestrator);
        var d2 = D.Advance(dAuto, W.OutcomeBlocked, null);
        d2.PendingWait!.ReasonCode.Should().Be("blocked");
        d2.PendingWait.PersonOnly.Should().BeTrue();
        d2.PendingWait.AutomaticRound.Should().BeFalse();

        // Issue cycle
        var p1 = P.Advance(CycleAtImplement(), W.OutcomeBlocked, null);
        p1.PendingWait!.ReasonCode.Should().Be("blocked");
        var pAuto = P.ApplyHumanResponse(p1, false, "retry", null, L.ByOrchestrator);
        var p2 = P.Advance(pAuto, W.OutcomeBlocked, null);
        p2.PendingWait!.ReasonCode.Should().Be("blocked");
        p2.PendingWait.PersonOnly.Should().BeTrue();
        p2.PendingWait.AutomaticRound.Should().BeFalse();
    }

    // ── Desktop Coding ──────────────────────────────────────────────────

    private static DesktopCodingState CodingAtDesign()
        => C.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t" }), isChild: false, protocolVersion: "v2");

    private static DesktopCodingState CodingFailDesignUntilAsked(DesktopCodingState s)
    {
        for (var i = 0; i < C.MaxRetriesFor(s, C.Design); i++) s = C.Advance(s, W.OutcomeFailed, Failed($"try {i}"));
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        return s;
    }

    [Test]
    public void Coding_same_result_after_automatic_retry_goes_to_the_person()
    {
        var asked = CodingFailDesignUntilAsked(CodingAtDesign());
        var retried = C.ApplyHumanResponse(asked, false, "retry", "try another angle", L.ByOrchestrator);
        retried.Attempts[C.Design].Should().Be(C.MaxRetriesFor(asked, C.Design), "automatic retry keeps counts");

        var again = C.Advance(retried, W.OutcomeFailed, Failed("reworded failure"));
        again.PendingWait!.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        again.PendingWait.PersonOnly.Should().BeTrue();
        again.PendingWait.AutomaticRound.Should().BeFalse();
    }

    [Test]
    public void Coding_changing_results_can_be_retried_again_and_counts_stay()
    {
        var asked = CodingFailDesignUntilAsked(CodingAtDesign());
        var retried = C.ApplyHumanResponse(asked, false, "retry", "report the checks", L.ByOrchestrator);
        var before = retried.Attempts[C.Design];

        // Different result: succeeded without design evidence (instead of failed).
        var different = C.Advance(retried, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        different.PendingWait.Should().NotBeNull("counts stayed at the limit so the next failure asks again");
        different.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        different.Attempts[C.Design].Should().Be(before + 1);

        // Orchestrator can retry again as long as results keep changing.
        var retried2 = C.ApplyHumanResponse(different, false, "retry", "try again", L.ByOrchestrator);
        retried2.Attempts[C.Design].Should().Be(before + 1);

        var different2 = C.Advance(retried2, W.OutcomeFailed, Failed("failed again"));
        different2.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        different2.Attempts[C.Design].Should().Be(before + 2);
    }

    [Test]
    public void Coding_persons_retry_starts_the_counts_over()
    {
        var asked = CodingFailDesignUntilAsked(CodingAtDesign() with { DebugRounds = 1, Redesigned = true });
        var answered = C.ApplyHumanResponse(asked, false, "retry", "use CSV writer", L.ByPerson);
        answered.Attempts.Should().BeEmpty();
        answered.DebugRounds.Should().Be(0);
        answered.Redesigned.Should().BeFalse();
    }

    [Test]
    public void Coding_run_from_before_keeps_its_rules()
    {
        var asked = CodingFailDesignUntilAsked(CodingAtDesign());
        var raw = JsonNode.Parse(C.Serialize(asked))!.AsObject();
        raw.Remove("keepCountsOnAutoRetry");
        var old = C.Deserialize(raw.ToJsonString());
        old.KeepCountsOnAutoRetry.Should().BeFalse();

        var retried = C.ApplyHumanResponse(old, false, "retry", "auto", L.ByOrchestrator, keepCounters: false);
        retried.Attempts.Should().BeEmpty("old run without marked_answers reset counts on automatic retry");
    }

    // ── Desktop Debug ───────────────────────────────────────────────────

    private static DesktopDebugState DebugAtGather() => D.Initial() with { Stage = D.Gather };

    private static string DebugEvidenceMissing()
        => DesktopDebugPolicyTests.Receipt(new DebugReceipt { Evidence = D.EvidenceEnough });

    private static DesktopDebugState DebugFailUntilAsked(DesktopDebugState s, string outcome, string? receipt)
    {
        for (var i = 0; i <= D.MaxRetries; i++) s = D.Advance(s, outcome, receipt);
        s.PendingWait.Should().NotBeNull();
        return s;
    }

    [Test]
    public void Debug_same_result_after_automatic_retry_goes_to_the_person()
    {
        var asked = DebugFailUntilAsked(DebugAtGather(), W.OutcomeSucceeded, DebugEvidenceMissing());
        asked.PendingWait!.ReasonCode.Should().Be("evidence_missing");

        var retried = D.ApplyHumanResponse(asked, false, D.ChoiceRetry, null, L.ByOrchestrator);
        retried.Attempts[D.Gather].Should().Be(D.MaxRetries + 1);

        var again = D.Advance(retried, W.OutcomeSucceeded, DebugEvidenceMissing());
        again.PendingWait!.ReasonCode.Should().Be(D.SameResultAfterAnswer);
        again.PendingWait.PersonOnly.Should().BeTrue();
        again.PendingWait.AutomaticRound.Should().BeFalse();
    }

    [Test]
    public void Debug_changing_results_can_be_retried_again_and_counts_stay()
    {
        var asked = DebugFailUntilAsked(DebugAtGather(), W.OutcomeSucceeded, DebugEvidenceMissing());
        var retried = D.ApplyHumanResponse(asked, false, D.ChoiceRetry, null, L.ByOrchestrator);
        var before = retried.Attempts[D.Gather];

        var different = D.Advance(retried, W.OutcomeFailed, Failed("network hiccup"));
        different.PendingWait!.ReasonCode.Should().Be("step_failed");
        different.Attempts[D.Gather].Should().Be(before + 1);

        var retried2 = D.ApplyHumanResponse(different, false, D.ChoiceRetry, null, L.ByOrchestrator);
        retried2.Attempts[D.Gather].Should().Be(before + 1);

        var different2 = D.Advance(retried2, W.OutcomeSucceeded, DebugEvidenceMissing());
        different2.PendingWait!.ReasonCode.Should().Be("evidence_missing");
        different2.Attempts[D.Gather].Should().Be(before + 2);
    }

    [Test]
    public void Debug_persons_retry_starts_the_counts_over()
    {
        var asked = DebugFailUntilAsked(DebugAtGather() with { FixRounds = 2, Rehypothesized = true }, W.OutcomeFailed, Failed());
        var answered = D.ApplyHumanResponse(asked, false, D.ChoiceRetry, null, L.ByPerson);
        answered.Attempts.Should().BeEmpty();
        answered.FixRounds.Should().Be(0);
        answered.Rehypothesized.Should().BeFalse();
    }

    [Test]
    public void Debug_run_from_before_keeps_its_rules()
    {
        var asked = DebugFailUntilAsked(DebugAtGather(), W.OutcomeFailed, Failed());
        var raw = JsonNode.Parse(D.Serialize(asked))!.AsObject();
        raw.Remove("keepCountsOnAutoRetry");
        var old = D.Deserialize(raw.ToJsonString());

        var retried = D.ApplyHumanResponse(old, false, D.ChoiceRetry, null, L.ByOrchestrator, keepCounters: false);
        retried.Attempts.Should().BeEmpty();
    }

    // ── Desktop Requirements ────────────────────────────────────────────

    private static DesktopRequirementsState ReqFailAssessUntilAsked(DesktopRequirementsState s, string outcome = W.OutcomeFailed, string? receipt = null)
    {
        for (var i = 0; i <= R.MaxRetries; i++) s = R.Advance(s, outcome, receipt ?? Failed());
        s.PendingWait!.ReasonCode.Should().Be("step_failed");
        return s;
    }

    [Test]
    public void Requirements_same_result_after_answer_goes_to_the_person_for_both_person_and_orchestrator()
    {
        // After automatic retry
        var asked = ReqFailAssessUntilAsked(R.Initial());
        var autoRetried = R.ApplyHumanResponse(asked, false, R.ChoiceRetry, L.ByOrchestrator);
        autoRetried.Attempts[R.Assess].Should().Be(R.MaxRetries + 1);

        var sameAuto = R.Advance(autoRetried, W.OutcomeFailed, Failed("different text"));
        sameAuto.PendingWait!.ReasonCode.Should().Be(R.SameResultAfterAnswer);
        sameAuto.PendingWait.PersonOnly.Should().BeTrue();
        sameAuto.PendingWait.AutomaticRound.Should().BeFalse();

        // After person's retry, the Orchestrator gets one answer on same_result_after_answer, then person only.
        var personRetried = R.ApplyHumanResponse(sameAuto, false, R.ChoiceRetry, L.ByPerson);
        personRetried.Attempts.Should().BeEmpty("person's retry resets counts");
        var samePerson = R.Advance(personRetried, W.OutcomeFailed, Failed("still failing"));
        samePerson.PendingWait!.ReasonCode.Should().Be(R.SameResultAfterAnswer);
        samePerson.PendingWait.PersonOnly.Should().BeFalse();
        samePerson.PendingWait.AutomaticRound.Should().BeTrue();
    }

    [Test]
    public void Requirements_changing_results_can_be_retried_again_and_counts_stay()
    {
        var asked = ReqFailAssessUntilAsked(R.Initial(), W.OutcomeFailed, Failed());
        var retried = R.ApplyHumanResponse(asked, false, R.ChoiceRetry, L.ByOrchestrator);
        var before = retried.Attempts[R.Assess];

        // Different result: succeeded without verdict (verdict_missing vs step_failed).
        var different = R.Advance(retried, W.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        different.PendingWait!.ReasonCode.Should().Be("step_failed");
        different.Attempts[R.Assess].Should().Be(before + 1);

        var retried2 = R.ApplyHumanResponse(different, false, R.ChoiceRetry, L.ByOrchestrator);
        retried2.Attempts[R.Assess].Should().Be(before + 1);

        // Changing back to step_failed is a different result from verdict_missing.
        var different2 = R.Advance(retried2, W.OutcomeFailed, Failed());
        different2.PendingWait!.ReasonCode.Should().Be("step_failed");
        different2.Attempts[R.Assess].Should().Be(before + 2);
    }

    [Test]
    public void Requirements_success_forgets_the_answered_result()
    {
        var asked = ReqFailAssessUntilAsked(R.Initial());
        var answered = R.ApplyHumanResponse(asked, false, R.ChoiceRetry, L.ByPerson);
        var passed = R.Advance(answered, W.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { Verdict = R.VerdictProceed } }));
        passed.Stage.Should().Be(R.Write);
        passed.AnsweredResultCode.Should().BeNull();
    }

    [Test]
    public void Requirements_run_from_before_keeps_its_rules()
    {
        var asked = ReqFailAssessUntilAsked(R.Initial());
        var raw = JsonNode.Parse(R.Serialize(asked))!.AsObject();
        raw.Remove("keepCountsOnAutoRetry");
        raw.Remove("lastResultCode");
        raw.Remove("answeredResultCode");
        var old = R.Deserialize(raw.ToJsonString());

        var retried = R.ApplyHumanResponse(old, false, R.ChoiceRetry, L.ByOrchestrator);
        retried.Attempts.Should().BeEmpty("old requirements run reset counts on retry");
        var next = R.Advance(retried, W.OutcomeFailed, Failed());
        next.PendingWait.Should().BeNull("old requirements run did not detect same_result_after_answer");
    }

    // ── Desktop Issue Cycle ─────────────────────────────────────────────

    private static DesktopCycleState CycleAtImplement()
        => P.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false, protocolVersion: "v2") with { Stage = P.Implement };

    private static DesktopCycleState CycleFailImplementUntilAsked(DesktopCycleState s)
    {
        var limit = P.MaxRetriesFor(P.Implement) + 1;
        for (var i = 0; i < limit; i++) s = P.Advance(s with { Stage = P.Implement }, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}");
        // First time triggers replan, second time asks.
        for (var i = 0; i < limit; i++) s = P.Advance(s with { Stage = P.Implement }, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}");
        s.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        return s;
    }

    [Test]
    public void Cycle_same_result_after_automatic_retry_goes_to_the_person()
    {
        var asked = CycleFailImplementUntilAsked(CycleAtImplement());
        var retried = P.ApplyHumanResponse(asked, false, "retry", "try again", L.ByOrchestrator);
        retried.Attempts[P.Implement].Should().Be(asked.Attempts[P.Implement]);
        retried.Replanned.Should().BeTrue();

        var again = P.Advance(retried, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}");
        again.PendingWait!.ReasonCode.Should().Be(P.SameResultAfterAnswer);
        again.PendingWait.PersonOnly.Should().BeTrue();
        again.PendingWait.AutomaticRound.Should().BeFalse();
    }

    [Test]
    public void Cycle_changing_results_can_be_retried_again_and_counts_stay()
    {
        var asked = CycleFailImplementUntilAsked(CycleAtImplement());
        var retried = P.ApplyHumanResponse(asked, false, "retry", "fix it", L.ByOrchestrator);
        var before = retried.Attempts[P.Implement];

        // Different result: OutcomeFailed -> implement|step_failed (instead of implement|retries_exhausted).
        var different = P.Advance(retried, W.OutcomeFailed, Failed());
        different.PendingWait!.ReasonCode.Should().Be("step_failed");
        different.Attempts[P.Implement].Should().Be(before + 1);
        different.Replanned.Should().BeTrue();

        var retried2 = P.ApplyHumanResponse(different, false, "retry", "fix again", L.ByOrchestrator);
        retried2.Attempts[P.Implement].Should().Be(before + 1);

        var different2 = P.Advance(retried2, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}");
        different2.PendingWait!.ReasonCode.Should().Be("retries_exhausted");
        different2.Attempts[P.Implement].Should().Be(before + 2);
    }

    [Test]
    public void Cycle_persons_retry_starts_the_counts_over()
    {
        var asked = CycleFailImplementUntilAsked(CycleAtImplement());
        var answered = P.ApplyHumanResponse(asked, false, "retry", "use new library", L.ByPerson);
        answered.Attempts.Should().BeEmpty();
        answered.Replanned.Should().BeFalse();
    }

    [Test]
    public void Cycle_run_from_before_keeps_its_rules()
    {
        var asked = CycleFailImplementUntilAsked(CycleAtImplement());
        var raw = JsonNode.Parse(P.Serialize(asked))!.AsObject();
        raw.Remove("keepCountsOnAutoRetry");
        var old = P.Deserialize(raw.ToJsonString());

        var retried = P.ApplyHumanResponse(old, false, "retry", "auto", L.ByOrchestrator);
        retried.Attempts.Should().BeEmpty();
        retried.Replanned.Should().BeFalse();
    }

    // ── Desktop Triage ──────────────────────────────────────────────────

    private static DesktopTriageState TriageFailUntilAsked(DesktopTriageState s)
    {
        for (var i = 0; i <= T.MaxRetries; i++) s = T.Advance(s, W.OutcomeFailed, Failed());
        s.PendingWait!.ReasonCode.Should().Be("step_failed");
        return s;
    }

    [Test]
    public void Triage_automatic_retry_keeps_counts_and_same_result_goes_to_person()
    {
        var issue = T.SafeIssueJson(new IssueContext { Title = "Bug" });
        var asked = TriageFailUntilAsked(T.Initial(issue, "v2"));
        var retried = T.ApplyHumanResponse(asked, false, "retry", L.ByOrchestrator);
        retried.Attempts[asked.Stage].Should().Be(T.MaxRetries + 1);

        var again = T.Advance(retried, W.OutcomeFailed, Failed());
        again.PendingWait!.ReasonCode.Should().Be(T.SameResultAfterAnswer);

        var different = T.Advance(retried, W.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}");
        different.PendingWait!.ReasonCode.Should().Be("step_failed");
        different.Attempts[asked.Stage].Should().Be(T.MaxRetries + 2);

        var byPerson = T.ApplyHumanResponse(again, false, "retry", L.ByPerson);
        byPerson.Attempts.Should().BeEmpty();

        // Old run keeps its rules.
        var raw = JsonNode.Parse(T.Serialize(asked))!.AsObject();
        raw.Remove("keepCountsOnAutoRetry");
        var old = T.Deserialize(raw.ToJsonString());
        T.ApplyHumanResponse(old, false, "retry", L.ByOrchestrator).Attempts.Should().BeEmpty();
    }
}

/// <summary>Bridge-level tests for #910 on the real Elsa runtime: unmarked and <c>marked_answers</c> clients.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class AutomaticRetryLimitsBridgeTests
{
    private ElsaRuntimeHarness.Host _provider = null!;

    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context() => new() { DeviceId = "dev-1", ThreadId = "thread-1", Origin = RunOrigin.Chat };

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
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
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    private async Task<TResult> Bridge<TResult>(Func<IBrainCellBridgeService, Task<TResult>> run)
    {
        using var scope = _provider.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    [Test]
    public async Task Unmarked_client_same_result_after_automatic_retry_hands_over_with_200_instead_of_400_and_person_answers()
    {
        var start = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-req-910", Caller = Caller, WorkflowId = R.WorkflowId,
            Issue = new IssueContext { Title = "Req" }, ProtocolVersion = "v2", RunContext = Context(),
            // No marked_answers capability (simulates released Desktop v0.1.70-v0.1.76)!
        }, default))).Value!;

        var cur = start;
        for (var i = 0; i <= R.MaxRetries; i++)
        {
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run-req-910", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = (uint)(i + 1), StageId = R.Assess,
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            }, default))).Value!;
        }
        var wait1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be("step_failed");

        // Unmarked client's Orchestrator retries automatically: counts stay.
        var retried = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = wait1.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Same failure right after automatic retry -> same_result_after_answer (PersonOnly = true).
        var same = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = retried.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 10, StageId = R.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
        }, default))).Value!;
        var wait2 = same.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(R.SameResultAfterAnswer);

        // Released Desktop without marked_answers gets 200 OK handover (same wait_id, NOT 400) so it leaves RESPOND and shows the card!
        var handedOver = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = same.ElsaInstanceId,
            BookmarkToken = same.BookmarkToken, WaitId = wait2.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default));
        handedOver.Ok.Should().BeTrue("released Desktops must not get HTTP 400 and wedge in RESPOND");
        var wait3 = handedOver.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait3.WaitId.Should().Be(wait2.WaitId);
        wait3.ReasonCode.Should().Be(R.SameResultAfterAnswer);

        // Once handed over, another automatic answer is refused with 400 (PR #907 invariant).
        var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = handedOver.Value.ElsaInstanceId,
            BookmarkToken = handedOver.Value.BookmarkToken, WaitId = wait3.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("approval_requires_user");

        // Person's retry succeeds and resets counts.
        var byUser = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = handedOver.Value.ElsaInstanceId,
            BookmarkToken = handedOver.Value.BookmarkToken, WaitId = wait3.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        byUser.Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    [Test]
    public async Task Marked_answers_client_still_gets_one_automatic_retry_past_a_blocked_step_without_contradiction()
    {
        var start = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-dbg-blocked", Caller = Caller, WorkflowId = D.WorkflowId,
            Issue = new IssueContext { Title = "Bug" }, ProtocolVersion = "v2", RunContext = Context(),
            Capabilities = new List<string> { BrainCellCapabilities.MarkedAnswers },
        }, default))).Value!;

        var blocked1 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-dbg-blocked", Caller = Caller, ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken, StepSeq = 1, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var wait1 = blocked1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be("blocked");
        wait1.Options.Single(o => o.Id == D.ChoiceRetry).Orchestrator.Should().BeTrue("one automatic retry past blocked");

        var retried = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-dbg-blocked", Caller = Caller, ElsaInstanceId = blocked1.ElsaInstanceId,
            BookmarkToken = blocked1.BookmarkToken, WaitId = wait1.WaitId, Choice = D.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Blocked again at the same stage -> keeps reason "blocked" with PersonOnly = true, AutomaticRound = false.
        var blocked2 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-dbg-blocked", Caller = Caller, ElsaInstanceId = retried.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var wait2 = blocked2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be("blocked");
        wait2.Options.Single(o => o.Id == D.ChoiceRetry).Orchestrator.Should().BeFalse("second blocked goes to the person");

        var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-dbg-blocked", Caller = Caller, ElsaInstanceId = blocked2.ElsaInstanceId,
            BookmarkToken = blocked2.BookmarkToken, WaitId = wait2.WaitId, Choice = D.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("approval_requires_user");
    }

    [Test]
    public async Task Old_parent_and_new_debug_child_agree_on_saved_keep_counts_rule()
    {
        // Start a debug child with PropKeepCountsOnAutoRetry == "false" (what ChildRequestOf stamps for an old parent).
        string childId;
        using (var scope = _provider.CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var childClient = await runtime.CreateClientAsync();
            await childClient.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(D.WorkflowId, Elsa.Common.Models.VersionOptions.Published),
                Input = new Dictionary<string, object> { [DesktopStepMailbox.InputProtocolVersion] = "v2" },
                Properties = new Dictionary<string, object>
                {
                    [DesktopStepMailbox.KeepCountsOnAutoRetryProperty] = "false",
                    [ElsaBrainCellBridgeService.PropTenant] = Caller.TenantId,
                    [ElsaBrainCellBridgeService.PropSeat] = Caller.SeatId,
                    [ElsaBrainCellBridgeService.PropPool] = "desktop",
                    [ElsaBrainCellBridgeService.PropWorkflowId] = D.WorkflowId,
                    [ElsaBrainCellBridgeService.PropRunFormat] = ElsaBrainCellBridgeService.RunFormat,
                    [ElsaBrainCellBridgeService.PropProtocolVersion] = "v2",
                },
            });
            var childState = await childClient.ExportStateAsync();
            childId = childState.Id;
            DesktopStepMailbox.ExtractString(childState.Properties[DesktopStepMailbox.KeepCountsOnAutoRetryProperty]).Should().Be("false");
        }

        // Drive the child to a blocked wait and answer with Auto (no marked_answers): old rule resets attempts & does not track blocked.
        var cur = (await Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-old-parent", Caller = Caller, ElsaInstanceId = childId,
        }, default))).Value!;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-old-parent", Caller = Caller, ElsaInstanceId = childId,
            BookmarkToken = cur.BookmarkToken, StepSeq = 1, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var wait1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.ReasonCode.Should().Be("blocked");

        var retried = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-old-parent", Caller = Caller, ElsaInstanceId = childId,
            BookmarkToken = cur.BookmarkToken, WaitId = wait1.WaitId, Choice = D.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        retried.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Under old rule (KeepCountsOnAutoRetry == false), blocked again is still "blocked" (not same_result_after_answer).
        var blocked2 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-old-parent", Caller = Caller, ElsaInstanceId = childId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 2, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        blocked2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode
            .Should().Be("blocked", "child of old parent initialized KeepCountsOnAutoRetry=false and agrees with parent's saved rule");
    }

    [Test]
    public void Old_issue_cycle_run_keeps_strict_only_a_person_answers_same_result_rule()
    {
        // Round-3 Point 2: runs started before #913 (keepCountsOnAutoRetry = false) keep the older strict rule.
        DesktopCyclePolicy.OnlyAPersonAnswers(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.SameResultAfterAnswer, keepCountsOnAutoRetry: false)
            .Should().BeTrue("old issue-cycle runs reject non-user answers on same_result_after_answer");
        DesktopCyclePolicy.OnlyAPersonAnswers(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.SameResultAfterAnswer, keepCountsOnAutoRetry: true)
            .Should().BeFalse("new runs allow one Orchestrator round then hand over");

        var oldCycle = DesktopCyclePolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2", keepCountsOnAutoRetry: false)
            with { Stage = DesktopCyclePolicy.Plan, AnsweredResultCode = "plan|step_failed" };
        var same = DesktopCyclePolicy.Advance(oldCycle, W.OutcomeFailed, """{"status":"failed","notes":"still failing"}""");
        same.PendingWait!.ReasonCode.Should().Be(DesktopCyclePolicy.SameResultAfterAnswer);
        same.PendingWait.PersonOnly.Should().BeTrue("old issue-cycle run marks same_result_after_answer person-only immediately");
    }

    [Test]
    public void Automatic_stop_like_choices_on_person_only_wait_hand_over_across_all_five_policies()
    {
        // Astra check 2 point 1: explicit automatic stops (abort, stop, deny, decline, needs-human, needs_human, skip, escalate)
        // on a PersonOnly wait must hand over to the person and leave the run open across all five coded flows,
        // while automatic stops on non-PersonOnly waits keep working as before.
        var stopChoices = new[] { "abort", "stop", "deny", "decline", "needs-human", "needs_human", "skip", "escalate" };

        // 1. Requirements
        var reqFirst = R.Advance(R.Initial(), W.OutcomeBlocked, null);
        reqFirst.PendingWait!.PersonOnly.Should().BeFalse();
        R.ApplyHumanResponse(reqFirst, false, "abort", L.ByOrchestrator).IsTerminal.Should().BeTrue("non-PersonOnly automatic stop stays allowed");
        var reqPersonOnly = R.Advance(R.ApplyHumanResponse(reqFirst, false, R.ChoiceRetry, L.ByOrchestrator), W.OutcomeBlocked, null);
        reqPersonOnly.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var choice in stopChoices)
        {
            var handed = R.ApplyHumanResponse(reqPersonOnly, false, choice, L.ByOrchestrator);
            handed.IsTerminal.Should().BeFalse($"requirements PersonOnly automatic '{choice}' must leave run open");
            handed.PendingWait.Should().NotBeNull();
            handed.PendingWait!.PersonOnly.Should().BeTrue();
            handed.PendingWait.HandedOver.Should().BeTrue();
        }

        // 2. Coding
        var codingFirst = C.Advance(C.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = C.Green }, W.OutcomeBlocked, null);
        codingFirst.PendingWait!.PersonOnly.Should().BeFalse();
        C.ApplyHumanResponse(codingFirst, false, "abort", null, L.ByOrchestrator).IsTerminal.Should().BeTrue("non-PersonOnly automatic stop stays allowed");
        var codingPersonOnly = C.Advance(C.ApplyHumanResponse(codingFirst, false, "retry", null, L.ByOrchestrator), W.OutcomeBlocked, null);
        codingPersonOnly.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var choice in stopChoices)
        {
            var handed = C.ApplyHumanResponse(codingPersonOnly, false, choice, null, L.ByOrchestrator);
            handed.IsTerminal.Should().BeFalse($"coding PersonOnly automatic '{choice}' must leave run open");
            handed.PendingWait!.HandedOver.Should().BeTrue();
        }

        // 3. Debug
        var debugFirst = D.Advance(D.Initial(), W.OutcomeBlocked, null);
        debugFirst.PendingWait!.PersonOnly.Should().BeFalse();
        D.ApplyHumanResponse(debugFirst, false, D.ChoiceStop, null, L.ByOrchestrator).IsTerminal.Should().BeTrue("non-PersonOnly automatic stop stays allowed");
        var debugPersonOnly = D.Advance(D.ApplyHumanResponse(debugFirst, false, D.ChoiceRetry, null, L.ByOrchestrator), W.OutcomeBlocked, null);
        debugPersonOnly.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var choice in stopChoices)
        {
            var handed = D.ApplyHumanResponse(debugPersonOnly, false, choice, null, L.ByOrchestrator);
            handed.IsTerminal.Should().BeFalse($"debug PersonOnly automatic '{choice}' must leave run open");
            handed.PendingWait!.HandedOver.Should().BeTrue();
        }

        // 4. Triage
        var triageStart = T.Initial("""{"title":"Bug"}""", "v2") with { RetryLimit = 0 };
        var triageFirst = T.Advance(triageStart, W.OutcomeBlocked, null);
        triageFirst.PendingWait!.PersonOnly.Should().BeFalse();
        T.ApplyHumanResponse(triageFirst, false, "abort", L.ByOrchestrator).PendingWait.Should().BeNull("non-PersonOnly automatic stop stays allowed");
        var triagePersonOnly = T.Advance(T.ApplyHumanResponse(triageFirst, false, "retry", L.ByOrchestrator), W.OutcomeBlocked, null);
        triagePersonOnly.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var choice in stopChoices)
        {
            var handed = T.ApplyHumanResponse(triagePersonOnly, false, choice, L.ByOrchestrator);
            handed.IsTerminal.Should().BeFalse($"triage PersonOnly automatic '{choice}' must leave run open");
            handed.PendingWait!.HandedOver.Should().BeTrue();
        }

        // 5. Issue Cycle
        var cycleFirst = P.Advance(P.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2"), W.OutcomeBlocked, null);
        cycleFirst.PendingWait!.PersonOnly.Should().BeFalse();
        P.ApplyHumanResponse(cycleFirst, false, "abort", null, L.ByOrchestrator).IsTerminal.Should().BeTrue("non-PersonOnly automatic stop stays allowed");
        var cyclePersonOnly = P.Advance(P.ApplyHumanResponse(cycleFirst, false, "retry", null, L.ByOrchestrator), W.OutcomeBlocked, null);
        cyclePersonOnly.PendingWait!.PersonOnly.Should().BeTrue();
        foreach (var choice in stopChoices)
        {
            var handed = P.ApplyHumanResponse(cyclePersonOnly, false, choice, null, L.ByOrchestrator);
            handed.IsTerminal.Should().BeFalse($"issue-cycle PersonOnly automatic '{choice}' must leave run open");
            handed.PendingWait!.HandedOver.Should().BeTrue();
        }
    }

    [TestCase(R.WorkflowId)]
    [TestCase(C.WorkflowId)]
    [TestCase(D.WorkflowId)]
    [TestCase(T.WorkflowId)]
    [TestCase(P.RootWorkflowId)]
    public async Task Automatic_stop_on_person_only_wait_hands_over_and_leaves_run_open_across_all_five_flows(string workflowId)
    {
        // End-to-end bridge test without marked_answers (released Desktops):
        // 1) Non-PersonOnly wait still accepts automatic abort as before.
        var openRunId = $"run-open-stop-{workflowId}";
        var curOpen = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = openRunId, Caller = Caller, WorkflowId = workflowId,
            Issue = new IssueContext { Title = "Desktop request" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = $"thread-open-{workflowId}", Origin = RunOrigin.Chat },
        }, default))).Value!;
        uint openSeq = 0;
        while (curOpen.Decision is InternalCellDecision.Execute exec)
        {
            curOpen = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = openRunId, Caller = Caller, ElsaInstanceId = curOpen.ElsaInstanceId,
                BookmarkToken = curOpen.BookmarkToken, StepSeq = ++openSeq, StageId = exec.Step.StageId,
                Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
            }, default))).Value!;
        }
        var firstWait = curOpen.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var openAutoAbort = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = openRunId, Caller = Caller, ElsaInstanceId = curOpen.ElsaInstanceId,
            BookmarkToken = curOpen.BookmarkToken, WaitId = firstWait.WaitId, Choice = "abort", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        if (workflowId == T.WorkflowId)
            openAutoAbort.Decision.Should().BeOfType<InternalCellDecision.Execute>("triage abort moves to fallback label cleanup");
        else
            openAutoAbort.Decision.Should().BeOfType<InternalCellDecision.Escalate>("non-PersonOnly automatic abort stays allowed");

        // 2) PersonOnly wait (same_result_after_answer after automatic retry):
        //    explicit answered_by: auto, choice: abort must hand over (200 AwaitHuman) and leave the run open.
        var poRunId = $"run-po-stop-{workflowId}";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = poRunId, Caller = Caller, WorkflowId = workflowId,
            Issue = new IssueContext { Title = "Desktop request" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = $"thread-po-{workflowId}", Origin = RunOrigin.Chat },
        }, default))).Value!;
        uint seq = 0;
        while (cur.Decision is InternalCellDecision.Execute exec)
        {
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = poRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
                BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = exec.Step.StageId,
                Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
            }, default))).Value!;
        }
        var w1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = poRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w1.WaitId, Choice = "retry", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var retryExec = cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;

        // Same blocked result -> PersonOnly = true.
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = poRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = retryExec.Step.StageId,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var w2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be(workflowId == T.WorkflowId ? P.SameResultAfterAnswer : "blocked");

        // Explicit automatic abort MUST hand over and leave the run open!
        var handed = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = poRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w2.WaitId, Choice = "abort", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var handedWait = handed.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            $"{workflowId}: automatic abort on PersonOnly wait must hand over and leave run open").Subject.Wait;
        handedWait.WaitId.Should().Be(w2.WaitId);

        // Once handed over, another automatic abort is refused with 400 and the run stays open.
        var secondAutoAbort = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = poRunId, Caller = Caller, ElsaInstanceId = handed.ElsaInstanceId,
            BookmarkToken = handed.BookmarkToken, WaitId = handedWait.WaitId, Choice = "abort", AnsweredBy = AnsweredBy.Auto,
        }, default));
        secondAutoAbort.StatusCode.Should().Be(400);
        secondAutoAbort.Error.Should().Be("approval_requires_user");

        // The person's abort ends the wait cleanly.
        var userAbort = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = poRunId, Caller = Caller, ElsaInstanceId = handed.ElsaInstanceId,
            BookmarkToken = handed.BookmarkToken, WaitId = handedWait.WaitId, Choice = "abort", AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        if (workflowId == T.WorkflowId)
            userAbort.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        else
            userAbort.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    [Test]
    public async Task Authorless_retry_is_limited_like_automatic_and_hands_over_at_limit()
    {
        // Astra check 2 point 2:
        // 1) On runs with capabilities (e.g. desktop-debug), answered_by: null on PersonOnly is refused with 400 (except stop).
        var started = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-null-author", Caller = Caller, WorkflowId = D.WorkflowId,
            Issue = new IssueContext { Title = "Null author" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-null", Origin = RunOrigin.Chat },
            Capabilities = new List<string> { BrainCellCapabilities.CallsAndFill },
        }, default))).Value!;

        var b1 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-null-author", Caller = Caller, ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken, StepSeq = 1, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var w1 = b1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var auto1 = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-null-author", Caller = Caller, ElsaInstanceId = b1.ElsaInstanceId,
            BookmarkToken = b1.BookmarkToken, WaitId = w1.WaitId, Choice = D.ChoiceRetry, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        auto1.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Same blocked result -> PersonOnly = true.
        var b2 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-null-author", Caller = Caller, ElsaInstanceId = auto1.ElsaInstanceId,
            BookmarkToken = auto1.BookmarkToken, StepSeq = 2, StageId = D.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var w2 = b2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        w2.ReasonCode.Should().Be("blocked");

        // Authorless retry (answered_by: null) MUST NOT get past PersonOnly!
        var nullRetry = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-null-author", Caller = Caller, ElsaInstanceId = b2.ElsaInstanceId,
            BookmarkToken = b2.BookmarkToken, WaitId = w2.WaitId, Choice = D.ChoiceRetry, AnsweredBy = null,
        }, default));
        nullRetry.StatusCode.Should().Be(400);
        nullRetry.Error.Should().Be("approval_requires_user");

        // Authorless stop ("abort") still works so an older client can stop the run.
        var nullAbort = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-null-author", Caller = Caller, ElsaInstanceId = b2.ElsaInstanceId,
            BookmarkToken = b2.BookmarkToken, WaitId = w2.WaitId, Choice = "abort", AnsweredBy = null,
        }, default))).Value!;
        nullAbort.Decision.Should().BeOfType<InternalCellDecision.Escalate>();

        // 2) Pre-v0.1.66 desktop-requirements (TammaDesktop v0.1.59-v0.1.65 crates/tamma-brain-client/src/requirements.rs:106
        //    hardcoded answered_by: None and sent no capabilities): authorless retries are limited like automatic ones (1 round),
        //    then handed over to the person at the limit — NEVER unlimited!
        var reqStart = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, WorkflowId = R.WorkflowId,
            Issue = new IssueContext { Title = "Desktop request" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-old-req", Origin = RunOrigin.Chat },
            Capabilities = null,
        }, default))).Value!;
        var rb1 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = reqStart.ElsaInstanceId,
            BookmarkToken = reqStart.BookmarkToken, StepSeq = 1, StageId = R.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var rw1 = rb1.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // First authorless retry executes once (keeps counts & tracks SameResultAutoAnswered like automatic).
        var reqRetry1 = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = rb1.ElsaInstanceId,
            BookmarkToken = rb1.BookmarkToken, WaitId = rw1.WaitId, Choice = R.ChoiceRetry, AnsweredBy = null,
        }, default))).Value!;
        reqRetry1.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Same blocked result again -> PersonOnly = true.
        var rb2 = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = reqRetry1.ElsaInstanceId,
            BookmarkToken = reqRetry1.BookmarkToken, StepSeq = 2, StageId = R.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Blocked },
        }, default))).Value!;
        var rw2 = rb2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        rw2.ReasonCode.Should().Be("blocked");

        // Second authorless retry at the limit MUST hand over to the person (AwaitHuman, NOT Execute)!
        var handedOver = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = rb2.ElsaInstanceId,
            BookmarkToken = rb2.BookmarkToken, WaitId = rw2.WaitId, Choice = R.ChoiceRetry, AnsweredBy = null,
        }, default))).Value!;
        var handedWait = handedOver.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            "authorless retry on PersonOnly must hand over to the person instead of looping").Subject.Wait;
        handedWait.WaitId.Should().Be(rw2.WaitId);

        // Further authorless retries after handover are rejected with 400 (no unlimited retries).
        var reqRetry3 = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = handedOver.ElsaInstanceId,
            BookmarkToken = handedOver.BookmarkToken, WaitId = handedWait.WaitId, Choice = R.ChoiceRetry, AnsweredBy = null,
        }, default));
        reqRetry3.StatusCode.Should().Be(400);
        reqRetry3.Error.Should().Be("approval_requires_user");

        // An explicit person retry still succeeds.
        var userRetry = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-old-req-null-author", Caller = Caller, ElsaInstanceId = handedOver.ElsaInstanceId,
            BookmarkToken = handedOver.BookmarkToken, WaitId = handedWait.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        userRetry.Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    [Test]
    public async Task Coding_exhausted_needs_debug_switches_to_person_question_reason_and_run_continues_after_person_answer()
    {
        // Astra third check on #913: on a client without marked_answers (released Desktops v0.1.70-v0.1.76),
        // after two repeated automatic root-cause answers on needs_debug, the wait must switch away from "needs_debug"
        // (to "same_result_after_answer", which Desktop shows as waiting_for="human" without re-running devrun_handoff),
        // remain open for the person, and let the run continue when the person answers!
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix cache key" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-nd", Origin = RunOrigin.Chat },
            // No marked_answers capability (simulates released Desktop v0.1.70-v0.1.76).
        }, default))).Value!;

        // Walk design -> red -> green (3 failing attempts -> needs_debug wait).
        static List<CodingCheck> AllDone(string stage)
            => C.RequiredChecks(stage)
                .Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = $"ran {id}: ok" })
                .ToList();

        uint seq = 0;
        var designExec = cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        designExec.Step.StageId.Should().Be(C.Design);
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Design,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Coding = new CodingReceipt { Checks = AllDone(C.Design) },
            },
        }, default))).Value!;

        var redExec = cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
        redExec.Step.StageId.Should().Be(C.Red);
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt
                {
                    Checks = AllDone(C.Red),
                    TestsWritten = 2,
                    TestsFailed = 2,
                    FailReason = C.FailAssertion,
                    RedTestsSha256 = new string('a', 64),
                },
            },
        }, default))).Value!;

        async Task<InternalCellDirectiveResponse> FailGreenToNeedsDebugAsync(InternalCellDirectiveResponse state)
        {
            var r = state;
            for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            {
                var exec = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject;
                exec.Step.StageId.Should().Be(C.Green);
                r = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = r.ElsaInstanceId,
                    BookmarkToken = r.BookmarkToken, StepSeq = ++seq, StageId = C.Green,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false },
                }, default))).Value!;
            }
            return r;
        }

        // First needs_debug wait: automatic root cause #1 is tried on green.
        cur = await FailGreenToNeedsDebugAsync(cur);
        var nd1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        nd1.ReasonCode.Should().Be("needs_debug");

        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = nd1.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(C.Green);

        // Green fails again -> second needs_debug wait.
        cur = await FailGreenToNeedsDebugAsync(cur);
        var nd2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        nd2.ReasonCode.Should().Be("needs_debug");

        // Repeat 1 of the SAME root cause -> asks again (EmptyDebugAnswers = 1).
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = nd2.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var nd3 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        nd3.ReasonCode.Should().Be("needs_debug");

        // Repeat 2 of the SAME root cause -> handoff is exhausted!
        // Reason MUST switch from "needs_debug" to "same_result_after_answer" so released Desktops show a person card!
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = nd3.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var personWait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        personWait.ReasonCode.Should().Be(C.SameResultAfterAnswer, "exhausted debug hand-off must not stay 'needs_debug'");
        personWait.ReasonCode.Should().NotBe("needs_debug");

        // Even if an automatic answer still arrives, it hands over without changing back to needs_debug.
        var handed = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = personWait.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var handedWait = handed.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        handedWait.ReasonCode.Should().Be(C.SameResultAfterAnswer);

        // The person answers and the run continues on Green with the person's text in the next brief!
        var resumed = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-coding-needs-debug-loop", Caller = Caller, ElsaInstanceId = handed.ElsaInstanceId,
            BookmarkToken = handed.BookmarkToken, WaitId = handedWait.WaitId, Choice = "retry",
            Answer = "Include tenant_id in the Redis key prefix", AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        var nextStep = resumed.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        nextStep.StageId.Should().Be(C.Green);
        nextStep.Brief.Should().Contain("Include tenant_id in the Redis key prefix");
    }

    [Test]
    public void Upgrade_and_projection_apply_only_to_exhausted_coding_needs_debug_waits()
    {
        var nonExhausted = new PendingHumanWait
        {
            WaitId = "wait-green-1", Kind = "escalation", Purpose = WaitPurposes.TechnicalStop,
            ReasonCode = "needs_debug", OriginalReasonCode = "needs_debug",
            Question = "The implementation failed 3 times against its tests. " + C.NeedsDebugPromptSuffix,
            Options = new[] { new DesktopWaitOption("retry", "Retry with the root cause"), new DesktopWaitOption("abort", "Stop the run") },
            PersonOnly = false,
        };
        C.UpgradeExhaustedNeedsDebug(nonExhausted).Should().BeSameAs(nonExhausted);

        var blocked = nonExhausted with { ReasonCode = "blocked", OriginalReasonCode = "blocked", PersonOnly = true };
        C.UpgradeExhaustedNeedsDebug(blocked).Should().BeSameAs(blocked);

        var exhausted = nonExhausted with { PersonOnly = true };
        var upgraded = C.UpgradeExhaustedNeedsDebug(exhausted);
        upgraded.WaitId.Should().Be("wait-green-1");
        upgraded.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        upgraded.OriginalReasonCode.Should().Be("needs_debug");
        upgraded.Question.Should().EndWith(C.ExhaustedNeedsDebugPromptSuffix);
        upgraded.Options.Select(o => (o.Id, o.Label)).Should().Equal(("retry", "Continue with my answer"), ("abort", "Stop the run"));
        upgraded.AutomaticRound.Should().BeFalse();

        // Projection: only desktop-coding + personOnly + needs_debug.
        var dir = new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman, StageId = C.Green, WaitId = "wait-green-1",
            WaitReasonCode = "needs_debug", Question = exhausted.Question, Options = exhausted.Options,
        };
        C.ProjectExhaustedNeedsDebug(C.WorkflowId, personOnly: false, dir).Should().BeSameAs(dir);
        C.ProjectExhaustedNeedsDebug(D.WorkflowId, personOnly: true, dir).Should().BeSameAs(dir);
        C.ProjectExhaustedNeedsDebug(C.WorkflowId, personOnly: true, dir with { WaitReasonCode = "blocked" }).WaitReasonCode.Should().Be("blocked");
        var projected = C.ProjectExhaustedNeedsDebug(C.WorkflowId, personOnly: true, dir);
        projected.WaitId.Should().Be("wait-green-1");
        projected.WaitReasonCode.Should().Be(C.SameResultAfterAnswer);
        projected.Question.Should().Be(upgraded.Question);
        projected.Options.Should().Equal(upgraded.Options);
    }

    [Test]
    public async Task Pre_upgrade_exhausted_needs_debug_wait_projects_on_reads_upgrades_on_handover_and_continues_on_person_retry()
    {
        const string runId = "run-preupgrade-needs-debug";
        const string threadId = "thread-preupgrade-nd";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix cache key" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = threadId, Origin = RunOrigin.Chat },
        }, default))).Value!;

        static List<CodingCheck> AllDone(string stage)
            => C.RequiredChecks(stage)
                .Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = $"ran {id}: ok" })
                .ToList();

        uint seq = 0;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(C.Design) } },
        }, default))).Value!;

        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt
                {
                    Checks = AllDone(C.Red), TestsWritten = 2, TestsFailed = 2,
                    FailReason = C.FailAssertion, RedTestsSha256 = new string('a', 64),
                },
            },
        }, default))).Value!;

        async Task<InternalCellDirectiveResponse> FailGreenAsync(InternalCellDirectiveResponse state)
        {
            var r = state;
            for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            {
                r = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = r.ElsaInstanceId,
                    BookmarkToken = r.BookmarkToken, StepSeq = ++seq, StageId = C.Green,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false },
                }, default))).Value!;
            }
            return r;
        }

        // Reach exhausted needs_debug wait (EmptyDebugAnswers = 2, PersonOnly = true).
        cur = await FailGreenAsync(cur);
        var w1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w1.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        cur = await FailGreenAsync(cur);
        var w2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w2.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var w3 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w3.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var exhaustedWait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var savedWaitId = exhaustedWait.WaitId;
        var instanceId = cur.ElsaInstanceId;

        // Rewind persisted state to the OLD pre-upgrade saved form: PersonOnly = true with ReasonCode = "needs_debug",
        // old debug prompt suffix, old option label, HandedOver = false.
        var oldQuestion = "That root cause was tried already. The implementation failed 3 times against its tests. " + C.NeedsDebugPromptSuffix;
        var oldOptions = new[]
        {
            new DesktopWaitOption("retry", "Retry with the root cause"),
            new DesktopWaitOption("abort", "Stop the run"),
        };
        string rawSavedDirectiveBeforeReads;
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            var wfState = await client.ExportStateAsync();

            var oldDir = DesktopStepMailbox.Read(wfState.Properties[DesktopStepMailbox.DirectiveProperty])! with
            {
                WaitReasonCode = "needs_debug",
                Question = oldQuestion,
                Options = oldOptions,
            };
            rawSavedDirectiveBeforeReads = DesktopStepMailbox.Serialize(oldDir);
            wfState.Properties[DesktopStepMailbox.DirectiveProperty] = rawSavedDirectiveBeforeReads;
            wfState.Properties[AutomaticAnswers.PersonOnlyProperty] = "true";
            wfState.Properties.Remove(AutomaticAnswers.HandedOverProperty);

            var edited = 0;
            foreach (var bag in wfState.ActivityExecutionContexts.SelectMany(c => c.Properties.Values).OfType<System.Collections.IDictionary>())
                foreach (var key in bag.Keys.Cast<object>().ToList())
                {
                    if (bag[key]?.ToString() is not { } text || !text.StartsWith('{') || !text.Contains("\"emptyDebugAnswers\"", StringComparison.Ordinal)) continue;
                    var codingState = C.Deserialize(text);
                    codingState = codingState with
                    {
                        PendingWait = codingState.PendingWait! with
                        {
                            ReasonCode = "needs_debug",
                            OriginalReasonCode = "needs_debug",
                            Question = oldQuestion,
                            Options = oldOptions,
                            PersonOnly = true,
                            HandedOver = false,
                        },
                    };
                    bag[key] = JsonValue.Create(C.Serialize(codingState));
                    edited++;
                }
            edited.Should().BePositive();
            await client.ImportStateAsync(wfState);
        }

        // 1. Read paths (/active, /open, /continue, start replay) project the new form WITHOUT mutating saved state!
        var active = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = Caller, DeviceId = "dev-1", ThreadId = threadId,
        }, default))).Value!;
        var activeWait = active.Runs.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        activeWait.WaitId.Should().Be(savedWaitId);
        activeWait.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        activeWait.Question.Should().EndWith(C.ExhaustedNeedsDebugPromptSuffix);
        activeWait.Options.Select(o => (o.Id, o.Label)).Should().Equal(("retry", "Continue with my answer"), ("abort", "Stop the run"));

        var open = (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller }, default))).Value!;
        open.Runs.Single().WaitId.Should().Be(savedWaitId);
        open.Runs.Single().ReasonCode.Should().Be(C.SameResultAfterAnswer);

        var continued = (await Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
        }, default))).Value!;
        var contWait = continued.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        contWait.WaitId.Should().Be(savedWaitId);
        contWait.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        contWait.Question.Should().EndWith(C.ExhaustedNeedsDebugPromptSuffix);
        contWait.Options.Select(o => (o.Id, o.Label)).Should().Equal(("retry", "Continue with my answer"), ("abort", "Stop the run"));

        var replay = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix cache key" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = threadId, Origin = RunOrigin.Chat },
        }, default))).Value!;
        var replayWait = replay.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        replayWait.WaitId.Should().Be(savedWaitId);
        replayWait.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        replayWait.Question.Should().EndWith(C.ExhaustedNeedsDebugPromptSuffix);

        // Reads must NOT mutate saved state!
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            var afterReads = await client.ExportStateAsync();
            DesktopStepMailbox.ExtractString(afterReads.Properties[DesktopStepMailbox.DirectiveProperty])
                .Should().Be(rawSavedDirectiveBeforeReads, "read paths must not mutate saved state");
        }

        // 2. Automatic answer on the old saved wait hands it over in the new person-question form (same WaitId)!
        var handed = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = savedWaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var handedWait = handed.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        handedWait.WaitId.Should().Be(savedWaitId);
        handedWait.ReasonCode.Should().Be(C.SameResultAfterAnswer);
        handedWait.Question.Should().EndWith(C.ExhaustedNeedsDebugPromptSuffix);
        handedWait.Options.Select(o => (o.Id, o.Label)).Should().Equal(("retry", "Continue with my answer"), ("abort", "Stop the run"));

        // 3. Person answers with guidance -> run continues on Green and carries the person's text into the next brief!
        var resumed = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = handed.ElsaInstanceId,
            BookmarkToken = handed.BookmarkToken, WaitId = handedWait.WaitId, Choice = "retry",
            Answer = "Flush cache by tenant_id", AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        var nextStep = resumed.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        nextStep.StageId.Should().Be(C.Green);
        nextStep.Brief.Should().Contain("Flush cache by tenant_id");
    }

    [TestCase("retry")]
    [TestCase("abort")]
    public async Task Pre_upgrade_exhausted_needs_debug_wait_accepts_direct_person_answer_before_handover(string choice)
    {
        var runId = $"run-preupgrade-direct-{choice}";
        var threadId = $"thread-preupgrade-direct-{choice}";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix cache key" }, ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = threadId, Origin = RunOrigin.Chat },
        }, default))).Value!;

        static List<CodingCheck> AllDone(string stage)
            => C.RequiredChecks(stage)
                .Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = $"ran {id}: ok" })
                .ToList();

        uint seq = 0;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(C.Design) } },
        }, default))).Value!;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, StepSeq = ++seq, StageId = C.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt
                {
                    Checks = AllDone(C.Red), TestsWritten = 2, TestsFailed = 2,
                    FailReason = C.FailAssertion, RedTestsSha256 = new string('a', 64),
                },
            },
        }, default))).Value!;

        async Task<InternalCellDirectiveResponse> FailGreenAsync(InternalCellDirectiveResponse state)
        {
            var r = state;
            for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
                r = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = r.ElsaInstanceId,
                    BookmarkToken = r.BookmarkToken, StepSeq = ++seq, StageId = C.Green,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false },
                }, default))).Value!;
            return r;
        }

        cur = await FailGreenAsync(cur);
        var w1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w1.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        cur = await FailGreenAsync(cur);
        var w2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w2.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var w3 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = w3.WaitId, Choice = "retry",
            Answer = "Cache key ignores tenant id", AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var savedWaitId = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
        var instanceId = cur.ElsaInstanceId;

        // Rewind persisted state to the OLD pre-upgrade saved form (PersonOnly = true, ReasonCode = "needs_debug", HandedOver = false).
        var oldQuestion = "That root cause was tried already. The implementation failed 3 times against its tests. " + C.NeedsDebugPromptSuffix;
        var oldOptions = new[]
        {
            new DesktopWaitOption("retry", "Retry with the root cause"),
            new DesktopWaitOption("abort", "Stop the run"),
        };
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            var wfState = await client.ExportStateAsync();
            var oldDir = DesktopStepMailbox.Read(wfState.Properties[DesktopStepMailbox.DirectiveProperty])! with
            {
                WaitReasonCode = "needs_debug", Question = oldQuestion, Options = oldOptions,
            };
            wfState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(oldDir);
            wfState.Properties[AutomaticAnswers.PersonOnlyProperty] = "true";
            wfState.Properties.Remove(AutomaticAnswers.HandedOverProperty);

            foreach (var bag in wfState.ActivityExecutionContexts.SelectMany(c => c.Properties.Values).OfType<System.Collections.IDictionary>())
                foreach (var key in bag.Keys.Cast<object>().ToList())
                {
                    if (bag[key]?.ToString() is not { } text || !text.StartsWith('{') || !text.Contains("\"emptyDebugAnswers\"", StringComparison.Ordinal)) continue;
                    var codingState = C.Deserialize(text);
                    codingState = codingState with
                    {
                        PendingWait = codingState.PendingWait! with
                        {
                            ReasonCode = "needs_debug", OriginalReasonCode = "needs_debug",
                            Question = oldQuestion, Options = oldOptions,
                            PersonOnly = true, HandedOver = false,
                        },
                    };
                    bag[key] = JsonValue.Create(C.Serialize(codingState));
                }
            await client.ImportStateAsync(wfState);
        }

        // Person answers directly BEFORE any handover!
        var answered = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = instanceId,
            BookmarkToken = cur.BookmarkToken, WaitId = savedWaitId, Choice = choice,
            Answer = choice == "retry" ? "Flush cache by tenant_id" : null,
            AnsweredBy = AnsweredBy.User,
        }, default))).Value!;

        if (choice == "retry")
        {
            var nextStep = answered.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
            nextStep.StageId.Should().Be(C.Green);
            nextStep.Brief.Should().Contain("Flush cache by tenant_id");
        }
        else
        {
            answered.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("needs_debug");
        }
    }
}
