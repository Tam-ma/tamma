using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using I = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Questions and briefs fit what the gateway takes, whatever goes into them, and a question for the person says so everywhere.</summary>
[TestFixture]
public class DesktopQuestionTextTests
{
    // The gateway counts characters (Unicode scalars), not bytes: tamma-brain, backend.rs, valid_wait and validate_step.
    private const int MaxQuestion = 1_000;
    private const int MaxBrief = 32_000;

    private static int Chars(string text) => text.EnumerateRunes().Count();

    // ── lengths ─────────────────────────────────────────────────────────

    [Test]
    public void A_text_is_measured_in_characters_and_never_cut_inside_one()
    {
        WireText.Length("aé😀ع").Should().Be(4);
        var smiles = string.Concat(Enumerable.Repeat("😀", 10));
        WireText.Cut("a" + smiles, 4).Should().Be("a😀😀😀");
        WireText.Cut(smiles, 10).Should().Be(smiles);
        WireText.Cut(smiles, 0).Should().BeEmpty();
        for (var max = 1; max < 25; max++) WireText.Cut("ab" + smiles + "cd", max).Should().NotContain("\uFFFD").And.Subject.EnumerateRunes().Should().NotContain(r => r.Value == 0xFFFD);
    }

    [TestCase("x")]
    [TestCase("ع")]
    [TestCase("😀")]
    public void A_shortened_text_says_how_much_is_missing(string letter)
    {
        var text = string.Concat(Enumerable.Repeat(letter, 700));
        WireText.Shorten(text, 700).Should().Be(text);
        var some = WireText.Shorten(text, 500);
        Chars(some).Should().BeInRange(495, 500);
        var kept = some.EnumerateRunes().TakeWhile(r => r.ToString() == letter).Count();
        some.Should().EndWith($"[{700 - kept} more characters are not shown here]");
        WireText.Shorten(text, 10).Should().BeEmpty("not even the note fits");
    }

    [TestCase("x")]
    [TestCase("ع")]
    [TestCase("😀")]
    public void No_question_is_too_long_for_the_gateway_and_what_is_asked_stays(string letter)
    {
        const string asks = " What should Tamma do differently?";
        PendingHumanWait Wait(string question) => new() { WaitId = "w", Kind = "escalation", Purpose = null, ReasonCode = "r", Question = question, OriginalReasonCode = "r" };

        var fits = string.Concat(Enumerable.Repeat(letter, MaxQuestion - 1 - asks.Length)) + "." + asks;
        Chars(fits).Should().Be(MaxQuestion);
        Wait(fits).Question.Should().Be(fits, "exactly the limit still fits");

        foreach (var wait in new[] { Wait("a" + fits), Wait("short") with { Question = string.Concat(Enumerable.Repeat(letter, 5_000)) + "." + asks } })
        {
            Chars(wait.Question).Should().BeLessThanOrEqualTo(MaxQuestion);
            wait.Question.Should().EndWith(asks).And.Contain("more characters are not shown here");
        }
        Chars(Wait(string.Concat(Enumerable.Repeat(letter, 5_000))).Question).Should().BeLessThanOrEqualTo(MaxQuestion);
    }

    // ── the question of a stuck review loop ─────────────────────────────

    private static string Words(string word, int chars) => string.Concat(Enumerable.Repeat(word + " ", chars / (word.Length + 1) + 1))[..chars];

    private static ReviewSettle Proposal(string word, int direction, int findings = 32, int assessed = 32) => new()
    {
        Seq = 1, ReviewStage = C.SelfReview, Mode = "orchestrator", ReviseAllowed = true, Trigger = DesktopReviewProgress.StuckReason, Decision = DesktopReviewSettle.Revise,
        ActionKey = DesktopReviewSettle.ActionRevise, Level = 60,
        Issues = Enumerable.Range(0, findings).Select(i => new SettleIssue($"finding-{i:00}-with-an-id-of-32-ch", "major", "acceptance")).ToList(),
        Loop = new LoopDecision
        {
            Direction = Words(word, direction), Rationale = Words(word, 550),
            Assessment = Enumerable.Range(0, assessed).Select(i => new FindingAssessment(
                $"finding-{i:00}-with-an-id-of-32-ch", "wrong_results", "common", "major", null, null, null, false,
                Words(word, 200), Words(word, 200), Words(word, 200))).ToList(),
        },
    };

