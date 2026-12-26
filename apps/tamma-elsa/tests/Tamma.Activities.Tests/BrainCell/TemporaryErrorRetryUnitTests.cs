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
        => StepJsonFor("work", calls);

    private static string StepJsonFor(string stageId, params ExactCall[] calls)
        => BrainCellWire.Serialize(new InternalStep
        {
            StageId = stageId,
            Role = BrainRole.Developer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "Run calls",
            ExactCalls = calls.ToList(),
        });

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

    [TestCase("""{"status":"failed","reason_code":"account_limit","tests_passed":false}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","review_approved":false}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","lint_passed":false}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","refusal":{"code":"cannot_comply"}}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","calls":[{"id":"call-0","status":"failed"}]}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","coding":{"tests_failed":1}}""")]
    [TestCase("""{"status":"failed","reason_code":"account_limit","review_issues":[{"id":"r1","severity":"major"}]}""")]
    public void Failed_checks_or_refusals_with_account_limit_are_lasting_not_account_limit(string receipt)
    {
        var cls = StepErrorClassifier.Classify(receipt);
        cls.Kind.Should().Be(StepErrorKind.Lasting);
        cls.ReasonCode.Should().Be(StepErrorClassifier.CheckFailed);
    }

    [TestCase("""{"status":"succeeded"}""")]
    [TestCase("""{"status":"failed","action_outcome":"done","reason_code":"network"}""")]
    [TestCase("""{"status":"failed","calls":[{"id":"call-0","status":"done"}],"reason_code":"timeout"}""")]
    public void Receipts_reporting_done_or_succeeded_are_never_retried(string receipt)
    {
        SafeStepRetryPolicy.HasReportedDone(receipt).Should().BeTrue();
    }

    [Test]
    public void Account_limit_with_done_calls_still_classifies_as_account_limit_with_has_done_calls()
    {
        var withCallDone = StepErrorClassifier.Classify("""{"status":"failed","reason_code":"account_limit","calls":[{"id":"call-0","status":"done"}]}""");
        withCallDone.Kind.Should().Be(StepErrorKind.AccountLimit);
        withCallDone.HasDoneCalls.Should().BeTrue();

        var withActionDone = StepErrorClassifier.Classify("""{"status":"failed","reason_code":"account_limit","action_outcome":"done"}""");
        withActionDone.Kind.Should().Be(StepErrorKind.AccountLimit);
        withActionDone.HasDoneCalls.Should().BeTrue();

        var withoutDone = StepErrorClassifier.Classify("""{"status":"failed","reason_code":"account_limit"}""");
        withoutDone.Kind.Should().Be(StepErrorKind.AccountLimit);
        withoutDone.HasDoneCalls.Should().BeFalse();
    }

    // ── Part 1 SafeStepRetryPolicy: pure reading AI steps only (no catalog calls) ─

    [Test]
    public void Only_pure_reading_ai_steps_count_as_safe_to_repeat_and_no_catalog_calls_ever_do()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn).Should().BeTrue();

        var extendedReadTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "git_read", "forge_read", "tracker_read" }));
        SafeStepRetryPolicy.IsSafeToRepeat(extendedReadTurn).Should().BeTrue();

        // NO catalog calls are retried automatically in Part 1 (verify_gate & project_probe execute project code;
        // local_flow.run prepares worktrees; hygiene/git/forge/tracker actions are catalog calls).
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.ProjectProbe(new[] { ProjectProbeKind.GitStatus }))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.HygieneAction(HygieneOp.Scan))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.TrackerAction(CatalogCalls.LocalFlowRun))).Should().BeFalse();

        // Desktop-dispatched mutating stage names are excluded even if carrying a reading-only provider_turn.
        foreach (var excluded in new[] { "sync", "triage.mark", "triage.unmark", "labels.write", "split.create" })
        {
            var step = StepJsonFor(excluded, new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
            SafeStepRetryPolicy.IsSafeToRepeat(step).Should().BeFalse($"Desktop dispatches stage '{excluded}' specially");
        }

        // On the wire after_calls is a whole number (> 0 means post-turn calls exist -> NOT reading-only).
        var withAfterCalls = BrainCellWire.Serialize(new InternalStep
        {
            StageId = "work",
            Role = BrainRole.Architect,
            RecommendedTier = ModelTier.Balanced,
            Brief = "With after calls",
            AfterCalls = 1,
            ExactCalls = new() { new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }) },
        });
        SafeStepRetryPolicy.IsSafeToRepeat(withAfterCalls).Should().BeFalse("steps with after_calls > 0 are never reading-only");
    }

    [Test]
    public void Edit_write_bash_push_empty_and_unknown_calls_never_count_as_safe_even_with_read_only_flag()
    {
        // edit and write are NEVER safe to repeat in Part 1 (reading-only only).
        var editTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "edit" }));
        SafeStepRetryPolicy.IsSafeToRepeat(editTurn).Should().BeFalse("edit is not reading-only");

        var writeTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "write" }));
        SafeStepRetryPolicy.IsSafeToRepeat(writeTurn).Should().BeFalse("write is not reading-only");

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
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyWithBash)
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
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyEmptyTools).Should().BeFalse();

        // Triage creates issues / writes labels / unmarks with empty exact_calls (DesktopTriagePolicy.cs:358-396).
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson())
            .Should().BeFalse("empty exact_calls must NEVER count as safe");

        // Cycle implements, repairs, and merges/commits via bash (DesktopCyclePolicy.cs:595-605).
        var bashStep = StepJson(new ExactCall.ProviderTurn(
            BrainRole.Implementer, ModelTier.Balanced, new[] { "read", "grep", "glob", "edit", "write", "bash" }));
        SafeStepRetryPolicy.IsSafeToRepeat(bashStep)
            .Should().BeFalse("bash tool can run git commit/push/merge and must NEVER count as safe");

        // Mutating git/forge/hygiene/tracker calls.
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.GitAction("push"))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.GitAction("commit"))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.ForgeAction("open_pull_request"))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.HygieneAction(HygieneOp.Apply))).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(StepJson(new ExactCall.TrackerAction("unknown.mutating.call"))).Should().BeFalse();

        // Real coded policy steps: Cycle Sync (excluded stage + bash), Cycle Verify (catalog verify_gate),
        // and Triage CreateChildren (excluded stage + empty calls) are NOT safe; Cycle Plan (pure reading AI) IS safe.
        var cycleSync = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Sync });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleSync)).Should().BeFalse();

        var cycleVerify = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Verify });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cycleVerify)).Should().BeFalse("verify_gate runs project code");

        var cyclePlan = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("""{"title":"Fix"}""", false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Plan });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(cyclePlan)).Should().BeTrue();

        var triageCreate = DesktopTriagePolicy.StepFor(DesktopTriagePolicy.Initial("""{"title":"Epic"}""", "v2") with { Stage = DesktopTriagePolicy.CreateChildren });
        SafeStepRetryPolicy.IsSafeToRepeat(BrainCellWire.Serialize(triageCreate)).Should().BeFalse();
    }

    [Test]
    public void Safe_to_repeat_stays_only_as_false_and_true_is_rejected_on_every_stage()
    {
        var readOnlyTurn = StepJson(new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob" }));
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, stageDeclaredSafe: false).Should().BeFalse();
        SafeStepRetryPolicy.IsSafeToRepeat(readOnlyTurn, stageDeclaredSafe: null).Should().BeTrue();

        // Flow loader validation refuses safe_to_repeat: true on EVERY stage (even reading-only stages).
        var readWithTrue = """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "safe_to_repeat": true }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(readWithTrue).Should().Contain(e => e.Contains("safe_to_repeat is false or left out"));

        var editWithTrue = """
        {
          "stages": [
            { "stage_id": "code", "title": "Code", "role": "developer", "kind": "work",
              "allowed_tools": ["read", "edit"], "safe_to_repeat": true }
          ]
        }
        """;
        CatalogFlowPolicy.ValidateSpec(editWithTrue).Should().Contain(e => e.Contains("safe_to_repeat is false or left out"));

        var forbidFlow = """
        {
          "stages": [
            { "stage_id": "scan", "title": "Scan", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "safe_to_repeat": false }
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

    [Test]
    public void TempRetryAutoRound_stores_deduplicated_stage_set_reads_legacy_single_value_and_clears_only_succeeded_stage()
    {
        // Legacy saved state: plain single stage id string is read as a set of one.
        var props = new Dictionary<string, object>
        {
            [DesktopStepRetryState.RetryAutoRoundStageProperty] = "stage_a",
        };
        DesktopStepRetryState.HasUsedTempRetryAutoRound(props, "stage_a").Should().BeTrue();
        DesktopStepRetryState.HasUsedTempRetryAutoRound(props, "stage_b").Should().BeFalse();

        // Marking a second stage preserves the legacy stage and keeps the set deduplicated/bounded.
        DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, "stage_b");
        DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, "stage_a");
        DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, "stage_b");
        DesktopStepRetryState.ReadTempRetryAutoRoundStages(props).Should().BeEquivalentTo(new[] { "stage_a", "stage_b" });

        // Removing stage_b (stage_b succeeded) keeps stage_a intact.
        DesktopStepRetryState.ClearTempRetryAutoRoundForStage(props, "stage_b");
        DesktopStepRetryState.HasUsedTempRetryAutoRound(props, "stage_a").Should().BeTrue();
        DesktopStepRetryState.HasUsedTempRetryAutoRound(props, "stage_b").Should().BeFalse();

        // Removing the last stage removes the property completely.
        DesktopStepRetryState.ClearTempRetryAutoRoundForStage(props, "stage_a");
        props.ContainsKey(DesktopStepRetryState.RetryAutoRoundStageProperty).Should().BeFalse();

        // Full clear (person's answer) clears all unresolved stages.
        DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, "stage_a");
        DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, "stage_b");
        DesktopStepRetryState.ClearTempRetryAutoRound(props);
        props.ContainsKey(DesktopStepRetryState.RetryAutoRoundStageProperty).Should().BeFalse();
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
            var caps = pubStart.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).ToList();
            caps.Should().Contain("optional_max_turns");
            caps.Should().Contain(BrainCellCapabilities.TemporaryErrorRetry);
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
        using (var acctDoc = JsonDocument.Parse(examples["decision_await_human_account_limit"]))
        {
            var opts = acctDoc.RootElement.GetProperty("body").GetProperty("options").EnumerateArray().ToList();
            opts[0].GetProperty("orchestrator").GetBoolean().Should().BeTrue();
            opts[1].TryGetProperty("orchestrator", out _).Should().BeFalse("orchestrator: false is omitted on the wire");
        }

        var childState = BrainCellWire.Deserialize<ChildStateDto>(examples["child_state_retry_wait"]);
        childState.WaitingFor.Should().Be("retry_wait");
        childState.BookmarkToken.Should().Be("bm-child-retry-1");
        childState.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        var ev = BrainCellWire.Deserialize<RunEventDto>(examples["event_retry_scheduled"]);
        ev.Kind.Should().Be(DesktopRunEventKinds.RetryScheduled);
        ev.StageId.Should().Be("scan");
        ev.ReasonCode.Should().Be("rate_limit");

        // Round-9/10 contract doc accuracy assertions
        md.Should().Contain("`answered_by`");
        md.Should().Contain("ONLY on pure reading AI steps");
        md.Should().Contain("`done_actions` and `open_actions`");
        md.Should().NotContain("and `/start` replay (including for subtasks)",
            "public /start replays the original StartRunResponse rather than returning the current account_limit wait");
    }

    [Test]
    public void CatalogFlowPolicy_Advance_resets_stale_StageAccepted_on_rejected_receipt()
    {
        const string specJson = """
        {
          "stages": [
            { "stage_id": "stage_a", "title": "Stage A", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 1,
              "routes": { "pass": "next", "failed": "escalate" }
            },
            { "stage_id": "stage_b", "title": "Stage B", "role": "architect", "kind": "work",
              "allowed_tools": ["read", "grep", "glob"], "max_retries": 1,
              "routes": { "pass": "complete", "failed": "escalate" }
            }
          ]
        }
        """;

        var start = CatalogFlowPolicy.Initial("sample-stale-accepted", specJson, "v2");
        var afterA = CatalogFlowPolicy.Advance(
            start,
            WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect }));
        afterA.StageAccepted.Should().BeTrue();
        afterA.CurrentStageId.Should().Be("stage_b");

        // Feed the in-memory state directly into Advance (no JSON round-trip) with a rejected succeeded receipt (missing executed_role).
        var rejectedB = CatalogFlowPolicy.Advance(
            afterA,
            WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = null }));
        rejectedB.StageAccepted.Should().BeFalse(
            "CatalogFlowPolicy.Advance must reset StageAccepted at entry so an in-memory rejected receipt never inherits a stale true");
    }
}
