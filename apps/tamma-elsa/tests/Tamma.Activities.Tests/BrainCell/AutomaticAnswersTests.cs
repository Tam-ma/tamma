using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Who may answer which wait of the coded Desktop flows, for a client that declares <c>marked_answers</c>.</summary>
[TestFixture]
public class AutomaticAnswersTests
{
    private const string Requirements = DesktopRequirementsPolicy.WorkflowId;
    private const string Coding = DesktopCodingPolicy.WorkflowId;
    private const string Debug = DesktopDebugPolicy.WorkflowId;

    // Each wait kind: its flow, kind, reason, action key, its options, the ones the Orchestrator may pick while a round
    // is left that needs no person, and the ones it may pick when none is.
    private static readonly object[][] Waits =
    {
        new object[] { Requirements, "question", "clarifying_questions", "", "answer proceed escalate", "answer escalate", "answer escalate" },
        new object[] { Requirements, "plan_decision", "requirements_review", "doc.accept.acceptance_criteria", "approve change", "approve change", "approve" },
        new object[] { Requirements, "escalation", "step_failed", "", "retry abort", "", "" },
        new object[] { Coding, "escalation", "needs_debug", "", "retry abort", "retry", "retry" },
        new object[] { Coding, "escalation", "blocked", "", "retry abort", "retry", "" },
        new object[] { Coding, "escalation", "retries_exhausted", "", "retry abort", "", "" },
        new object[] { Coding, "escalation", "same_result_after_answer", "", "retry abort", "retry", "" },
        new object[] { Coding, "escalation", "action_needs_approval", "", "retry abort", "", "" },
        new object[] { Coding, "action_approval", "action_denied", "commit", "approve retry abort", "", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "action_approval", "action_denied", "commit", "approve retry abort", "", "" },
        new object[] { Coding, "escalation", DesktopCodingPolicy.RedTestsEdited, "", "restore_red_tests approve_red_edit abort", "", "" },
        new object[] { Coding, "escalation", DesktopReviewProgress.StuckReason, "", "retry known_issue tech_debt abort", "retry", "" },
        new object[] { Coding, "escalation", DesktopReviewProgress.RoundCapReason, "", "retry known_issue tech_debt abort", "", "" },
        new object[] { Coding, "escalation", DesktopReviewSettle.ReasonPerson, "", "accept revise escalate", "escalate", "escalate" },
        new object[] { Coding, "action_approval", DesktopReviewSettle.ReasonApproval, "review.settle.revise", "approve retry revise known_issue tech_debt escalate abort", "retry escalate", "escalate" },
        new object[] { Coding, "action_approval", "action_approval_required", DesktopFileIssue.ActionKey, "approve skip", "", "" },
        new object[] { Debug, "question", "clarifying_questions", "", "answer proceed escalate", "answer proceed escalate", "answer proceed escalate" },
        new object[] { Debug, "escalation", "not_reproduced", "", "more_info no_repro escalate", "no_repro escalate", "no_repro escalate" },
        new object[] { Debug, "escalation", "no_root_cause", "", "more_info escalate", "escalate", "escalate" },
        new object[] { Debug, "escalation", "blocked", "", "retry abort", "retry", "" },
        new object[] { Debug, "escalation", "step_failed", "", "retry abort", "", "" },
        new object[] { Debug, "escalation", "evidence_missing", "", "retry abort", "", "" },
        new object[] { Debug, "escalation", "fix_rejected", "", "retry abort", "", "" },
        new object[] { Debug, "escalation", "fix_masks_symptom", "", "retry abort", "", "" },
        new object[] { Debug, "escalation", "same_result_after_answer", "", "retry abort", "retry", "" },
        new object[] { Debug, "escalation", DesktopReviewProgress.StuckReason, "", "retry known_issue tech_debt abort", "retry", "" },
        new object[] { Debug, "escalation", DesktopReviewProgress.RoundCapReason, "", "retry known_issue tech_debt abort", "", "" },
        new object[] { Debug, "action_approval", DesktopReviewSettle.ReasonApproval, "review.settle.revise", "approve retry known_issue tech_debt abort", "retry", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "action_approval", "action_approval_required", "push", "approve skip deny", "", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "plan_decision", "plan_decision_required", "", "approve revise abort", "", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "escalation", "blocked", "", "retry abort", "", "" },
        new object[] { DesktopTriagePolicy.WorkflowId, "escalation", "step_failed", "", "retry abort", "", "" },
    };

