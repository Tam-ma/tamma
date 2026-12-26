using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Core.Actions;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Unit tests for the standalone retry-with-backoff building blocks (Goals A–D):
/// <see cref="StepErrorClassifier"/>, <see cref="RetryBackoffSchedule"/>,
/// <see cref="RiskyActionRetryGuard"/>, and <see cref="LastingErrorRouter"/>.
/// </summary>
[TestFixture]
public class TemporaryErrorRetryUnitTests
{
    // ── Goal A & B: StepErrorClassifier ─────────────────────────────────

    [TestCase("network", StepErrorClassifier.Network)]
    [TestCase("network_error", StepErrorClassifier.Network)]
    [TestCase("unreachable", StepErrorClassifier.Network)]
    [TestCase("provider_turn.network", StepErrorClassifier.Network)]
    [TestCase("timeout", StepErrorClassifier.Timeout)]
    [TestCase("timed_out", StepErrorClassifier.Timeout)]
    [TestCase("provider_turn.timeout", StepErrorClassifier.Timeout)]
    [TestCase("server_error", StepErrorClassifier.ServerError)]
    [TestCase("service_unavailable", StepErrorClassifier.ServerError)]
    [TestCase("unavailable", StepErrorClassifier.ServerError)]
    [TestCase("busy", StepErrorClassifier.Busy)]
    [TestCase("overloaded", StepErrorClassifier.Busy)]
    [TestCase("rate_limit", StepErrorClassifier.RateLimit)]
    [TestCase("rate_limited", StepErrorClassifier.RateLimit)]
    [TestCase("provider_turn.rate_limited", StepErrorClassifier.RateLimit)]
    public void Temporary_error_codes_on_failed_receipt_classify_as_temporary(string wireCode, string expectedCanonical)
    {
        var receipt = "{\"status\":\"failed\",\"reason_code\":\"" + wireCode + "\"}";
        var result = StepErrorClassifier.Classify(receipt);
        result.Kind.Should().Be(StepErrorKind.Temporary);
        result.ReasonCode.Should().Be(expectedCanonical);
    }

    [Test]
    public void Retry_after_ms_and_retry_after_seconds_are_extracted_on_temporary_errors()
    {
        StepErrorClassifier.Classify("""{"status":"failed","reason_code":"rate_limit","retry_after_ms":45000}""")
            .Should().Be(new StepErrorClassification(StepErrorKind.Temporary, "rate_limit", 45_000));

        StepErrorClassifier.Classify("""{"status":"failed","reason_code":"busy","retry_after_seconds":90}""")
            .Should().Be(new StepErrorClassification(StepErrorKind.Temporary, "busy", 90_000));
    }

    [TestCase("""{"status":"succeeded"}""", StepErrorKind.None)]
    [TestCase("""{"status":"needs_revision","reason_code":"rate_limit"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","action_outcome":"denied","reason_code":"network"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","action_outcome":"needs_approval","reason_code":"timeout"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","action_outcome":"nothing_to_do","reason_code":"network"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","tests_passed":false,"reason_code":"timeout"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","lint_passed":false,"reason_code":"busy"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","review_approved":false,"reason_code":"server_error"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"timeout","refusal":{"code":"red_tests_edited","subject_sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"network","coding":{"tests_failed":2}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"network","coding":{"checks":[{"id":"tests","status":"failed","evidence":"x"}]}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"busy","debug":{"repro_passed":false}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"busy","debug":{"matches_root_cause":false}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"busy","debug":{"masking":["catch_all"]}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"busy","debug":{"checks":[{"id":"logs","status":"failed"}]}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"timeout","acceptance":{"criteria":3,"met":2,"unmet":1,"untested":0}}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","reason_code":"timeout","review_issues":[{"id":"f1","severity":"major","category":"correctness"}]}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"blocked","reason_code":"rate_limit"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","notes":"provider_turn.failed"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","notes":"unknown; timeout"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","notes":"timeout"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","notes":"something about network timeout in free text"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed"}""", StepErrorKind.Lasting)]
    [TestCase("not-json", StepErrorKind.Lasting)]
    public void Wrong_result_refusal_failed_check_and_free_text_are_never_temporary(string receipt, StepErrorKind expected)
    {
        StepErrorClassifier.Classify(receipt).Kind.Should().Be(expected);
    }

