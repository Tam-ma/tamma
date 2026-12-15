using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// A lifecycle dispatched with no rules uses the shipped defaults, and gets the shipped acceptor
/// floor the server's system-default tier applies (Story 43-16): at the default dial (70) a sprint
/// plan (catalog level 95) is accepted by a person. A supplied rules body is used as it is.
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

    [Test]
    public void A_supplied_rules_body_is_used_as_it_is()
    {
        var body = AcceptanceRulesJson.Serialize(
            AcceptanceDefaults.For(DocumentTypeKey.SprintPlan) with { AcceptorRequirement = AcceptorRequirement.Any });

        DocumentLifecycleHelper.ResolveRules(body, "sprint-plan", DateTimeOffset.UtcNow)
            .Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Any,
                "the server resolved it; an explicit per-type lowering is the product's choice");
    }
}
