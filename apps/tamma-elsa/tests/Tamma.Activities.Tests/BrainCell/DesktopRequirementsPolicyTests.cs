using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class DesktopRequirementsPolicyTests
{
    private const string Ok = WaitForDesktopStepActivity.OutcomeSucceeded;

    [Test]
    public void Proceed_skips_the_questions_and_goes_to_write()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictProceed));
        s.Stage.Should().Be(P.Write);
        s.Rounds.Should().Be(0);
        s.Assumed.Should().BeFalse();
        s.PendingWait.Should().BeNull();
    }

    [Test]
    public void Clarify_asks_then_waits_with_the_questions_and_options()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictClarify));
        s.Stage.Should().Be(P.Ask);
        s = P.Advance(s, Ok, Questions(("Which users?", new[] { "Admins", "Everyone" }), ("What happens on error?", Array.Empty<string>())));

        s.Stage.Should().Be(P.Ask);
        s.Rounds.Should().Be(1);
        var wait = s.PendingWait!;
        wait.ActionKey.Should().BeNull();
        wait.Options.Select(o => o.Id).Should().Equal(P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate);
        wait.Questions!.Select(q => q.Text).Should().Equal("Which users?", "What happens on error?");
        wait.Questions![0].Options.Should().Equal("Admins", "Everyone");
        wait.Questions!.Select(q => q.Id).Should().OnlyHaveUniqueItems();
    }

    [Test]
    public void Escalate_verdict_never_ends_the_request_it_asks_the_open_questions()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictEscalate));
        s.IsTerminal.Should().BeFalse();
        s.Stage.Should().Be(P.Ask, "the ask step writes the concrete questions for the person");
    }

    [Test]
    public void Escalate_verdict_with_no_round_left_writes_the_requirements_on_stated_assumptions()
    {
        var spent = P.Initial() with { Rounds = P.DefaultMaxRounds };
        var s = P.Advance(spent, Ok, Verdict(P.VerdictEscalate));
        s.Stage.Should().Be(P.Write);
        s.Assumed.Should().BeTrue();
        s.AssumptionReason.Should().Be("round_cap");

        s = P.Advance(s, Ok, Json(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('d', 64), ByteLen = 42 } },
        }));
        s.Stage.Should().Be(P.Approve);
        s.PendingWait!.ActionKey.Should().BeNull("a person was needed and none has answered, so no automation level covers it");
        s.PendingWait!.Assumed.Should().BeTrue();
        s.PendingWait!.AssumptionReason.Should().Be("round_cap");
    }

    [Test]
    public void A_question_waits_until_it_is_answered()
        => P.Initial().WaitTimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);

    [Test]
    public void A_blocked_step_asks_the_person_and_there_is_no_step_cap()
    {
        var s = P.Advance(P.Initial(), WaitForDesktopStepActivity.OutcomeBlocked, null);
        s.PendingWait!.ReasonCode.Should().Be("blocked");
        P.ApplyHumanResponse(s, false, P.ChoiceRetry).Stage.Should().Be(P.Assess);

        P.Advance(P.Initial() with { Steps = 10_000 }, Ok, Verdict(P.VerdictProceed)).Stage.Should().Be(P.Write);
    }

    [Test]
    public void Answer_goes_to_incorporate_then_back_to_assess()
    {
        var s = AtFirstWait();
        s = P.ApplyHumanResponse(s, timedOut: false, P.ChoiceAnswer);
        s.Stage.Should().Be(P.Incorporate);
        s = P.Advance(s, Ok, NewQuestions(false));
        s.Stage.Should().Be(P.Assess);
    }

    [Test]
    public void Follow_up_round_only_when_the_answers_opened_a_new_question()
    {
        // Answers raised nothing new: a second "clarify" goes to write on stated assumptions.
        var noNew = Incorporated(AtFirstWait(), newQuestions: false);
        var s = P.Advance(noNew, Ok, Verdict(P.VerdictClarify));
        s.Stage.Should().Be(P.Write);
        s.Assumed.Should().BeTrue();
        s.AssumptionReason.Should().Be("no_new_questions");

        // Answers opened a real new question: one more round.
        var withNew = Incorporated(AtFirstWait(), newQuestions: true);
        s = P.Advance(withNew, Ok, Verdict(P.VerdictClarify));
        s.Stage.Should().Be(P.Ask);
    }

    [Test]
    public void A_question_already_asked_is_not_asked_again()
    {
        var s = Incorporated(AtFirstWait(), newQuestions: true);
        s = P.Advance(s, Ok, Verdict(P.VerdictClarify));
        // Same question, different wording/casing → nothing new → write on assumptions.
        s = P.Advance(s, Ok, Questions(("which USERS??", Array.Empty<string>())));
        s.Stage.Should().Be(P.Write);
        s.AssumptionReason.Should().Be("no_new_questions");
    }

    [Test]
    public void Questions_in_any_script_are_asked()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictClarify));
        s = P.Advance(s, Ok, Questions(("誰が承認しますか？", Array.Empty<string>())));
        s.PendingWait!.Questions!.Should().ContainSingle().Which.Text.Should().Be("誰が承認しますか？");
    }

    [Test]
    public void Round_cap_writes_on_stated_assumptions()
    {
        var s = P.Initial(maxRounds: 2);
        for (var round = 1; round <= 2; round++)
        {
            s = P.Advance(s, Ok, Verdict(P.VerdictClarify));
            s = P.Advance(s, Ok, Questions(($"Question {round}?", Array.Empty<string>())));
            s.Rounds.Should().Be(round);
            s = Incorporated(s, newQuestions: true);
        }

        s = P.Advance(s, Ok, Verdict(P.VerdictClarify));
        s.Stage.Should().Be(P.Write);
        s.Rounds.Should().Be(2);
        s.Assumed.Should().BeTrue();
        s.AssumptionReason.Should().Be("round_cap");
        P.StepFor(s).Brief.Should().Contain("state every assumption");
    }

    [Test]
    public void Default_round_cap_is_three()
        => P.Initial().MaxRounds.Should().Be(3);

    [Test]
    public void Skip_at_ask_writes_on_assumptions_and_escalate_hands_to_a_person()
    {
        P.ApplyHumanResponse(AtFirstWait(), false, P.ChoiceProceed).Should()
            .Match<DesktopRequirementsState>(s => s.Stage == P.Write && s.Assumed && s.AssumptionReason == "user_skipped");
        P.ApplyHumanResponse(AtFirstWait(), false, P.ChoiceEscalate).Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void Write_then_approve_completes_with_the_document()
    {
        var s = AtApproval();
        s.Stage.Should().Be(P.Approve);
        s.PendingWait!.ActionKey.Should().Be("doc.accept.acceptance_criteria");
        s.PendingWait!.Assumed.Should().BeNull();
        s.PendingWait!.AssumptionReason.Should().BeNull();
        s.PendingWait!.Options.Select(o => o.Id).Should().Equal(P.ChoiceApprove, P.ChoiceChange);

        s = P.ApplyHumanResponse(s, false, P.ChoiceApprove);
        s.Stage.Should().Be(P.Complete);
        var d = P.TerminalDirective(s);
        d.Kind.Should().Be(DesktopDirectiveKinds.Complete);
        d.Document!.Sha256.Should().Be(new string('b', 64));
        d.NextWorkflowId.Should().Be("desktop-issue-cycle");
    }

    [Test]
    public void Change_at_approve_loops_back_to_incorporate()
    {
        var s = P.ApplyHumanResponse(AtApproval(), false, P.ChoiceChange);
        s.Stage.Should().Be(P.Incorporate);
        s.IsChange.Should().BeTrue();
        s.Changes.Should().Be(1);
        P.StepFor(s).Brief.Should().Contain("change");

        s = P.Advance(s, Ok, NewQuestions(false));
        s.Stage.Should().Be(P.Assess);
        s.IsChange.Should().BeFalse();
    }

    [Test]
    public void Expired_wait_halts_with_wait_expired()
    {
        var s = P.ApplyHumanResponse(AtFirstWait(), timedOut: true, null);
        s.Stage.Should().Be(P.Halt);
        P.TerminalDirective(s).ReasonCode.Should().Be("wait_expired");
    }

    [Test]
    public void Missing_verdict_retries_then_asks_the_person()
    {
        var s = P.Initial();
        for (var i = 0; i < P.MaxRetries; i++)
        {
            s = P.Advance(s, Ok, "{\"status\":\"succeeded\"}");
            s.Stage.Should().Be(P.Assess);
            s.IsRevision.Should().BeTrue();
        }
        s = P.Advance(s, Ok, "{\"status\":\"succeeded\"}");
        s.Stage.Should().Be(P.Assess);
        s.PendingWait!.ReasonCode.Should().Be("step_failed");
        var carried = P.ApplyHumanResponse(s, false, P.ChoiceRetry);
        carried.Stage.Should().Be(P.Assess);
        carried.Attempts.Should().BeEmpty();
    }

    [Test]
    public void Receipts_over_the_limits_are_refused_and_notes_are_dropped()
    {
        P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt { Verdict = "maybe" },
        }).Should().BeNull();
        P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt
            {
                Questions = Enumerable.Range(0, P.MaxQuestions + 1).Select(i => new WaitQuestion { Text = $"q{i}?" }).ToList(),
            },
        }).Should().BeNull();

        var kept = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Notes = "private-note",
            Requirements = new RequirementsReceipt { Verdict = P.VerdictProceed },
        });
        kept.Should().NotBeNull().And.NotContain("private-note");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static DesktopRequirementsState AtFirstWait()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictClarify));
        return P.Advance(s, Ok, Questions(("Which users?", new[] { "Admins" })));
    }

    private static DesktopRequirementsState Incorporated(DesktopRequirementsState atWait, bool newQuestions)
    {
        var s = P.ApplyHumanResponse(atWait, false, P.ChoiceAnswer);
        return P.Advance(s, Ok, NewQuestions(newQuestions));
    }

    private static DesktopRequirementsState AtApproval()
    {
        var s = P.Advance(P.Initial(), Ok, Verdict(P.VerdictProceed));
        return P.Advance(s, Ok, Json(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('b', 64), ByteLen = 42 } },
        }));
    }

    private static string Verdict(string verdict)
        => Json(new StepReceipt { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { Verdict = verdict } });

    private static string NewQuestions(bool value)
        => Json(new StepReceipt { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { NewQuestions = value } });

    private static string Questions(params (string Text, string[] Options)[] qs)
        => Json(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt
            {
                Questions = qs.Select(q => new WaitQuestion { Text = q.Text, Options = q.Options.ToList() }).ToList(),
            },
        });

    private static string Json(StepReceipt r) => P.ReceiptJsonFor(r)!;
}
