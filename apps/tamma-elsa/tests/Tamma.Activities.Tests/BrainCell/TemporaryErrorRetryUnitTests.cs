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
    private const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ShaC = "cccccccccccccccccccccccccccccccccccccccc";

    private static IReadOnlyDictionary<string, JsonElement> JsonParams(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    private static string StepJson(params ExactCall[] calls)
        => BrainCellWire.Serialize(new InternalStep
        {
            StageId = "deliver",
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

    // ── Round-4 Point 3: Real ExactCall wire shape, call indices, NO Distinct ─

    [Test]
    public void BuildCheckActions_reads_real_ExactCall_wire_shape_keeps_call_indices_targets_and_duplicates()
    {
        // Built via the real BrainCellWire converter (NEVER hand-typed JSON!).
        var step = StepJson(
            new ExactCall.GitAction("commit", Params: JsonParams($$"""{"expected_parent_id":"{{ShaA}}","expected_tree_id":"{{ShaB}}"}""")),
            new ExactCall.GitAction("push", Params: JsonParams("""{"repository":"Tam-ma/tamma","remote_ref":"refs/heads/feat/x"}""")),
            new ExactCall.GitAction("push", Params: JsonParams("""{"repository":"Tam-ma/tamma","remote_ref":"refs/heads/feat/y"}""")),
            new ExactCall.ForgeAction("open_pull_request", Params: JsonParams("""{"repository":"Tam-ma/tamma","base_ref":"main","head_ref":"feat/x"}""")),
            new ExactCall.TrackerAction("post_comment", Params: JsonParams("""{"repository":"Tam-ma/tamma","issue_id":"910"}""")));

        var actions = RiskyActionRetryGuard.BuildCheckActions(step, (t, k) => CatalogCalls.Find(t, k)?.Changes);
        actions.Should().HaveCount(5, "duplicate push calls stay distinct entries with their own call_index");

        actions[0].ActionId.Should().Be("call-0");
        actions[0].CallIndex.Should().Be(0);
        actions[0].ActionKey.Should().Be("commit");
        actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckCommit);
        actions[0].Target!.ExpectedParentId.Should().Be(ShaA);
        actions[0].Target!.ExpectedTreeId.Should().Be(ShaB);

        actions[1].ActionId.Should().Be("call-1");
        actions[1].CallIndex.Should().Be(1);
        actions[1].ActionKey.Should().Be("push");
        actions[1].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
        actions[1].Target!.RemoteRef.Should().Be("refs/heads/feat/x");

        actions[2].ActionId.Should().Be("call-2");
        actions[2].CallIndex.Should().Be(2);
        actions[2].ActionKey.Should().Be("push");
        actions[2].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
        actions[2].Target!.RemoteRef.Should().Be("refs/heads/feat/y");

        actions[3].ActionId.Should().Be("call-3");
        actions[3].CallIndex.Should().Be(3);
        actions[3].ActionKey.Should().Be("open_pull_request");
        actions[3].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPullRequest);
        actions[3].Target!.BaseRef.Should().Be("main");
        actions[3].Target!.HeadRef.Should().Be("feat/x");

        actions[4].ActionId.Should().Be("call-4");
        actions[4].CallIndex.Should().Be(4);
        actions[4].ActionKey.Should().Be("post_comment");
        actions[4].CheckKind.Should().Be(RiskyActionRetryGuard.CheckComment);
        actions[4].Target!.IssueId.Should().Be("910");
    }

    [Test]
    public void BuildCheckActions_reads_allowed_tools_inside_provider_turn_and_never_flags_read_only_work()
    {
        var readOnlyStep = StepJson(
            new ExactCall.ProviderTurn(BrainRole.Architect, ModelTier.Balanced, new[] { "read", "grep", "glob", "edit", "write" }),
            new ExactCall.VerifyGate("tests", new[] { "tests" }));
        RiskyActionRetryGuard.BuildCheckActions(readOnlyStep).Should().BeEmpty("read-only and worktree-only provider turns need no check_effect");

        var externalToolStep = StepJson(
            new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, new[] { "read", "git_push" }));
        var actions = RiskyActionRetryGuard.BuildCheckActions(externalToolStep);
        actions.Should().ContainSingle();
        actions[0].CallIndex.Should().Be(0);
        actions[0].ActionKey.Should().Be("tool:git_push");
        actions[0].CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
    }

    // ── Independent retry_time_limit_seconds ────────────────────────────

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
            now += dec.PauseMs + 30_000;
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

    // ── Round-4 Point 4: Exact proof matching, not_applied contradictions, external=unknown ─

    [Test]
    public void Effect_check_not_applied_rejects_failed_check_contradicting_proof_or_prior_done_receipt()
    {
        var actions = new[]
        {
            new EffectCheckAction("call-0", 0, "push", RiskyActionRetryGuard.CheckPush,
                new EffectCheckTarget { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x" }),
        };

        // Failed check reporting not_applied -> CannotVerify.
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusFailed,
            Actions = new() { new() { ActionId = "call-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
        }).Verdict.Should().Be(RiskyRetryVerdict.CannotVerify);

        // Succeeded check reporting not_applied WITH contradicting proof -> CannotVerify (Point 4)!
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new()
            {
                new()
                {
                    ActionId = "call-0",
                    EffectStatus = RiskyActionRetryGuard.EffectNotApplied,
                    Proof = new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x", HeadSha = ShaA },
                },
            },
        }).Verdict.Should().Be(RiskyRetryVerdict.CannotVerify, "not_applied with contradicting proof must count as unknown");

        // Original receipt already said action_outcome: done -> not_applied rejected (Point 4)!
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new() { new() { ActionId = "call-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
        }, originalReceiptJson: """{"status":"failed","action_outcome":"done"}""")
            .Verdict.Should().Be(RiskyRetryVerdict.CannotVerify, "not_applied cannot override an original receipt that already reported done");

        // Clean succeeded not_applied with no contradicting proof and no prior done -> VerifiedNotApplied!
        RiskyActionRetryGuard.EvaluateEffectCheckResult(actions, new EffectCheckResult
        {
            Status = RiskyActionRetryGuard.StatusSucceeded,
            Actions = new() { new() { ActionId = "call-0", EffectStatus = RiskyActionRetryGuard.EffectNotApplied } },
        }, originalReceiptJson: """{"status":"failed","reason_code":"network"}""")
            .Verdict.Should().Be(RiskyRetryVerdict.VerifiedNotApplied);
    }

    [Test]
    public void Already_applied_proof_must_match_exact_target_and_external_never_proves_success()
    {
        // commit: full 40-char SHA + exact expected parent & tree
        var commitAct = new EffectCheckAction("call-0", 0, "commit", RiskyActionRetryGuard.CheckCommit,
            new EffectCheckTarget { ExpectedParentId = ShaA, ExpectedTreeId = ShaB });
        RiskyActionRetryGuard.IsValidProof(commitAct, new EffectCheckProof { CommitId = ShaC, ParentId = ShaA, TreeId = ShaB }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(commitAct, new EffectCheckProof { CommitId = "abcdef1", ParentId = ShaA, TreeId = ShaB }).Should().BeFalse("short SHA rejected");
        RiskyActionRetryGuard.IsValidProof(commitAct, new EffectCheckProof { CommitId = ShaC, ParentId = ShaC, TreeId = ShaB }).Should().BeFalse("wrong parent rejected");

        // push: repository + remote_ref + full head_sha matching target
        var pushAct = new EffectCheckAction("call-1", 1, "push", RiskyActionRetryGuard.CheckPush,
            new EffectCheckTarget { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x" });
        RiskyActionRetryGuard.IsValidProof(pushAct, new EffectCheckProof { Repository = "Tam-ma/tamma", RemoteRef = "refs/heads/feat/x", HeadSha = ShaC }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(pushAct, new EffectCheckProof { Repository = "Other/repo", RemoteRef = "refs/heads/feat/x", HeadSha = ShaC }).Should().BeFalse("wrong repo rejected");

        // pull_request: repository + pr_number + base_ref + head_ref + head_sha
        var prAct = new EffectCheckAction("call-2", 2, "open_pull_request", RiskyActionRetryGuard.CheckPullRequest,
            new EffectCheckTarget { Repository = "Tam-ma/tamma", BaseRef = "main", HeadRef = "feat/x" });
        RiskyActionRetryGuard.IsValidProof(prAct, new EffectCheckProof { Repository = "Tam-ma/tamma", PrNumber = 912, BaseRef = "main", HeadRef = "feat/x", HeadSha = ShaC }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(prAct, new EffectCheckProof { Repository = "Tam-ma/tamma", PrNumber = 912, BaseRef = "dev", HeadRef = "feat/x", HeadSha = ShaC }).Should().BeFalse("wrong base_ref rejected");

        // merge: repository + pr_number + merge_commit_sha
        var mergeAct = new EffectCheckAction("call-3", 3, "merge", RiskyActionRetryGuard.CheckMerge,
            new EffectCheckTarget { Repository = "Tam-ma/tamma", PrNumber = 912 });
        RiskyActionRetryGuard.IsValidProof(mergeAct, new EffectCheckProof { Repository = "Tam-ma/tamma", PrNumber = 912, MergeCommitSha = ShaC }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(mergeAct, new EffectCheckProof { Repository = "Tam-ma/tamma", PrNumber = 999, MergeCommitSha = ShaC }).Should().BeFalse("wrong PR number rejected");

        // issue: repository + issue_id
        var issueAct = new EffectCheckAction("call-4", 4, "file_issue", RiskyActionRetryGuard.CheckIssue,
            new EffectCheckTarget { Repository = "Tam-ma/tamma", IssueId = "910" });
        RiskyActionRetryGuard.IsValidProof(issueAct, new EffectCheckProof { Repository = "Tam-ma/tamma", IssueId = "910" }).Should().BeTrue();

        // comment: repository + issue_id + comment_id
        var commentAct = new EffectCheckAction("call-5", 5, "post_comment", RiskyActionRetryGuard.CheckComment,
            new EffectCheckTarget { Repository = "Tam-ma/tamma", IssueId = "910" });
        RiskyActionRetryGuard.IsValidProof(commentAct, new EffectCheckProof { Repository = "Tam-ma/tamma", IssueId = "910", CommentId = "cmt-77" }).Should().BeTrue();

        // deploy: environment + deployment_id + head_sha
        var deployAct = new EffectCheckAction("call-6", 6, "deploy", RiskyActionRetryGuard.CheckDeploy,
            new EffectCheckTarget { Environment = "production" });
        RiskyActionRetryGuard.IsValidProof(deployAct, new EffectCheckProof { Environment = "production", DeploymentId = "dep-42", HeadSha = ShaC }).Should().BeTrue();
        RiskyActionRetryGuard.IsValidProof(deployAct, new EffectCheckProof { Environment = "staging", DeploymentId = "dep-42", HeadSha = ShaC }).Should().BeFalse("wrong environment rejected");

        // external: NEVER proves success (Contract!)
        var extAct = new EffectCheckAction("call-7", 7, "mcp:custom:run", RiskyActionRetryGuard.CheckExternal);
        RiskyActionRetryGuard.IsValidProof(extAct, new EffectCheckProof { DeploymentId = "x", IssueId = "y", HeadSha = ShaC }).Should().BeFalse("external can never prove success");
    }

    // ── Round-4 Point 8: account_limit waits as a lasting error with retry ─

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

    // ── Round-4 Point 9: Centralized DesktopStepRetryState markers ───────

    [Test]
    public void ClearAllRetryAndAnswerMarkers_removes_retry_force_check_counters_and_answer_markers_in_one_call()
    {
        var props = new Dictionary<string, object>
        {
            [DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted,
            [DesktopStepMailbox.ForceEffectCheckProperty] = "true",
            [DesktopStepRetryState.RetryStageIdProperty] = "push",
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

        examples.Keys.Should().Contain(new[]
        {
            "next_step_temporary_failure",
            "decision_wait_retry",
            "decision_check_effect",
            "next_step_effect_check_result",
            "decision_await_human_risky_doubt",
            "child_state_retry_wait",
            "event_effect_check_requested",
        });

        // 1. Temporary failure next-step request
        var tempReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(examples["next_step_temporary_failure"]);
        tempReq.Receipt.Should().NotBeNull();
        tempReq.EffectCheckResult.Should().BeNull();
        tempReq.Receipt!.ReasonCode.Should().Be("rate_limit");
        tempReq.Receipt.RetryAfterMs.Should().Be(15000);

        // 2. wait_retry decision
        var waitRetry = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_wait_retry"])
            .Should().BeOfType<InternalCellDecision.WaitRetry>().Subject.Retry;
        waitRetry.StageId.Should().Be("scan");
        waitRetry.Attempt.Should().Be(1);

        // 3. check_effect decision + matching effect_check_result request
        var checkDecision = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_check_effect"])
            .Should().BeOfType<InternalCellDecision.CheckEffect>().Subject.Check;
        checkDecision.Actions.Should().HaveCount(2);

        var checkReq = BrainCellWire.Deserialize<InternalCellNextStepRequest>(examples["next_step_effect_check_result"]);
        checkReq.Receipt.Should().BeNull();
        checkReq.EffectCheckResult.Should().NotBeNull();
        RiskyActionRetryGuard.EvaluateEffectCheckResult(checkDecision.Actions, checkReq.EffectCheckResult)
            .Verdict.Should().Be(RiskyRetryVerdict.AlreadyApplied, "doc's effect_check_result example must pass real proof validation against doc's check_effect actions");

        // 4. Risky doubt await_human decision
        var doubt = BrainCellWire.Deserialize<InternalCellDecision>(examples["decision_await_human_risky_doubt"])
            .Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        doubt.ReasonCode.Should().Be(StepErrorClassifier.RiskyActionUnverified);
        doubt.Options.Select(o => o.Id).Should().Equal("check_again", "confirm_done", "abort");

        // 5. Parent /continue waiting child state
        var childState = BrainCellWire.Deserialize<ChildStateDto>(examples["child_state_retry_wait"]);
        childState.WaitingFor.Should().Be("retry_wait");
        childState.BookmarkToken.Should().Be("bm-child-retry-1");
        childState.Decision.Should().BeOfType<InternalCellDecision.WaitRetry>();

        // 6. step.effect_check_requested event with dedicated check_kind field
        var ev = BrainCellWire.Deserialize<RunEventDto>(examples["event_effect_check_requested"]);
        ev.Kind.Should().Be(DesktopRunEventKinds.EffectCheckRequested);
        ev.CheckKind.Should().Be(RiskyActionRetryGuard.CheckPush);
        ev.ReasonCode.Should().BeNull();
    }
}
