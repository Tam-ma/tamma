using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// A lifecycle dispatched with no rules uses the shipped defaults, and gets the shipped acceptor
/// floor the server's system-default tier applies (Story 43-16): at the default dial (70) a sprint
/// plan (catalog level 95) is accepted by a person. A supplied rules body gets the floor too, at its own dial.
/// </summary>
[TestFixture]
public class LifecycleDefaultAcceptorFloorTests
{
    [Test]
    public void With_no_rules_a_sprint_plan_needs_a_person_at_the_default_dial()
    {
        var resolved = DocumentLifecycleHelper.ResolveRules(null, "sprint-plan", DateTimeOffset.UtcNow);

        resolved.Rules.AutonomyLevel.Should().Be(AcceptanceDefaults.DefaultAutonomyLevel);
        resolved.Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Human);
    }

    [TestCase("plan")]
    [TestCase("threat-model")]
    [TestCase("design")]
    public void With_no_rules_a_type_at_or_below_the_default_dial_stays_any(string type)
        => DocumentLifecycleHelper.ResolveRules(null, type, DateTimeOffset.UtcNow)
            .Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Any);

    // A supplied body can't be told apart from a forged one (a model can put any rules in a dispatch's
    // input), so it gets the shipped floor too, at the dial it states.
    [Test]
    public void A_supplied_rules_body_gets_the_floor_at_its_own_dial()
    {
        var body = AcceptanceRulesJson.Serialize(
            AcceptanceDefaults.For(DocumentTypeKey.SprintPlan) with { AcceptorRequirement = AcceptorRequirement.Any });

        var resolved = DocumentLifecycleHelper.ResolveRules(body, "sprint-plan", DateTimeOffset.UtcNow);
        resolved.Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Human);
        resolved.AcceptorRequirementFloored.Should().BeTrue();
    }

    [TestCase(10, AcceptorRequirement.Human)]
    [TestCase(44, AcceptorRequirement.Human)]
    [TestCase(45, AcceptorRequirement.Any)]
    [TestCase(50, AcceptorRequirement.Any)]
    public void A_supplied_design_body_saying_any_is_floored_below_45(int dial, AcceptorRequirement expected)
    {
        var body = AcceptanceRulesJson.Serialize(AcceptanceDefaults.For(DocumentTypeKey.Design)
            with { AcceptorRequirement = AcceptorRequirement.Any, AutonomyLevel = dial });

        DocumentLifecycleHelper.ResolveRules(body, "design", DateTimeOffset.UtcNow)
            .Rules.AcceptorRequirement.Should().Be(expected);
    }
}
