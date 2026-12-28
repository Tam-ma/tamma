using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>untilAnswered</c> and <c>maxChangeRounds</c> of <c>desktop-requirements</c> (engine 25).</summary>
[TestFixture]
public class DesktopRequirementsUntilAnsweredTests
{
    private const string Ok = WaitForDesktopStepActivity.OutcomeSucceeded;
    private const string Person = DesktopLoopSettle.ByPerson;
    private const string Auto = DesktopLoopSettle.ByOrchestrator;

    // ── no round limit ──────────────────────────────────────────────────

    [TestCase(true)]
    [TestCase(false)]
    public void A_new_question_is_asked_however_many_rounds_there_were(bool newQuestions)
    {
        var s = Start();
        for (var round = 1; round <= 15; round++)
        {
            s = Asked(s, $"Question {round}?");
            (s.Rounds, s.PendingWait!.ReasonCode, s.Assumed).Should().Be((round, "clarifying_questions", false));
            s = Incorporated(s, newQuestions);
        }
    }

    [Test]
    public void Max_rounds_is_not_a_limit_and_not_in_the_brief()
    {
        var s = Incorporated(Asked(P.Initial(maxRounds: 1, untilAnswered: true), "One?"), false);
        s = P.Advance(s, Ok, Verdict(P.VerdictClarify));
        s.Stage.Should().Be(P.Ask);
        P.StepFor(s).Brief.Should().Contain("Question rounds so far: 1.").And.NotContain("1 of")
            .And.Contain("Ask one that was not answered and still matters again, in the same words");
    }

    // ── a question that comes back ──────────────────────────────────────

    [Test]
    public void A_question_left_open_is_asked_again_with_the_choice_how_to_go_on()
    {
        var s = Asked(Incorporated(Asked(Start(), "Which users?", "Past ones too?"), true), "past ones TOO?");
        s.Assumed.Should().BeFalse();
        var wait = s.PendingWait!;
        (s.Stage, wait.Kind, wait.ReasonCode).Should().Be((P.Ask, "question", "questions_unsettled"));
        wait.Questions!.Select(q => q.Text).Should().Equal("past ones TOO?");
        wait.Options.Select(o => o.Id).Should().Equal(P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate);
        Incorporated(s, false).Stage.Should().Be(P.Assess);
    }

    [Test]
    public void A_repeat_beside_a_new_question_waits_until_it_comes_back()
    {
        var s = Asked(Incorporated(Asked(Start(), "Which users?", "Past ones too?"), true), "Which users?", "Past ones too?", "Which colour?");
        (s.PendingWait!.ReasonCode, string.Join("|", s.PendingWait.Questions!.Select(q => q.Text))).Should().Be(("clarifying_questions", "Which colour?"));
        s = Asked(Incorporated(s, false), "Past ones too?");
        (s.PendingWait!.ReasonCode, s.PendingWait.Questions!.Single().Text).Should().Be(("questions_unsettled", "Past ones too?"));
    }

    [Test]
    public void The_only_question_the_person_answered_is_never_shown_again()
    {
        var s = Asked(Incorporated(Asked(Start(), "Which users?"), false), "Which users?");
        (s.Stage, s.PendingWait, s.AskAgain).Should().Be((P.Ask, null, true), "something else must be open");
        s = AskedMore(s, "Which users?");
        s.PendingWait!.Questions!.Single().Text.Should().Be(P.GeneralQuestion);
    }

    [TestCase(true, Person, TestName = "It is when the answers step says something is still open")]
    [TestCase(false, Auto, TestName = "It is when the answer was not the person's")]
    public void It_is_shown_again(bool newQuestions, string by)
        => Asked(Incorporated(Asked(Start(), "Which users?"), newQuestions, by), "Which users?").PendingWait!.Questions!.Should().ContainSingle();

    // ── no question, and something is open ──────────────────────────────

    [Test]
    public void The_persons_answers_settle_it_and_nothing_is_assumed()
    {
        var s = AskedWith(Incorporated(Asked(Start(), "A?", "B?"), true), "answers");
        (s.Stage, s.Assumed, s.AssumptionReason).Should().Be((P.Write, false, null));
        P.StepFor(s).Brief.Should().NotContain("every assumption you made where a question was not answered");
        s = P.Advance(s, Ok, Document());
        s.PendingWait!.Assumed.Should().BeNull();
        Marked(s).Should().Equal(P.ChoiceApprove, P.ChoiceChange);
    }

