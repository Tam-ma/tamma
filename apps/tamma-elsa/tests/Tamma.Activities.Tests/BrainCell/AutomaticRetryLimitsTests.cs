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

    // ── Rule 1: OnlyAPersonAnswers ──────────────────────────────────────

    [TestCase(P.RootWorkflowId)]
    [TestCase(P.ChildWorkflowId)]
    [TestCase(C.WorkflowId)]
    [TestCase(D.WorkflowId)]
    [TestCase(R.WorkflowId)]
    [TestCase(T.WorkflowId)]
    public void Same_result_after_answer_is_for_the_person_only_in_every_coded_flow(string workflowId)
    {
        P.OnlyAPersonAnswers(workflowId, P.SameResultAfterAnswer).Should().BeTrue();
    }

    [TestCase(C.WorkflowId, false)]
    [TestCase(D.WorkflowId, false)]
    [TestCase(P.RootWorkflowId, true)]
    [TestCase(P.ChildWorkflowId, true)]
    public void Old_runs_keep_their_previous_OnlyAPersonAnswers_rules(string workflowId, bool expected)
    {
        P.OnlyAPersonAnswers(workflowId, P.SameResultAfterAnswer, strictSameResult: false).Should().Be(expected);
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
        P.OnlyAPersonAnswers(C.WorkflowId, again.PendingWait.ReasonCode).Should().BeTrue();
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
        P.OnlyAPersonAnswers(D.WorkflowId, again.PendingWait.ReasonCode).Should().BeTrue();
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
        P.OnlyAPersonAnswers(R.WorkflowId, sameAuto.PendingWait.ReasonCode).Should().BeTrue();

        // After person's retry too
        var personRetried = R.ApplyHumanResponse(sameAuto, false, R.ChoiceRetry, L.ByPerson);
        personRetried.Attempts.Should().BeEmpty("person's retry resets counts");
        var samePerson = R.Advance(personRetried, W.OutcomeFailed, Failed("still failing"));
        samePerson.PendingWait!.ReasonCode.Should().Be(R.SameResultAfterAnswer);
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
        P.OnlyAPersonAnswers(P.RootWorkflowId, again.PendingWait.ReasonCode).Should().BeTrue();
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
    private ServiceProvider _provider = null!;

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
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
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
    public async Task Unmarked_client_same_result_after_automatic_retry_is_refused_for_auto_and_accepted_for_user_in_requirements()
    {
        var start = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-req-910", Caller = Caller, WorkflowId = R.WorkflowId,
            Issue = new IssueContext { Title = "Req" }, ProtocolVersion = "v2", RunContext = Context(),
            // No marked_answers capability!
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

        // Same failure right after automatic retry -> same_result_after_answer (person only!).
        var same = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = retried.ElsaInstanceId,
            BookmarkToken = retried.BookmarkToken, StepSeq = 10, StageId = R.Assess,
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
        }, default))).Value!;
        var wait2 = same.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(R.SameResultAfterAnswer);

        // Automatic answer and missing author are both refused.
        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run-req-910", Caller = Caller, ElsaInstanceId = same.ElsaInstanceId,
                BookmarkToken = same.BookmarkToken, WaitId = wait2.WaitId, Choice = R.ChoiceRetry, AnsweredBy = by,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("approval_requires_user");
        }

        // Person's retry succeeds and resets counts.
        var byUser = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-req-910", Caller = Caller, ElsaInstanceId = same.ElsaInstanceId,
            BookmarkToken = same.BookmarkToken, WaitId = wait2.WaitId, Choice = R.ChoiceRetry, AnsweredBy = AnsweredBy.User,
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

        // Blocked again at the same stage -> AutomaticRound is now false -> person only.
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
}