    [TestCase("account_limit")]
    [TestCase("quota_exhausted")]
    [TestCase("provider_turn.quota_exhausted")]
    public void Account_limit_is_never_temporary_so_cell_does_not_pause(string code)
    {
        var result = StepErrorClassifier.Classify("{\"status\":\"failed\",\"reason_code\":\"" + code + "\"}");
        result.Kind.Should().Be(StepErrorKind.AccountLimit);
        result.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
    }

    [TestCase("tool_missing")]
    [TestCase("missing_tool")]
    [TestCase("provider_turn.tool_unavailable")]
    public void Missing_tool_is_never_temporary_and_carries_tool_missing(string code)
    {
        var result = StepErrorClassifier.Classify("{\"status\":\"failed\",\"reason_code\":\"" + code + "\"}");
        result.Kind.Should().Be(StepErrorKind.MissingTool);
        result.ReasonCode.Should().Be(StepErrorClassifier.ToolMissing);
    }

    // ── Goal A: RetryBackoffSchedule ────────────────────────────────────

    [Test]
    public void Default_schedule_is_10s_30s_1m_3m_5m_then_stops()
    {
        var schedule = RetryBackoffSchedule.Default;
        schedule.PausesSeconds.Should().Equal(10, 30, 60, 180, 300);
        schedule.TotalWindowMs.Should().Be(580_000);

        long elapsed = 0;
        var expectedMs = new long[] { 10_000, 30_000, 60_000, 180_000, 300_000 };
        for (var i = 0; i < expectedMs.Length; i++)
        {
            var d = schedule.NextDecision(i, elapsed);
            d.ShouldRetry.Should().BeTrue();
            d.PauseMs.Should().Be(expectedMs[i]);
            d.Attempt.Should().Be(i + 1);
            d.MaxAttempts.Should().Be(5);
            d.StopReason.Should().BeNull();
            elapsed += d.PauseMs;
        }

        var afterLast = schedule.NextDecision(5, elapsed);
        afterLast.ShouldRetry.Should().BeFalse();
        afterLast.StopReason.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);
    }

    [Test]
    public void Service_retry_after_longer_than_remaining_window_stops_retrying_at_once()
    {
        var schedule = RetryBackoffSchedule.Default;

        // First attempt: 580s left. Asking for 581s stops immediately.
        var tooLong = schedule.NextDecision(0, 0, serviceRetryAfterMs: 581_000);
        tooLong.ShouldRetry.Should().BeFalse();
        tooLong.StopReason.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);

        // First attempt: asking for 45s fits in 580s -> waits max(10s, 45s) = 45s.
        var fits = schedule.NextDecision(0, 0, serviceRetryAfterMs: 45_000);
        fits.ShouldRetry.Should().BeTrue();
        fits.PauseMs.Should().Be(45_000);

        // Last attempt (index 4): 300s left. Asking for 301s stops immediately.
        var lastTooLong = schedule.NextDecision(4, 280_000, serviceRetryAfterMs: 301_000);
        lastTooLong.ShouldRetry.Should().BeFalse();
        lastTooLong.StopReason.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
    }

    [Test]
    public void Custom_flow_data_schedule_is_validated_and_clamped_by_safety_floors()
    {
        RetryBackoffSchedule.Validate(new[] { 5, 15, 30 }).Should().BeEmpty();
        RetryBackoffSchedule.Validate(Array.Empty<int>()).Should().BeEmpty("empty disables retries");
        RetryBackoffSchedule.Validate(new[] { 0 }).Should().NotBeEmpty("below floor");
        RetryBackoffSchedule.Validate(new[] { 4000 }).Should().NotBeEmpty("above ceiling");
        RetryBackoffSchedule.Validate(Enumerable.Repeat(10, 11).ToList()).Should().NotBeEmpty("too many pauses");
        RetryBackoffSchedule.Validate(new[] { 2000, 2000 }).Should().NotBeEmpty("total exceeds ceiling");

        var custom = RetryBackoffSchedule.FromData(new[] { 5, 15 });
        custom.PausesSeconds.Should().Equal(5, 15);
        custom.NextDecision(0).PauseMs.Should().Be(5_000);
        custom.NextDecision(1, 5_000).PauseMs.Should().Be(15_000);
        custom.NextDecision(2, 20_000).ShouldRetry.Should().BeFalse();
    }

    [Test]
    public void Wall_clock_deadline_counts_step_work_and_downtime_not_only_pauses()
    {
        // Schedule [10, 30] -> 40s total window from first error at t=1_000_000.
        var schedule = RetryBackoffSchedule.FromData(new[] { 10, 30 });
        const long startMs = 1_000_000;
        var deadlineMs = startMs + schedule.TotalWindowMs; // 1_040_000

        // Attempt 1 at t=startMs: 40s left -> schedules 10s pause.
        var d1 = schedule.NextDecisionWithDeadline(0, startMs, deadlineMs);
        d1.ShouldRetry.Should().BeTrue();
        d1.PauseMs.Should().Be(10_000);

        // Suppose step work + downtime consumed 20s (now t = startMs + 20s, only 20s left < 30s scheduled pause!).
        var d2 = schedule.NextDecisionWithDeadline(1, startMs + 20_000, deadlineMs);
        d2.ShouldRetry.Should().BeFalse("work + downtime left only 20s before deadline, less than the 30s pause");
        d2.StopReason.Should().Be(StepErrorClassifier.TemporaryErrorExhausted);

        // And a Retry-After of 25s when 15s work elapsed (25s left) fits if <= remaining, while 26s stops immediately.
        var d3 = schedule.NextDecisionWithDeadline(1, startMs + 15_000, deadlineMs, serviceRetryAfterMs: 26_000);
        d3.ShouldRetry.Should().BeFalse();
        d3.StopReason.Should().Be(StepErrorClassifier.RetryAfterExceedsWindow);
    }

    // ── Goal C: RiskyActionRetryGuard (driven by existing action-key data) ─

    private static bool? CatalogLookup(string type, string? key) => CatalogCalls.Find(type, key)?.Changes;

    [TestCase("""{"stage_id":"commit","exact_calls":[{"type":"git_action","action_key":"commit"}]}""")]
    [TestCase("""{"stage_id":"push","exact_calls":[{"type":"git_action","action_key":"push"}]}""")]
    [TestCase("""{"stage_id":"pr","exact_calls":[{"type":"git_action","action_key":"open_pull_request"}]}""")]
    [TestCase("""{"stage_id":"merge","exact_calls":[{"type":"git_action","action_key":"merge"}]}""")]
    [TestCase("""{"stage_id":"merge_pr","exact_calls":[{"type":"git_action","action_key":"merge_pull_request"}]}""")]
    [TestCase("""{"stage_id":"issue","exact_calls":[{"type":"tracker_action","action":"tracker.issue.create"}]}""")]
    [TestCase("""{"stage_id":"comment","exact_calls":[{"type":"forge_action","action":"forge.pr.comment"}]}""")]
    [TestCase("""{"stage_id":"file_issue","exact_calls":[{"type":"file_issue","kind":"tech-debt","title":"t","body":"b"}]}""")]
    [TestCase("""{"stage_id":"release","exact_calls":[{"type":"tracker_action","action":"git.release.publish"}]}""")]
    [TestCase("""{"stage_id":"teardown","exact_calls":[{"type":"tracker_action","action":"preview.teardown"}]}""")]
    [TestCase("""{"stage_id":"deploy","exact_calls":[{"type":"provider_turn","role":"devops","tier":"balanced","allowed_tools":["read"],"skill":"deploy"}]}""")]
    [TestCase("""{"stage_id":"shell","exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","bash"]}]}""")]
    [TestCase("""{"stage_id":"mcp","exact_calls":[{"type":"mcp_tool","server":"s","tool":"deploy"}]}""")]
    public void Risky_actions_cannot_repeat_without_verified_not_applied_check(string stepJson)
    {
        var uncheckedReceipt = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"network"}""", CatalogLookup);
        uncheckedReceipt.IsRisky.Should().BeTrue();
        uncheckedReceipt.Verdict.Should().Be(RiskyRetryVerdict.NeedsCheck);
        uncheckedReceipt.MayRetry.Should().BeFalse();
        uncheckedReceipt.CheckKind.Should().NotBeNullOrEmpty();

        var unverified = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"network","effect_status":"unknown"}""", CatalogLookup);
        unverified.IsRisky.Should().BeTrue();
        unverified.Verdict.Should().Be(RiskyRetryVerdict.CannotVerify);
        unverified.MayRetry.Should().BeFalse();
        unverified.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);

        var already = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"network","effect_status":"already_applied"}""", CatalogLookup);
        already.Verdict.Should().Be(RiskyRetryVerdict.AlreadyApplied);
        already.MayRetry.Should().BeFalse();
        already.ReasonCode.Should().Be(StepErrorClassifier.ActionAlreadyApplied);

        var verified = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"network","effect_status":"not_applied"}""", CatalogLookup);
        verified.Verdict.Should().Be(RiskyRetryVerdict.VerifiedNotApplied);
        verified.MayRetry.Should().BeTrue();
        verified.ReasonCode.Should().BeNull();
    }

    [TestCase("commit", RiskyActionRetryGuard.CheckCommit)]
    [TestCase("push", RiskyActionRetryGuard.CheckPush)]
    [TestCase("open_pull_request", RiskyActionRetryGuard.CheckPullRequest)]
    [TestCase("merge", RiskyActionRetryGuard.CheckMerge)]
    [TestCase("merge_pull_request", RiskyActionRetryGuard.CheckMerge)]
    [TestCase("tracker.issue.create", RiskyActionRetryGuard.CheckIssue)]
    [TestCase("forge.pr.comment", RiskyActionRetryGuard.CheckComment)]
    [TestCase("agent-action:deploy", RiskyActionRetryGuard.CheckDeploy)]
    [TestCase("tool:bash", RiskyActionRetryGuard.CheckExternal)]
    public void Risky_action_check_kind_is_classified_per_action_type(string actionKey, string expectedKind)
    {
        RiskyActionRetryGuard.ClassifyCheckKind(new[] { actionKey }).Should().Be(expectedKind);
    }

    [TestCase("""{"stage_id":"plan","exact_calls":[{"type":"provider_turn","role":"architect","tier":"balanced","allowed_tools":["read","grep","glob"]}]}""")]
    [TestCase("""{"stage_id":"inspect","read_only":true,"exact_calls":[{"type":"provider_turn","role":"devops","tier":"balanced","allowed_tools":["read","bash"]}]}""")]
    [TestCase("""{"stage_id":"verify","exact_calls":[{"type":"verify_gate","gate_id":"v","required_checks":["tests"]}]}""")]
    [TestCase("""{"stage_id":"probe","exact_calls":[{"type":"project_probe","probes":["git_status"]}]}""")]
    [TestCase("""{"stage_id":"checks","exact_calls":[{"type":"tracker_action","action":"forge.pr.checks.wait"}]}""")]
    [TestCase("""{"stage_id":"prep","exact_calls":[{"type":"tracker_action","action":"local_flow.run"}]}""")]
    [TestCase("""{"stage_id":"scan","exact_calls":[{"type":"hygiene_action","action":"scan"}]}""")]
    public void Non_risky_steps_are_safe_to_retry_without_external_check(string stepJson)
    {
        var decision = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"rate_limit"}""", CatalogLookup);
        decision.IsRisky.Should().BeFalse();
        decision.Verdict.Should().Be(RiskyRetryVerdict.SafeToRetry);
        decision.MayRetry.Should().BeTrue();
        decision.RiskyActions.Should().BeEmpty();
    }

    [Test]
    public void ActionCatalog_metadata_drives_risk_classification_directly()
    {
        RiskyActionRetryGuard.IsRiskyActionKey("agent-action:deploy").Should().BeTrue();
        RiskyActionRetryGuard.IsRiskyActionKey("agent-action:rollback").Should().BeTrue();
        RiskyActionRetryGuard.IsRiskyActionKey("tool:git_operations.write").Should().BeTrue();
        RiskyActionRetryGuard.IsRiskyActionKey("tool:shell_execute").Should().BeTrue();
        RiskyActionRetryGuard.IsRiskyActionKey("effect:tracker.work_item.create").Should().BeTrue();

        RiskyActionRetryGuard.IsRiskyActionKey("agent-action:context-scan").Should().BeFalse();
        RiskyActionRetryGuard.IsRiskyActionKey("tool:file_read").Should().BeFalse();
        RiskyActionRetryGuard.IsRiskyActionKey("tool:git_operations.read").Should().BeFalse();
    }

    // ── Goal D: LastingErrorRouter ──────────────────────────────────────

    [Test]
    public void Lasting_error_routes_to_orchestrator_when_authorized_else_person_and_carries_reason()
    {
        var toOrch = LastingErrorRouter.Route(StepErrorClassifier.TemporaryErrorExhausted, orchestratorAuthorized: true);
        toOrch.Should().Be(new LastingErrorRoute("temporary_error", LastingErrorTarget.Orchestrator));

        var toPerson = LastingErrorRouter.Route(StepErrorClassifier.TemporaryErrorExhausted, orchestratorAuthorized: false);
        toPerson.Should().Be(new LastingErrorRoute("temporary_error", LastingErrorTarget.Person));
    }

    [Test]
    public void Missing_tool_carries_reason_and_flags_missing_install_automation()
    {
        var withAuth = LastingErrorRouter.Route(StepErrorClassifier.ToolMissing, orchestratorAuthorized: true);
        withAuth.ReasonCode.Should().Be("tool_missing");
        withAuth.Target.Should().Be(LastingErrorTarget.Orchestrator);
        withAuth.MissingInstallAutomation.Should().BeTrue();

        var withoutAuth = LastingErrorRouter.Route(StepErrorClassifier.ToolMissing, orchestratorAuthorized: false);
        withoutAuth.ReasonCode.Should().Be("tool_missing");
        withoutAuth.Target.Should().Be(LastingErrorTarget.Person);
        withoutAuth.MissingInstallAutomation.Should().BeTrue();
    }

    [TestCase(StepErrorClassifier.RiskyActionUnverified)]
    [TestCase(StepErrorClassifier.ActionAlreadyApplied)]
    [TestCase(StepErrorClassifier.TemporaryErrorExhausted)]
    public void Orchestrator_tries_first_when_authorized_then_person_when_same_result_repeats(string reason)
    {
        var first = LastingErrorRouter.Route(reason, orchestratorAuthorized: true, sameResultAlreadyAutoAnswered: false);
        first.Target.Should().Be(LastingErrorTarget.Orchestrator);
        first.ReasonCode.Should().Be(reason);

        var second = LastingErrorRouter.Route(reason, orchestratorAuthorized: true, sameResultAlreadyAutoAnswered: true);
        second.Target.Should().Be(LastingErrorTarget.Person);
        second.ReasonCode.Should().Be(reason);

        var unauthorized = LastingErrorRouter.Route(reason, orchestratorAuthorized: false, sameResultAlreadyAutoAnswered: false);
        unauthorized.Target.Should().Be(LastingErrorTarget.Person);
    }

    [Test]
    public void Explicit_policy_refusal_always_goes_to_person()
    {
        var routed = LastingErrorRouter.Route(StepErrorClassifier.ActionDenied, orchestratorAuthorized: true);
        routed.Target.Should().Be(LastingErrorTarget.Person);
        routed.ReasonCode.Should().Be(StepErrorClassifier.ActionDenied);
    }

    [TestCase(LastingErrorRouter.ToolOutcomeAvailable, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeAlternative, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeProceedWithout, false, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeInstallRequested, true, ToolAvailabilityAction.RepeatStep)]
    [TestCase(LastingErrorRouter.ToolOutcomeInstallRequested, false, ToolAvailabilityAction.AskPerson)]
    [TestCase(LastingErrorRouter.ToolOutcomeNotAvailable, true, ToolAvailabilityAction.AskPerson)]
    [TestCase(LastingErrorRouter.ToolOutcomeStoppedByPerson, true, ToolAvailabilityAction.StopRun)]
    [TestCase(LastingErrorRouter.ToolOutcomeStoppedByPerson, false, ToolAvailabilityAction.AskPerson)]
    public void Tool_availability_1_0_1_outcomes_route_safely(string outcome, bool endedByPerson, ToolAvailabilityAction expected)
    {
        var route = LastingErrorRouter.RouteToolAvailabilityResult(outcome, endedByPerson);
        route.Action.Should().Be(expected);
        if (expected == ToolAvailabilityAction.RepeatStep)
            route.StepNote.Should().NotBeNullOrWhiteSpace();
    }
}