    private static DesktopStepDirective Wait(string kind, string reason, string action, string options, long? expiresAtMs = null) => new()
    {
        Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "s", WaitId = "w", WaitKind = kind, WaitReasonCode = reason,
        ActionKey = action.Length == 0 ? null : action, ExpiresAtMs = expiresAtMs,
        Options = options.Split(' ').Select(o => new DesktopWaitOption(o, o)).ToList(),
    };

    [TestCaseSource(nameof(Waits))]
    public void Only_the_marked_options_take_an_automatic_answer_and_a_deadline_changes_nothing(
        string flow, string kind, string reason, string action, string options, string withRound, string withoutRound)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // No deadline, before it and after it.
        foreach (var expires in new long?[] { null, 0, now + 60_000, now - 60_000 })
        foreach (var (roundLeft, orchestrator) in new[] { (true, withRound), (false, withoutRound) })
        {
            var wait = Wait(kind, reason, action, options, expires);
            var marked = AutomaticAnswers.Mark(flow, wait, null, roundLeft);
            marked.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(orchestrator.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            AutomaticAnswers.Mark(flow, wait, null, roundLeft, personOnly: true).Should().NotContain(o => o.Orchestrator);
            foreach (var option in marked)
            {
                AutomaticAnswers.Allows(marked, AnsweredBy.Auto, option.Id).Should().Be(option.Orchestrator);
                AutomaticAnswers.Allows(marked, AnsweredBy.User, option.Id).Should().BeTrue();
                AutomaticAnswers.Allows(marked, null, option.Id).Should().BeFalse("nobody said who answered");
            }
        }
    }

    // ── every wait the coded flows really build ─────────────────────────

