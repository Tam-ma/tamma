using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Assessment;
using Tamma.Activities.Documents;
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
    // ── Assessment: the response window is a real timer ───────────────

    [Test]
    public void AssessmentWait_ArmsADurableTimeout_NotOnlyAnExternalSignal()
    {
        var src = ReadSource("Tamma.Activities", "Assessment", "WaitForResponseActivity.cs");
        src.Should().Contain("context.DelayFor(", "the skill-level deadline must be armed, not only logged");
        src.Should().Contain("OnTimeoutAsync");
        src.Should().NotContain("ScheduleAtAsync(", "an in-memory timer is lost on restart");
    }

    [Test]
    public void AssessmentTimeout_UsesTheSkillLevelWindow_AndIsNeverZero()
    {
        WaitForResponseActivity.GetTimeoutMinutes(null, 1).Should().Be(10);
        WaitForResponseActivity.GetTimeoutMinutes(null, 5).Should().Be(5);
        var zero = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Assessment:TimeoutMinutes:3"] = "0" }).Build();
        WaitForResponseActivity.GetTimeoutMinutes(zero, 3).Should().Be(1);
    }

    // ── Deployment approvals expire ───────────────────────────────────

    [Test]
    public void DeploymentApproval_HasATimedOutOutcome_AndASaneDefaultSla()
    {
        WaitForDeploymentApprovalActivity.ResolveTimeoutMinutes(null).Should().Be(1440);
        WaitForDeploymentApprovalActivity.ResolveTimeoutMinutes(0).Should().Be(1);
        var src = ReadSource("Tamma.Activities", "ADL", "WaitForDeploymentApprovalActivity.cs");
        src.Should().Contain("context.DelayFor(");
        src.Should().Contain("CompleteActivityWithOutcomesAsync(\"TimedOut\")");
    }

    [TestCase("WaitQaApproval", "EmitQaApprovalTimedOut", "SetQAFailed")]
    [TestCase("WaitUatApproval", "EmitUatApprovalTimedOut", "SetUATFailed")]
    [TestCase("WaitProdApproval", "EmitProdApprovalTimedOut", "SetProdFailed")]
    public void EveryStageApproval_TimesOutIntoThatStagesFailure(string gate, string emit, string failed)
    {
        var g = new FlowGraph(new DeploymentPipelineWorkflow());
        g.HasEdge(gate, emit, "TimedOut").Should().BeTrue();
        g.HasEdge(emit, failed).Should().BeTrue();
        g.Reachable(gate, "TimedOut").Should().NotContain(n => n.EndsWith("Deploy", StringComparison.Ordinal),
            "an expired approval never deploys");
    }

    [Test]
    public void ApprovalTimeoutEvents_AreLoud()
    {
        DeployEvents.IsFailureType(DeployEvents.StageApprovalTimedOut).Should().BeTrue();
        DeployEvents.IsFailureType(DeployEvents.ProductionApprovalTimedOut).Should().BeTrue();
    }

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

        WaitForDocumentDecisionActivity.ResolveReminderMinutes(null).Should().Be(1440);
        WaitForDocumentDecisionActivity.ResolveReminderMinutes(-5).Should().Be(1);
    }

    private static string ReadSource(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "src" }.Concat(parts).ToArray()));
    }
}
