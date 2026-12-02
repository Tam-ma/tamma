using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;
using Tamma.Core.Requirements;

namespace Tamma.Core.Tests.Requirements;

/// <summary>
/// The up-front "can this run fully automatic?" verdict. It combines how clear the request is
/// with how the governance gate answers for each action the cycle will request. The gate's
/// answer already includes the autonomy dial; the verdict never reads the dial number itself.
/// </summary>
[TestFixture]
public class AutomationVerdictTests
{
    private static ActionPreview Automated(string action) =>
        new(action, ActionPreview.OutcomeAutomated, Enforced: true, AutonomyLevel: 70, EffectiveMinAutonomy: 50, Reason: "at-or-above-min-autonomy");

    private static ActionPreview Human(string action, bool enforced = true) =>
        new(action, ActionPreview.OutcomeRequiresHuman, enforced, AutonomyLevel: 70, EffectiveMinAutonomy: 90, Reason: "below-min-autonomy");

    [Test]
    public void Clear_request_and_every_action_automated_is_fully_automatic()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { Automated("effect:git.branch.create"), Automated("effect:deploy.prod") });

        result.Verdict.Should().Be(AutomationVerdict.FullyAutomatic);
        result.Checkpoints.Should().BeEmpty();
        result.Denied.Should().BeEmpty();
    }

    [Test]
    public void An_action_the_gate_sends_to_a_person_is_listed_as_a_checkpoint()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { Automated("effect:git.branch.create"), Human("effect:deploy.prod") });

        result.Verdict.Should().Be(AutomationVerdict.AutomaticWithCheckpoints);
        result.Checkpoints.Should().Equal("effect:deploy.prod");
    }

    [Test]
    public void An_observe_only_human_answer_does_not_pause_the_run()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { Human("effect:deploy.prod", enforced: false) });

        result.Verdict.Should().Be(AutomationVerdict.FullyAutomatic,
            "enforced=false means report only; the gate will not block");
    }

    [Test]
    public void An_unreadable_gate_answer_is_a_checkpoint_not_a_grant()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { new ActionPreview("effect:deploy.prod", ActionPreview.OutcomeUnavailable, false, 0, 0, null),
                    new ActionPreview("effect:deploy.qa", "something-new", true, 0, 0, null) });

        result.Verdict.Should().Be(AutomationVerdict.AutomaticWithCheckpoints);
        result.Checkpoints.Should().Equal("effect:deploy.prod", "effect:deploy.qa");
    }

    [Test]
    public void A_denied_action_needs_you_first()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { new ActionPreview("effect:deploy.prod", ActionPreview.OutcomeDenied, true, 70, 90, "disabled") });

        result.Verdict.Should().Be(AutomationVerdict.NeedsYouFirst);
        result.Denied.Should().Equal("effect:deploy.prod");
    }

    [Test]
    public void An_unclear_request_needs_you_first_even_when_every_action_is_automated()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityUnclear, new[] { Automated("effect:git.branch.create") });

        result.Verdict.Should().Be(AutomationVerdict.NeedsYouFirst);
        result.Reasons.Should().Contain(r => r.Contains("clarif", StringComparison.OrdinalIgnoreCase));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("maybe")]
    public void An_unknown_clarity_is_treated_as_unclear(string? clarity)
    {
        var result = AutomationVerdict.Decide(clarity, new[] { Automated("effect:git.branch.create") });
        result.Clarity.Should().Be(AutomationVerdict.ClarityUnclear);
        result.Verdict.Should().Be(AutomationVerdict.NeedsYouFirst);
    }

    [Test]
    public void A_clarified_request_counts_as_clear()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClarified, new[] { Automated("effect:git.branch.create") });
        result.Verdict.Should().Be(AutomationVerdict.FullyAutomatic);
        result.Clarity.Should().Be(AutomationVerdict.ClarityClarified);
    }

    [Test]
    public void Fixed_human_gates_of_the_cycle_are_always_checkpoints()
    {
        var result = AutomationVerdict.Decide(AutomationVerdict.ClarityClear,
            new[] { Automated("effect:git.branch.create") }, fixedCheckpoints: new[] { "merge-approval" });

        result.Verdict.Should().Be(AutomationVerdict.AutomaticWithCheckpoints);
        result.Checkpoints.Should().Equal("merge-approval");
    }

    [Test]
    public void Cycle_delivery_actions_are_well_formed_catalogued_keys()
    {
        AutomationVerdict.CycleDeliveryActions.Should().NotBeEmpty();
        foreach (var wire in AutomationVerdict.CycleDeliveryActions)
        {
            ActionKey.TryParse(wire, out var key).Should().BeTrue(wire);
            ActionCatalog.TryGet(key, out _).Should().BeTrue($"{wire} must be a catalogued action");
        }
        AutomationVerdict.CycleDeliveryActions.Should().Contain("effect:deploy.prod",
            "the preview uses the same key the deployment gate evaluates");
    }
}