    /// <summary>
    /// Gives every wait its real options, picks each marked one as the Orchestrator would, and fails when that ends the
    /// run, finishes it as done, or gives it attempts or rounds back. One end is agreed: requirements nobody has a doubt
    /// about. Two counters too, each for a round that is itself counted and capped: a debug round gives the implementation
    /// its attempts again, and a stuck fix review's extra round gives them to the fix.
    /// </summary>
    [Test]
    public void No_marked_option_ends_a_run_finishes_it_as_done_or_gives_it_more_attempts()
    {
        var waits = RealWaits().ToList();
        waits.Should().HaveCountGreaterThan(40);
        foreach (var (flow, wait, answer) in waits)
        {
            var directive = new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "s", WaitId = wait.WaitId, WaitKind = wait.Kind, WaitReasonCode = wait.ReasonCode,
                ActionKey = wait.ActionKey, Assumed = wait.Assumed, Options = wait.Options,
            };
            foreach (var option in AutomaticAnswers.Mark(flow, directive, null, wait.AutomaticRound == true, wait.PersonOnly).Where(o => o.Orchestrator))
            {
                if ((flow, option.Id) == (Requirements, DesktopRequirementsPolicy.ChoiceApprove)) continue;
                if (option.Id == AutomaticAnswers.Escalate)
                {
                    answer(option.Id).Should().BeNull("it leaves the question to the person, and the run goes on");
                    continue;
                }
                var because = $"{flow} {wait.ReasonCode} {option.Id}";
                new[] { "abort", "deny", "accept", "skip", "escalate", "approve" }.Should().NotContain(option.Id, because);
                option.Id.Should().NotStartWith("known_issue", because).And.NotStartWith("tech_debt", because);
                answer(option.Id).Should().BeNull(because);
            }
        }
    }

    /// <summary>From the Orchestrator the same wait stays open for the person. From anybody else it is an answer, as it always was.</summary>
    [Test]
    public void An_automatic_escalate_hands_the_question_over_and_nobody_elses_does()
    {
        var waits = RealWaits().Select(w => w.Wait).Where(w => w.Options.Any(o => o.Id == AutomaticAnswers.Escalate)).ToList();
        waits.Should().HaveCountGreaterThan(8);
        foreach (var wait in waits)
        {
            AutomaticAnswers.HandOver(wait, false, " Escalate ", DesktopLoopSettle.ByOrchestrator)
                .Should().BeEquivalentTo(wait with { PersonOnly = true, HandedOver = true });
            AutomaticAnswers.HandOver(wait, true, "escalate", DesktopLoopSettle.ByOrchestrator).Should().BeNull("it expired");
            foreach (var by in new[] { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByUnknown })
                AutomaticAnswers.HandOver(wait, false, "escalate", by).Should().BeNull(by);
        }
        var without = RealWaits().Select(w => w.Wait).First(w => w.Options.All(o => o.Id != AutomaticAnswers.Escalate));
        AutomaticAnswers.HandOver(without, false, "escalate", DesktopLoopSettle.ByOrchestrator).Should().BeNull("the wait does not offer it");
    }

    /// <summary>
    /// For every client: a choice to be done with open findings leaves the same question open unless it names the person.
    /// The person's own answer is taken, and other choices count as before.
    /// </summary>
    [Test]
    public void Being_done_with_open_findings_is_the_persons_choice()
    {
        var handed = new HashSet<(string?, string)>();
        foreach (var (flow, wait, answer) in RealWaits().Where(w => !w.Wait.PersonOnly))
        foreach (var option in wait.Options.Select(o => o.Id).Where(o => o != AutomaticAnswers.Escalate))
        {
            var because = $"{flow} {wait.ReasonCode} {option}";
            var doneWithFindings = option.StartsWith("known_issue") || option.StartsWith("tech_debt")
                || (wait.ReasonCode, option) == (DesktopReviewSettle.ReasonPerson, "accept")
                || ((wait.ReasonCode, option) == (DesktopReviewSettle.ReasonApproval, "approve") && wait.ActionKey != DesktopReviewSettle.ActionRevise);
            var over = AutomaticAnswers.HandOver(wait, false, $" {option.ToUpperInvariant()} ", DesktopLoopSettle.ByOrchestrator);
            if (doneWithFindings)
            {
                over.Should().BeEquivalentTo(wait with { PersonOnly = true, HandedOver = true }, because);
                AutomaticAnswers.HandOver(wait, false, option, DesktopLoopSettle.ByUnknown).Should().BeEquivalentTo(over, because);
                answer(option).Should().BeNull(because);
                handed.Add((wait.ReasonCode, option));
            }
            else over.Should().BeNull(because);

            AutomaticAnswers.HandOver(wait, false, option, DesktopLoopSettle.ByPerson).Should().BeNull(because);
            AutomaticAnswers.HandOver(wait, true, option, DesktopLoopSettle.ByOrchestrator).Should().BeNull("it expired");
        }
        var deferrals = new[] { "known_issue", "known_issue_fix_next", "tech_debt", "tech_debt_fix_next" };
        handed.Should().BeEquivalentTo(
            new[] { DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason, DesktopReviewSettle.ReasonApproval }
                .SelectMany(r => deferrals.Select(o => ((string?)r, o)))
                .Append((DesktopReviewSettle.ReasonPerson, "accept")).Append((DesktopReviewSettle.ReasonApproval, "approve")));
    }

    /// <summary>A new place that builds a wait has to be added to <see cref="RealWaits"/>.</summary>
    [Test]
    public void The_walk_knows_every_place_that_builds_a_wait()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell"), "Desktop*Policy.cs")
            .Concat(new[] { "DesktopFileIssue.cs", "DesktopLoopSettle.cs", "DesktopReviewSettle.cs" }
                .Select(f => Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell", f)))
            .Sum(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"\bWaitId = ").Count)
            .Should().Be(19);
    }

    /// <summary>Each wait as its own builder makes it, and what an answer to it does that only the person may do; null when nothing.</summary>
    internal static IEnumerable<(string Flow, PendingHumanWait Wait, Func<string, string?> Problem)> RealWaits()
    {
        const string by = DesktopLoopSettle.ByOrchestrator;
        const string direction = "Go left.";
        const string directionDoc = "direction document sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var reasons = new[] { "blocked", "step_failed", "retries_exhausted", "evidence_missing", "fix_rejected", "fix_masks_symptom", "action_needs_approval", "same_result_after_answer" };
        var questions = new[] { new DesktopWaitQuestion("r1q1", "Which one?", Array.Empty<string>()) };

        (string, PendingHumanWait, Func<string, string?>) OfCoding(DesktopCodingState s) => (Coding, s.PendingWait!, c =>
        {
            var answer = s.Stage == DesktopCodingPolicy.SettleOrchestrator && s.Settle is not null && DesktopLoopSettle.IsLoopWait(s.Settle, s.PendingWait!)
                ? directionDoc : direction;
            var next = DesktopCodingPolicy.ApplyHumanResponse(s, false, c, answer, by, keepCounters: true);
            var spent = next.DebugRounds > s.DebugRounds ? DesktopCodingPolicy.Green : null;
            return next.IsTerminal ? "ends the run"
                : next.DeferredAs is not null ? "defers the findings"
                : Lowered(s.Attempts, next.Attempts, spent) ? "lowers Attempts"
                : next.DebugRounds < s.DebugRounds ? "lowers DebugRounds"
                : s.Redesigned && !next.Redesigned ? "clears Redesigned" : null;
        });
        (string, PendingHumanWait, Func<string, string?>) OfDebug(DesktopDebugState s) => (Debug, s.PendingWait!, c =>
        {
            var answer = s.Stage == DesktopDebugPolicy.SettleOrchestrator && s.Settle is not null && DesktopLoopSettle.IsLoopWait(s.Settle, s.PendingWait!)
                ? directionDoc : direction;
            var next = DesktopDebugPolicy.ApplyHumanResponse(s, false, c, answer, by, keepCounters: true);
            var spent = next.SettleExtraRounds.Values.Sum() > s.SettleExtraRounds.Values.Sum() ? DesktopDebugPolicy.Fix : null;
            return next.IsTerminal ? "ends the run"
                : next.DeferredAs is not null ? "defers the findings"
                : Lowered(s.Attempts, next.Attempts, spent) ? "lowers Attempts"
                : next.FixRounds < s.FixRounds ? "lowers FixRounds"
                : next.ReproAttempts < s.ReproAttempts ? "lowers ReproAttempts"
                : next.MaxRounds > s.MaxRounds ? "raises MaxRounds"
                : s.Rehypothesized && !next.Rehypothesized ? "clears Rehypothesized" : null;
        });
        (string, PendingHumanWait, Func<string, string?>) OfRequirements(DesktopRequirementsState s) => (Requirements, s.PendingWait!, c =>
        {
            var next = DesktopRequirementsPolicy.ApplyHumanResponse(s, false, c, by);
            return next.IsTerminal ? "ends the run"
                : Lowered(s.Attempts, next.Attempts) ? "lowers Attempts"
                : next.Rounds < s.Rounds ? "lowers Rounds"
                : next.MaxRounds > s.MaxRounds ? "raises MaxRounds" : null;
        });
        (string, PendingHumanWait, Func<string, string?>) OfTriage(DesktopTriageState s) => (DesktopTriagePolicy.WorkflowId, s.PendingWait!, c =>
            DesktopTriagePolicy.ApplyHumanResponse(s, false, c, by).IsTerminal ? "ends the run" : null);
        (string, PendingHumanWait, Func<string, string?>) OfCycle(DesktopCycleState s) => (DesktopCyclePolicy.RootWorkflowId, s.PendingWait!, c =>
            DesktopCyclePolicy.ApplyHumanResponse(s, false, c, direction, by).IsTerminal ? "ends the run" : null);
        static bool Lowered(IReadOnlyDictionary<string, int> before, IReadOnlyDictionary<string, int> after, string? except = null)
            => before.Any(b => b.Key != except && after.GetValueOrDefault(b.Key) < b.Value);

        var issue = BrainCellWire.Serialize(new IssueContext { Title = "CSV export", Summary = "Export orders", Labels = new() { "tamma:feature" } });
        var coding = DesktopCodingPolicy.Initial(issue, isChild: false, protocolVersion: "v2") with
        {
            Attempts = new Dictionary<string, int> { [DesktopCodingPolicy.Green] = 2, [DesktopCodingPolicy.Design] = 1 }, DebugRounds = 1, Redesigned = true,
        };
        var debug = DesktopDebugPolicy.Initial() with
        {
            Attempts = new Dictionary<string, int> { [DesktopDebugPolicy.Fix] = 2, [DesktopDebugPolicy.Verify] = 1 }, FixRounds = 2, ReproAttempts = 2, Rounds = 2, Rehypothesized = true,
        };
        var requirements = DesktopRequirementsPolicy.Initial() with
        {
            Attempts = new Dictionary<string, int> { [DesktopRequirementsPolicy.Write] = 2 }, Rounds = 2,
        };
        var triage = DesktopTriagePolicy.Initial(DesktopTriagePolicy.SafeIssueJson(BrainCellWire.Deserialize<IssueContext>(issue)), "v2");
        var cycle = DesktopCyclePolicy.Initial(issue.Replace("tamma:feature", "tamma:docs"), isChild: false, protocolVersion: "v2");

        foreach (var reason in reasons)
        {
            yield return OfCoding(Build(coding, "AskPerson", coding, DesktopCodingPolicy.Green, reason, "?"));
            yield return OfDebug(Build(debug, "AskPerson", debug, DesktopDebugPolicy.Fix, reason, "?"));
            yield return OfRequirements(Build(requirements, "AskPerson", requirements, DesktopRequirementsPolicy.Write, reason, "?"));
        }
        yield return OfCoding(Build(coding, "NeedsDebugWait", coding, ""));
        yield return OfCoding(Build(coding, "RedChangeWait", coding));
        yield return OfCoding(Build(coding, "DeniedCommitWait", coding));
        yield return OfDebug(Build(debug, "PauseForAnswers", debug, questions));
        yield return OfDebug(Build(debug, "PauseNotReproduced", debug));
        yield return OfDebug(Build(debug, "PauseNoRootCause", debug));
        yield return OfRequirements(Build(requirements, "PauseForAnswers", requirements, questions, false));
        foreach (var stalls in new[] { 1, DesktopRequirementsPolicy.MaxStalls })
        {
            var open = requirements with { UntilAnswered = true, Stalls = stalls };
            yield return OfRequirements(Build(open, "PauseForAnswers", open, questions, true));
        }
        yield return OfRequirements(Build(requirements, "PauseForApproval", requirements));
        yield return OfTriage(Build(triage, "PauseForAnswers", triage) with { Stage = DesktopTriagePolicy.Ask });
        yield return OfTriage(Build(triage, "AskStepFailing", triage));

        // The issue cycle: each kind of question, at each stage it can come from.
        foreach (var stage in new[] { DesktopCyclePolicy.Plan, DesktopCyclePolicy.Implement, DesktopCyclePolicy.Verify, DesktopCyclePolicy.Accept,
                     DesktopCyclePolicy.Push, DesktopCyclePolicy.OpenPr, DesktopCyclePolicy.Merge })
        {
            var at = cycle with { Stage = stage };
            foreach (var outcome in new[] { WaitForDesktopStepActivity.OutcomeBlocked, WaitForDesktopStepActivity.OutcomeNeedsApproval })
            {
                var asked = DesktopCyclePolicy.Advance(at, outcome, """{"status":"blocked"}""");
                asked.PendingWait.Should().NotBeNull($"{outcome} at {stage}");
                yield return OfCycle(asked);
            }
        }
        yield return OfCycle(DesktopCyclePolicy.Advance(
            cycle with { IssueJson = issue.Replace("tamma:feature", "plan-approval") }, WaitForDesktopStepActivity.OutcomeSucceeded, """{"status":"succeeded"}"""));

        // Filing the deferred findings, and every form of the settle questions, in each flow that asks them.
        var filing = new DesktopFiling { By = by, Kind = DesktopFindingRisk.TechDebt, When = DesktopFindingRisk.WhenBacklog, Title = "t", Body = "b" };
        var file = DesktopFileIssue.ApprovalWait(filing, "file_issue", 1, 60);
        yield return OfCoding(coding with { Stage = DesktopCodingPolicy.FileIssue, Filing = filing, PendingWait = file });
        yield return OfDebug(debug with { Stage = DesktopDebugPolicy.FileIssue, Filing = filing, PendingWait = file });
        yield return OfCycle(cycle with { Stage = DesktopCyclePolicy.FileIssue, Filing = filing, PendingWait = file });

        foreach (var decision in new[] { DesktopReviewSettle.Person, DesktopReviewSettle.Revise, DesktopReviewSettle.Accept })
            foreach (var trigger in new[] { null, DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason })
            foreach (var reviseAllowed in new[] { true, false })
            {
                var settle = new ReviewSettle
                {
                    Seq = 1, ReviewStage = "review", Mode = DesktopReviewSettle.Orchestrator, Trigger = trigger, Decision = decision, ReviseAllowed = reviseAllowed,
                    DecidedBy = DesktopReviewSettle.ByOrchestrator, ActionKey = DesktopReviewSettle.ActionFor(decision, null),
                    Loop = trigger is null ? null : new LoopDecision { DoneKind = decision == DesktopReviewSettle.Accept ? DesktopFindingRisk.TechDebt : null, Direction = direction },
                };
                var wait = trigger is null
                    ? DesktopReviewSettle.WaitFor(settle, "settle", 1, 60, "review")
                    : DesktopLoopSettle.WaitFor(settle, "settle", 1, 60, "Stuck.", null, "");
                yield return OfCoding(coding with { Stage = DesktopCodingPolicy.SettleOrchestrator, Settle = settle with { ReviewStage = DesktopCodingPolicy.SelfReview }, PendingWait = wait });
                yield return OfDebug(debug with { Stage = DesktopDebugPolicy.SettleOrchestrator, Settle = settle with { ReviewStage = DesktopDebugPolicy.Review }, PendingWait = wait });
                if (trigger is not null)
                    yield return OfCycle(cycle with { Stage = DesktopCyclePolicy.SettleOrchestrator, Settle = settle with { ReviewStage = DesktopCyclePolicy.Review }, PendingWait = wait });
            }
    }

    /// <summary>A stuck review goes on once without the person; past the round cap and after that round it does not.</summary>
    [TestCase(DesktopReviewProgress.StuckReason, true, true)]
    [TestCase(DesktopReviewProgress.StuckReason, false, false)]
    [TestCase(DesktopReviewProgress.RoundCapReason, true, false)]
    public void Only_a_stuck_review_with_its_extra_round_left_takes_an_automatic_direction(string trigger, bool reviseAllowed, bool marked)
    {
        foreach (var decision in new[] { DesktopReviewSettle.Person, DesktopReviewSettle.Revise })
        {
            var wait = DesktopLoopSettle.WaitFor(new ReviewSettle
            {
                Seq = 1, ReviewStage = "review", Mode = DesktopReviewSettle.Orchestrator, Trigger = trigger, Decision = decision, ReviseAllowed = reviseAllowed,
                ActionKey = DesktopReviewSettle.ActionFor(decision, null), Loop = new LoopDecision { Direction = "Go left." },
            }, "settle", 1, 60, "Stopped.", null, "");
            var directive = new DesktopStepDirective
            { Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "s", WaitId = wait.WaitId, WaitKind = wait.Kind, WaitReasonCode = wait.ReasonCode, Options = wait.Options };
            foreach (var flow in new[] { Coding, Debug })
                AutomaticAnswers.Mark(flow, directive, null, wait.AutomaticRound == true).Where(o => o.Orchestrator).Select(o => o.Id)
                    .Should().Equal(marked ? new[] { "retry" } : Array.Empty<string>());
        }
    }

    /// <summary>The person may ask for changes as often as they like. The Orchestrator stops at the flow's round limit.</summary>
    [Test]
    public void Automatic_changes_to_the_requirements_end_at_the_round_limit()
    {
        var s = DesktopRequirementsPolicy.Initial() with { Rounds = 1 };
        for (var asked = 0; asked <= s.MaxRounds; asked++)
        {
            s = Build(s, "PauseForApproval", s);
            s.PendingWait!.AutomaticRound.Should().Be(asked < s.MaxRounds, $"{asked} changes were asked for");
            s = DesktopRequirementsPolicy.ApplyHumanResponse(s, false, DesktopRequirementsPolicy.ChoiceChange, DesktopLoopSettle.ByOrchestrator);
            (s.IsTerminal, s.Changes, s.Rounds, s.MaxRounds).Should().Be((false, asked + 1, 1, DesktopRequirementsPolicy.DefaultMaxRounds));
        }
    }

    /// <summary>The person's answer starts the attempts over, and so does an older client's: only a marked run keeps them.</summary>
    [Test]
    public void A_retry_at_a_blocked_step_starts_the_attempts_over_unless_the_run_keeps_them()
    {
        var coding = DesktopCodingPolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2") with
        { Attempts = new Dictionary<string, int> { [DesktopCodingPolicy.Green] = 2 }, DebugRounds = 1, Redesigned = true };
        coding = Build(coding, "AskPerson", coding, DesktopCodingPolicy.Green, "blocked", "?");
        var kept = DesktopCodingPolicy.ApplyHumanResponse(coding, false, "retry", "Use the mirror.", DesktopLoopSettle.ByOrchestrator, keepCounters: true);
        (kept.Attempts[DesktopCodingPolicy.Green], kept.DebugRounds, kept.Redesigned, kept.Stage, kept.LastNotes)
            .Should().Be((2, 1, true, DesktopCodingPolicy.Green, "Use the mirror."));
        kept.PendingWait.Should().BeNull();
        var fresh = DesktopCodingPolicy.ApplyHumanResponse(coding, false, "retry", null);
        (fresh.Attempts.Count, fresh.DebugRounds, fresh.Redesigned).Should().Be((0, 0, false));

        var debug = DesktopDebugPolicy.Initial() with { Attempts = new Dictionary<string, int> { [DesktopDebugPolicy.Fix] = 2 }, FixRounds = 2, Rehypothesized = true };
        debug = Build(debug, "AskPerson", debug, DesktopDebugPolicy.Fix, "blocked", "?");
        var on = DesktopDebugPolicy.ApplyHumanResponse(debug, false, "retry", null, DesktopLoopSettle.ByOrchestrator, keepCounters: true);
        (on.Attempts[DesktopDebugPolicy.Fix], on.FixRounds, on.Rehypothesized, on.Stage).Should().Be((2, 2, true, DesktopDebugPolicy.Fix));
        var over = DesktopDebugPolicy.ApplyHumanResponse(debug, false, "retry");
        (over.Attempts.Count, over.FixRounds, over.Rehypothesized).Should().Be((0, 0, false));
    }

    /// <summary>One automatic retry per blocked stage, until a step succeeds.</summary>
    [Test]
    public void A_stage_that_is_blocked_again_after_an_automatic_retry_is_the_persons()
    {
        const string blocked = WaitForDesktopStepActivity.OutcomeBlocked, failed = WaitForDesktopStepActivity.OutcomeFailed, ok = WaitForDesktopStepActivity.OutcomeSucceeded;

        // New rule (KeepCountsOnAutoRetry = true, POINT2.md / #913 Point 4): tied to the result, not the whole stage.
        var coding = DesktopCodingPolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCodingPolicy.Green };
        DesktopCodingState AnswerCoding(DesktopCodingState s, bool person) => DesktopCodingPolicy.ApplyHumanResponse(s, false, "retry", null,
            person ? DesktopLoopSettle.ByPerson : DesktopLoopSettle.ByOrchestrator, keepCounters: !person);
        coding = DesktopCodingPolicy.Advance(coding, blocked, null);
        coding.PendingWait!.AutomaticRound.Should().BeTrue();
        coding = AnswerCoding(coding, person: false);
        // Same result again straight after automatic retry -> person's alone.
        coding = DesktopCodingPolicy.Advance(coding, blocked, null);
        coding.PendingWait!.AutomaticRound.Should().BeFalse("same blocked result right after automatic retry");
        coding.PendingWait!.PersonOnly.Should().BeTrue();
        // A person's retry starts over for the Orchestrator (1 automatic round on same_result_after_answer).
        coding = DesktopCodingPolicy.Advance(AnswerCoding(coding, person: true), blocked, null);
        coding.PendingWait!.AutomaticRound.Should().BeTrue("person's retry resets the stage-wide block for marked_answers");
        coding = AnswerCoding(coding, person: false);
        // A different result (failed) in between starts it over too.
        coding = DesktopCodingPolicy.Advance(DesktopCodingPolicy.Advance(coding, failed, null), blocked, null);
        coding.PendingWait!.AutomaticRound.Should().BeTrue("a different result in between starts over");

        // Legacy rule (KeepCountsOnAutoRetry = false): stage-wide AutoRetriedStages stays until a step succeeds.
        var oldCoding = DesktopCodingPolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2", keepCountsOnAutoRetry: false) with { Stage = DesktopCodingPolicy.Green };
        oldCoding = DesktopCodingPolicy.Advance(oldCoding, blocked, null);
        oldCoding.PendingWait!.AutomaticRound.Should().BeTrue();
        oldCoding = AnswerCoding(oldCoding, person: false);
        oldCoding = DesktopCodingPolicy.Advance(DesktopCodingPolicy.Advance(oldCoding, failed, null), blocked, null);
        oldCoding.PendingWait!.AutomaticRound.Should().BeFalse();
        oldCoding = DesktopCodingPolicy.Advance(AnswerCoding(oldCoding, person: true), blocked, null);
        oldCoding.PendingWait!.AutomaticRound.Should().BeFalse("legacy run keeps stage-wide block until a step succeeds");
        oldCoding = DesktopCodingPolicy.Advance(AnswerCoding(oldCoding, person: true), ok, """{"status":"succeeded"}""");
        DesktopCodingPolicy.Advance(oldCoding with { Stage = DesktopCodingPolicy.Green }, blocked, null).PendingWait!.AutomaticRound.Should().BeTrue("a step succeeded");

        var debug = DesktopDebugPolicy.Advance(DesktopDebugPolicy.Initial(), blocked, null);
        debug.PendingWait!.AutomaticRound.Should().BeTrue();
        debug = DesktopDebugPolicy.ApplyHumanResponse(debug, false, "retry", null, DesktopLoopSettle.ByOrchestrator, keepCounters: true);
        debug = DesktopDebugPolicy.Advance(debug, blocked, null);
        debug.PendingWait!.AutomaticRound.Should().BeFalse();
        debug.PendingWait!.PersonOnly.Should().BeTrue();
        // Person's retry resets AutoRetriedStages and SameResultAutoAnswered.
        debug = DesktopDebugPolicy.Advance(DesktopDebugPolicy.ApplyHumanResponse(debug, false, "retry"), blocked, null);
        debug.PendingWait!.AutomaticRound.Should().BeTrue("person's retry gives Orchestrator a fresh round");
        debug = DesktopDebugPolicy.Advance(DesktopDebugPolicy.ApplyHumanResponse(debug, false, "retry"), ok, """{"status":"succeeded"}""");
        DesktopDebugPolicy.Advance(debug with { PendingWait = null }, blocked, null).PendingWait!.AutomaticRound.Should().BeTrue("a step succeeded");
    }

    /// <summary>Calls the private builder of the policy that owns <paramref name="state"/>.</summary>
    private static T Build<T>(T state, string method, params object[] args)
    {
        var policy = typeof(DesktopCyclePolicy).Assembly.GetType(typeof(T).FullName!.Replace("State", "Policy"), throwOnError: true)!;
        var builder = policy.GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        builder.Should().NotBeNull($"{policy.Name}.{method} builds a wait");
        return (T)builder!.Invoke(null, args)!;
    }

    [Test]
    public void Abort_is_the_persons_even_when_it_is_marked()
    {
        var options = new[] { new DesktopWaitOption("abort", "Stop", Orchestrator: true) };
        AutomaticAnswers.Allows(options, AnsweredBy.Auto, "abort").Should().BeFalse();
        AutomaticAnswers.Allows(options, AnsweredBy.User, "abort").Should().BeTrue();
        CatalogAnswerRules.Allows(CatalogAnswerRules.Orchestrator, AnsweredBy.Auto, "abort", marked: true).Should().BeFalse();
    }

    [TestCase("""[{"description":"Keeps the order","keeps_existing":true}]""", null, true)]
    [TestCase("""[{"description":"Keeps the order","keeps_existing":true},{"description":"New order","keeps_existing":false}]""", null, false)]
    [TestCase("""[{"description":"New order"}]""", null, false)]
    [TestCase("""["New order"]""", null, false)]
    [TestCase(null, null, true)]
    [TestCase(null, true, false)] // it went on with assumptions, and nobody listed them
    public void The_requirements_are_the_persons_to_approve_when_an_assumption_may_change_existing_behaviour(string? assumptions, bool? assumed, bool marked)
    {
        var wait = Wait("plan_decision", "requirements_review", "doc.accept.acceptance_criteria", "approve change") with { Assumed = assumed };
        AutomaticAnswers.Mark(Requirements, wait, DesktopAssumptions.Read(assumptions), roundLeft: true).Select(o => (o.Id, o.Orchestrator))
            .Should().Equal(("approve", marked), ("change", true));
    }

    [TestCase("plain_approval")]
    [TestCase("unrouted")]
    [TestCase(CatalogAnswerRules.PersonOnly)]
    [TestCase(null)]
    public void A_catalog_wait_saved_by_an_older_engine_is_the_persons(string? saved)
    {
        foreach (var choice in new[] { "approve", "decline", "abort", "retry" })
        {
            CatalogAnswerRules.Allows(saved, AnsweredBy.Auto, choice).Should().BeFalse();
            CatalogAnswerRules.Allows(saved, null, choice).Should().BeFalse();
            CatalogAnswerRules.Allows(saved, AnsweredBy.User, choice).Should().BeTrue();
        }
    }

    [Test]
    public void The_rule_is_new_in_engine_20() => BrainEngine.CodedRulesIntroduced[BrainEngine.RuleMarkedAnswers].Should().Be(20);

    [Test]
    public void A_deadline_alone_never_completes_a_run()
    {
        var requirements = DesktopRequirementsPolicy.Initial(waitTimeoutSeconds: 60);
        foreach (var reason in new[] { "clarifying_questions", "requirements_review" })
        {
            var waiting = requirements with
            {
                Stage = reason == "requirements_review" ? DesktopRequirementsPolicy.Approve : DesktopRequirementsPolicy.Ask,
                PendingWait = new PendingHumanWait { WaitId = "w", Kind = "question", Purpose = null, ReasonCode = reason, Question = "?", Options = Array.Empty<DesktopWaitOption>() },
            };
            Expired(DesktopRequirementsPolicy.ApplyHumanResponse(waiting, timedOut: true, null) is var s ? (s.Stage, s.ReasonCode) : default);
        }
        foreach (var reason in new[] { "needs_debug", "blocked", "action_needs_approval" })
        {
            var s = DesktopCodingPolicy.ApplyHumanResponse(DesktopCodingPolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2", waitTimeoutSeconds: 60) with { PendingWait = Pending(reason) }, true, null, null);
            Expired((s.Stage, s.ReasonCode));
        }
        foreach (var reason in new[] { "clarifying_questions", "not_reproduced", "no_root_cause", "step_failed" })
        {
            var s = DesktopDebugPolicy.ApplyHumanResponse(DesktopDebugPolicy.Initial(waitTimeoutSeconds: 60) with { PendingWait = Pending(reason) }, true, null);
            Expired((s.Stage, s.ReasonCode));
        }

        static PendingHumanWait Pending(string reason) => new()
        { WaitId = "w", Purpose = null, Kind = "escalation", ReasonCode = reason, OriginalReasonCode = reason, Question = "?", Options = Array.Empty<DesktopWaitOption>() };
        static void Expired((string Stage, string? Reason) end) => end.Should().Be((DesktopCodingPolicy.Halt, "wait_expired"));
    }
}
