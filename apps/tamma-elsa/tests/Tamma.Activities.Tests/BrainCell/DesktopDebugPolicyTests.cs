using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class DesktopDebugPolicyTests
{
    private const string Ok = WaitForDesktopStepActivity.OutcomeSucceeded;

    // ── intake and evidence ─────────────────────────────────────────────

    [Test]
    public void A_clear_report_gathers_evidence_before_reproducing()
    {
        var s = P.Advance(P.Initial(), Ok, Intake(P.VerdictReady, P.EnvTargetRuntime));
        s.Stage.Should().Be(P.Gather);
        s.Environment.Should().Be(P.EnvTargetRuntime);
        P.StepFor(s).Brief.Should().Contain("devops `collect-telemetry`").And.Contain("`logs`").And.Contain("`data`").And.Contain("`changes`");

        s = P.Advance(s, Ok, Gathered(P.EvidenceEnough));
        s.Stage.Should().Be(P.Reproduce);
        P.StepFor(s).Brief.Should().Contain("tester `write-regression-test`").And.Contain("target runtime");
    }

    [Test]
    public void A_thin_report_asks_the_same_question_shape_as_requirements()
    {
        var s = P.Advance(P.Initial(), Ok, Receipt(new DebugReceipt
        {
            Verdict = P.VerdictClarify, Environment = P.EnvProd,
            Questions = new() { new WaitQuestion { Text = "Which route fails?", Options = new() { "/api", "/" } } },
        }));
        s.Stage.Should().Be(P.Intake);
        s.PendingWait!.Questions!.Should().ContainSingle().Which.Options.Should().Equal("/api", "/");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate);

        P.ApplyHumanResponse(s, false, P.ChoiceAnswer).Stage.Should().Be(P.Intake);
        P.ApplyHumanResponse(s, false, P.ChoiceProceed).Stage.Should().Be(P.Gather);
        P.ApplyHumanResponse(s, false, P.ChoiceEscalate).Stage.Should().Be(P.Escalate);
        P.ApplyHumanResponse(s, true, null).ReasonCode.Should().Be("wait_expired");
    }

    [Test]
    public void Thin_evidence_adds_instrumentation_then_gathers_again_up_to_the_cap()
    {
        var s = AtGather();
        s = P.Advance(s, Ok, Gathered(P.EvidenceThin));
        s.Stage.Should().Be(P.Instrument);
        P.StepFor(s).Brief.Should().Contain("developer `add-observability`").And.Contain("request ids");

        s = P.Advance(s, Ok, Receipt(new DebugReceipt { InstrumentationAdded = true, Checks = Checks(P.Instrument) }));
        s.Stage.Should().Be(P.Gather);
        s.InstrumentationAdded.Should().BeTrue();

        s = P.Advance(s, Ok, Gathered(P.EvidenceThin));
        s.Stage.Should().Be(P.Instrument);
        s = P.Advance(s, Ok, Receipt(new DebugReceipt { InstrumentationAdded = true, Checks = Checks(P.Instrument) }));
        // At the cap (2) a still-thin picture goes on to reproduce.
        P.Advance(s, Ok, Gathered(P.EvidenceThin)).Stage.Should().Be(P.Reproduce);
    }

    [Test]
    public void A_receipt_without_its_evidence_is_sent_back_with_what_is_missing()
    {
        var s = AtGather();

        // No evidence document, no data check, and logs "done" with no command.
        var thin = Receipt(new DebugReceipt
        {
            Evidence = P.EvidenceEnough,
            Checks = new()
            {
                new DebugCheck { Check = "logs", Status = P.CheckDone, Commands = 0 },
                new DebugCheck { Check = "config", Status = P.CheckDone, Commands = 1 },
                new DebugCheck { Check = "changes", Status = P.CheckUnavailable },
                new DebugCheck { Check = "traces", Status = P.CheckUnavailable },
            },
        }, docs: 0);
        var next = P.Advance(s, Ok, thin);

        next.Stage.Should().Be(P.Gather);
        next.IsRevision.Should().BeTrue();
        next.Missing.Should().BeEquivalentTo("evidence_document", "commands:logs", "check:data", "check:changes");
        P.StepFor(next).Brief.Should().Contain("Missing: ").And.Contain("check:data");

        // Traces and data may honestly be unavailable; logs and changes must run.
        P.Advance(s, Ok, Receipt(new DebugReceipt
        {
            Evidence = P.EvidenceEnough,
            Checks = new()
            {
                Ran("logs"), Ran("changes"),
                new DebugCheck { Check = "data", Status = P.CheckNotApplicable },
                new DebugCheck { Check = "config", Status = P.CheckUnavailable },
                new DebugCheck { Check = "traces", Status = P.CheckUnavailable },
            },
        })).Stage.Should().Be(P.Reproduce);
    }

    [Test]
    public void Evidence_missing_three_times_asks_the_person_and_carries_on()
    {
        var s = AtGather();
        for (var i = 0; i <= P.MaxRetries; i++) s = P.Advance(s, Ok, Receipt(new DebugReceipt { Evidence = P.EvidenceEnough }));
        s.Stage.Should().Be(P.Gather);
        s.PendingWait!.ReasonCode.Should().Be("evidence_missing");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(P.ChoiceRetry, P.ChoiceStop);
        s.PendingWait.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);

        var carried = P.ApplyHumanResponse(s, false, P.ChoiceRetry);
        carried.Stage.Should().Be(P.Gather);
        carried.Attempts.Should().BeEmpty();
        P.StepJsonFor(carried).Should().NotBeNull();

        var stopped = P.ApplyHumanResponse(s, false, P.ChoiceStop);
        stopped.Stage.Should().Be(P.Escalate);
        stopped.ReasonCode.Should().Be("evidence_missing");
    }

    [Test]
    public void A_blocked_step_asks_the_person_and_there_is_no_step_cap()
    {
        var s = P.Advance(AtGather(), WaitForDesktopStepActivity.OutcomeBlocked, null);
        s.Stage.Should().Be(P.Gather);
        s.PendingWait!.ReasonCode.Should().Be("blocked");
        P.ApplyHumanResponse(s, false, P.ChoiceRetry).IsTerminal.Should().BeFalse();

        var late = P.Advance(AtGather() with { Steps = 10_000 }, WaitForDesktopStepActivity.OutcomeFailed, null);
        late.IsTerminal.Should().BeFalse();
    }

    // ── reproduce cap ───────────────────────────────────────────────────

    [Test]
    public void Not_reproducing_retries_then_waits_for_the_user_at_the_cap()
    {
        var s = AtReproduce();
        s = P.Advance(s, Ok, Repro(false));
        s.Stage.Should().Be(P.Reproduce);
        s.PendingWait.Should().BeNull();
        P.StepFor(s).Brief.Should().Contain("did not reproduce").And.Contain("different approach");

        s = P.Advance(s, Ok, Repro(false));
        s.ReproAttempts.Should().Be(P.DefaultMaxReproAttempts);
        var wait = s.PendingWait!;
        wait.ReasonCode.Should().Be("not_reproduced");
        wait.Options.Select(o => o.Id).Should().Equal(P.ChoiceMoreInfo, P.ChoiceNoRepro, P.ChoiceEscalate);

        var more = P.ApplyHumanResponse(s, false, P.ChoiceMoreInfo);
        more.Stage.Should().Be(P.Reproduce);
        more.ReproAttempts.Should().Be(0);

        var without = P.ApplyHumanResponse(s, false, P.ChoiceNoRepro);
        without.Stage.Should().Be(P.Hypothesize);
        without.NoRepro.Should().BeTrue();

        P.ApplyHumanResponse(s, false, P.ChoiceEscalate).Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void A_reproduction_records_its_report()
    {
        var s = P.Advance(AtReproduce(), Ok, Repro(true));
        s.Stage.Should().Be(P.Hypothesize);
        s.Reproduction!.Kind.Should().Be("test_report");
        P.StepFor(s).Brief.Should().Contain("senior_developer `debug-rootcause`");
    }

    // ── hypothesize ⇄ experiment ────────────────────────────────────────

    [Test]
    public void A_confirmed_hypothesis_advances_to_the_root_cause_document()
    {
        var s = AtExperiment("h1", "h2");
        P.StepFor(s).Brief.Should().Contain("developer `debug`").And.Contain("h1, h2").And.Contain("prediction");

        s = P.Advance(s, Ok, Results(("h1", P.RuledOutResult), ("h2", P.Confirmed)));
        s.Stage.Should().Be(P.RootCauseStage);
        s.ConfirmedId.Should().Be("h2");
        s.Evidence.Should().NotBeNull();
        s.Rounds.Should().Be(1);
    }

    [Test]
    public void All_ruled_out_starts_a_new_round()
    {
        var s = AtExperiment("h1", "h2");
        s = P.Advance(s, Ok, Results(("h1", P.RuledOutResult), ("h2", P.Inconclusive)));
        s.Stage.Should().Be(P.Hypothesize);
        s.RuledOut.Should().Be(1);
        s.Hypotheses.Should().BeEmpty();
        P.StepFor(s).Brief.Should().Contain("ruled out so far: 1");

        s = P.Advance(s, Ok, Hypotheses("h3"));
        s.Rounds.Should().Be(2);
        s.Stage.Should().Be(P.Experiment);
    }

    [Test]
    public void An_experiment_without_a_prediction_or_changing_two_variables_is_sent_back()
    {
        var s = AtExperiment("h1");
        var bad = Receipt(new DebugReceipt
        {
            Results = new() { new DebugExperimentResult { Id = "h1", Result = P.Confirmed, Predicted = false, Variables = 2 } },
        });
        var next = P.Advance(s, Ok, bad);
        next.Stage.Should().Be(P.Experiment);
        next.Missing.Should().BeEquivalentTo("prediction:h1", "one_variable:h1", "instrumentation_added");
    }

    [Test]
    public void The_hypothesis_cap_waits_for_the_user_and_more_info_buys_one_round()
    {
        var s = AtExperiment("h1");
        for (var round = 1; round < P.DefaultMaxRounds; round++)
        {
            s = P.Advance(s, Ok, Results(("h1", P.RuledOutResult)));
            s.Stage.Should().Be(P.Hypothesize);
            s = P.Advance(s, Ok, Hypotheses("h1"));
        }
        s.Rounds.Should().Be(P.DefaultMaxRounds);
        s = P.Advance(s, Ok, Results(("h1", P.RuledOutResult)));

        s.Stage.Should().Be(P.Hypothesize);
        s.PendingWait!.ReasonCode.Should().Be("no_root_cause");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal(P.ChoiceMoreInfo, P.ChoiceEscalate);
        P.StepJsonFor(s).Should().BeNull();

        var more = P.ApplyHumanResponse(s, false, P.ChoiceMoreInfo);
        more.Stage.Should().Be(P.Hypothesize);
        more.PendingWait.Should().BeNull();
        more.MaxRounds.Should().Be(P.DefaultMaxRounds + 1);

        P.ApplyHumanResponse(s, false, P.ChoiceEscalate).Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void A_rejected_root_cause_reopens_the_investigation()
    {
        var s = AtRootCauseReview();
        s.Stage.Should().Be(P.RootCauseReview);
        P.StepFor(s).Role.Should().Be(BrainRole.Reviewer, "the reviewer role gets a different provider from /orc/decide");

        s = P.Advance(s, Ok, Approved(false));
        s.Stage.Should().Be(P.Hypothesize);
        s.RootCause.Should().BeNull();
        P.StepFor(s).Brief.Should().Contain("did not accept the last root cause");
    }

    [Test]
    public void The_root_cause_document_needs_every_section()
    {
        var s = AtExperiment("h1");
        s = P.Advance(s, Ok, Results(("h1", P.Confirmed)));
        s.Stage.Should().Be(P.RootCauseStage);
        P.StepFor(s).Brief.Should().Contain("observability_followups");

        var partial = P.Advance(s, Ok, Receipt(new DebugReceipt { Sections = new() { "cause", "evidence" } }));
        partial.Stage.Should().Be(P.RootCauseStage);
        partial.Missing.Should().Contain("section:instrumentation").And.Contain("section:observability_followups");

        P.Advance(s, Ok, RootCauseDoc()).Stage.Should().Be(P.RootCauseReview);
    }

    // ── fix, verify (masking), review ───────────────────────────────────

    [Test]
    public void Fix_must_cover_error_handling_logging_and_failure_path_tests_and_say_what_happened_to_the_instrumentation()
    {
        var s = AtFix(instrumented: true);
        P.StepFor(s).Brief.Should().Contain("developer `implement-fix`").And.Contain("loud and handled").And.Contain("removed | kept");

        var noDisposition = P.Advance(s, Ok, FixReceipt(instrumentation: null));
        noDisposition.Stage.Should().Be(P.Fix);
        noDisposition.Missing.Should().Contain("instrumentation_disposition");

        var noLogging = P.Advance(s, Ok, Receipt(new DebugReceipt
        {
            ReproPassed = true, Instrumentation = P.Kept,
            Checks = Checks(P.Fix).Where(c => c.Check != "logging").ToList(),
        }, tests: true, kinds: new[] { DocumentKind.Patch, DocumentKind.TestReport }));
        noLogging.Missing.Should().Contain("check:logging");

        var ok = P.Advance(s, Ok, FixReceipt(instrumentation: P.Kept));
        ok.Stage.Should().Be(P.Verify);
        ok.Fix!.Kind.Should().Be("patch");
        ok.InstrumentationDisposition.Should().Be(P.Kept);
    }

    [Test]
    public void Fix_logging_accepts_not_applicable_with_commands_and_rejects_zero_commands_unavailable_and_other_must_run_checks()
    {
        var s = AtFix();

        string FixWithCheck(string code, string status, int commands)
            => Receipt(new DebugReceipt
            {
                ReproPassed = true,
                Checks = Checks(P.Fix)
                    .Select(c => c.Check == code ? new DebugCheck { Check = code, Status = status, Commands = commands } : c)
                    .ToList(),
            }, tests: true, kinds: new[] { DocumentKind.TestReport, DocumentKind.Patch });

        // fix/logging = not_applicable with >= 1 command is accepted.
        var accepted = P.Advance(s, Ok, FixWithCheck("logging", P.CheckNotApplicable, 1));
        accepted.Stage.Should().Be(P.Verify);
        accepted.Missing.Should().BeEmpty();

        // fix/logging = not_applicable with 0 commands reports commands:logging (not check:logging).
        var zeroCommands = P.Advance(s, Ok, FixWithCheck("logging", P.CheckNotApplicable, 0));
        zeroCommands.Stage.Should().Be(P.Fix);
        zeroCommands.Missing.Should().Equal("commands:logging");

        // fix/logging = unavailable remains refused even with commands >= 1.
        var unavailable = P.Advance(s, Ok, FixWithCheck("logging", P.CheckUnavailable, 1));
        unavailable.Stage.Should().Be(P.Fix);
        unavailable.Missing.Should().Equal("check:logging");

        // All other fix must-run checks stay refused when not_applicable.
        foreach (var other in new[] { "error_handling", "regression_test", "failure_path_tests" })
        {
            var refused = P.Advance(s, Ok, FixWithCheck(other, P.CheckNotApplicable, 1));
            refused.Stage.Should().Be(P.Fix, other);
            refused.Missing.Should().Equal("check:" + other);
        }

        // Other stages' must-run checks (verify/logs, gather/logs) remain refused when not_applicable.
        var verifyLogsNa = P.Advance(AtVerify(), Ok, Receipt(new DebugReceipt
        {
            Masking = new(), MatchesRootCause = true, ReproPassed = true,
            Checks = Checks(P.Verify)
                .Select(c => c.Check == "logs" ? new DebugCheck { Check = "logs", Status = P.CheckNotApplicable, Commands = 1 } : c)
                .ToList(),
        }, tests: true, lint: true));
        verifyLogsNa.Stage.Should().Be(P.Verify);
        verifyLogsNa.Missing.Should().Equal("check:logs");

        var gatherLogsNa = P.Advance(AtGather(), Ok, Receipt(new DebugReceipt
        {
            Evidence = P.EvidenceEnough,
            Checks = Checks(P.Gather)
                .Select(c => c.Check == "logs" ? new DebugCheck { Check = "logs", Status = P.CheckNotApplicable, Commands = 1 } : c)
                .ToList(),
        }));
        gatherLogsNa.Stage.Should().Be(P.Gather);
        gatherLogsNa.Missing.Should().Equal("check:logs");
    }

    [Test]
    public void Fix_and_review_step_texts_describe_logging_evidence_and_review_check()
    {
        var fixStep = P.StepFor(AtFix());
        fixStep.Brief.Should()
            .NotContain("cannot be shown")
            .And.Contain("where the changed path can fail and a logger is called for")
            .And.Contain("name the log statement (file and line) in the evidence document and show output of a run that contains it.")
            .And.Contain("A test command alone is not evidence of logging")
            .And.Contain("not_applicable")
            .And.Contain("at least one inspection command")
            .And.Contain("Put the log statement and run output (for `done`), or the reason (for `not_applicable`), in the evidence document, not only in the reply's notes")
            .And.Contain("Include the evidence for all checks in this step's evidence document on every try, also when nothing changed, because the fix review reads only the evidence document of the latest fix try.");
        fixStep.AcceptanceChecks.Should().Contain(c =>
            c.Contains("done with the log statement and run output")
            && c.Contains("or as not_applicable with the reason")
            && c.Contains("inspection command"));

        var reviewStep = P.StepFor(AtVerify() with { Stage = P.Review });
        reviewStep.Brief.Should()
            .Contain("`logging` report in the evidence document of the latest fix try.")
            .And.Contain("For `not_applicable`, judge whether the written reason holds (no log statement is expected).")
            .And.Contain("For `done`, find the named log statement in the diff or code and check that the run output contains it.")
            .And.Contain("For `done`, if the log statement or its run output is missing, report it as a finding with a stable id.")
            .And.Contain("For `not_applicable`, if the reason is wrong, report that as a finding with a stable id.");
        reviewStep.AcceptanceChecks.Should().Contain(c =>
            c.Contains("latest fix try's evidence document")
            && c.Contains("for done: log statement and run output")
            && c.Contains("for not_applicable: written reason"));
    }

    [TestCase("catch_all")]
    [TestCase("disabled_feature")]
    [TestCase("skipped_test")]
    public void A_fix_that_masks_the_symptom_is_rejected_even_when_everything_is_green(string masking)
    {
        var s = AtVerify();
        s = P.Advance(s, Ok, VerifyReceipt(masking: new() { masking }));
        s.Stage.Should().Be(P.Fix);
        s.FixRounds.Should().Be(1);
        s.Rejection.Should().Contain("masking:" + masking);
        P.StepFor(s).Brief.Should().Contain("masking:" + masking);
    }

    [Test]
    public void Verify_rejects_a_fix_that_misses_the_root_cause_or_leaves_problems_in_the_logs_or_data()
    {
        var s = AtVerify();
        P.Advance(s, Ok, VerifyReceipt(matches: false)).Rejection.Should().Equal("does_not_match_root_cause");

        var logs = P.Advance(s, Ok, VerifyReceipt(failed: "logs"));
        logs.Stage.Should().Be(P.Fix);
        logs.Rejection.Should().Equal("check_failed:logs");

        P.Advance(s, Ok, VerifyReceipt(failed: "data")).Rejection.Should().Equal("check_failed:data");
        P.Advance(s, Ok, VerifyReceipt(reproPassed: false)).Rejection.Should().Equal("repro_failing");
    }

    [Test]
    public void Masking_rejected_past_the_cap_looks_for_another_cause_then_asks_the_person()
    {
        var s = AtVerify();
        for (var i = 0; i < P.DefaultMaxFixRounds; i++)
        {
            s = P.Advance(s, Ok, VerifyReceipt(masking: new() { "catch_all" }));
            s.Stage.Should().Be(P.Fix);
            s = P.Advance(s, Ok, FixReceipt());
        }
        s = P.Advance(s, Ok, VerifyReceipt(masking: new() { "catch_all" }));
        s.Stage.Should().Be(P.Hypothesize, "the cause may be wrong: one more hypothesis round first");
        s.Rehypothesized.Should().BeTrue();
        s.FixRounds.Should().Be(0);
        s.RootCause.Should().BeNull();
        P.StepFor(s).Brief.Should().Contain("The cause may be wrong");

        // The fix runs out of rounds again: now the person is asked, and the flow carries on from the answer.
        s = s with { Stage = P.Verify, FixRounds = P.DefaultMaxFixRounds };
        s = P.Advance(s, Ok, VerifyReceipt(masking: new() { "catch_all" }));
        s.Stage.Should().Be(P.Fix);
        s.PendingWait!.ReasonCode.Should().Be("fix_masks_symptom");
        var carried = P.ApplyHumanResponse(s, false, P.ChoiceRetry);
        carried.Stage.Should().Be(P.Fix);
        carried.FixRounds.Should().Be(0);
        carried.Rehypothesized.Should().BeFalse();
        P.ApplyHumanResponse(s, false, P.ChoiceStop).Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void A_clean_fix_is_reviewed_and_completes_with_the_root_cause_the_fix_and_the_regression_test()
    {
        var s = P.Advance(AtVerify(), Ok, VerifyReceipt());
        s.Stage.Should().Be(P.Review);
        P.StepFor(s).Role.Should().Be(BrainRole.Reviewer);

        P.Advance(s, Ok, Approved(false)).Stage.Should().Be(P.Fix);

        s = P.Advance(s, Ok, Approved(true));
        s.Stage.Should().Be(P.Complete);
        var done = P.TerminalDirective(s);
        done.Kind.Should().Be(DesktopDirectiveKinds.Complete);
        done.Document!.Sha256.Should().Be(Sha('d'));
        done.Fix!.Kind.Should().Be("patch");
        done.RegressionTest!.Kind.Should().Be("test_report");
        P.RunOutcomeOf(s).Should().Be("completed");
    }

    [Test]
    public void Without_a_repro_the_fix_and_verify_do_not_require_the_repro()
    {
        var s = AtReproduce();
        s = P.Advance(s, Ok, Repro(false));
        s = P.Advance(s, Ok, Repro(false));
        s = P.ApplyHumanResponse(s, false, P.ChoiceNoRepro);
        s = P.Advance(s, Ok, Hypotheses("h1"));
        s = P.Advance(s, Ok, Results(("h1", P.Confirmed)));
        s = P.Advance(s, Ok, RootCauseDoc());
        s = P.Advance(s, Ok, Approved(true));
        s.Stage.Should().Be(P.Fix);
        P.StepFor(s).Brief.Should().Contain("There is no reproduction");

        s = P.Advance(s, Ok, FixReceipt(reproPassed: null));
        s.Stage.Should().Be(P.Verify);
        var verify = Receipt(new DebugReceipt
        {
            Masking = new(), MatchesRootCause = true,
            Checks = new() { new DebugCheck { Check = "repro", Status = P.CheckNotApplicable }, Ran("logs"), Ran("data"), Ran("traces") },
        }, tests: true);
        P.Advance(s, Ok, verify).Stage.Should().Be(P.Review);
        P.TerminalDirective(P.Advance(P.Advance(s, Ok, verify), Ok, Approved(true))).RegressionTest.Should().BeNull();
    }

    // ── review findings ─────────────────────────────────────────────────

    [Test]
    public void A_negative_review_routed_as_needs_revision_is_the_reviewers_answer_not_a_retry()
    {
        const string revise = WaitForDesktopStepActivity.OutcomeNeedsRevision;
        WaitForDesktopStepActivity.OutcomeForReceipt(Approved(false)).Should().Be(revise, "the shared step activity routes it this way");

        P.Advance(AtRootCauseReview(), revise, Approved(false)).Stage.Should().Be(P.Hypothesize);

        var review = P.Advance(AtVerify(), Ok, VerifyReceipt());
        P.Advance(review, revise, Approved(false)).Stage.Should().Be(P.Fix);

        // A verify receipt with failing tests is a rejection of the fix too.
        var failing = Receipt(new DebugReceipt { Masking = new(), MatchesRootCause = true, ReproPassed = true, Checks = Checks(P.Verify) }, tests: false);
        var back = P.Advance(AtVerify(), revise, failing);
        back.Stage.Should().Be(P.Fix);
        back.Rejection.Should().Equal("tests_failing");

        // A failed step (status failed) still retries.
        P.Advance(AtVerify(), WaitForDesktopStepActivity.OutcomeFailed, null).Stage.Should().Be(P.Verify);
    }

    [Test]
    public void Verify_rejects_a_failed_repro_check_and_a_lint_failure_even_with_repro_passed()
    {
        P.Advance(AtVerify(), Ok, VerifyReceipt(failed: "repro")).Rejection.Should().Equal("check_failed:repro");

        var lint = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = false,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = Sha('a'), ByteLen = 5 } },
            Debug = new DebugReceipt { Masking = new(), MatchesRootCause = true, ReproPassed = true, Checks = Checks(P.Verify) },
        })!;
        lint.Should().Contain("\"lint_passed\":false");
        P.Advance(AtVerify(), WaitForDesktopStepActivity.OutcomeNeedsRevision, lint).Rejection.Should().Equal("lint_failing");
    }

    [Test]
    public void Fix_needs_a_non_empty_patch_and_separate_evidence_and_its_own_checks_must_pass()
    {
        var s = AtFix();
        var onlyPatch = Receipt(new DebugReceipt { ReproPassed = true, Checks = Checks(P.Fix) }, tests: true, kinds: new[] { DocumentKind.Patch });
        P.Advance(s, Ok, onlyPatch).Missing.Should().Contain("evidence_document");

        var noPatch = Receipt(new DebugReceipt { ReproPassed = true, Checks = Checks(P.Fix) }, tests: true, kinds: new[] { DocumentKind.TestReport });
        P.Advance(s, Ok, noPatch).Missing.Should().Contain("patch");

        var empty = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true,
            Documents = new()
            {
                new DocumentSummary { Kind = DocumentKind.Patch, Sha256 = Sha('a'), ByteLen = 0 },
                new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = Sha('b'), ByteLen = 5 },
            },
            Debug = new DebugReceipt { ReproPassed = true, Checks = Checks(P.Fix) },
        })!;
        P.Advance(s, Ok, empty).Missing.Should().Contain("patch").And.Contain("empty_document");

        var failedCheck = Receipt(new DebugReceipt
        {
            ReproPassed = true,
            Checks = Checks(P.Fix).Select(c => c.Check == "failure_path_tests" ? new DebugCheck { Check = c.Check, Status = P.CheckFailed, Commands = 1 } : c).ToList(),
        }, tests: true, kinds: new[] { DocumentKind.TestReport, DocumentKind.Patch });
        P.Advance(s, Ok, failedCheck).Missing.Should().Contain("failed:failure_path_tests");

        P.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            Receipt(new DebugReceipt { ReproPassed = true, Checks = Checks(P.Fix) }, tests: false, kinds: new[] { DocumentKind.TestReport, DocumentKind.Patch }))
            .Missing.Should().Contain("tests_passing");
    }

    [Test]
    public void A_reproduction_needs_a_test_report_and_hypotheses_need_a_document()
    {
        var notAReport = Receipt(new DebugReceipt { Reproduced = true, Checks = new() { Ran("repro") } }, kinds: new[] { DocumentKind.Summary });
        P.Advance(AtReproduce(), Ok, notAReport).Missing.Should().Contain("test_report");

        var hyp = P.Advance(AtReproduce(), Ok, Repro(true));
        P.Advance(hyp, Ok, Receipt(new DebugReceipt { Hypotheses = new() { new DebugHypothesisRef { Id = "h1", Rank = 1 } } }, docs: 0))
            .Missing.Should().Contain("evidence_document");
    }

    [Test]
    public void Retry_counts_reset_on_accepted_progress()
    {
        var s = AtExperiment("h1");
        var bad = Receipt(new DebugReceipt { InstrumentationAdded = false });
        s = P.Advance(s, Ok, bad);
        s = P.Advance(s, Ok, bad);
        s.Attempts[P.Experiment].Should().Be(2);
        s = P.Advance(s, Ok, Results(("h1", P.RuledOutResult)));
        s = P.Advance(s, Ok, Hypotheses("h2"));
        s.Attempts.Should().NotContainKey(P.Experiment);

        s = P.Advance(s, Ok, bad);
        s.Stage.Should().Be(P.Experiment, "one bad receipt in a new round is not the third failure");
    }

    [Test]
    public void Instrumentation_reported_on_a_rejected_receipt_still_needs_a_disposition()
    {
        var s = AtExperiment("h1");
        s = P.Advance(s, Ok, Receipt(new DebugReceipt
        {
            InstrumentationAdded = true,
            Results = new() { new DebugExperimentResult { Id = "h1", Result = P.Confirmed, Predicted = false, Variables = 1 } },
        }));
        s.Stage.Should().Be(P.Experiment);
        s.InstrumentationAdded.Should().BeTrue();
    }

    [Test]
    public void Hypothesis_ids_are_opaque()
    {
        P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Debug = new DebugReceipt { Hypotheses = new() { new DebugHypothesisRef { Id = "api_key_abc", Rank = 1 } } },
        }).Should().BeNull();
    }

    // ── limits, privacy, routing ────────────────────────────────────────

    [Test]
    public void Unknown_values_are_refused_and_text_is_dropped()
    {
        P.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Debug = new DebugReceipt { Environment = "mars" } }).Should().BeNull();
        P.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Debug = new DebugReceipt { Masking = new() { "made_up" } } }).Should().BeNull();
        P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Debug = new DebugReceipt { Checks = new() { new DebugCheck { Check = "ssh_into_prod", Status = P.CheckDone, Commands = 1 } } },
        }).Should().BeNull();
        P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Debug = new DebugReceipt { Hypotheses = new() { new DebugHypothesisRef { Id = "h1", Rank = 1 }, new DebugHypothesisRef { Id = "h1", Rank = 2 } } },
        }).Should().BeNull();

        var kept = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Notes = "private-notes",
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Other, Sha256 = Sha('a'), ByteLen = 1, Summary = "private-log-line" } },
            Debug = new DebugReceipt { Reproduced = true, Checks = new() { Ran("repro") } },
        })!;
        kept.Should().NotContain("private-").And.Contain("\"reproduced\":true");
    }

    [Test]
    public void Requirements_route_a_bug_with_an_unknown_cause_to_debug()
    {
        P.RouteFor(true).Should().Be(P.WorkflowId);
        P.RouteFor(false).Should().Be(DesktopCyclePolicy.RootWorkflowId);

        var bug = Approve(causeUnknown: true);
        DesktopRequirementsPolicy.TerminalDirective(bug).NextWorkflowId.Should().Be(P.WorkflowId);

        var feature = Approve(causeUnknown: false);
        DesktopRequirementsPolicy.TerminalDirective(feature).NextWorkflowId.Should().Be(DesktopCyclePolicy.RootWorkflowId);

        DesktopRequirementsPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt { Verdict = DesktopRequirementsPolicy.VerdictProceed, CauseUnknown = true },
        }).Should().Contain("\"cause_unknown\":true");
    }

    [Test]
    public void Triage_names_debug_for_a_bug_with_an_unknown_cause_and_nothing_otherwise()
    {
        static DesktopTriageState Triaged(bool causeUnknown, string kind = "backend-bug", string v = "v2")
        {
            var s = DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", v);
            s = DesktopTriagePolicy.Advance(s, Ok, null);
            s = DesktopTriagePolicy.Advance(s, Ok, null);
            s = DesktopTriagePolicy.Advance(s, Ok, """{"triage":{"clarity":"clear"}}""");
            s = DesktopTriagePolicy.Advance(s, Ok, null);
            s = DesktopTriagePolicy.Advance(s, Ok,
                "{\"triage\":{\"kind\":\"" + kind + "\",\"priority\":\"p1\",\"automation\":\"auto\",\"split\":false,\"cause_unknown\":"
                + (causeUnknown ? "true" : "false") + "}}");
            for (var i = 0; i < 4; i++) s = DesktopTriagePolicy.Advance(s, Ok, """{"review_approved":true}""");
            s = DesktopTriagePolicy.Advance(s, Ok, null); // labels.write
            s = DesktopTriagePolicy.Advance(s, Ok, null); // triage.unmark
            s.Stage.Should().Be(DesktopTriagePolicy.Complete);
            return s;
        }

        DesktopTriagePolicy.TerminalDirective(Triaged(true)).NextWorkflowId.Should().Be(P.WorkflowId);
        DesktopTriagePolicy.TerminalDirective(Triaged(false)).NextWorkflowId.Should().BeNull();
        DesktopTriagePolicy.TerminalDirective(Triaged(true, kind: "feature")).NextWorkflowId.Should().BeNull("a feature is not a bug");
        DesktopTriagePolicy.TerminalDirective(Triaged(true, kind: "investigation")).NextWorkflowId.Should().Be(P.WorkflowId);
        DesktopTriagePolicy.TerminalDirective(Triaged(true, v: "v1")).NextWorkflowId.Should().BeNull("v1 keeps the unit complete");
    }

    [Test]
    public void Every_stage_names_its_prompt_store_cell()
    {
        foreach (var stage in new[] { P.Intake, P.Gather, P.Instrument, P.Reproduce, P.Hypothesize, P.Experiment, P.RootCauseStage, P.RootCauseReview, P.Fix, P.Verify, P.Review })
        {
            var (role, action) = P.StagePrompts[stage];
            Tamma.Api.Services.Agents.RolePhaseMap.IsRoleEligibleForPhase(action, role).Should().BeTrue($"{stage} uses {role}/{action}");
            P.StepFor(P.Initial() with { Stage = stage, Hypotheses = new[] { new DebugHypothesis("h1", 1) } })
                .Brief.Should().Contain($"{role} `{action}`");
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "apps", "tamma-elsa"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static DesktopRequirementsState Approve(bool causeUnknown)
    {
        var s = DesktopRequirementsPolicy.Advance(DesktopRequirementsPolicy.Initial(), Ok, BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt { Verdict = DesktopRequirementsPolicy.VerdictProceed, CauseUnknown = causeUnknown },
        }));
        s = DesktopRequirementsPolicy.Advance(s, Ok, BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = Sha('e'), ByteLen = 9 } },
        }));
        return DesktopRequirementsPolicy.ApplyHumanResponse(s, false, DesktopRequirementsPolicy.ChoiceApprove);
    }

    internal static string Sha(char c) => new(c, 64);

    internal static DebugCheck Ran(string check) => new() { Check = check, Status = P.CheckDone, Commands = 1 };

    internal static List<DebugCheck> Checks(string stage)
        => P.RequiredChecks[stage].Report.Select(Ran).ToList();

    /// <summary>A receipt as the bridge would store it (through <see cref="P.ReceiptJsonFor"/>).</summary>
    internal static string Receipt(DebugReceipt d, bool? tests = null, bool? approved = null, int docs = 1, DocumentKind[]? kinds = null, char sha = 'a', bool? lint = null)
    {
        var documents = (kinds ?? Enumerable.Repeat(DocumentKind.Other, docs).ToArray())
            .Select((k, i) => new DocumentSummary { Kind = k, Sha256 = Sha((char)(sha + i)), ByteLen = 10 })
            .ToList();
        return P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = tests, LintPassed = lint, ReviewApproved = approved, Documents = documents, Debug = d,
        }) ?? throw new AssertionException("the receipt was refused");
    }

    internal static string Intake(string verdict, string env) => Receipt(new DebugReceipt { Verdict = verdict, Environment = env });

    internal static string Gathered(string evidence) => Receipt(new DebugReceipt { Evidence = evidence, Checks = Checks(P.Gather) });

    internal static string Repro(bool reproduced)
        => Receipt(new DebugReceipt
        {
            Reproduced = reproduced,
            Checks = new() { new DebugCheck { Check = "repro", Status = reproduced ? P.CheckFailed : P.CheckDone, Commands = 1 } },
        }, kinds: new[] { DocumentKind.TestReport });

    internal static string Hypotheses(params string[] ids)
        => Receipt(new DebugReceipt { Hypotheses = ids.Select((id, i) => new DebugHypothesisRef { Id = id, Rank = i + 1 }).ToList() });

    internal static string Results(params (string Id, string Result)[] results)
        => Receipt(new DebugReceipt
        {
            Results = results.Select(r => new DebugExperimentResult { Id = r.Id, Result = r.Result, Predicted = true, Variables = 1 }).ToList(),
            InstrumentationAdded = false,
        });

    internal static string RootCauseDoc()
        => Receipt(new DebugReceipt { Sections = P.RootCauseSections.ToList() }, kinds: new[] { DocumentKind.Summary }, sha: 'd');

    internal static string Approved(bool approved) => Receipt(new DebugReceipt(), approved: approved, docs: 0);

    internal static string FixReceipt(string? instrumentation = null, bool? reproPassed = true)
        => Receipt(new DebugReceipt { ReproPassed = reproPassed, Instrumentation = instrumentation, Checks = Checks(P.Fix) },
            tests: true, kinds: new[] { DocumentKind.TestReport, DocumentKind.Patch });

    internal static string VerifyReceipt(List<string>? masking = null, bool matches = true, string? failed = null, bool reproPassed = true, bool? lint = true)
        => Receipt(new DebugReceipt
        {
            Masking = masking ?? new(),
            MatchesRootCause = matches,
            ReproPassed = reproPassed,
            Checks = Checks(P.Verify)
                .Select(c => c.Check == failed ? new DebugCheck { Check = c.Check, Status = P.CheckFailed, Commands = 1 } : c).ToList(),
        }, tests: true, lint: lint); // the verify gate runs the linter when the project has one; lint: null is a project without one

    private static DesktopDebugState AtGather() => P.Advance(P.Initial(), Ok, Intake(P.VerdictReady, P.EnvTargetRuntime));

    private static DesktopDebugState AtReproduce() => P.Advance(AtGather(), Ok, Gathered(P.EvidenceEnough));

    private static DesktopDebugState AtExperiment(params string[] ids)
        => P.Advance(P.Advance(AtReproduce(), Ok, Repro(true)), Ok, Hypotheses(ids));

    private static DesktopDebugState AtRootCauseReview()
        => P.Advance(P.Advance(AtExperiment("h1"), Ok, Results(("h1", P.Confirmed))), Ok, RootCauseDoc());

    private static DesktopDebugState AtFix(bool instrumented = false)
    {
        var s = P.Advance(AtRootCauseReview(), Ok, Approved(true));
        return instrumented ? s with { InstrumentationAdded = true } : s;
    }

    private static DesktopDebugState AtVerify() => P.Advance(AtFix(), Ok, FixReceipt());
}
