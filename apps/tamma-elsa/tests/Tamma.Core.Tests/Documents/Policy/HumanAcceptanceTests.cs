using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Policy;

/// <summary>
/// A document type can say that only a person may accept a given document, judged from its
/// body. The orchestrator then hands the decision to a person, and the clamp turns any
/// orchestrator Accept into an escalation, whatever the autonomy dial says. The threat model
/// is the first type with such a rule: a threat whose remaining risk is high or critical has
/// not been mitigated, and an escalation statement does not change that.
/// </summary>
[TestFixture]
public class HumanAcceptanceTests
{
    private const string Unmitigated = """
        {"assets":[{"id":"A1","name":"tokens"},{"id":"A2","name":"export"}],
         "threats":[
           {"id":"T1","assetRef":"A1","category":"information-disclosure","description":"d","mitigation":"stripped from logs","residualRisk":"low"},
           {"id":"T2","assetRef":"A2","category":"elevation-of-privilege","description":"d","mitigation":"handler check only","residualRisk":"high"},
           {"id":"T3","assetRef":"A2","category":"tampering","description":"d","mitigation":"none","residualRisk":"critical"}],
         "escalation":"T2 and T3 go to the security owner."}
        """;

    private const string Mitigated = """
        {"assets":[{"id":"A1","name":"tokens"}],
         "threats":[
           {"id":"T1","assetRef":"A1","category":"information-disclosure","description":"was high before the fix","mitigation":"stripped from logs, 15 minute expiry","residualRisk":"low"},
           {"id":"T2","assetRef":"A1","category":"spoofing","description":"d","mitigation":"signed links","residualRisk":"medium"}]}
        """;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Test]
    public void A_threat_model_with_high_or_critical_remaining_risk_needs_a_person()
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated));

        verdict.Required.Should().BeTrue("an escalation statement is not a mitigation");
        verdict.Ids.Should().Equal("T2", "T3");
        verdict.RoleWire.Should().Be("security");
        verdict.Reason.Should().Contain("T2").And.Contain("T3");
    }

    [Test]
    public void A_threat_model_whose_threats_are_mitigated_to_low_or_medium_needs_no_person()
    {
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Mitigated)).Required.Should().BeFalse();
    }

    [TestCase("[]")]
    [TestCase("\"text\"")]
    [TestCase("{\"threats\":\"not a list\"}")]
    [TestCase("{\"threats\":[{\"id\":\"T1\",\"residualRisk\":7}]}")]
    [TestCase("{\"threats\":[{\"id\":\"T1\",\"residualRisk\":\"severe\"}]}")]
    public void A_threat_model_body_that_cannot_be_read_needs_a_person(string body)
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(body));

        verdict.Required.Should().BeTrue("the rule fails closed");
        verdict.Reason.Should().Contain("could not be read");
    }

    [Test]
    public void A_threat_model_with_no_body_needs_a_person()
    {
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, payload: null).Required.Should().BeTrue();
        HumanAcceptance.EvaluateEnvelopeJson(DocumentTypeKey.ThreatModel, "not json").Required.Should().BeTrue();
        HumanAcceptance.EvaluateEnvelopeJson(DocumentTypeKey.ThreatModel, "").Required.Should().BeTrue();
    }

    [Test]
    public void The_envelope_form_reads_the_payload()
    {
        var envelope = "{\"id\":\"0192a8b0-1111-7abc-8def-000000000001\",\"type\":\"threat-model\",\"payload\":" + Unmitigated + "}";
        HumanAcceptance.EvaluateEnvelopeJson(DocumentTypeKey.ThreatModel, envelope).Ids.Should().Equal("T2", "T3");
    }

    [Test]
    public void Other_document_types_are_unaffected_even_with_an_unreadable_body()
    {
        foreach (var type in Enum.GetValues<DocumentTypeKey>().Where(t => t != DocumentTypeKey.ThreatModel))
        {
            HumanAcceptance.Evaluate(type, Json("[]")).Required.Should().BeFalse($"{type.ToWire()} declares no rule");
            HumanAcceptance.EvaluateEnvelopeJson(type, "not json").Required.Should().BeFalse();
        }
    }

    // ── The clamp ────────────────────────────────────────────────────

    private static AcceptanceGateContext Ctx(ApprovalChannel channel, HumanAcceptanceVerdict? verdict) => new(
        DocumentTypeKey.ThreatModel, "threat-model", new ReviewFacts(ReviewDecision.Approve, false), 0,
        AcceptanceDefaults.For(DocumentTypeKey.ThreatModel) with { AutonomyLevel = 100 }, channel)
    { HumanRequirement = verdict };

    [Test]
    public void An_orchestrator_accept_at_autonomy_100_is_clamped_when_a_person_is_required()
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated));

        var result = AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), Ctx(ApprovalChannel.Orchestrator, verdict));

        var escalate = result.Should().BeOfType<AcceptanceDecision.Escalate>().Subject;
        escalate.Reason.Should().Be(AcceptanceEscalationReason.HumanRequired);
        escalate.Detail.Should().Contain("T2").And.Contain("T3");
    }

    [Test]
    public void A_persons_accept_stands_when_a_person_is_required()
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated));

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), Ctx(ApprovalChannel.User, verdict))
            .Should().BeOfType<AcceptanceDecision.Accept>();
    }

    [Test]
    public void An_orchestrator_accept_stands_when_no_person_is_required()
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Mitigated));

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), Ctx(ApprovalChannel.Orchestrator, verdict))
            .Should().BeOfType<AcceptanceDecision.Accept>();
    }

    [Test]
    public void An_automated_accept_with_no_verdict_is_clamped_for_a_type_with_a_rule()
    {
        // Fail closed: a caller that forgot to evaluate the rule cannot let an accept through.
        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), Ctx(ApprovalChannel.Orchestrator, null))
            .Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.HumanRequired);
    }

    [Test]
    public void An_automated_accept_with_no_verdict_stands_for_a_type_without_a_rule()
    {
        var ctx = new AcceptanceGateContext(
            DocumentTypeKey.Plan, "plan", new ReviewFacts(ReviewDecision.Approve, false), 0,
            AcceptanceDefaults.For(DocumentTypeKey.Plan) with { AutonomyLevel = 100 }, ApprovalChannel.Orchestrator);

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), ctx).Should().BeOfType<AcceptanceDecision.Accept>();
    }

    [Test]
    public void An_api_channel_accept_is_clamped_when_a_person_is_required()
    {
        // The api channel is a service credential, not a person.
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated));

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.Accept(), Ctx(ApprovalChannel.Api, verdict))
            .Should().BeOfType<AcceptanceDecision.Escalate>();
    }

    [Test]
    public void A_threat_with_no_mitigation_needs_a_person_even_at_low_risk()
    {
        var body = """{"threats":[{"id":"T9","mitigation":"  ","residualRisk":"low"}]}""";
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(body)).Ids.Should().Equal("T9");
    }

    [Test]
    public void An_orchestrator_request_for_revision_is_not_clamped_by_the_rule()
    {
        var verdict = HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated));

        AcceptanceGuardrails.Clamp(new AcceptanceDecision.RequestRevision("tighten T2"), Ctx(ApprovalChannel.Orchestrator, verdict))
            .Should().BeOfType<AcceptanceDecision.RequestRevision>("only an automated accept is refused");
    }

    [Test]
    public void An_unreadable_verdict_says_so_and_a_readable_one_does_not()
    {
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json("{}")).IsUnreadable.Should().BeTrue();
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Unmitigated)).IsUnreadable.Should().BeFalse();
        HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, Json(Mitigated)).IsUnreadable.Should().BeFalse();
    }
}