    /// <summary>Also when the person answered some and left the rest.</summary>
    [Test]
    public void What_the_person_left_to_Tamma_is_assumed_and_the_person_approves_it()
    {
        var s = AskedWith(Incorporated(Asked(Start(), "A?", "B?"), true), "left_to_tamma");
        (s.Stage, s.Assumed, s.AssumptionReason).Should().Be((P.Write, true, "left_to_tamma"));
        P.StepFor(s).Brief.Should().Contain("every assumption you made where a question was not answered");
        s = P.Advance(s, Ok, Document());
        (s.PendingWait!.Assumed, s.PendingWait.AssumptionReason).Should().Be((true, "left_to_tamma"));
        Marked(s).Should().Equal(P.ChoiceChange);
    }

    [Test]
    public void Answers_that_settle_it_do_not_clear_an_earlier_assumption()
    {
        var s = P.Advance(P.ApplyHumanResponse(Asked(Start(), "A?"), false, P.ChoiceProceed), Ok, Document());
        s = P.Advance(P.ApplyHumanResponse(s, false, P.ChoiceChange), Ok, NewQuestions(true));
        s = AskedWith(s, "answers");
        (s.Stage, s.Assumed, s.AssumptionReason).Should().Be((P.Write, true, "user_skipped"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("ANSWERS")]
    [TestCase("something_new")]
    public void Without_a_known_reason_ask_runs_once_more_and_then_the_person_gets_a_general_question(string? settledBy)
    {
        var s = AskedWith(Incorporated(Asked(Start(), "A?", "B?"), true), settledBy);
        (s.Stage, s.PendingWait, s.Assumed, s.Rounds).Should().Be((P.Ask, null, false, 1));
        P.StepFor(s).Brief.Should().Contain("Something is still open").And.Contain("Turn the open point into a question");

        s = P.Advance(s, Ok, Json(new RequirementsReceipt { SettledBy = settledBy }));
        var wait = s.PendingWait!;
        (wait.ReasonCode, wait.AutomaticRound, s.Assumed).Should().Be(("questions_unsettled", false, false));
        wait.Questions.Should().ContainSingle().Which.Should().BeEquivalentTo(new DesktopWaitQuestion("r2q1", P.GeneralQuestion, Array.Empty<string>()));
        Marked(s).Should().Equal(new[] { P.ChoiceEscalate }, "the answer is the person's");
        foreach (var choice in new[] { P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate })
            StaysOpen(s, choice);

        // The person's answer settles it when nothing comes after it, on assumptions: nobody can tell that it covers the point.
        var answered = Asked(Incorporated(s, false));
        (answered.Stage, answered.Assumed, answered.AssumptionReason).Should().Be((P.Write, true, "no_new_questions"));
        var skipped = P.ApplyHumanResponse(s, false, P.ChoiceProceed);
        (skipped.Stage, skipped.Assumed, skipped.AssumptionReason).Should().Be((P.Write, true, "user_skipped"));
    }

    [TestCase("answers", false)]
    [TestCase("left_to_tamma", true)]
    public void The_second_ask_may_say_what_settled_it(string settledBy, bool assumed)
    {
        var s = P.Advance(Asked(Incorporated(Asked(Start(), "A?"), true)), Ok, Json(new RequirementsReceipt { SettledBy = settledBy }));
        (s.Stage, s.Assumed).Should().Be((P.Write, assumed));
    }

    [Test]
    public void A_question_wins_over_what_settled_it()
    {
        foreach (var text in new[] { "B?", "C?" })
        foreach (var settledBy in new[] { "answers", "left_to_tamma" })
        {
            var s = P.Advance(Incorporated(Asked(Start(), "A?", "B?"), true), Ok, Verdict(P.VerdictClarify));
            s = P.Advance(s, Ok, Json(new RequirementsReceipt { Questions = new() { new WaitQuestion { Text = text } }, SettledBy = settledBy }));
            s.PendingWait!.Questions!.Single().Text.Should().Be(text);
            s.Assumed.Should().BeFalse();
        }
    }

    /// <summary>The second ask names the point, and it comes back open: the one more ask and the general question start over.</summary>
    [Test]
    public void A_question_that_comes_starts_the_one_more_ask_over()
    {
        var s = AskedMore(Asked(Incorporated(Asked(Start(), "A?"), true)), "What about B?");
        s.PendingWait!.ReasonCode.Should().Be("clarifying_questions");
        s = Asked(Incorporated(s, true));
        (s.Stage, s.AskAgain).Should().Be((P.Ask, true));
        s = AskedMore(s);
        s.GeneralAsked.Should().BeTrue();
        s = Asked(Incorporated(s, true), "What about C?");
        s.PendingWait!.ReasonCode.Should().Be("clarifying_questions");
        s = Asked(Incorporated(s, true));
        (s.Stage, s.AskAgain, s.GeneralAsked).Should().Be((P.Ask, true, false));
    }

    [Test]
    public void A_failed_second_ask_is_still_the_second_one()
    {
        var s = P.Advance(Asked(Incorporated(Asked(Start(), "A?"), true)), WaitForDesktopStepActivity.OutcomeFailed, null);
        P.StepFor(s).Brief.Should().Contain("Something is still open");
        AskedMore(s).PendingWait!.Questions!.Single().Text.Should().Be(P.GeneralQuestion);
    }

    [Test]
    public void Without_the_setting_no_question_left_is_written_on_assumptions_whatever_settled_it()
    {
        foreach (var settledBy in new[] { null, "answers", "left_to_tamma" })
        {
            var s = AskedWith(Incorporated(Asked(P.Initial(), "A?", "B?"), true), settledBy);
            (s.Stage, s.PendingWait, s.Assumed, s.AssumptionReason).Should().Be((P.Write, null, true, "no_new_questions"));
        }
    }

    [Test]
    public void Only_the_persons_skip_goes_on_with_assumptions_and_it_settles_the_question()
    {
        var s = P.ApplyHumanResponse(Asked(Start(), "Which users?", "Past ones too?"), false, P.ChoiceProceed, Person);
        (s.Stage, s.Assumed, s.AssumptionReason).Should().Be((P.Write, true, "user_skipped"));
        s = P.ApplyHumanResponse(P.Advance(s, Ok, Document()), false, P.ChoiceChange, Person);
        s = Asked(P.Advance(s, Ok, NewQuestions(false)), "Past ones too?");
        (s.Stage, s.PendingWait, s.AssumptionReason).Should().Be((P.Write, null, "user_skipped"));
    }

    // ── who decides ─────────────────────────────────────────────────────

    [Test]
    public void The_orchestrator_decides_once_when_a_question_comes_back()
    {
        var s = Asked(Start(), "A?", "B?");
        Marked(s).Should().Equal(P.ChoiceAnswer, P.ChoiceEscalate);
        s = Asked(Incorporated(s, false, Auto), "B?");
        Marked(s).Should().Equal(P.ChoiceAnswer, P.ChoiceEscalate);
        s = Asked(Incorporated(s, true, Auto), "B?");
        Marked(s).Should().Equal(new[] { P.ChoiceEscalate }, "the same question came back after its decision");

        // An answer of a client that reads no marks changes nothing: the same wait stays open, for the person.
        foreach (var choice in new[] { P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate })
            StaysOpen(s, choice);

        s = Asked(Incorporated(s, false, Person), "B?", "A?");
        Marked(s).Should().Equal(P.ChoiceAnswer, P.ChoiceEscalate);
    }

    /// <summary>The cell compares wordings, so a reworded question looks new, and the client may call it new every time.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Reworded_questions_do_not_keep_an_automatic_run_going(bool newQuestions)
    {
        var s = Asked(Start(), "A?");
        s = Asked(Incorporated(s, newQuestions, Auto), "A, that is?");
        Marked(s).Should().Equal(P.ChoiceAnswer, P.ChoiceEscalate);
        s = Asked(Incorporated(s, newQuestions, Auto), "So, A?");
        (s.PendingWait!.ReasonCode, s.PendingWait.Questions!.Single().Text).Should().Be(("questions_unsettled", "So, A?"));
        Marked(s).Should().Equal(P.ChoiceEscalate);
        s = Asked(Incorporated(s, newQuestions, Person), "And B?");
        s.PendingWait!.ReasonCode.Should().Be("clarifying_questions", "the person answered");
    }

    [Test]
    public void Automatic_answers_go_on_while_fewer_questions_are_left()
    {
        var s = Start();
        for (var left = 5; left >= 1; left--)
        {
            s = Asked(s, Enumerable.Range(1, left).Select(i => $"Question {left} {i}?").ToArray());
            Marked(s).Should().Equal(P.ChoiceAnswer, P.ChoiceEscalate);
            s = Incorporated(s, true, Auto);
        }
    }

    /// <summary>Whatever a client reports, automatic answers alone come to a wait that is the person's.</summary>
    [Test]
    public void Automatic_answers_always_come_to_an_end()
    {
        var random = new Random(25);
        for (var run = 0; run < 200; run++)
        {
            var (s, round) = (Start(), 0);
            while (true)
            {
                s = Asked(s, Enumerable.Range(0, random.Next(0, 6)).Select(_ => $"Q{random.Next(12)}?").ToArray());
                if (s.PendingWait is null) s = AskedMore(s);
                if (!Marked(s).Contains(P.ChoiceAnswer)) break;
                s = Incorporated(s, random.Next(2) == 0, Auto);
                (++round).Should().BeLessThan(20);
            }
            (s.PendingWait!.ReasonCode, s.PendingWait.Questions!.Count > 0).Should().Be(("questions_unsettled", true));
        }
    }

    /// <summary>An automatic answer leaves the wait as it is. Handing it over marks it as the person's, and nothing else.</summary>
    private static void StaysOpen(DesktopRequirementsState s, string choice)
    {
        var after = P.ApplyHumanResponse(s, false, choice, Auto);
        after.PendingWait!.PersonOnly.Should().Be(choice == P.ChoiceEscalate);
        P.Serialize(after with { PendingWait = after.PendingWait with { PersonOnly = false } }).Should().Be(P.Serialize(s), choice);
        P.Serialize(P.ApplyHumanResponse(after, false, choice, Auto)).Should().Be(P.Serialize(after));
    }

    [TestCase(P.ChoiceEscalate)]
    [TestCase(P.ChoiceProceed)]
    public void An_automatic_choice_that_is_no_answer_leaves_the_questions_to_the_person(string choice)
    {
        var asked = Asked(Start(), "A?", "B?");
        var s = P.ApplyHumanResponse(asked, false, choice, Auto);
        (s.IsTerminal, s.Stage, s.Assumed, s.PendingWait!.ReasonCode).Should().Be((false, P.Ask, false, "questions_unsettled"));
        s.PendingWait.WaitId.Should().NotBe(asked.PendingWait!.WaitId);
        s.PendingWait.Questions.Should().BeEquivalentTo(asked.PendingWait.Questions);
        Marked(s).Should().BeEmpty("it is the person's now");
        P.ApplyHumanResponse(s, false, P.ChoiceAnswer, Person).Stage.Should().Be(P.Incorporate);
        P.ApplyHumanResponse(s, false, P.ChoiceEscalate, Person).Stage.Should().Be(P.Escalate);
    }

    /// <summary>A step that is blocked asks something else. There the answers mean what they mean without the setting.</summary>
    [TestCase(Auto)]
    [TestCase(DesktopLoopSettle.ByUnknown)]
    public void A_blocked_ask_step_takes_its_own_answers(string by)
    {
        foreach (var until in new[] { true, false })
        {
            var s = P.Advance(P.Advance(P.Initial(untilAnswered: until), Ok, Verdict(P.VerdictClarify)), WaitForDesktopStepActivity.OutcomeBlocked, null);
            s.PendingWait!.ReasonCode.Should().Be("blocked");
            P.ApplyHumanResponse(s, false, P.ChoiceStop, by).Stage.Should().Be(P.Escalate);
            var again = P.ApplyHumanResponse(s, false, P.ChoiceRetry, by);
            (again.Stage, again.PendingWait).Should().Be((P.Ask, null));
        }
    }

    // ── changes ─────────────────────────────────────────────────────────

    [TestCase(0, 3)]
    [TestCase(1, 1)]
    [TestCase(5, 5)]
    [TestCase(99, 10)]
    public void Automatic_changes_have_their_own_number(int setting, int automatic)
    {
        foreach (var until in new[] { true, false })
        {
            var s = P.Initial(maxChangeRounds: setting, untilAnswered: until);
            for (var asked = 0; asked <= automatic; asked++)
            {
                s = P.Advance(P.Advance(s, Ok, Verdict(P.VerdictProceed)), Ok, Document());
                s.PendingWait!.AutomaticRound.Should().Be(asked < automatic, $"{asked} changes were asked for");
                s = P.Advance(P.ApplyHumanResponse(s, false, P.ChoiceChange, Auto), Ok, NewQuestions(false));
            }
            s.Rounds.Should().Be(0);
        }
    }

    // ── what 1.0.0 stores and does ──────────────────────────────────────

    [Test]
    public void Without_the_settings_the_stored_state_and_the_rules_are_todays()
    {
        const string pre910 = """{"stage":"assess","retryLimit":2,"protocolVersion":"v2","steps":0,"attempts":{},"rounds":0,"maxRounds":3,"waitTimeoutSeconds":-1,"openQuestions":[],"askedKeys":[],"newQuestions":false,"assumed":false,"assumptions":null,"said":[],"causeUnknown":false,"assumptionReason":null,"changes":0,"isChange":false,"isRevision":false,"document":null,"pendingWait":null,"waitSeq":0,"lastStage":null,"reasonCode":null,"message":null}""";
        const string todays = """{"stage":"assess","retryLimit":2,"protocolVersion":"v2","steps":0,"attempts":{},"rounds":0,"maxRounds":3,"waitTimeoutSeconds":-1,"openQuestions":[],"askedKeys":[],"newQuestions":false,"assumed":false,"assumptions":null,"said":[],"causeUnknown":false,"assumptionReason":null,"changes":0,"isChange":false,"isRevision":false,"document":null,"pendingWait":null,"waitSeq":0,"stateVersion":1,"lastStage":null,"reasonCode":null,"message":null,"keepCountsOnAutoRetry":true}""";
        P.Serialize(P.Initial()).Should().Be(todays);
        var loadedOld = P.Deserialize(pre910);
        loadedOld.UntilAnswered.Should().BeFalse();
        loadedOld.KeepCountsOnAutoRetry.Should().BeFalse();

        var s = Asked(Incorporated(Asked(P.Initial(), "A?", "B?"), true), "B?");
        (s.Stage, s.Assumed, s.AssumptionReason).Should().Be((P.Write, true, "no_new_questions"));
        var asked = Asked(P.Initial(), "A?");
        var handed = P.ApplyHumanResponse(asked, false, P.ChoiceEscalate, Auto);
        (handed.IsTerminal, handed.PendingWait!.WaitId, handed.PendingWait.HandedOver).Should().Be((false, asked.PendingWait!.WaitId, true));
        P.ApplyHumanResponse(handed, false, P.ChoiceEscalate, Person).Stage.Should().Be(P.Escalate);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static DesktopRequirementsState Start() => P.Initial(untilAnswered: true);

    /// <summary>From <c>assess</c>: the request is unclear, and <c>ask</c> brings these questions.</summary>
    private static DesktopRequirementsState Asked(DesktopRequirementsState s, params string[] texts)
    {
        s = P.Advance(s, Ok, Verdict(P.VerdictClarify));
        return P.Advance(s, Ok, Json(new RequirementsReceipt { Questions = texts.Select(t => new WaitQuestion { Text = t }).ToList() }));
    }

    /// <summary>From <c>assess</c>: the request is unclear, and <c>ask</c> brings no question.</summary>
    private static DesktopRequirementsState AskedWith(DesktopRequirementsState s, string? settledBy)
        => P.Advance(P.Advance(s, Ok, Verdict(P.VerdictClarify)), Ok, Json(new RequirementsReceipt { SettledBy = settledBy }));

    /// <summary>The second <c>ask</c> in a row.</summary>
    private static DesktopRequirementsState AskedMore(DesktopRequirementsState s, params string[] texts)
        => P.Advance(s, Ok, Json(new RequirementsReceipt { Questions = texts.Select(t => new WaitQuestion { Text = t }).ToList() }));

    private static DesktopRequirementsState Incorporated(DesktopRequirementsState atWait, bool newQuestions, string by = Person)
        => P.Advance(P.ApplyHumanResponse(atWait, false, P.ChoiceAnswer, by), Ok, NewQuestions(newQuestions));

    private static IEnumerable<string> Marked(DesktopRequirementsState s)
        => AutomaticAnswers.Mark(P.WorkflowId, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman, StageId = s.Stage, WaitReasonCode = s.PendingWait!.ReasonCode, ActionKey = s.PendingWait.ActionKey, Options = s.PendingWait.Options, Assumed = s.PendingWait.Assumed,
        }, null, s.PendingWait.AutomaticRound == true, s.PendingWait.PersonOnly).Where(o => o.Orchestrator).Select(o => o.Id);

    private static string Verdict(string verdict) => Json(new RequirementsReceipt { Verdict = verdict });
    private static string NewQuestions(bool value) => Json(new RequirementsReceipt { NewQuestions = value });
    private static string Json(RequirementsReceipt r) => P.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Requirements = r })!;

    private static string Document() => P.ReceiptJsonFor(new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('b', 64), ByteLen = 42 } },
    })!;
}
