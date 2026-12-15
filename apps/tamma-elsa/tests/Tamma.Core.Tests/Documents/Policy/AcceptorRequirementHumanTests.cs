using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Policy;

/// <summary>
/// The resolved rules' <see cref="AcceptorRequirement.Human"/> is enforced, not just stored. The
/// shipped floor makes it Human for <c>design</c> and <c>threat-model</c> below dial 45 and for
/// <c>sprint-plan</c> below 95 (the catalog's "a person accepts while the dial is below 45"). An
/// accept from the orchestrator or the API is then turned into an escalation, whatever the body
/// says; a person's accept stands.
/// </summary>
[TestFixture]
public class AcceptorRequirementHumanTests
{
    private const string Mitigated = """
        {"assets":[{"id":"A1","name":"tokens"}],
         "threats":[{"id":"T1","assetRef":"A1","category":"spoofing","description":"d","mitigation":"signed links","residualRisk":"low"}]}
        """;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    /// <summary>The rules as the resolver gives them for a base dial: the shipped floor applied.</summary>
    private static AcceptanceRules RulesAt(DocumentTypeKey type, int dial)
    {
        var resolved = new ResolvedAcceptanceRules(
            AcceptanceDefaults.For(type) with { AutonomyLevel = dial },
            AcceptanceRulesSource.PrincipalDefault, 1, type.ToWire(), DateTimeOffset.UnixEpoch);
        return AcceptanceFloors.ApplyShippedAcceptorFloor(resolved, type, dial).Rules;
    }

    private static AcceptanceGateContext Ctx(DocumentTypeKey type, AcceptanceRules rules, ApprovalChannel channel,
        JsonElement? body = null) => new(
        type, "a", new ReviewFacts(ReviewDecision.Approve, false), 0, rules, channel)
    { HumanRequirement = HumanAcceptance.Evaluate(type, body) };

    [Test]
    public void A_fully_mitigated_threat_model_at_dial_10_still_needs_a_person()
    {
        var rules = RulesAt(DocumentTypeKey.ThreatModel, 10);
        rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Human, "the shipped floor below 45");

        var result = AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(),
            Ctx(DocumentTypeKey.ThreatModel, rules, ApprovalChannel.Orchestrator, Json(Mitigated)));

        var escalate = result.Should().BeOfType<AcceptanceDecision.Escalate>().Subject;
        escalate.Reason.Should().Be(AcceptanceEscalationReason.HumanRequired);
        escalate.Detail.Should().Contain(HumanAcceptance.AcceptorRequirementHumanCode);
    }

    [TestCase(ApprovalChannel.Orchestrator)]
    [TestCase(ApprovalChannel.Api)]
    public void A_design_at_dial_30_needs_a_person(ApprovalChannel channel)
    {
        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(),
                Ctx(DocumentTypeKey.Design, RulesAt(DocumentTypeKey.Design, 30), channel))
            .Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.HumanRequired);
    }

    [Test]
    public void A_design_at_dial_50_may_be_accepted_automatically()
    {
        var rules = RulesAt(DocumentTypeKey.Design, 50);
        rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Any);

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(),
                Ctx(DocumentTypeKey.Design, rules, ApprovalChannel.Orchestrator))
            .Should().BeOfType<AcceptanceDecision.Accept>();
    }

    [Test]
    public void A_mitigated_threat_model_at_dial_50_may_be_accepted_automatically()
        => AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(),
                Ctx(DocumentTypeKey.ThreatModel, RulesAt(DocumentTypeKey.ThreatModel, 50), ApprovalChannel.Orchestrator, Json(Mitigated)))
            .Should().BeOfType<AcceptanceDecision.Accept>();

    [Test]
    public void A_persons_accept_stands_when_the_rules_require_a_person()
        => AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(),
                Ctx(DocumentTypeKey.Design, RulesAt(DocumentTypeKey.Design, 30), ApprovalChannel.User))
            .Should().BeOfType<AcceptanceDecision.Accept>();

    [Test]
    public void ForAcceptance_reports_the_rules_requirement_with_its_code_and_a_routing_role()
    {
        var verdict = HumanAcceptance.ForAcceptance(DocumentTypeKey.Design, null, RulesAt(DocumentTypeKey.Design, 30));

        verdict.Required.Should().BeTrue();
        verdict.Code.Should().Be(HumanAcceptance.AcceptorRequirementHumanCode);
        verdict.RoleWire.Should().NotBeNullOrWhiteSpace("the decision is routed to someone");
    }

    [Test]
    public void ForAcceptance_prefers_the_body_rule_when_both_hold()
    {
        const string open = """{"threats":[{"id":"T2","mitigation":"partial","residualRisk":"high"}]}""";
        var verdict = HumanAcceptance.ForAcceptance(DocumentTypeKey.ThreatModel, Json(open), RulesAt(DocumentTypeKey.ThreatModel, 10));

        verdict.Code.Should().Be(HumanAcceptance.DocumentRuleCode);
        verdict.Ids.Should().Equal("T2");
    }

    [Test]
    public void ForAcceptance_is_not_required_when_neither_holds()
        => HumanAcceptance.ForAcceptance(DocumentTypeKey.Plan, null, RulesAt(DocumentTypeKey.Plan, 70))
            .Required.Should().BeFalse();
}
