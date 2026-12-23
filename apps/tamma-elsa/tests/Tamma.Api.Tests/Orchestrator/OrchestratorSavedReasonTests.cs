using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>The short reason of a decision is saved with the request it decided, and nowhere else.</summary>
[TestFixture]
public class OrchestratorSavedReasonTests
{
    private const string Why = "The plan covers every requirement 7f3a.";
    private const string Accept = """{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"The plan covers every requirement 7f3a."}""";

    private OrchestratorTestHarness.Rig _rig = null!;

    private void Start(bool gateNotFound = false)
    {
        _rig = new OrchestratorTestHarness.Rig(gateNotFound: gateNotFound);
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.TRIGGERED", null, It.IsAny<int>()))
            .ReturnsAsync([new DomainEvent { Type = "ESCALATION.TRIGGERED", Tags = """{"escalationId":"esc-1"}""", CreatedAt = DateTime.UtcNow }]);
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.RESOLVED", null, It.IsAny<int>())).ReturnsAsync([]);
    }

    /// <summary>Delivers the message as production does, and waits until it is acknowledged.</summary>
    private async Task<(string Reference, string? Reasoning)?> DeliverAsync(ChannelMessage message)
    {
        var id = Guid.NewGuid();
        await _rig.Inbox.EnqueueAsync(new OrchestratorInboxItem(id, _rig.TenantId, message, DateTimeOffset.UtcNow));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = _rig.Instance.RunAsync(stop.Token);
        while ((await _rig.Inbox.GetTenantsWithPendingItemsAsync()).Contains(_rig.TenantId)) await Task.Delay(10, stop.Token);
        await stop.CancelAsync();
        try { await loop; } catch (OperationCanceledException) { }
        return _rig.Inbox.Decided.TryGetValue(id, out var decided) ? decided : null;
    }

    private static EscalationRaised Escalation => new("esc-1", "escalated", "[]", "org/repo#42", "findings@v2");

    [Test]
    public async Task AnAcceptance_SavesItsReason_UnderTheSessionsId()
    {
        Start();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(Accept));
        var request = OrchestratorTestHarness.MakeRequest();

        var saved = await DeliverAsync(new AcceptanceRequested(request));

        saved.Should().Be((request.DecisionSessionId.ToString("D"), Why));
        _rig.EmittedEvents.Should().NotBeEmpty().And.NotContain(e => (e.Data + e.Tags + e.Metadata).Contains("7f3a"));
    }

    [Test]
    public async Task AnAnswerThatCameTooLate_SavesNoReason()
    {
        Start(gateNotFound: true);
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(Accept));

        (await DeliverAsync(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()))).Should().BeNull("someone else decided it");
    }

    [Test]
    public async Task AnEscalation_SavesItsReason_UnderTheEscalationsId()
    {
        Start();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            """{"routing":"disposition","disposition":"resolved","note":"n","reasoningSummary":"The plan covers every requirement 7f3a."}"""));

        (await DeliverAsync(Escalation)).Should().Be(("escalation:esc-1", Why));
        _rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags).Contains("7f3a"));
    }

    [Test]
    public async Task AnEscalationClosedByAPersonFirst_SavesNoReason()
    {
        Start();
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.RESOLVED", null, It.IsAny<int>()))
            .ReturnsAsync([new DomainEvent { Type = "ESCALATION.RESOLVED", Tags = """{"escalationId":"esc-1"}""" }]);
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            """{"routing":"disposition","disposition":"resolved","note":"n","reasoningSummary":"The plan covers every requirement 7f3a."}"""));

        (await DeliverAsync(Escalation)).Should().BeNull();
    }

    [Test]
    public async Task ATaskGivenToAPerson_NamesTheDecision()
    {
        Start();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            """{"routing":"assign-to-role","roleWire":"admin","basis":"repo-access","reasoningSummary":"The plan covers every requirement 7f3a."}"""));

        (await DeliverAsync(Escalation))!.Value.Reference.Should().Be("escalation:esc-1");
        _rig.TaskAssignment.Verify(t => t.AssignAsync(_rig.TenantId, It.Is<TaskRef>(r => r.DecisionReference == "escalation:esc-1"),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Test]
    public void TheReason_IsMaskedBeforeItIsCut_AndBounded()
    {
        var secret = "ghp_" + new string('a', 36);
        DecisionReason.ToSave(new string('x', DecisionReason.MaxLength - 10) + " " + secret).Should().NotContain("ghp_a");
        DecisionReason.ToSave($"Uses {secret} to push.").Should().NotContain(secret).And.StartWith("Uses ");
        DecisionReason.ToSave(new string('y', 5000)).Should().HaveLength(DecisionReason.MaxLength).And.EndWith("…");
        DecisionReason.ToSave(string.Concat(Enumerable.Repeat("a😀", 2000)))!.Should().Match(s => s.IsNormalized(), "no half character");
        DecisionReason.ToSave("a\0b").Should().Be("ab");
        DecisionReason.ToSave("  ").Should().BeNull();
    }
}
