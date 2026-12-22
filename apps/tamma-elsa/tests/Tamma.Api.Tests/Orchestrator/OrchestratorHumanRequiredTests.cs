using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>
/// The Orchestrator may never accept a document whose type says only a person may: a threat
/// model with a threat that is not mitigated (residual risk high or critical), or whose body
/// cannot be read for that rule. The autonomy dial does not change this. The decision goes to
/// the tenant's admins and owners (the server knows no "security" people), and <c>DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED</c> records why.
/// </summary>
[TestFixture]
public class OrchestratorHumanRequiredTests
{
    private const string Unmitigated = """
        {"assets":[{"id":"A1","name":"export"}],
         "threats":[
           {"id":"T1","assetRef":"A1","category":"tampering","description":"d","mitigation":"signed","residualRisk":"low"},
           {"id":"T2","assetRef":"A1","category":"elevation-of-privilege","description":"d","mitigation":"handler check only","residualRisk":"high"}],
         "escalation":"T2 goes to the security owner."}
        """;

    private const string Mitigated = """
        {"assets":[{"id":"A1","name":"export"}],
         "threats":[{"id":"T1","assetRef":"A1","category":"tampering","description":"d","mitigation":"signed","residualRisk":"medium"}]}
        """;

    private const string AcceptTurn =
        """{"routing":"decide-self","decision":{"kind":"accept","note":"Looks fine."},"reasoningSummary":"Accepting."}""";

    private static AcceptanceRequest ThreatModelRequest(string payload) =>
        OrchestratorTestHarness.MakeRequest(docType: DocumentTypeKey.ThreatModel, autonomyLevel: 100) with
        {
            Document = OrchestratorTestHarness.MakeDoc(DocumentTypeKey.ThreatModel, payloadJson: payload),
        };

    [Test]
    public async Task An_unmitigated_high_threat_at_autonomy_100_goes_to_a_person_without_asking_the_model()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));
        var req = ThreatModelRequest(Unmitigated);

        var res = await rig.Instance.HandleAcceptanceRequestAsync(req);

        res.Routing.Should().Be("assign-to-role");
        res.AssignedRole.Should().Be("admin");
        res.Decision.Should().BeNull("the Orchestrator does not decide it");
        rig.Runner.CallCount.Should().Be(0);
        rig.ResumeCalls.Should().BeEmpty("nothing was accepted");
        rig.TaskAssignment.Verify(t => t.AssignAsync(rig.TenantId, It.IsAny<TaskRef>(), "admin",
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        var evt = rig.EmittedEvents.Should().ContainSingle(e => e.Type == "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED").Subject;
        evt.TenantId.Should().Be(rig.TenantId);
        evt.Data.Should().Contain("human-required").And.Contain("security").And.Contain("T2").And.Contain(req.Document.Id.ToString());
    }

    [Test]
    public async Task A_mitigated_threat_model_can_be_accepted_automatically()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(ThreatModelRequest(Mitigated));

        res.Decision.Should().BeOfType<AcceptanceDecision.Accept>();
        res.Clamped.Should().BeFalse();
        rig.ResumeCalls.Should().ContainSingle().Which.Channel.Should().Be("orchestrator");
        rig.EmittedEvents.Should().NotContain(e => e.Type == "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED");
    }

    [Test]
    public async Task A_threat_model_body_that_cannot_be_read_goes_to_a_person()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(ThreatModelRequest("""{"summary":"no threats here"}"""));

        res.AssignedRole.Should().Be("admin");
        rig.Runner.CallCount.Should().Be(0);
        rig.ResumeCalls.Should().BeEmpty();
    }

    [Test]
    public async Task When_no_one_can_take_it_the_decision_escalates_and_is_never_accepted()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.TaskAssignment.Setup(t => t.AssignAsync(
                It.IsAny<Guid>(), It.IsAny<TaskRef>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssignmentResult.Refused(AssignmentOutcome.RefusedEmptyAudience, "no security role holders"));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(ThreatModelRequest(Unmitigated));

        res.Decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.HumanRequired);
        rig.ResumeCalls.Should().ContainSingle().Which.DecisionJson.Should().Contain("human-required");
        rig.Runner.CallCount.Should().Be(0);
    }

    /// <summary>A request whose rules are resolved at <paramref name="dial"/>, the shipped floor applied.</summary>
    private static AcceptanceRequest FlooredRequest(DocumentTypeKey type, int dial, string? payload = null)
    {
        var req = OrchestratorTestHarness.MakeRequest(docType: type, autonomyLevel: dial);
        if (payload is not null)
            req = req with { Document = OrchestratorTestHarness.MakeDoc(type, payloadJson: payload) };
        return req with { Rules = AcceptanceFloors.ApplyShippedAcceptorFloor(req.Rules, type, dial) };
    }

    [Test]
    public async Task A_fully_mitigated_threat_model_at_dial_10_goes_to_a_person()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(FlooredRequest(DocumentTypeKey.ThreatModel, 10, Mitigated));

        res.Routing.Should().Be("assign-to-role");
        rig.Runner.CallCount.Should().Be(0, "a person accepts below the type's level; the model is not asked");
        rig.ResumeCalls.Should().BeEmpty();
        rig.EmittedEvents.Should().ContainSingle(e => e.Type == "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED")
            .Which.Data.Should().Contain("acceptor_requirement_human");
    }

    [Test]
    public async Task A_design_at_dial_30_goes_to_a_person()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(FlooredRequest(DocumentTypeKey.Design, 30));

        res.Routing.Should().Be("assign-to-role");
        res.Decision.Should().BeNull();
        rig.Runner.CallCount.Should().Be(0);
        rig.ResumeCalls.Should().BeEmpty();
    }

    [Test]
    public async Task A_design_at_dial_50_can_be_accepted_automatically()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(FlooredRequest(DocumentTypeKey.Design, 50));

        res.Decision.Should().BeOfType<AcceptanceDecision.Accept>();
        rig.ResumeCalls.Should().ContainSingle().Which.Channel.Should().Be("orchestrator");
        rig.EmittedEvents.Should().NotContain(e => e.Type == "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED");
    }

    [Test]
    public async Task Other_document_types_are_unaffected()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(AcceptTurn));

        var res = await rig.Instance.HandleAcceptanceRequestAsync(
            OrchestratorTestHarness.MakeRequest(docType: DocumentTypeKey.Findings, autonomyLevel: 100));

        res.Decision.Should().BeOfType<AcceptanceDecision.Accept>();
        rig.EmittedEvents.Should().NotContain(e => e.Type == "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED");
    }
}
