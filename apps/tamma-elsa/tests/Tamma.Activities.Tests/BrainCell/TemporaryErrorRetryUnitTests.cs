using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class TemporaryErrorRetryUnitTests
{
    private static string StepJson(params ExactCall[] calls)
        => BrainCellWire.Serialize(new InternalStep
        {
            StageId = "work",
            Role = BrainRole.Developer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "Run calls",
            ExactCalls = calls.ToList(),
        });

    private static bool? CatalogLookup(string type, string? key) => CatalogCalls.Find(type, key)?.Changes;

    // ── Closed reason_code set (Contract — NO synonyms) ─────────────────

    [TestCase("network")]
    [TestCase("timeout")]
    [TestCase("server_error")]
    [TestCase("busy")]
    [TestCase("rate_limit")]
    public void Only_the_five_canonical_codes_on_failed_receipts_are_temporary(string code)
    {
        var receipt = $$"""{"status":"failed","reason_code":"{{code}}"}""";
        var result = StepErrorClassifier.Classify(receipt);
        result.Kind.Should().Be(StepErrorKind.Temporary);
        result.ReasonCode.Should().Be(code);
        StepErrorClassifier.IsKnownReasonCode(code).Should().BeTrue();
        StepErrorClassifier.IsTemporaryCode(code).Should().BeTrue();
    }

    [TestCase("network_error")]
    [TestCase("timed_out")]
    [TestCase("service_unavailable")]
    [TestCase("overloaded")]
    [TestCase("rate_limited")]
    [TestCase("provider_turn.timeout")]
    [TestCase("quota_exhausted")]
    [TestCase("missing_tool")]
    public void Synonyms_are_rejected_and_never_classified_as_temporary(string synonym)
    {
        StepErrorClassifier.IsKnownReasonCode(synonym).Should().BeFalse("no synonyms: Desktop translates to the closed set");
        var receipt = $$"""{"status":"failed","reason_code":"{{synonym}}"}""";
        StepErrorClassifier.Classify(receipt).Kind.Should().Be(StepErrorKind.Lasting);
    }

    [TestCase("account_limit", StepErrorKind.AccountLimit)]
    [TestCase("tool_missing", StepErrorKind.MissingTool)]
    [TestCase("step_failed", StepErrorKind.Lasting)]
    [TestCase("action_denied", StepErrorKind.Lasting)]
    [TestCase("approval_missing", StepErrorKind.Lasting)]
    [TestCase("check_failed", StepErrorKind.Lasting)]
    [TestCase("wrong_result", StepErrorKind.Lasting)]
    public void Closed_lasting_receipt_codes_are_recognized_and_never_temporary(string code, StepErrorKind expected)
    {
        StepErrorClassifier.IsKnownReasonCode(code).Should().BeTrue();
        StepErrorClassifier.IsTemporaryCode(code).Should().BeFalse();
        var receipt = $$"""{"status":"failed","reason_code":"{{code}}"}""";
        var cls = StepErrorClassifier.Classify(receipt);
        cls.Kind.Should().Be(expected);
        cls.ReasonCode.Should().Be(code);
    }

    [TestCase("temporary_error")]
    [TestCase("retry_after_exceeds_window")]
    public void Cell_only_wait_reasons_are_not_accepted_as_receipt_reason_codes(string code)
    {
        StepErrorClassifier.IsCellOnlyWaitReason(code).Should().BeTrue();
        StepErrorClassifier.IsKnownReasonCode(code).Should().BeFalse();
    }

    [TestCase("""{"status":"failed","notes":"unknown; timeout"}""")]
    [TestCase("""{"status":"failed","notes":"HTTP 429 rate limit exceeded"}""")]
    [TestCase("""{"status":"failed","notes":"503 service unavailable"}""")]
    public void Free_text_notes_never_make_an_error_temporary(string receipt)
    {
        var cls = StepErrorClassifier.Classify(receipt);
        cls.Kind.Should().Be(StepErrorKind.Lasting);
        cls.ReasonCode.Should().Be(StepErrorClassifier.StepFailed);
    }

    [TestCase("""{"status":"failed","reason_code":"timeout","tests_passed":false}""")]
    [TestCase("""{"status":"failed","reason_code":"network","action_outcome":"denied"}""")]
    [TestCase("""{"status":"failed","reason_code":"network","action_outcome":"needs_approval"}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","calls":[{"id":"c0","status":"denied"}]}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","calls":[{"id":"c0","status":"needs_approval"}]}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","calls":[{"id":"c0","status":"failed"}]}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","refusal":{"code":"cannot_comply"}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","coding":{"tests_failed":2}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","coding":{"checks":[{"id":"tests","status":"failed"}]}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","debug":{"repro_passed":false}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","debug":{"matches_root_cause":false}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","debug":{"masking":["skipped_test"]}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","acceptance":{"criteria":3,"met":2,"unmet":1,"untested":0}}""")]
    [TestCase("""{"status":"failed","reason_code":"timeout","review_issues":[{"id":"r1","severity":"major"}]}""")]
    [TestCase("""{"status":"needs_revision","reason_code":"timeout"}""")]
    [TestCase("""{"status":"blocked","reason_code":"network"}""")]
    public void Refused_calls_nested_refusals_failed_checks_and_non_failed_receipts_are_never_temporary(string receipt)
    {
        StepErrorClassifier.Classify(receipt).Kind.Should().Be(StepErrorKind.Lasting);
    }

    [TestCase("""{"status":"succeeded"}""")]
    [TestCase("""{"status":"failed","action_outcome":"done","reason_code":"network"}""")]
    [TestCase("""{"status":"failed","calls":[{"id":"call-0","status":"done"}],"reason_code":"timeout"}""")]
    public void Receipts_reporting_done_or_succeeded_are_never_retried(string receipt)
    {
        SafeStepRetryPolicy.HasReportedDone(receipt).Should().BeTrue();
    }

    // ── Part 1 SafeStepRetryPolicy: flow data & catalog only, NO guessing ─

    [Test]
    public void Read_only_and_local_worktree_steps_count_as_safe_to_repeat()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, null, CatalogLookup).Should().BeTrue();

        var localEditTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "grep", "glob", "edit", "write" }));
        SafeStepRetryPolicy.IsSafeToRepeat(localEditTurn, null, CatalogLookup).Should().BeTrue();

        var verifyStep = StepJson(new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }));
        SafeStepRetryPolicy.IsSafeToRepeat(verifyStep, null, CatalogLookup).Should().BeTrue();

        // Explicit read-only flag on InternalStep
        var explicitReadOnly = BrainCellWire.Serialize(new InternalStep
        {
            StageId = "review",
            Role = BrainRole.Reviewer,
            RecommendedTier = ModelTier.Frontier,
            Brief = "Review",
            ReadOnly = true,
            ExactCalls = new() { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, new[] { "read" }) },
        });
        SafeStepRetryPolicy.IsSafeToRepeat(explicitReadOnly, null, CatalogLookup).Should().BeTrue();
    }

    [Test]
    public void Empty_exact_calls_and_bash_and_mutating_calls_never_count_as_safe()
    {
        // Triage creates issues / writes labels / unmarks with empty exact_calls (DesktopTriagePolicy.cs:358-396).
        var emptyCalls = StepJson();
        SafeStepRetryPolicy.IsSafeToRepeat(emptyCalls, null, CatalogLookup)
            .Should().BeFalse("empty exact_calls must NEVER count as safe");

        // Cycle implements, repairs, and merges/commits via bash (DesktopCyclePolicy.cs:595-605).
        var bashStep = StepJson(new ExactCall.ProviderTurn(
            BrainRole.Implementer, ModelTier.Balanced, new[] { "read", "grep", "glob", "edit", "write", "bash" }));
        SafeStepRetryPolicy.IsSafeToRepeat(bashStep, null, CatalogLookup)
            .Should().BeFalse("bash tool can run git commit/push/merge and must NEVER count as safe");

        // Mutating git/forge/tracker calls.
        var pushStep = StepJson(new ExactCall.GitAction("push"));
        SafeStepRetryPolicy.IsSafeToRepeat(pushStep, null, CatalogLookup).Should().BeFalse();

        var commitStep = StepJson(new ExactCall.GitAction("commit"));
        SafeStepRetryPolicy.IsSafeToRepeat(commitStep, null, CatalogLookup).Should().BeFalse();

        var prStep = StepJson(new ExactCall.ForgeAction("open_pull_request"));
        SafeStepRetryPolicy.IsSafeToRepeat(prStep, null, CatalogLookup).Should().BeFalse();

        // Unknown call type or key fails closed.
        var unknownCall = StepJson(new ExactCall.TrackerAction("unknown.mutating.call"));
        SafeStepRetryPolicy.IsSafeToRepeat(unknownCall, null, CatalogLookup).Should().BeFalse();

        // Real coded policy steps: Cycle Sync (bash) and Triage CreateChildren (empty calls) are NOT safe; Cycle Verify IS safe.
        var cycleSync = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Sync });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleSync), null, CatalogLookup).Should().BeFalse();

        var cycleVerify = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Verify });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleVerify), null, CatalogLookup).Should().BeTrue();

        var triageCreate = DesktopTriagePolicy.StepFor(DesktopTriagePolicy.Initial("""{"title":"Epic"}""", "v2") with { Stage = DesktopTriagePolicy.CreateChildren });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(triageCreate), null, CatalogLookup).Should().BeFalse();
    }

    [Test]
    public void Explicit_safe_to_repeat_declaration_in_flow_data_overrides_derivation()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, stageDeclaredSafe: false, CatalogLookup).Should().BeFalse();

        var customStep = StepJson();
        SafeStepRetryPolicy.IsSafeToRepeat(customStep, stageDeclaredSafe: true, CatalogLookup).Should().BeTrue();
    }

    // ── Independent retry_time_limit_seconds & schedule limits ──────────

    [Test]
    public void Default_schedule_time_limit_allows_all_five_pauses_even_with_step_work_between_them()
    {
        var sched = RetryBackoffSchedule.Default;
        sched.PausesSeconds.Should().Equal(10, 30, 60, 180, 300);
        sched.TotalPauseMs.Should().Be(580_000);
        sched.TimeLimitMs.Should().Be(1_200_000, "default retry_time_limit_seconds is max(1200, sum)");

        long now = 1_000_000;
        long deadline = now + sched.TimeLimitMs;
        for (var i = 0; i < 5; i++)
        {
            var dec = sched.NextDecisionWithDeadline(i, now, deadline);
            dec.ShouldRetry.Should().BeTrue($"pause {i + 1} must run with 30s step work between pauses");
            dec.PauseMs.Should().Be(sched.PausesSeconds[i] * 1000L);
            now += dec.PauseMs + 30_000;
        }
        sched.NextDecisionWithDeadline(5, now, deadline).ShouldRetry.Should().BeFalse();
    }

    [Test]
    public void Default_time_limit_uses_max_of_1200_and_pause_sum_and_caps_total_pauses_at_3600s()
    {
        var larger = RetryBackoffSchedule.FromData(new[] { 600, 600, 600 });
        larger.TotalPauseMs.Should().Be(1_800_000);
        larger.TimeLimitMs.Should().Be(1_800_000, "default time limit is max(1200, sum)");

        RetryBackoffSchedule.Validate(new[] { 1800, 1801 }).Should().NotBeEmpty("total pauses > 3600s rejected");
        RetryBackoffSchedule.Validate(new[] { 1800, 1800 }).Should().BeEmpty("3600s total pauses allowed");
    }

    [Test]
    public void Wall_clock_deadline_counts_step_work_and_downtime_against_time_limit()
    {
        var sched = RetryBackoffSchedule.FromData(new[] { 10, 30, 60 }, timeLimitSeconds: 120);
        long firstFailure = 1_000_000;
        long deadline = firstFailure + 120_000;

        var d1 = sched.NextDecisionWithDeadline(0, firstFailure, deadline);
        d1.ShouldRetry.Should().BeTrue();
        d1.PauseMs.Should().Be(10_000);

        var d2 = sched.NextDecisionWithDeadline(1, firstFailure + 100_000, deadline);
        d2.ShouldRetry.Should().BeFalse();
        d2.StopReason.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }

    [Test]
    public void Retry_after_exceeding_remaining_time_limit_stops_at_once()
    {
        var sched = RetryBackoffSchedule.FromData(new[] { 10, 30 }, timeLimitSeconds: 60);
        var dec = sched.NextDecisionWithDeadline(0, nowMs: 1_000, deadlineMs: 61_000, serviceRetryAfterMs: 90_000);
        dec.ShouldRetry.Should().BeFalse();
        dec.StopReason.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
    }

    [Test]
    public void Schedule_validation_checks_time_limit_bounds_and_pause_sum()
    {
        RetryBackoffSchedule.Validate(new[] { 10, 30 }, timeLimitSeconds: 20).Should().NotBeEmpty("time limit < sum of pauses");
        RetryBackoffSchedule.Validate(new[] { 10, 30 }, timeLimitSeconds: 60).Should().BeEmpty();
        RetryBackoffSchedule.Validate(null, timeLimitSeconds: 0).Should().NotBeEmpty();
        RetryBackoffSchedule.Validate(null, timeLimitSeconds: 9999).Should().NotBeEmpty();
    }

    [Test]
    public void Schedule_round_trips_pauses_and_time_limit_through_json()
    {
        var sched = RetryBackoffSchedule.FromData(new[] { 5, 15 }, timeLimitSeconds: 300);
        var parsed = RetryBackoffSchedule.FromJson(sched.ToJson());
        parsed.PausesSeconds.Should().Equal(5, 15);
        parsed.TimeLimitMs.Should().Be(300_000);
    }

    // ── account_limit & tool-availability routing ───────────────────────

    [Test]
    public void Account_limit_routes_as_waiting_lasting_error_to_orchestrator_or_person_not_stop()
    {
        var withAuth = LastingErrorRouter.Route(StepErrorClassifier.AccountLimit, orchestratorAuthorized: true);
        withAuth.Target.Should().Be(LastingErrorTarget.Orchestrator);
        withAuth.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);

        var withoutAuth = LastingErrorRouter.Route(StepErrorClassifier.AccountLimit, orchestratorAuthorized: false);
        withoutAuth.Target.Should().Be(LastingErrorTarget.Person);

        var afterAuto = LastingErrorRouter.Route(StepErrorClassifier.AccountLimit, orchestratorAuthorized: true, sameResultAlreadyAutoAnswered: true);
        afterAuto.Target.Should().Be(LastingErrorTarget.Person);
    }

    [TestCase(LastingErrorRouter.ToolOutcomeAvailable, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeAlternative, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeProceedWithout, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeInstallRequested, true, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeInstallRequested, false, ToolAvailabilityAction.AskPerson)]
    [TestCase(LastingErrorRouter.ToolOutcomeNotAvailable, true, ToolAvailabilityAction.AskPerson)]
    [TestCase(LastingErrorRouter.ToolOutcomeStoppedByPerson, true, ToolAvailabilityAction.StopRun)]
    [TestCase(LastingErrorRouter.ToolOutcomeStoppedByPerson, false, ToolAvailabilityAction.AskPerson)]
    public void Tool_availability_outcomes_route_as_specified(string outcome, bool endedByPerson, ToolAvailabilityAction expected)
    {
        var route = LastingErrorRouter.RouteToolAvailabilityResult(outcome, endedByPerson);
        route.Action.Should().Be(expected);
    }

    // ── Centralized DesktopStepRetryState markers ───────────────────────

    [Test]
    public void ClearAllRetryAndAnswerMarkers_removes_retry_counters_and_answer_markers_in_one_call()
    {
        var props = new Dictionary<string, object>
        {
            [DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted,
            [DesktopStepMailbox.StepSafeToRepeatProperty] = "true",
            [DesktopStepRetryState.RetryStageIdProperty] = "scan",
            [DesktopStepRetryState.RetryCountProperty] = "2",
            [DesktopStepRetryState.RetryDeadlineMsProperty] = "123456789",
            [DesktopStepRetryState.RetryFirstReceiptProperty] = """{"status":"failed"}""",
            [DesktopStepRetryState.RetryLastReceiptProperty] = """{"status":"failed"}""",
            [AutomaticAnswers.RoundProperty] = "true",
            [AutomaticAnswers.PersonOnlyProperty] = "true",
            [AutomaticAnswers.HandedOverProperty] = "true",
            ["unrelated"] = "keep",
        };
        DesktopStepRetryState.ClearAllRetryAndAnswerMarkers(props);
        props.Keys.Should().Equal("unrelated");
    }

    // ── Contract doc JSON examples validated directly against wire DTOs ──

    [Test]
    public void Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        string? docPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "brain-cell", "temporary-error-retry-contract.md");
            if (File.Exists(candidate))
            {
                docPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        docPath.Should().NotBeNull("contract doc docs/brain-cell/temporary-error-retry-contract.md must exist");
        var md = File.ReadAllText(docPath!);

        var examples = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(md, @"<!--\s*example:([a-z0-9_]+)\s*-->\s*```json\s*(.*?)\s*```", RegexOptions.Singleline))
            examples[m.Groups[1].Value] = m.Groups[2].Value;

        examples.Keys.Should().BeEquivalentTo(new[]
        {
            "next_step_temporary_failure",
            "decision_wait_retry",
            "decision_await_human_account_limit",
            "child_state_retry_wait",
            "event_retry_scheduled",
        });

        // 1. Temporary failure next-step request
        var tempReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(examples["next_step_temporary_failure"]);
        tempReq.Receipt.ReasonCode.Should().Be("rate_limit");
        tempReq.Receipt.RetryAfterMs.Should().Be(15000);

        // 2. wait_retry decision
        var waitRetry = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_wait_retry"])
            .Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
        waitRetry.StageId.Should().Be("scan");
        waitRetry.Attempt.Should().Be(1);

        // 3. account_limit await_human decision (with expires_at_ms!)
        var acctWait = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_await_human_account_limit"])
            .Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctWait.ExpiresAtMs.Should().Be(0);
        acctWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        // 4. Parent /continue waiting child state
        var childState = BrainCellWire.Deserialize<ChildStateDto>(examples["child_state_retry_wait"]);
        childState.WaitingFor.Should().Be("retry_wait");
        childState.BookmarkToken.Should().Be("bm-child-retry-1");
        childState.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // 5. step.retry_scheduled event
        var ev = BrainCellWire.Deserialize<RunEventDto>(examples["event_retry_scheduled"]);
        ev.Kind.Should().Be(DesktopRunEventKinds.RetryScheduled);
        ev.StageId.Should().Be("scan");
        ev.ReasonCode.Should().Be("rate_limit");
    }
}
