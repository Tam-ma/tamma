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

    private static bool? CatalogLookup(string type, string? key) => CatalogCalls.ChangesOf(type, key);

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

    // ── Part 1 SafeStepRetryPolicy: reading-only calls only ────────────

    [Test]
    public void Only_reading_only_steps_count_as_safe_to_repeat()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, null, CatalogLookup).Should().BeTrue();

        var extendedReadTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "git_read", "forge_read", "tracker_read" }));
        SafeStepRetryPolicy.IsSafeToRepeat(extendedReadTurn, null, CatalogLookup).Should().BeTrue();

        var verifyStep = StepJson(new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }));
        SafeStepRetryPolicy.IsSafeToRepeat(verifyStep, null, CatalogLookup).Should().BeTrue();

        var probeStep = StepJson(new ExactCall.ProjectProbe(new[] { ProjectProbeKind.GitStatus }));
        SafeStepRetryPolicy.IsSafeToRepeat(probeStep, null, CatalogLookup).Should().BeTrue();

        var hygieneCheck = StepJson(new ExactCall.HygieneAction(HygieneOp.Check));
        SafeStepRetryPolicy.IsSafeToRepeat(hygieneCheck, null, CatalogLookup).Should().BeTrue();
    }

    [Test]
    public void Edit_write_bash_push_empty_and_unknown_calls_never_count_as_safe_even_with_read_only_flag()
    {
        // edit and write are NEVER safe to repeat in Part 1 (reading-only only).
        var editTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "edit" }));
        SafeStepRetryPolicy.IsSafeToRepeat(editTurn, null, CatalogLookup).Should().BeFalse("edit is not reading-only");

        var writeTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "write" }));
        SafeStepRetryPolicy.IsSafeToRepeat(writeTurn, null, CatalogLookup).Should().BeFalse("write is not reading-only");

        // read_only flag on InternalStep NEVER bypasses the allowed_tools check!
        var readOnlyWithBash = BrainCellWire.Serialize(new InternalStep
        {
            StageId = "review",
            Role = BrainRole.Reviewer,
            RecommendedTier = ModelTier.Frontier,
            Brief = "Review",
            ReadOnly = true,
            ExactCalls = new() { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, new[] { "read", "bash" }) },
        });
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyWithBash, null, CatalogLookup)
            .Should().BeFalse("read_only must still check every tool; bash is never safe");

        var readOnlyEmptyTools = BrainCellWire.Serialize(new InternalStep
        {
            StageId = "review",
            Role = BrainRole.Reviewer,
            RecommendedTier = ModelTier.Frontier,
            Brief = "Review",
            ReadOnly = true,
            ExactCalls = new() { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, Array.Empty<string>()) },
        });
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyEmptyTools, null, CatalogLookup).Should().BeFalse();

        // Triage creates issues / writes labels / unmarks with empty exact_calls (DesktopTriagePolicy.cs:358-396).
        var emptyCalls = StepJson();
        SafeStepRetryPolicy.IsSafeToRepeat(emptyCalls, null, CatalogLookup)
            .Should().BeFalse("empty exact_calls must NEVER count as safe");

        // Cycle implements, repairs, and merges/commits via bash (DesktopCyclePolicy.cs:595-605).
        var bashStep = StepJson(new ExactCall.ProviderTurn(
            BrainRole.Implementer, ModelTier.Balanced, new[] { "read", "grep", "glob", "edit", "write", "bash" }));
        SafeStepRetryPolicy.IsSafeToRepeat(bashStep, null, CatalogLookup)
            .Should().BeFalse("bash tool can run git commit/push/merge and must NEVER count as safe");

        // Mutating git/forge/hygiene/tracker calls.
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.GitAction("push")), null, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.GitAction("commit")), null, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.ForgeAction("open_pull_request")), null, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.HygieneAction(HygieneOp.Apply)), null, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.TrackerAction("unknown.mutating.call")), null, CatalogLookup).Should().BeFalse();

        // Real coded policy steps: Cycle Sync (bash) and Triage CreateChildren (empty calls) are NOT safe; Cycle Verify IS safe.
        var cycleSync = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Sync });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleSync), null, CatalogLookup).Should().BeFalse();

        var cycleVerify = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Verify });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleVerify), null, CatalogLookup).Should().BeTrue();

        var triageCreate = DesktopTriagePolicy.StepFor(DesktopTriagePolicy.Initial("""{"title":"Epic"}""", "v2") with { Stage = DesktopTriagePolicy.CreateChildren });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(triageCreate), null, CatalogLookup).Should().BeFalse();
    }

    [Test]
    public void Safe_to_repeat_can_only_forbid_and_true_on_non_reading_stage_is_rejected_on_load()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, stageDeclaredSafe: false, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, stageDeclaredSafe: true, CatalogLookup).Should().BeTrue();

        // safe_to_repeat: true NEVER allows edit, bash, push, or empty calls!
        var editTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "edit" }));
        SafeStepRetryPolicy.IsSafeToRepeat(editTurn, stageDeclaredSafe: true, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(), stageDeclaredSafe: true, CatalogLookup).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.GitAction("push")), stageDeclaredSafe: true, CatalogLookup).Should().BeFalse();

        // Flow loader validation refuses safe_to_repeat: true on non-reading stages.
        var editFlow = """
        {
          "stages": [
            { "stage_id": "code", "title": "Code", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "safe_to_repeat": true }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(editFlow).Should().Contain(e => e.Contains("safe_to_repeat"));

        var pushFlow = """
        {
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "safe_to_repeat": true }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(pushFlow).Should().Contain(e => e.Contains("safe_to_repeat"));

        var readFlow = """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "safe_to_repeat": true }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(readFlow).Should().BeEmpty();

        var forbidFlow = """
        {
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "safe_to_repeat": false }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(forbidFlow).Should().BeEmpty();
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
            [DesktopStepRetryState.RetryLastReceiptProperty] = """{"status":"failed"}""",
            [AutomaticAnswers.RoundProperty] = "true",
            [AutomaticAnswers.PersonOnlyProperty] = "true",
            [AutomaticAnswers.HandedOverProperty] = "true",
            ["unrelated"] = "keep",
        };
        DesktopStepRetryState.ClearStepRetryCounters(props);
        props.ContainsKey(DesktopStepMailbox.LastingErrorReasonProperty).Should().BeTrue("ClearStepRetryCounters preserves LastingErrorReasonProperty for Advance");
        props.ContainsKey(DesktopStepRetryState.RetryCountProperty).Should().BeFalse();

        DesktopStepRetryState.ClearAllRetryAndAnswerMarkers(props);
        props.Keys.Should().Equal("unrelated");
    }

    // ── Round-6 Point 4: Same receipt with/without reason_code takes exact same route across every policy ─

    [Test]
    public void Non_account_limit_reason_code_never_changes_route_across_all_six_policies()
    {
        const string plain = """{"status":"failed"}""";
        const string withReason = """{"status":"failed","reason_code":"rate_limit","retry_after_ms":5000}""";
        const string withToolMissing = """{"status":"failed","reason_code":"tool_missing"}""";

        // 1. DesktopCodingPolicy
        var codingInit = DesktopCodingPolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2");
        var codingA = DesktopCodingPolicy.Advance(codingInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var codingB = DesktopCodingPolicy.Advance(codingInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        var codingC = DesktopCodingPolicy.Advance(codingInit, WaitForDesktopStepActivity.OutcomeFailed, withToolMissing);
        (codingB.Stage, codingB.IsTerminal, codingB.PendingWait?.ReasonCode, codingB.Attempts.GetValueOrDefault(codingInit.Stage))
            .Should().Be((codingA.Stage, codingA.IsTerminal, codingA.PendingWait?.ReasonCode, codingA.Attempts.GetValueOrDefault(codingInit.Stage)));
        (codingC.Stage, codingC.IsTerminal, codingC.PendingWait?.ReasonCode)
            .Should().Be((codingA.Stage, codingA.IsTerminal, codingA.PendingWait?.ReasonCode));

        // 2. DesktopCyclePolicy
        var cycleInit = DesktopCyclePolicy.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2");
        var cycleA = DesktopCyclePolicy.Advance(cycleInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var cycleB = DesktopCyclePolicy.Advance(cycleInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        (cycleB.Stage, cycleB.IsTerminal, cycleB.PendingWait?.ReasonCode, cycleB.Attempts.GetValueOrDefault(cycleInit.Stage))
            .Should().Be((cycleA.Stage, cycleA.IsTerminal, cycleA.PendingWait?.ReasonCode, cycleA.Attempts.GetValueOrDefault(cycleInit.Stage)));

        // 3. DesktopDebugPolicy
        var debugInit = DesktopDebugPolicy.Initial();
        var debugA = DesktopDebugPolicy.Advance(debugInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var debugB = DesktopDebugPolicy.Advance(debugInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        (debugB.Stage, debugB.IsTerminal, debugB.PendingWait?.ReasonCode, debugB.Attempts.GetValueOrDefault(debugInit.Stage))
            .Should().Be((debugA.Stage, debugA.IsTerminal, debugA.PendingWait?.ReasonCode, debugA.Attempts.GetValueOrDefault(debugInit.Stage)));

        // 4. DesktopRequirementsPolicy
        var reqInit = DesktopRequirementsPolicy.Initial();
        var reqA = DesktopRequirementsPolicy.Advance(reqInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var reqB = DesktopRequirementsPolicy.Advance(reqInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        (reqB.Stage, reqB.IsTerminal, reqB.PendingWait?.ReasonCode, reqB.Attempts.GetValueOrDefault(reqInit.Stage))
            .Should().Be((reqA.Stage, reqA.IsTerminal, reqA.PendingWait?.ReasonCode, reqA.Attempts.GetValueOrDefault(reqInit.Stage)));

        // 5. DesktopTriagePolicy (must keep its retry counter & failure route!)
        var triageInit = DesktopTriagePolicy.Initial("""{"title":"Bug"}""", "v2");
        var triageA = DesktopTriagePolicy.Advance(triageInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var triageB = DesktopTriagePolicy.Advance(triageInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        (triageB.Stage, triageB.IsTerminal, triageB.PendingWait?.ReasonCode, triageB.Attempts.GetValueOrDefault(triageInit.Stage))
            .Should().Be((triageA.Stage, triageA.IsTerminal, triageA.PendingWait?.ReasonCode, triageA.Attempts.GetValueOrDefault(triageInit.Stage)));

        // 6. CatalogFlowPolicy
        const string spec = """
        {
          "stages": [
            { "stage_id": "push_it", "title": "Push", "role": "developer", "kind": "bookkeeping",
              "call": { "type": "git_action", "key": "push" }, "max_retries": 1,
              "routes": { "pass": "complete", "failed": { "ask": { "timeout": "none", "choices": { "retry": "retry", "abort": "escalate" } } } }
            }
          ]
        }
        """;
        var catInit = CatalogFlowPolicy.Initial("sample-push", spec, "v2");
        var catA = CatalogFlowPolicy.Advance(catInit, WaitForDesktopStepActivity.OutcomeFailed, plain);
        var catB = CatalogFlowPolicy.Advance(catInit, WaitForDesktopStepActivity.OutcomeFailed, withReason);
        (catB.StageIndex, catB.IsTerminal, catB.PendingAsk?.ReasonCode, catB.Attempts.GetValueOrDefault("push_it"))
            .Should().Be((catA.StageIndex, catA.IsTerminal, catA.PendingAsk?.ReasonCode, catA.Attempts.GetValueOrDefault("push_it")));
    }

    // ── Round-6 Point 5: account_limit never ends a run (including subtasks, file_issue, Accept/Verify/Sync) ─

    [Test]
    public void Account_limit_never_ends_any_policy_including_subtasks_and_file_issue_and_retry_repeats_same_stage()
    {
        var filing = new DesktopFiling
        {
            Kind = DesktopFindingRisk.TechDebt, When = "backlog", By = DesktopLoopSettle.ByPerson,
            Title = "Defer", Body = "Body",
        };

        // 1. DesktopCodingPolicy: subtask (IsChild = true) AND FileIssue!
        var codingChild = DesktopCodingPolicy.Initial("""{"title":"Sub"}""", isChild: true, protocolVersion: "v2") with { Stage = DesktopCodingPolicy.Green };
        var codingChildWait = DesktopCodingPolicy.Advance(codingChild, WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
        codingChildWait.IsTerminal.Should().BeFalse("account_limit must never end a desktop-coding subtask");
        codingChildWait.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        codingChildWait.PendingWait.Options.Select(o => o.Id).Should().Contain("retry");
        var codingChildRetried = DesktopCodingPolicy.ApplyHumanResponse(codingChildWait, false, "retry", null);
        codingChildRetried.Stage.Should().Be(DesktopCodingPolicy.Green);

        var codingFileIssue = DesktopCodingPolicy.Initial("""{"title":"Root"}""", isChild: false, protocolVersion: "v2") with
        {
            Stage = DesktopCodingPolicy.FileIssue, Filing = filing,
        };
        var codingFileWait = DesktopCodingPolicy.Advance(codingFileIssue, WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
        codingFileWait.IsTerminal.Should().BeFalse("account_limit must never end desktop-coding file_issue");
        codingFileWait.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        var codingFileRetried = DesktopCodingPolicy.ApplyHumanResponse(codingFileWait, false, "retry", null);
        codingFileRetried.Stage.Should().Be(DesktopCodingPolicy.FileIssue);
        codingFileRetried.Filing.Should().Be(filing);

        // 2. DesktopCyclePolicy: subtask (desktop-subtask), Verify, Sync, Accept, and FileIssue!
        foreach (var (stage, isChild, withFiling) in new[]
        {
            (DesktopCyclePolicy.Implement, true, false),
            (DesktopCyclePolicy.Verify, false, false),
            (DesktopCyclePolicy.Sync, false, false),
            (DesktopCyclePolicy.Accept, false, false),
            (DesktopCyclePolicy.FileIssue, false, true),
        })
        {
            var cycle = DesktopCyclePolicy.Initial("""{"title":"Cycle"}""", isChild: isChild, protocolVersion: "v2") with
            {
                Stage = stage, Filing = withFiling ? filing : null,
            };
            var waited = DesktopCyclePolicy.Advance(cycle, WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
            waited.IsTerminal.Should().BeFalse($"account_limit must never end desktop-cycle stage '{stage}' (isChild={isChild})");
            waited.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
            waited.PendingWait.Options.Select(o => o.Id).Should().Contain("retry");
            var retried = DesktopCyclePolicy.ApplyHumanResponse(waited, false, "retry", null);
            retried.Stage.Should().Be(stage, $"retry on account_limit must re-run exact stage '{stage}'");
        }

        // 3. DesktopDebugPolicy: FileIssue (and subtask — Debug has no IsChild restriction)!
        var debugFile = DesktopDebugPolicy.Initial() with { Stage = DesktopDebugPolicy.FileIssue, Filing = filing };
        var debugFileWait = DesktopDebugPolicy.Advance(debugFile, WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
        debugFileWait.IsTerminal.Should().BeFalse("account_limit must never end desktop-debug file_issue");
        debugFileWait.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        DesktopDebugPolicy.ApplyHumanResponse(debugFileWait, false, DesktopDebugPolicy.ChoiceRetry).Stage.Should().Be(DesktopDebugPolicy.FileIssue);

        // 4. DesktopRequirementsPolicy & DesktopTriagePolicy
        var reqWait = DesktopRequirementsPolicy.Advance(DesktopRequirementsPolicy.Initial(), WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
        reqWait.IsTerminal.Should().BeFalse();
        reqWait.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        DesktopRequirementsPolicy.ApplyHumanResponse(reqWait, false, DesktopRequirementsPolicy.ChoiceRetry).Stage.Should().Be(DesktopRequirementsPolicy.Assess);

        var triageWait = DesktopTriagePolicy.Advance(DesktopTriagePolicy.Initial("""{"title":"Bug"}""", "v2"), WaitForDesktopStepActivity.OutcomeFailed, null, lastingErrorReason: StepErrorClassifier.AccountLimit);
        triageWait.IsTerminal.Should().BeFalse();
        triageWait.PendingWait!.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        DesktopTriagePolicy.ApplyHumanResponse(triageWait, false, "retry").Stage.Should().Be(triageWait.Stage);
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
            "public_start_request",
            "public_next_step_request",
            "public_next_step_wait_retry_response",
            "public_continue_request",
            "public_continue_wait_retry_response",
            "next_step_temporary_failure",
            "decision_wait_retry",
            "decision_await_human_account_limit",
            "child_state_retry_wait",
            "event_retry_scheduled",
        });

        // Public gateway examples
        using (var pubStart = JsonDocument.Parse(examples["public_start_request"]))
        {
            pubStart.RootElement.GetProperty("client_request_id").GetString().Should().Be("req-start-001");
            pubStart.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString())
                .Should().Contain(BrainCellCapabilities.TemporaryErrorRetry);
        }

        using (var pubNextReq = JsonDocument.Parse(examples["public_next_step_request"]))
        {
            pubNextReq.RootElement.GetProperty("run_token").GetString().Should().NotBeNullOrEmpty();
            pubNextReq.RootElement.GetProperty("step_seq").GetUInt32().Should().Be(1);
            pubNextReq.RootElement.TryGetProperty("capabilities", out _).Should().BeFalse("public next-step carries capabilities in header only");
            var receipt = BrainCellWire.Deserialize<StepReceipt>(pubNextReq.RootElement.GetProperty("receipt").GetRawText());
            receipt.ReasonCode.Should().Be("rate_limit");
            receipt.RetryAfterMs.Should().Be(15000);
        }

        using (var pubNextResp = JsonDocument.Parse(examples["public_next_step_wait_retry_response"]))
        {
            pubNextResp.RootElement.GetProperty("run_token").GetString().Should().NotBeNullOrEmpty();
            var dec = BrainCellWire.Deserialize<InternalCellDecision>(pubNextResp.RootElement.GetProperty("decision").GetRawText())
                .Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
            (dec.StageId, dec.ReasonCode, dec.Attempt, dec.MaxAttempts).Should().Be(("scan", "rate_limit", 1, 5));
        }

        using (var pubContReq = JsonDocument.Parse(examples["public_continue_request"]))
        {
            Guid.TryParse(pubContReq.RootElement.GetProperty("run_id").GetString(), out _).Should().BeTrue();
        }

        using (var pubContResp = JsonDocument.Parse(examples["public_continue_wait_retry_response"]))
        {
            pubContResp.RootElement.GetProperty("outcome").GetString().Should().Be("continued");
            var nextEl = pubContResp.RootElement.GetProperty("next");
            nextEl.GetProperty("run_token").GetString().Should().NotBeNullOrEmpty();
            var dec = BrainCellWire.Deserialize<InternalCellDecision>(nextEl.GetProperty("decision").GetRawText())
                .Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
            dec.StageId.Should().Be("scan");
        }

        // Internal cell examples
        var tempReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(examples["next_step_temporary_failure"]);
        tempReq.Receipt.ReasonCode.Should().Be("rate_limit");
        tempReq.Receipt.RetryAfterMs.Should().Be(15000);

        var waitRetry = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_wait_retry"])
            .Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
        waitRetry.StageId.Should().Be("scan");
        waitRetry.Attempt.Should().Be(1);

        var acctWait = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_await_human_account_limit"])
            .Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        acctWait.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
        acctWait.ExpiresAtMs.Should().Be(0);
        acctWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        var childState = BrainCellWire.Deserialize<ChildStateDto>(examples["child_state_retry_wait"]);
        childState.WaitingFor.Should().Be("retry_wait");
        childState.BookmarkToken.Should().Be("bm-child-retry-1");
        childState.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var ev = BrainCellWire.Deserialize<RunEventDto>(examples["event_retry_scheduled"]);
        ev.Kind.Should().Be(DesktopRunEventKinds.RetryScheduled);
        ev.StageId.Should().Be("scan");
        ev.ReasonCode.Should().Be("rate_limit");
    }
}
