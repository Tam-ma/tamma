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

    // Each wait kind: its flow, kind, reason, action key, its options, and the ones the Orchestrator may pick.
    private static readonly object[][] Waits =
    {
        new object[] { Requirements, "question", "clarifying_questions", "", "answer proceed escalate", "answer" },
        new object[] { Requirements, "plan_decision", "requirements_review", "doc.accept.acceptance_criteria", "approve change", "approve change" },
        new object[] { Requirements, "escalation", "step_failed", "", "retry abort", "" },
        new object[] { Coding, "escalation", "needs_debug", "", "retry abort", "retry" },
        new object[] { Coding, "escalation", "blocked", "", "retry abort", "retry" },
        new object[] { Coding, "escalation", "retries_exhausted", "", "retry abort", "retry" },
        new object[] { Coding, "escalation", "action_needs_approval", "", "retry abort", "" },
        new object[] { Coding, "escalation", DesktopReviewProgress.StuckReason, "", "retry known_issue tech_debt abort", "retry" },
        new object[] { Coding, "escalation", DesktopReviewProgress.RoundCapReason, "", "retry known_issue tech_debt abort", "retry" },
        new object[] { Coding, "escalation", DesktopReviewSettle.ReasonPerson, "", "accept revise escalate", "" },
        new object[] { Coding, "action_approval", DesktopReviewSettle.ReasonApproval, "review.settle.revise", "approve retry revise known_issue tech_debt escalate abort", "retry" },
        new object[] { Coding, "action_approval", "action_approval_required", DesktopFileIssue.ActionKey, "approve skip", "" },
        new object[] { Debug, "question", "clarifying_questions", "", "answer proceed escalate", "answer proceed" },
        new object[] { Debug, "escalation", "not_reproduced", "", "more_info no_repro escalate", "more_info no_repro" },
        new object[] { Debug, "escalation", "no_root_cause", "", "more_info escalate", "more_info" },
        new object[] { Debug, "escalation", "step_failed", "", "retry abort", "retry" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "action_approval", "action_approval_required", "push", "approve skip deny", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "plan_decision", "plan_decision_required", "", "approve revise abort", "" },
        new object[] { DesktopCyclePolicy.RootWorkflowId, "escalation", "blocked", "", "retry abort", "" },
        new object[] { DesktopTriagePolicy.WorkflowId, "escalation", "step_failed", "", "retry abort", "" },
    };

    private static DesktopStepDirective Wait(string kind, string reason, string action, string options, long? expiresAtMs = null) => new()
    {
        Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "s", WaitId = "w", WaitKind = kind, WaitReasonCode = reason,
        ActionKey = action.Length == 0 ? null : action, ExpiresAtMs = expiresAtMs,
        Options = options.Split(' ').Select(o => new DesktopWaitOption(o, o)).ToList(),
    };

    [TestCaseSource(nameof(Waits))]
    public void Only_the_marked_options_take_an_automatic_answer_and_a_deadline_changes_nothing(
        string flow, string kind, string reason, string action, string options, string orchestrator)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // No deadline, before it and after it.
        foreach (var expires in new long?[] { null, 0, now + 60_000, now - 60_000 })
        {
            var wait = Wait(kind, reason, action, options, expires);
            var marked = AutomaticAnswers.Mark(flow, wait, null);
            marked.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(orchestrator.Split(' ', StringSplitOptions.RemoveEmptyEntries));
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
    /// run or finishes it as done. The one exception is agreed: requirements nobody has a doubt about.
    /// </summary>
    [Test]
    public void No_marked_option_ends_a_run_or_finishes_it_as_done()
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
            foreach (var option in AutomaticAnswers.Mark(flow, directive, null).Where(o => o.Orchestrator))
            {
                if ((flow, option.Id) == (Requirements, DesktopRequirementsPolicy.ChoiceApprove)) continue;
                var because = $"{flow} {wait.ReasonCode} {option.Id}";
                new[] { "abort", "deny", "accept", "skip", "escalate", "approve" }.Should().NotContain(option.Id, because);
                option.Id.Should().NotStartWith("known_issue", because).And.NotStartWith("tech_debt", because);
                answer(option.Id).Should().BeFalse($"{because} may not end the run");
            }
        }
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
            .Should().Be(17);
    }

    /// <summary>Each wait as its own builder makes it, and whether an answer to it ends the run or defers its findings.</summary>
    private static IEnumerable<(string Flow, PendingHumanWait Wait, Func<string, bool> Ends)> RealWaits()
    {
        const string by = DesktopLoopSettle.ByOrchestrator;
        const string direction = "Go left.";
        var reasons = new[] { "blocked", "step_failed", "retries_exhausted", "evidence_missing", "fix_rejected", "fix_masks_symptom", "action_needs_approval", "same_result_after_answer" };
        var questions = new[] { new DesktopWaitQuestion("r1q1", "Which one?", Array.Empty<string>()) };

        (string, PendingHumanWait, Func<string, bool>) OfCoding(DesktopCodingState s) => (Coding, s.PendingWait!, c =>
            DesktopCodingPolicy.ApplyHumanResponse(s, false, c, direction, by) is { IsTerminal: true } or { DeferredAs: not null });
        (string, PendingHumanWait, Func<string, bool>) OfDebug(DesktopDebugState s) => (Debug, s.PendingWait!, c =>
            DesktopDebugPolicy.ApplyHumanResponse(s, false, c, direction, by) is { IsTerminal: true } or { DeferredAs: not null });
        (string, PendingHumanWait, Func<string, bool>) OfRequirements(DesktopRequirementsState s) => (Requirements, s.PendingWait!, c =>
            DesktopRequirementsPolicy.ApplyHumanResponse(s, false, c, by).IsTerminal);
        (string, PendingHumanWait, Func<string, bool>) OfTriage(DesktopTriageState s) => (DesktopTriagePolicy.WorkflowId, s.PendingWait!, c =>
            DesktopTriagePolicy.ApplyHumanResponse(s, false, c, by).IsTerminal);
        (string, PendingHumanWait, Func<string, bool>) OfCycle(DesktopCycleState s) => (DesktopCyclePolicy.RootWorkflowId, s.PendingWait!, c =>
            DesktopCyclePolicy.ApplyHumanResponse(s, false, c, direction, by).IsTerminal);

        var issue = BrainCellWire.Serialize(new IssueContext { Title = "CSV export", Summary = "Export orders", Labels = new() { "tamma:feature" } });
        var coding = DesktopCodingPolicy.Initial(issue, isChild: false, protocolVersion: "v2");
        var debug = DesktopDebugPolicy.Initial();
        var requirements = DesktopRequirementsPolicy.Initial();
        var triage = DesktopTriagePolicy.Initial(DesktopTriagePolicy.SafeIssueJson(BrainCellWire.Deserialize<IssueContext>(issue)), "v2");
        var cycle = DesktopCyclePolicy.Initial(issue.Replace("tamma:feature", "tamma:docs"), isChild: false, protocolVersion: "v2");

        foreach (var reason in reasons)
        {
            yield return OfCoding(Build(coding, "AskPerson", coding, DesktopCodingPolicy.Green, reason, "?"));
            yield return OfDebug(Build(debug, "AskPerson", debug, DesktopDebugPolicy.Fix, reason, "?"));
            yield return OfRequirements(Build(requirements, "AskPerson", requirements, DesktopRequirementsPolicy.Write, reason, "?"));
        }
        yield return OfCoding(Build(coding, "NeedsDebugWait", coding, ""));
        yield return OfDebug(Build(debug, "PauseForAnswers", debug, questions));
        yield return OfDebug(Build(debug, "PauseNotReproduced", debug));
        yield return OfDebug(Build(debug, "PauseNoRootCause", debug));
        yield return OfRequirements(Build(requirements, "PauseForAnswers", requirements, questions));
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
            {
                var settle = new ReviewSettle
                {
                    Seq = 1, ReviewStage = "review", Mode = DesktopReviewSettle.Orchestrator, Trigger = trigger, Decision = decision, ReviseAllowed = true,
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
        AutomaticAnswers.Mark(Requirements, wait, DesktopAssumptions.Read(assumptions)).Select(o => (o.Id, o.Orchestrator))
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
                PendingWait = new PendingHumanWait { WaitId = "w", Kind = "question", ReasonCode = reason, Question = "?", Options = Array.Empty<DesktopWaitOption>() },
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
        { WaitId = "w", Kind = "escalation", ReasonCode = reason, OriginalReasonCode = reason, Question = "?", Options = Array.Empty<DesktopWaitOption>() };
        static void Expired((string Stage, string? Reason) end) => end.Should().Be((DesktopCodingPolicy.Halt, "wait_expired"));
    }
}
