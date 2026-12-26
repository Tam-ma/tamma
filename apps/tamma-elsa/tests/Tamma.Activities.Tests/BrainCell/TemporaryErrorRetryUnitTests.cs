using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class TemporaryErrorRetryUnitTests
{
    // ── Closed reason_code set (Round-3 Point 6 — NO synonyms) ──────────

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
        var receipt = $$"""{"status":"failed","reason_code":"{{code}}"}""";
        var cls = StepErrorClassifier.Classify(receipt);
        cls.Kind.Should().Be(expected);
        cls.ReasonCode.Should().Be(code);
    }

    [TestCase("temporary_error")]
    [TestCase("retry_after_exceeds_window")]
    [TestCase("risky_action_unverified")]
    [TestCase("action_already_applied")]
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

    // ── Independent retry_time_limit_seconds (Round-3 Point 8) ──────────

    [Test]
    public void Default_schedule_time_limit_allows_all_five_pauses_even_with_step_work_between_them()
    {
        var sched = RetryBackoffSchedule.Default;
        sched.PausesSeconds.Should().Equal(10, 30, 60, 180, 300);
        sched.TotalPauseMs.Should().Be(580_000);
        sched.TimeLimitMs.Should().Be(1_200_000, "default retry_time_limit_seconds is 1200s, separate from 580s pause sum");

        long now = 1_000_000;
        long deadline = now + sched.TimeLimitMs;
        for (var i = 0; i < 5; i++)
        {
            var dec = sched.NextDecisionWithDeadline(i, now, deadline);
            dec.ShouldRetry.Should().BeTrue($"pause {i + 1} must run with 30s step work between pauses");
            dec.PauseMs.Should().Be(sched.PausesSeconds[i] * 1000L);
            now += dec.PauseMs + 30_000; // pause + 30s of step work
        }
        sched.NextDecisionWithDeadline(5, now, deadline).ShouldRetry.Should().BeFalse();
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

        // 100s of downtime/work elapsed -> only 20s left < 30s next pause -> stops!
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

    // ── Effect check proof & completeness validation (Round-3 Points 5 & 6) ─

    [Test]
    public void Effect_check_not_applied_requires_succeeded_status_and_complete_actions()
    {
        var actions = new[]
        {
            new EffectCheckAction("action-0", "push", RiskyActionRetryGuard.CheckPush),
            new EffectCheckAction("action-1", "open_pull_request", RiskyActionRetryGuard.CheckPullRequest),
        };

        // Failed check with not_applied MUST count as unknown (Point 5)!
        var failedCheck = new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusFailed,
            Actions = new()
            {
                new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
                new() { ActionId = "action-1", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
            },
        };
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, failedCheck).Verdict.Should().Be(RiskyRetryVerdict.CannotVerify);

        // Incomplete (missing action-1) -> unknown!
        var incomplete = new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new() { new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
        };
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, incomplete).Verdict.Should().Be(RiskyRetryVerdict.CannotVerify);

        // Contradictory (one already_applied with proof, one not_applied) -> unknown!
        var mixed = new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new()
            {
                new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectAlreadyApplied, Proof = new() { RemoteRef = "refs/heads/main", CommitId = "abcdef1234567" } },
                new() { ActionId = "action-1", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
            },
        };
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, mixed).Verdict.Should().Be(RiskyRetryVerdict.CannotVerify);

        // Succeeded with ALL actions not_applied -> VerifiedNotApplied!
        var allAbsent = new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new()
            {
                new() { ActionId = "action-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
                new() { ActionId = "action-1", EffectStatus = RiskyActionRetryGuard.EffectNotApplied },
            },
        };
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, allAbsent).Verdict.Should().Be(RiskyRetryVerdict.VerifiedNotApplied);
    }

    [Test]
    public void Already_applied_requires_valid_structured_proof_per_check_kind_with_no_paths()
    {
        // commit: commit_id + parent_id + tree_id
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckCommit, new EffectCheckProof { CommitId = "abcdef1", ParentId = "1234567", TreeId = "7654321" }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckCommit, new EffectCheckProof { CommitId = "abcdef1" }).Should().BeFalse("missing parent_id and tree_id");

        // push: remote_ref + commit_id
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckPush, new EffectCheckProof { RemoteRef = "refs/heads/feat/x", CommitId = "abcdef1" }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckPush, new EffectCheckProof { RemoteRef = "/Users/me/repo", CommitId = "abcdef1" }).Should().BeFalse("filesystem paths rejected");

        // pull_request: pr_number + repository + base_ref + head_ref + commit_id
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckPullRequest, new EffectCheckProof
        {
            PrNumber = 912, Repository = "Tam-ma/tamma", BaseRef = "main", HeadRef = "feat/x", CommitId = "abcdef1",
        }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(RiskyActionRetryGuard.CheckPullRequest, new EffectCheckProof { PrNumber = 912 }).Should().BeFalse("missing repo/base/head/commit");

        // merge / issue / comment / deploy / external: opaque id (no paths/whitespace)
        foreach (var kind in new[] { RiskyActionRetryGuard.CheckMerge, RiskyActionRetryGuard.CheckIssue, RiskyActionRetryGuard.CheckComment, RiskyActionRetryGuard.CheckDeploy, RiskyActionRetryGuard.CheckExternal })
        {
            RiskyActionRetryGuard.IsValidProof(kind, new EffectCheckProof { Id = "item-42" }).Should().BeTrue(kind);
            RiskyActionRetryGuard.IsValidProof(kind, new EffectCheckProof { Id = "/tmp/path" }).Should().BeFalse(kind);
            RiskyActionRetryGuard.IsValidProof(kind, null).Should().BeFalse(kind);
        }
    }

    // ── LastingErrorRouter & AccountLimit & ToolAvailability (Point 9) ──

    [Test]
    public void Account_limit_routes_to_stop_never_asking_orchestrator_or_person()
    {
        var r = LastingErrorRouter.Route(StepErrorClassifier.AccountLimit, orchestratorAuthorized: true);
        r.Target.Should().Be(LastingErrorTarget.Stop);
        r.ReasonCode.Should().Be(StepErrorClassifier.AccountLimit);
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

    // ── Centralized retry markers (Round-3 Point 10) ────────────────────

    [Test]
    public void ClearWorkflowMarkers_removes_all_workflow_retry_markers_in_one_call()
    {
        var props = new Dictionary<string, object>
        {
            [DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted,
            [DesktopStepMailbox.ForceEffectCheckProperty] = "true",
            ["unrelated"] = "keep",
        };
        DesktopStepRetryState.ClearWorkflowMarkers(props);
        props.Should().ContainKey("unrelated");
        props.Should().NotContainKey(DesktopStepMailbox.LastingErrorReasonProperty);
        props.Should().NotContainKey(DesktopStepMailbox.ForceEffectCheckProperty);
    }
}