    private static PendingHumanWait Ask(ReviewSettle settle)
        => DesktopLoopSettle.WaitFor(settle, C.SettleOrchestrator, 1, 60, "The self-review loop is stuck: no progress, also after a different approach.",
            " Tried: 3 fix round(s), then a different approach on the frontier tier.", string.Empty);

    [TestCase("word")]
    [TestCase("كلمة")]
    public void What_the_person_approves_is_there_whole_and_the_rest_gets_shorter(string word)
    {
        var settle = Proposal(word, 550);
        var wait = Ask(settle);
        Chars(wait.Question).Should().BeLessThanOrEqualTo(MaxQuestion);
        wait.Kind.Should().Be("action_approval");
        wait.Question.Should().Contain($"\"{settle.Loop!.Direction}\"").And.Contain("Open findings: finding-00").And.Contain(" more.");
        wait.Question.Should().NotContain("finding-31", "the last ones are counted");
    }

    [TestCase("word")]
    [TestCase("كلمة")]
    public void A_proposal_that_cannot_be_shown_whole_is_not_there_to_approve(string word)
    {
        var settle = Proposal(word, 990);
        var wait = Ask(settle);
        Chars(wait.Question).Should().BeLessThanOrEqualTo(MaxQuestion);
        (wait.Kind, wait.PersonOnly, wait.ActionKey).Should().Be(("escalation", true, null));
        wait.Options.Select(o => o.Id).Should().NotContain(DesktopReviewSettle.ChoiceApprove);
        wait.Options.Should().OnlyContain(o => o.ActionKey == null);
        wait.Question.Should().Contain("too long to show here").And.EndWith("Give the agents a direction, record it as a known issue, or defer it as tech debt?");
        DesktopLoopSettle.IsLoopWait(settle, wait).Should().BeTrue();
        DesktopLoopSettle.Answer(settle, wait, "retry", "Sort by date.").Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be("Sort by date.");
    }

    /// <summary>A direction and a fix are stored whole or not at all, counted in characters as the client counts them.</summary>
    [TestCase("w")]
    [TestCase("😀")]
    public void What_is_to_be_carried_out_is_never_cut_on_the_way_in(string character)
    {
        // In words: one long run of letters is taken for a secret.
        static string Of(string c, int n) => string.Concat(Enumerable.Range(1, n).Select(i => i % 5 == 0 ? " " : c));
        var fits = Of(character, DesktopReviewSettle.MaxReasonChars - 4) + "end.";
        var kept = DesktopReviewSettle.Filter(new SettleReceipt { Decision = "revise", Direction = fits, SuggestedFix = fits })!;
        (kept.Direction, kept.SuggestedFix).Should().Be((fits, fits));
        var tooLong = DesktopReviewSettle.Filter(new SettleReceipt { Decision = "revise", Direction = "x" + fits, SuggestedFix = "x" + fits })!;
        (tooLong.Direction, tooLong.SuggestedFix).Should().Be((null, null));
    }

    /// <summary>Text that is taken out as a secret does not make a proposal short enough.</summary>
    [Test]
    public void A_proposal_is_measured_before_anything_is_taken_out_of_it()
    {
        var text = string.Concat(Enumerable.Repeat("word ", 100)) + "Bearer " + new string('a', 200) + " end.";
        DesktopReviewSettle.Text(text, int.MaxValue)!.Length.Should().BeLessThan(DesktopReviewSettle.MaxReasonChars);
        var kept = DesktopReviewSettle.Filter(new SettleReceipt { Decision = "revise", Direction = text, SuggestedFix = text })!;
        (kept.Direction, kept.SuggestedFix).Should().Be((null, null));
    }

