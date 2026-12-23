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
        new object[] { Coding, "escalation", DesktopReviewProgress.StuckReason, "", "retry known_issue tech_debt abort", "" },
        new object[] { Coding, "escalation", DesktopReviewProgress.RoundCapReason, "", "retry known_issue tech_debt abort", "" },
        new object[] { Coding, "escalation", DesktopReviewSettle.ReasonPerson, "", "accept revise escalate", "" },
        new object[] { Coding, "action_approval", DesktopReviewSettle.ReasonApproval, "review.settle.revise", "approve retry revise known_issue tech_debt escalate abort", "approve retry revise" },
        new object[] { Coding, "action_approval", "action_approval_required", DesktopFileIssue.ActionKey, "approve skip", "skip" },
        new object[] { Debug, "question", "clarifying_questions", "", "answer proceed escalate", "answer proceed escalate" },
        new object[] { Debug, "escalation", "not_reproduced", "", "more_info no_repro escalate", "more_info no_repro escalate" },
        new object[] { Debug, "escalation", "no_root_cause", "", "more_info escalate", "more_info escalate" },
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
            var s = DesktopCodingPolicy.ApplyHumanResponse(DesktopCodingPolicy.Initial("{}", isChild: false, protocolVersion: "v2", waitTimeoutSeconds: 60) with { PendingWait = Pending(reason) }, true, null, null);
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
