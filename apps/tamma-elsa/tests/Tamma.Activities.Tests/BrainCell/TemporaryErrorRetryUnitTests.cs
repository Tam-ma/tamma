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
    [TestCase("""{"status":"blocked","reason_code":"rate_limit"}""", StepErrorKind.Lasting)]
    [TestCase("""{"status":"failed","notes":"provider_turn.failed"}""", StepErrorKind.Lasting)]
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
        var unverified = RiskyActionRetryGuard.Evaluate(stepJson, """{"status":"failed","reason_code":"network"}""", CatalogLookup);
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
    [TestCase(StepErrorClassifier.ActionDenied)]
    [TestCase("same_result_after_answer")]
    public void Unverified_risky_actions_refusals_and_same_results_always_go_to_person(string reason)
    {
        var routed = LastingErrorRouter.Route(reason, orchestratorAuthorized: true);
        routed.Target.Should().Be(LastingErrorTarget.Person);
        routed.ReasonCode.Should().Be(reason);
    }
}