    [TestCase("tech_debt")]
    [TestCase("known_issue_fix_next")]
    public void A_fix_the_question_did_not_show_is_not_kept_with_the_answer(string choice)
    {
        var fix = Words("word", 100);
        LoopAnswer.Defer Answered(ReviewSettle settle, bool shown)
        {
            var wait = Ask(settle);
            wait.Question.Contains(fix, StringComparison.Ordinal).Should().Be(shown);
            return DesktopLoopSettle.Answer(settle, wait, choice, null).Should().BeOfType<LoopAnswer.Defer>().Subject;
        }

        var small = Proposal("word", 60, findings: 1, assessed: 1);
        var handed = small with { Decision = DesktopReviewSettle.Person, ActionKey = null, Loop = small.Loop! with { Direction = null, SuggestedFix = fix } };
        Answered(handed, shown: false).SuggestedFix.Should().BeNull();

        var tooLong = Proposal("word", 60) with { Decision = DesktopReviewSettle.Accept, ActionKey = DesktopReviewSettle.ActionAcceptProtected };
        tooLong = tooLong with { Loop = tooLong.Loop! with { Direction = null, DoneKind = "tech_debt", When = "backlog", SuggestedFix = Words("word", 990) } };
        Ask(tooLong).Kind.Should().Be("escalation");
        Answered(tooLong, shown: false).SuggestedFix.Should().BeNull();

        var proposed = handed with { Decision = DesktopReviewSettle.Accept, ActionKey = DesktopReviewSettle.ActionAcceptProtected, Loop = handed.Loop! with { DoneKind = "tech_debt", When = "backlog" } };
        Answered(proposed, shown: true).SuggestedFix.Should().Be(fix);
        DesktopLoopSettle.Answer(proposed, Ask(proposed), "approve", null).Should().BeOfType<LoopAnswer.Defer>().Which.SuggestedFix.Should().Be(fix);
    }

    [Test]
    public void The_persons_own_fix_is_kept_whole_or_asked_for_again()
    {
        var settle = Proposal("word", 60, findings: 1, assessed: 1) with { Decision = DesktopReviewSettle.Person };
        LoopAnswer Say(string words) => DesktopLoopSettle.Answer(settle, Ask(settle), "tech_debt", words);

        var fits = Words("word", 900) + " end.";
        Say(fits).Should().BeOfType<LoopAnswer.Defer>().Which.SuggestedFix.Should().Be(fits);
        Say(Words("word", 1_200) + " end.").Should().BeOfType<LoopAnswer.AskAgain>().Which.Prefix.Should().Contain("1,205").And.Contain("1,000");
    }

