using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Assessment;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Waits end honestly: the assessment response and the deployment approvals arm durable
/// timeouts, and the document decision stays explicitly pending with a durable reminder.
/// Runtime proofs (firing the timers through Elsa) live in
/// <c>DeploymentPipelineStagedGateExecutionTests</c> and <c>DocumentLifecycleExecutionTests</c>.
/// </summary>
[TestFixture]
public class HonestWaitTests
{
    // ── Shared schedule: escalate, keep waiting, back off ────────────

    [Test]
    public void Reminders_BackOff_FromAnHourFloor_ToAWeekCap()
    {
        WaitReminders.NextDelayMinutes(1440, 0).Should().Be(1440);
        WaitReminders.NextDelayMinutes(1440, 1).Should().Be(2880);
        WaitReminders.NextDelayMinutes(1, 0).Should().Be(60, "a config typo cannot mean one event a minute");
        WaitReminders.NextDelayMinutes(1440, 30).Should().Be(7 * 24 * 60);
    }

    // ── Assessment: a person's window that escalates, never ends the session ──

    [Test]
    public void AssessmentWait_EscalatesAndKeepsWaiting_InsteadOfTimingOut()
    {
        var src = ReadSource("Tamma.Activities", "Assessment", "WaitForResponseActivity.cs");
        src.Should().Contain("context.DelayFor(", "the window is a durable timer");
        src.Should().Contain("AssessmentEvents.ResponseOverdue");
        var overdue = src[src.IndexOf("private ValueTask OnOverdueAsync", StringComparison.Ordinal)..];
        overdue = overdue[..overdue.IndexOf("\n    }", StringComparison.Ordinal)];
        overdue.Should().NotContain("CompleteActivityWithOutcomesAsync", "an overdue answer escalates; the wait stays open");
        overdue.Should().Contain("context.DelayFor(", "the next reminder is scheduled");
    }

    [Test]
    public void AssessmentWindow_IsADayByDefault()
    {
        WaitForResponseActivity.GetTimeoutMinutes(null, 1).Should().Be(WaitForResponseActivity.DefaultWindowMinutes);
        WaitForResponseActivity.DefaultWindowMinutes.Should().Be(1440);
    }

    [Test]
    public void Mentorship_RoutesANoResponseSignalToASenior_NotToTheSessionsEnd()
    {
        var g = new FlowGraph(new MentorshipWorkflow());
        g.HasEdge("AssessJuniorCapability", "EscalateToSenior", "Timeout").Should().BeTrue();
        g.HasEdge("AssessJuniorCapability", "Timeout", "Timeout").Should().BeFalse();
    }

    // ── Deployment approvals escalate and stay resumable ─────────────

    [Test]
    public void DeploymentApproval_HasNoTimeoutOutcome_AndCancelIsExplicit()
    {
        var outcomes = typeof(WaitForDeploymentApprovalActivity)
            .GetCustomAttributes(typeof(Elsa.Workflows.Activities.Flowchart.Attributes.FlowNodeAttribute), false)
            .Cast<Elsa.Workflows.Activities.Flowchart.Attributes.FlowNodeAttribute>().Single().Outcomes;
        outcomes.Should().BeEquivalentTo(new[] { "Approve", "Reject", "Invalid" }, "expiry is not an outcome");
        WaitForDeploymentApprovalActivity.Normalize("cancel").Should().Be(("Reject", "cancel"));

        var e = WaitForDeploymentApprovalActivity.BuildEscalationEvent("production", 42, "acme/widgets", "sha", null, 1);
        e.EventType.Should().Be(DeployEvents.ProductionApprovalEscalated);
        e.Data["needsHuman"].Should().Be(true);
        DeployEvents.IsFailureType(e.EventType).Should().BeFalse("an escalation is not a failure");
    }

    [TestCase("WaitDevApproval")]
    [TestCase("WaitStagingApproval")]
    [TestCase("WaitProdApproval")]
    public void NoStageApproval_HasAnExpiryEdge(string gate)
        => new FlowGraph(new DeploymentPipelineWorkflow()).Ports(gate).Should().NotContain("TimedOut");

    // ── Document decision: explicit pending, reminder, cancel ─────────

    [Test]
    public void DocumentDecision_AdvertisesPending_ResumeAndCancel()
    {
        var requested = WaitForDocumentDecisionActivity.BuildRequestedEvent(
            Guid.NewGuid(), null, "i-1", "d-1", "plan", "c-1", null, "2026-11-30T00:00:00.000Z");
        requested.Data["status"].Should().Be("pending");
        requested.Data["cancelWithDecisionKind"].Should().Be("reject");
        requested.Data["resumeWith"].Should().Be("document-decision");

        var reminder = WaitForDocumentDecisionActivity.BuildReminderEvent(
            Guid.NewGuid(), null, "i-1", "d-1", "plan", "c-1", "2026-11-30T00:00:00.000Z");
        reminder.EventType.Should().Be(ApprovalEvents.ReminderSent);
        reminder.Data["status"].Should().Be("pending");

        WaitForDocumentDecisionActivity.ReminderDelayMinutes(null, 0).Should().Be(1440);
        WaitForDocumentDecisionActivity.ReminderDelayMinutes(1, 0).Should().Be(60, "an hour floor");
        WaitForDocumentDecisionActivity.ReminderDelayMinutes(null, 1).Should().Be(2880, "reminders back off");
    }

    // Story 41-22 (review M6) — an opt-in end to the wait. Without one, nothing changes.
    [TestCase(1440, null, 0.0, 1440, false)]
    [TestCase(1440, 60, 0.0, 60, true)]
    [TestCase(60, 1000, 0.0, 60, false)]
    [TestCase(60, 1000, 990.0, 10, true)]
    [TestCase(60, 1000, 5000.0, 1, true)]
    public void TheNextWake_IsTheReminder_OrTheEndOfTheWindow_WhicheverIsFirst(
        int reminder, int? expiry, double elapsed, int minutes, bool isExpiry)
        => WaitForDocumentDecisionActivity.NextWake(reminder, expiry, elapsed).Should().Be((minutes, isExpiry));

    [Test]
    public void AnExpiredDecision_IsAnEscalation_WithItsOwnReason_AndItsOwnEvent()
    {
        var decision = WaitForDocumentDecisionActivity.ExpiredDecision(60);
        decision.Reason.Should().Be(AcceptanceEscalationReason.DecisionExpired);
        decision.Reason.ToLifecycleOutcome().Should().Be(DocumentLifecycleOutcome.DecisionExpired);

        var expired = WaitForDocumentDecisionActivity.BuildExpiredEvent(
            Guid.NewGuid(), null, "i-1", "d-1", "plan", "c-1", "2026-11-30T00:00:00.000Z", 60);
        expired.EventType.Should().Be(ApprovalEvents.DecisionExpired);
        expired.Data["expireAfterMinutes"].Should().Be(60);
    }

    private static string ReadSource(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "src" }.Concat(parts).ToArray()));
    }
}
