using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Policy;
using Tamma.Core.Requirements;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// The recorded "can this run fully automatic?" verdict: how a gate answer becomes a preview
/// row, and what the audit event carries for the orchestrator to read.
/// </summary>
[TestFixture]
public class RecordAutomationVerdictActivityTests
{
    [Test]
    public void A_gate_answer_maps_onto_a_preview_row()
    {
        var row = RecordAutomationVerdictActivity.ToPreview("effect:deploy.prod",
            new GovernanceEvaluateResponse("requires-human", "effect:deploy.prod", AutonomyLevel: 70,
                EffectiveMinAutonomy: 90, Enforced: true, Reason: "below-min-autonomy"));

        row.Should().Be(new ActionPreview("effect:deploy.prod", "requires-human", true, 70, 90, "below-min-autonomy"));
    }

    [Test]
    public void No_gate_answer_is_unavailable()
    {
        var row = RecordAutomationVerdictActivity.ToPreview("effect:deploy.prod", null);
        row.Outcome.Should().Be(ActionPreview.OutcomeUnavailable);
        row.Enforced.Should().BeFalse();
    }

    [Test]
    public void The_preview_request_opens_no_approval_and_spends_no_grant()
    {
        var request = RecordAutomationVerdictActivity.PreviewRequest("effect:deploy.prod", "acme/widgets", 42);
        request.CorrelationId.Should().BeNull(
            "without a correlation id the gate neither consumes a grant nor records a pending authorization");
        request.Operation.Should().Be(RecordAutomationVerdictActivity.PreviewOperation);
        request.Target.Should().Be("acme/widgets#42");
    }

    [Test]
    public void The_event_carries_the_verdict_the_checkpoints_and_every_gate_answer()
    {
        var actions = new[]
        {
            new ActionPreview("effect:git.branch.create", "automated", true, 70, 50, "at-or-above-min-autonomy"),
            new ActionPreview("effect:deploy.prod", "requires-human", true, 70, 90, "below-min-autonomy"),
        };
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear, actions, new[] { "merge-approval" });

        var evt = RecordAutomationVerdictActivity.BuildEvent(result, actions, "intake", "acme/widgets", 42,
            Guid.Parse("11111111-2222-3333-4444-555555555555"), ambiguityScore: 0.2, ambiguityThreshold: 0.7);

        evt.EventType.Should().Be(CycleEvents.AutomationVerdictRecorded);
        evt.Tags!["issueNumber"].Should().Be("42");
        evt.Tags["repository"].Should().Be("acme/widgets");
        evt.Tags["verdict"].Should().Be(AutomationVerdict.AutomaticWithCheckpoints);
        evt.Data["stage"].Should().Be("intake");
        evt.Data["advisory"].Should().Be(true, "the workflow does not branch on the verdict");
        evt.Data["clarity"].Should().Be("clear");
        ((IEnumerable<string>)evt.Data["checkpoints"]!).Should().Equal("effect:deploy.prod", "merge-approval");
        ((IEnumerable<ActionPreview>)evt.Data["actions"]!).Should().HaveCount(2);
        evt.Data["ambiguityScore"].Should().Be(0.2);
    }
}