    /// <summary>What repeats in the question makes room for the proposal, also after an answer that could not be used.</summary>
    [Test]
    public void A_long_list_of_findings_does_not_push_a_proposal_out_of_its_question()
    {
        var fix = Words("fix", 500) + "to the end.";
        var ids = Enumerable.Range(0, 32).Select(i => $"finding-{i:00}-with-an-id-of-32-ch").ToList();
        var loop = new ReviewLoop { Rounds = 3, LastReason = DesktopReviewProgress.FindingRepeated, Repeated = ids };
        var settle = Proposal("word", 60, findings: 1, assessed: 1);
        settle = settle with
        {
            Trigger = DesktopReviewProgress.StuckReason, Decision = DesktopReviewSettle.Accept, ActionKey = DesktopReviewSettle.ActionAcceptProtected,
            Loop = settle.Loop! with { Direction = null, DoneKind = "tech_debt", When = "backlog", SuggestedFix = fix },
        };
        void Same(PendingHumanWait asked, PendingHumanWait again)
        {
            asked.Question.Should().Contain(fix).And.MatchRegex(@"unfixed: (\d+,|.*and \d+ more)");
            asked.Kind.Should().Be("action_approval");
            again.Question.Should().Contain(fix, "the correction does not take its place");
            (again.Kind, again.PersonOnly).Should().Be(("action_approval", true));
            again.Question.Should().Contain("shorten it");
            Chars(again.Question).Should().BeLessThanOrEqualTo(MaxQuestion);
        }
        var tooLong = Words("mine", 1_200);
        const string none = "{}";
        string Receipt() => BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded });

        var cycle = I.Initial("""{"title":"t","labels":["tamma:docs"]}""", false, protocolVersion: "v2") with { Stage = I.SettleOrchestrator, Settle = settle, ReviewLoop = loop };
        var asked = I.ApplyHumanResponse(I.Advance(cycle, W.OutcomeFailed, none) with { Settle = settle }, false, "nonsense", null);
        Same(asked.PendingWait!, I.ApplyHumanResponse(asked, false, "tech_debt", tooLong).PendingWait!);

        var coding = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2") with { Stage = C.SettleOrchestrator, Settle = settle, SelfReviewLoop = loop };
        var codingAsked = C.ApplyHumanResponse(C.Advance(coding, W.OutcomeSucceeded, Receipt()) with { Settle = settle }, false, "nonsense", null);
        Same(codingAsked.PendingWait!, C.ApplyHumanResponse(codingAsked, false, "tech_debt", tooLong).PendingWait!);

        var debug = D.Initial() with { Stage = D.SettleOrchestrator, Settle = settle, ReviewLoop = loop };
        var debugAsked = D.ApplyHumanResponse(D.Advance(debug, W.OutcomeSucceeded, Receipt()) with { Settle = settle }, false, "nonsense", null);
        Same(debugAsked.PendingWait!, D.ApplyHumanResponse(debugAsked, false, "tech_debt", tooLong).PendingWait!);
    }

    /// <summary>What is taken out of a text does not make it short enough.</summary>
    [Test]
    public void A_fix_the_person_writes_is_measured_as_they_wrote_it()
    {
        var settle = Proposal("word", 60, findings: 1, assessed: 1) with { Decision = DesktopReviewSettle.Person };
        var fix = Words("word", 900) + " Bearer " + new string('a', 200) + " end.";
        DesktopLoopSettle.Answer(settle, Ask(settle), "tech_debt", fix).Should().BeOfType<LoopAnswer.AskAgain>().Which.Prefix.Should().Contain("1,113");
        // White space at the ends is not part of it.
        DesktopLoopSettle.Answer(settle, Ask(settle), "tech_debt", "  " + Words("word", 990) + "end.  \n").Should().BeOfType<LoopAnswer.Defer>();
    }

    [Test]
    public void A_question_with_room_for_everything_leaves_nothing_out()
    {
        var wait = Ask(Proposal("word", 60, findings: 1, assessed: 0));
        wait.Question.Should().Contain("Tried: 3").And.Contain("The Orchestrator's reason:").And.NotContain("not shown here").And.NotContain(" more.");
    }

    // ── a question for the person says so everywhere ────────────────────

    [Test]
    public void A_question_for_the_person_names_no_action_to_answer_it_by()
    {
        var wait = new PendingHumanWait
        {
            WaitId = "w", Kind = "escalation", Purpose = null, ReasonCode = "r", Question = "?", OriginalReasonCode = "r", ActionKey = "push", AutomaticRound = true,
            Options = new[] { new DesktopWaitOption("retry", "Again", ActionKey: "push"), new DesktopWaitOption("abort", "Stop") },
        }.ForThePerson();
        (wait.PersonOnly, wait.AutomaticRound, wait.ActionKey).Should().Be((true, false, null));
        wait.Options.Should().OnlyContain(o => o.ActionKey == null);
        (wait with { Kind = "action_approval", ActionKey = "push" }).ForThePerson().ActionKey.Should().Be("push", "an approval still says what it approves");
    }

    // ── a part that stops at a question of the person's ─────────────────

    [TestCase(true)]
    [TestCase(false)]
    public void The_issue_asks_the_person_what_only_they_decide_in_a_part(bool needsPerson)
    {
        var child = new DesktopChildResult("coding-1", "escalated", ReasonCode: "retries_exhausted", Message: "Out of attempts.", StageId: C.Green, NeedsPerson: needsPerson);
        JsonSerializer.Serialize(child, DesktopStepMailbox.Json).Contains("needsPerson").Should().Be(needsPerson, "an older record has no such field");

        var asked = I.Advance(I.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, protocolVersion: "v2") with { Stage = I.Implement },
            W.OutcomeFailed, null, JsonSerializer.Serialize(new[] { child }, DesktopStepMailbox.Json));
        (asked.PendingWait!.ReasonCode, asked.PendingWait.PersonOnly).Should().Be(("child_escalated", needsPerson));
        if (!needsPerson) return;
        asked.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);
        var auto = I.ApplyHumanResponse(asked, false, "retry", "Go on.", DesktopLoopSettle.ByOrchestrator);
        (auto.Stage, auto.PendingWait!.WaitId, auto.PendingWait.HandedOver).Should().Be((asked.Stage, asked.PendingWait.WaitId, true));
    }

    [Test]
    public void With_several_parts_stopped_the_one_only_the_person_can_settle_is_asked_first()
    {
        var parts = new[]
        {
            new DesktopChildResult("coding-1", "escalated", ReasonCode: "retries_exhausted", Message: "Out of attempts.", StageId: C.Green),
            new DesktopChildResult("coding-2", "escalated", ReasonCode: "red_tests_edited", Message: "The tests changed.", StageId: C.Verify, NeedsPerson: true),
        };
        var asked = I.Advance(I.Initial("""{"title":"t","labels":["tamma:feature","fanout:2"]}""", false, protocolVersion: "v2") with { Stage = I.Implement },
            W.OutcomeFailed, null, JsonSerializer.Serialize(parts, DesktopStepMailbox.Json));
        asked.PendingWait!.PersonOnly.Should().BeTrue();
        asked.PendingWait.Question.Should().Contain("The tests changed.");
    }

    [Test]
    public void A_part_tells_its_parent_that_the_decision_is_the_persons()
    {
        var part = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", isChild: true, "v2") with
        {
            Stage = C.Verify, RefactorDone = true, RedTestsSha256 = new string('a', 64), TestsWritten = 2, RedTestsFailed = 2,
        };
        for (var i = 0; i < 20 && !part.IsTerminal; i++)
            part = C.Advance(part with { Stage = C.Verify }, W.OutcomeSucceeded, C.ReceiptJsonFor(C.Verify, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
                Coding = new CodingReceipt
                {
                    Checks = C.RequiredChecks(C.Verify).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = $"ran the project's command for {id}; all good" }).ToList(),
                    RedTestsSha256 = new string('b', 64),
                },
            }));
        part.ReasonCode.Should().Be("retries_exhausted");
        part.Message.Should().Contain("other tests than the accepted ones");
        C.TerminalDirective(part).NeedsPerson.Should().BeTrue();

        var stuck = DesktopReviewProgressTests.Decide(DesktopReviewProgressTests.Stuck(isChild: true), "person", DesktopReviewProgressTests.Assess("sum_order", "wrong_results", "common", "critical"));
        stuck.IsTerminal.Should().BeTrue();
        C.TerminalDirective(stuck).NeedsPerson.Should().BeTrue();

        C.TerminalDirective(C.Advance(part with { Stage = C.Verify, ReasonCode = null, EndNeedsPerson = false }, W.OutcomeBlocked, null)).NeedsPerson.Should().BeFalse();
    }

    // ── an approval after a change ──────────────────────────────────────

    private const string NeedsApproval = """{"status":"succeeded","action_outcome":"needs_approval"}""";

    [TestCase(I.Push, "push")]
    [TestCase(I.Implement, "commit")]
    public void The_approval_after_a_change_is_the_persons_whether_the_work_changed_or_not(string stage, string action)
    {
        var at = I.Initial("""{"title":"t","labels":["tamma:docs"]}""", false, protocolVersion: "v2", approvalChanges: true) with { Stage = stage };
        DesktopCycleState Asks(DesktopCycleState s) => I.Advance(s, W.OutcomeNeedsApproval, $$"""{"status":"succeeded","action_outcome":"needs_approval","action_key":"{{action}}"}""");

        var first = Asks(at);
        first.PendingWait!.PersonOnly.Should().BeFalse();
        var sent = I.Deserialize(I.Serialize(I.ApplyHumanResponse(first, false, "request_changes", null)));

        var changed = Asks(sent with { Stage = stage, Rework = null });
        (changed.PendingWait!.PersonOnly, changed.PendingWait.ActionKey).Should().Be((true, action));
        changed.PendingWait.Options.Should().OnlyContain(o => o.ActionKey == null);
        var same = I.Advance(sent, W.OutcomeSucceeded, """{"status":"succeeded","changed":false}""");
        same.PendingWait!.PersonOnly.Should().BeTrue();
        same.PendingWait.Question.Should().StartWith("The work came back without a change.");

        // Nobody but the person approves it, and their yes gives the next one back.
        I.ApplyHumanResponse(changed, false, "approve", null, DesktopLoopSettle.ByOrchestrator).PendingWait!.WaitId.Should().Be(changed.PendingWait.WaitId);
        var approved = I.ApplyHumanResponse(changed, false, "approve", null);
        approved.SentBackActions.Should().BeNull();
        Asks(approved with { Stage = stage }).PendingWait!.PersonOnly.Should().BeFalse();
    }

    [TestCase(true, "request_changes")]
    [TestCase(false, "retry")]
    public void So_is_the_next_commit_after_one_the_person_refused(bool offersChanges, string choice)
    {
        var at = I.Initial("""{"title":"t","labels":["tamma:docs"]}""", false, protocolVersion: "v2", approvalChanges: offersChanges) with { Stage = I.Implement };
        var back = I.ApplyHumanResponse(I.Advance(at, W.OutcomeDenied, NeedsApproval), false, choice, null);
        I.Advance(back with { Rework = null }, W.OutcomeNeedsApproval, NeedsApproval).PendingWait!.PersonOnly.Should().BeTrue();

        var coding = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2", approvalChanges: offersChanges) with { Stage = C.Green };
        var codingBack = C.ApplyHumanResponse(C.Advance(coding, W.OutcomeDenied, null), false, choice, null);
        C.Advance(codingBack with { Rework = null }, W.OutcomeNeedsApproval, NeedsApproval).PendingWait!.PersonOnly.Should().BeTrue();
    }

    [Test]
    public void A_coding_run_and_a_bug_fix_do_the_same_with_their_commit()
    {
        var coding = C.Advance(C.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2", approvalChanges: true) with { Stage = C.Green }, W.OutcomeNeedsApproval, NeedsApproval);
        coding.PendingWait!.PersonOnly.Should().BeFalse();
        var again = C.Advance(C.Deserialize(C.Serialize(C.ApplyHumanResponse(coding, false, "request_changes", null))), W.OutcomeNeedsApproval, NeedsApproval);
        (again.PendingWait!.PersonOnly, again.PendingWait.ActionKey).Should().Be((true, "commit"));
        C.ApplyHumanResponse(again, false, "approve", null).CommitSentBack.Should().BeFalse();

        var debug = D.Advance(D.Initial(approvalChanges: true) with { Stage = D.Fix }, W.OutcomeNeedsApproval, NeedsApproval);
        debug.PendingWait!.PersonOnly.Should().BeFalse();
        var fixedAgain = D.Advance(D.Deserialize(D.Serialize(D.ApplyHumanResponse(debug, false, "request_changes", null))), W.OutcomeNeedsApproval, NeedsApproval);
        (fixedAgain.PendingWait!.PersonOnly, fixedAgain.PendingWait.ActionKey).Should().Be((true, "commit"));
        D.ApplyHumanResponse(fixedAgain, false, "approve", null).CommitSentBack.Should().BeFalse();
    }

    // ── briefs ──────────────────────────────────────────────────────────

    [TestCase("n")]
    [TestCase("😀")]
    public void A_brief_with_everything_at_its_longest_still_fits_and_keeps_the_persons_words(string letter)
    {
        string Long(int n) => string.Concat(Enumerable.Repeat(letter, n));
        var words = "The header is missing. " + Long(3_900);
        var direction = "Sort by the raw value. " + Long(900);
        var issue = BrainCellWire.Serialize(new IssueContext
        {
            Title = Long(120), Summary = Long(1_990), OriginalRequest = Long(1_990), Labels = new() { "tamma:feature" }, PersonSaid = new() { words },
        });
        var attempts = Enumerable.Range(0, 960).ToDictionary(i => $"verify:a-check-with-a-long-name-{i:000}", _ => 1);
        var said = (IReadOnlyList<SaidAtWait>)Array.Empty<SaidAtWait>();
        for (var i = 0; i < 40; i++) said = DesktopAuthors.Add(said, "answer at self_review", DesktopLoopSettle.ByPerson, Long(1_000));

        var coding = C.Initial(issue, isChild: true, "v2") with
        {
            IsRevision = true, IsRevisionRun = true, Attempts = attempts, Said = said, LastNotes = Long(3_900), LastNotesBy = null,
            LoopDirection = direction, LoopDirectionBy = DesktopLoopSettle.ByPerson,
            SelfReviewLoop = new ReviewLoop { SeenIds = Enumerable.Range(0, 640).Select(i => $"finding-{i:000}-" + new string('i', 20)).ToList() },
        };
        foreach (var stage in new[] { C.Design, C.Red, C.Green, C.RedReview, C.Refactor, C.Verify, C.SelfReview })
        {
            var brief = C.StepFor(coding with { Stage = stage }).Brief;
            Chars(brief).Should().BeLessThanOrEqualTo(MaxBrief, stage);
            brief.Should().Contain(words, stage);
            // The steps that do the work have the direction, and so does the one that judges it.
            if (stage is not (C.RedReview or C.Verify)) brief.Should().Contain(direction, stage);
        }

        var cycle = I.Initial(issue, isChild: true) with
        {
            IsRevision = true, Said = said, LastNotes = words, LastNotesBy = DesktopLoopSettle.ByPerson, LoopDirection = direction, LoopDirectionBy = DesktopLoopSettle.ByPerson,
        };
        foreach (var stage in new[] { I.Plan, I.Implement, I.Verify, I.Repair, I.Review, I.Accept })
            Chars(I.StepFor(cycle with { Stage = stage }).Brief).Should().BeLessThanOrEqualTo(MaxBrief, stage);
    }

    [Test]
    public void Notes_without_room_say_how_much_is_missing_and_a_persons_never_get_shorter()
    {
        var notes = string.Concat(Enumerable.Repeat("a line of the log\n", 400));
        var quote = DesktopAuthors.QuoteIn(notes, 1_000);
        Chars(quote).Should().BeLessThanOrEqualTo(1_000);
        quote.Should().Contain("more characters are not shown here");
        DesktopAuthors.QuoteIn("short", 1_000).Should().Be(DesktopAuthors.Quote("short"));
        DesktopAuthors.QuoteIn(notes, 5).Should().Contain("characters of notes are not shown here");
    }

    // ── a commit the person sent back, between an issue and its parts ───

    private static string Ended(params DesktopChildResult[] parts) => JsonSerializer.Serialize(parts, DesktopStepMailbox.Json);

    [TestCase("tamma:feature")]
    [TestCase("tamma:docs", "fanout:2")]
    public void A_part_knows_that_the_person_sent_the_commit_back(params string[] labels)
    {
        var issue = I.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t", Labels = labels.ToList() }), false, protocolVersion: "v2", approvalChanges: true) with { Stage = I.Implement };
        List<DesktopChildRequest> Parts(DesktopCycleState s) => JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)!;
        Parts(issue).Should().OnlyContain(p => !p.IssueJson.Contains("commit_sent_back"), "a part without it reads as before");

        foreach (var part in Parts(issue with { SentBackActions = new[] { "commit" } }))
        {
            if (part.WorkflowId == C.WorkflowId)
            {
                var coding = C.Initial(part.IssueJson, isChild: true, "v2", approvalChanges: true) with { Stage = C.Green };
                C.Advance(coding, W.OutcomeNeedsApproval, NeedsApproval).PendingWait!.PersonOnly.Should().BeTrue();
                // An app that cannot ask in a part: the issue asks, and it is still the person's.
                var older = C.Advance(C.Initial(part.IssueJson, isChild: true, "v2") with { Stage = C.Green }, W.OutcomeNeedsApproval, NeedsApproval);
                (older.IsTerminal, C.TerminalDirective(older).NeedsPerson, C.TerminalDirective(older).CommitSentBack).Should().Be((true, true, true));
            }
            else
            {
                var step = I.Initial(part.IssueJson, isChild: true, protocolVersion: "v2", approvalChanges: true);
                I.Advance(step, W.OutcomeNeedsApproval, NeedsApproval).PendingWait!.PersonOnly.Should().BeTrue();
                var older = I.Advance(I.Initial(part.IssueJson, isChild: true, protocolVersion: "v2"), W.OutcomeNeedsApproval, NeedsApproval);
                (older.IsTerminal, I.TerminalDirective(older).NeedsPerson, I.TerminalDirective(older).CommitSentBack).Should().Be((true, true, true));
            }
        }
    }

    [Test]
    public void A_bug_fix_knows_it_from_its_coding_run()
    {
        var coding = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", true, "v2", approvalChanges: true, debugAvailable: true) with { Stage = C.Debug, CommitSentBack = true };
        var child = JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(coding)!, DesktopStepMailbox.Json)!.Should().ContainSingle().Subject;
        I.ParseIssue(child.IssueJson).CommitSentBack.Should().BeTrue();

        var debug = D.Initial(approvalChanges: true, commitSentBack: true) with { Stage = D.Fix };
        D.TerminalDirective(debug).CommitSentBack.Should().BeTrue();
        var asked = D.Advance(debug, W.OutcomeNeedsApproval, NeedsApproval);
        asked.PendingWait!.PersonOnly.Should().BeTrue();
        D.TerminalDirective(D.ApplyHumanResponse(asked, false, "approve", null)).CommitSentBack.Should().BeFalse();
    }

    // The parts' ends, what the parent knew before, and whether the next approval is the person's.
    [TestCase("completed", false, "completed", true, false, true)]
    [TestCase("escalated", true, "completed", false, false, true)]
    [TestCase("completed", false, "completed", false, true, false)]
    [TestCase("completed", false, "escalated", false, true, true)]
    [TestCase("completed", false, "escalated", false, false, false)]
    public void What_the_parts_know_of_it_comes_back(string first, bool firstBack, string second, bool secondBack, bool before, bool expected)
    {
        var parts = Ended(new("part-1", first, CommitSentBack: firstBack), new("part-2", second, CommitSentBack: secondBack));
        var outcome = first == "completed" && second == "completed" ? W.OutcomeSucceeded : W.OutcomeFailed;

        var issue = I.Initial("""{"title":"t","labels":["tamma:feature","fanout:2"]}""", false, protocolVersion: "v2", approvalChanges: true) with
        {
            Stage = I.Implement, SentBackActions = before ? new[] { "commit", "push" } : new[] { "push" },
        };
        var after = I.Advance(issue, outcome, null, parts).SentBackActions!;
        after.Contains("commit").Should().Be(expected);
        after.Should().Contain("push", "only the commit is a part's");

        var coding = C.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2", approvalChanges: true, debugAvailable: true) with { Stage = C.Debug, CommitSentBack = before };
        C.Advance(coding, outcome, null, parts).CommitSentBack.Should().Be(expected);
    }

    [Test]
    public void Only_the_cell_says_that_a_commit_was_sent_back()
    {
        var sent = BrainCellWire.Deserialize<IssueContext>("""{"title":"t","labels":["tamma:feature"],"commit_sent_back":true}""")!;
        DesktopAssumptions.On(sent, null).CommitSentBack.Should().BeFalse();
        C.Initial(BrainCellWire.Serialize(sent), isChild: false, "v2").CommitSentBack.Should().BeFalse();

        var kept = DesktopAssumptions.Add(BrainCellWire.Serialize(sent), """{"assumptions":[{"text":"CSV is UTF-8."}]}""");
        I.ParseIssue(kept).CommitSentBack.Should().BeTrue("a part keeps what the cell told it");
    }

    [Test]
    public void A_result_without_it_reads_as_before()
    {
        JsonSerializer.Serialize(new DesktopChildResult("part-1", "completed"), DesktopStepMailbox.Json).Should().NotContain("commitSentBack");
        JsonSerializer.Deserialize<DesktopChildResult>("""{"instanceId":"part-1","outcome":"completed"}""", DesktopStepMailbox.Json)!.CommitSentBack.Should().BeFalse();
    }

    // ── a part that gets the person's words and a direction ─────────────

    [Test]
    public void A_part_sent_back_with_the_persons_words_still_has_their_direction_whole()
    {
        var direction = "Keep the header row. " + new string('d', 950);
        var asked = I.Advance(I.Initial("""{"title":"Add CSV export","labels":["tamma:feature"]}""", false, protocolVersion: "v2", acceptanceSupported: true) with
        {
            Stage = I.Accept, LoopDirection = direction, LoopDirectionBy = DesktopLoopSettle.ByPerson,
            Said = DesktopAuthors.Add(Array.Empty<SaidAtWait>(), "direction for the review", DesktopLoopSettle.ByPerson, direction),
        }, W.OutcomeBlocked, null);
        var part = PartOf(I.ApplyHumanResponse(asked, false, "revise", "Sort by date."));
        part.PersonSaid.Should().Equal(new[] { direction, "Sort by date." }, "the direction is there once, and whole");
        part.Summary.Should().NotContain(direction);

        // A long result of a step makes room for it.
        var failed = PartOf(asked with { PendingWait = null, Stage = I.Implement, IsRevision = true, DelegatesCoding = true, LastNotes = new string('n', 3_900), LastNotesBy = null });
        failed.PersonSaid.Should().Equal(direction);
        failed.Summary.Should().Contain("more characters are not shown here");
        Chars(failed.Summary!).Should().BeLessThanOrEqualTo(4_000);
    }

    private static IssueContext PartOf(DesktopCycleState s)
        => I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)!.Should().ContainSingle().Subject.IssueJson);
}
