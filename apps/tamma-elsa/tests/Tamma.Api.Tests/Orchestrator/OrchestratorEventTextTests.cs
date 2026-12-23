using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>What the model wrote stays in the transcript: the events have a fixed reason and ids.</summary>
[TestFixture]
public class OrchestratorEventTextTests
{
    private const string Marker = "MARKER-5d0e";
    private OrchestratorTestHarness.Rig _rig = null!;

    [SetUp]
    public void SetUp()
    {
        _rig = new OrchestratorTestHarness.Rig();
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.TRIGGERED", null, It.IsAny<int>()))
            .ReturnsAsync([new DomainEvent { Type = "ESCALATION.TRIGGERED", Tags = """{"escalationId":"esc-1"}""", CreatedAt = DateTime.UtcNow }]);
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.RESOLVED", null, It.IsAny<int>())).ReturnsAsync([]);
    }

    private string Reason(string reasonOf)
    {
        _rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags).Contains(Marker));
        using var data = JsonDocument.Parse(_rig.EmittedEvents.Single(e => e.Type == reasonOf).Data);
        return data.RootElement.GetProperty("reason").GetString()!;
    }

    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"MARKER-5d0e"}""", true, "model-decision")]
    [TestCase("MARKER-5d0e", true, "reply-refused")]
    [TestCase("MARKER-5d0e", false, "turn-failed")]
    public async Task AnAcceptance_HasAFixedReason(string reply, bool success, string reason)
    {
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(reply, Success: success,
            ErrorCode: success ? null : "PROVIDER_ERROR", ErrorMessage: success ? null : "The provider answered with an error."));

        await _rig.Instance.HandleAcceptanceRequestAsync(OrchestratorTestHarness.MakeRequest());

        Reason(OrchestratorEvents.DecisionMade).Should().Be(reason);
    }

    [Test]
    public async Task ADisposition_HasAFixedReason_InBothEvents()
    {
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            """{"routing":"disposition","disposition":"resolved","note":"MARKER-5d0e","reasoningSummary":"MARKER-5d0e"}"""));

        await _rig.Instance.HandleEscalationAsync(new EscalationRaised("esc-1", "escalated", "[]", "org/repo#42", "findings@v2"));

        Reason(OrchestratorEvents.DecisionMade).Should().Be("model-decision");
        Reason("ESCALATION.RESOLVED").Should().Be("model-decision");
        // The transcript of the turn is kept under the same id.
        _rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.DecisionMade).Tags.Should().Contain("escalation:esc-1");
        _rig.Runner.RecordedRequests.Single().CorrelationId.Should().Be("escalation:esc-1");
    }

    [TestCase("PROVIDER_ERROR", "I can't answer right now: the AI provider answered with an error. Try again.")]
    [TestCase("BUDGET_EXCEEDED", "I can't answer right now: the budget is used up. Try again later, or ask an admin about the spending limit.")]
    [TestCase("PROMPT.RESOLVE.NO_DEFAULT", "I can't answer right now: the Orchestrator's prompt is missing. Ask an admin to check the Orchestrator's prompt.")]
    [TestCase("MARKER-5d0e", "I can't answer right now: something went wrong. Try again.")]
    public async Task AFailedChatTurn_SaysWhatThePersonCanDo_AndNeverTheProvidersText(string code, string said)
    {
        var recorder = new Mock<Tamma.Api.Services.Orchestrator.IChatTranscriptRecorder>();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("", Success: false, ErrorCode: code, ErrorMessage: "HTTP 500 MARKER-5d0e"));
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("Hello."));
        var user = Guid.NewGuid();
        Task<AgentConversationMessage> Chat(string text) => _rig.Instance.HandleConversationAsync(
            user, new AgentConversationMessage(Guid.NewGuid(), user, "user->agent", text), recorder: recorder.Object);

        (await Chat("hello")).Text.Should().Be(said);

        recorder.Verify(r => r.RecordSentAsync(_rig.TenantId, user, It.Is<AgentConversationMessage>(m => m.Text == said), It.IsAny<CancellationToken>()), Times.Once);
        Reason(OrchestratorEvents.DecisionMade).Should().Be("turn-failed");
        // The next turn does not carry it either.
        await Chat("again");
        _rig.Runner.RecordedRequests.Last().Messages.Should().NotContain(m => m.Content != null && m.Content.Contains(Marker));
    }
}
