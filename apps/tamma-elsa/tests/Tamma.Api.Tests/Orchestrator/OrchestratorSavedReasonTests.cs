using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>The short reason of a decision is saved with the request it decided, and nowhere else.</summary>
[TestFixture]
public class OrchestratorSavedReasonTests
{
    private const string Why = "The plan covers every requirement 7f3a.";
    private const string Accept = """{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"The plan covers every requirement 7f3a."}""";

    private const string Resolve = """{"routing":"disposition","disposition":"resolved","note":"n","reasoningSummary":"The plan covers every requirement 7f3a."}""";
    private const string Assign = """{"routing":"assign-to-role","roleWire":"admin","basis":"repo-access","reasoningSummary":"The plan covers every requirement 7f3a."}""";

    private OrchestratorTestHarness.Rig _rig = null!;

    /// <summary>The event store holds what was emitted, as in production.</summary>
    private void Start(bool gateNotFound = false)
    {
        _rig = new OrchestratorTestHarness.Rig(gateNotFound: gateNotFound);
        _rig.EmittedEvents.Add(new DomainEvent
        {
            Type = "ESCALATION.TRIGGERED", Tags = """{"escalationId":"esc-1","issueId":"org/repo#42"}""", CreatedAt = DateTime.UtcNow,
        });
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), null, It.IsAny<int>()))
            .ReturnsAsync((Guid? _, string? type, int? _, int _) => _rig.EmittedEvents.Where(e => e.Type == type).ToList());
        _rig.TaskAssignment.Setup(t => t.AssignAsync(It.IsAny<Guid>(), It.IsAny<TaskRef>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid tenant, TaskRef task, string role, string basis, string? context, CancellationToken ct) => RealAssignment().AssignAsync(tenant, task, role, basis, context, ct));
    }

    private Tamma.Api.Services.Tasks.TaskAssignmentService RealAssignment()
    {
        _rig.AudienceResolver.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>()))
            .ReturnsAsync([new AudienceMember(Guid.NewGuid(), "admin")]);
        return new(_rig.AudienceResolver.Object, _rig.Events.Object);
    }

    private void Reply(string text) => _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(text));

    /// <summary>Delivers the message as production does, and waits until it is acknowledged.</summary>
    private async Task<InMemoryOrchestratorInbox.SavedDecision?> DeliverAsync(ChannelMessage message, Guid? messageId = null)
    {
        var id = messageId ?? Guid.NewGuid();
        await _rig.Inbox.EnqueueAsync(new OrchestratorInboxItem(id, _rig.TenantId, message, DateTimeOffset.UtcNow));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = _rig.Instance.RunAsync(stop.Token);
        while ((await _rig.Inbox.GetTenantsWithPendingItemsAsync()).Contains(_rig.TenantId)) await Task.Delay(10, stop.Token);
        await stop.CancelAsync();
        try { await loop; } catch (OperationCanceledException) { }
        return _rig.Inbox.Decided.GetValueOrDefault(id);
    }

    /// <summary>The engine's own event for the Orchestrator's answer to this request.</summary>
    private void EngineTook(AcceptanceRequest request, string decisionJson)
    {
        var read = WaitForDocumentDecisionActivity.ReadDecision(new Dictionary<string, object> { ["DecisionJson"] = decisionJson, ["Channel"] = "orchestrator" });
        var evt = WaitForDocumentDecisionActivity.BuildProvidedEvent(request.DecisionSessionId, _rig.TenantId.ToString(), request.IssueId,
            null, null, null, null, read, 5, request.RoundsUsed);
        _rig.EmittedEvents.Add(new DomainEvent { Type = evt.EventType, Data = JsonSerializer.Serialize(evt.Data), Tags = JsonSerializer.Serialize(evt.Tags) });
    }

    private Guid IdOf(AcceptanceRequest request) =>
        EngineChannelPublisher.AcceptanceRequestMessageId(_rig.TenantId, request.DecisionSessionId, request.RoundsUsed);

    private IEnumerable<string> Named(string type) => _rig.EmittedEvents.Where(e => e.Type == type).Select(e => e.Data);

    private static EscalationRaised Escalation => new("esc-1", "escalated", "[]", "org/repo#42", "findings@v2");

    [Test]
    public async Task AnAcceptance_SavesItsReason_AndItsEventsNameTheRequest()
    {
        Start();
        Reply(Accept);
        var id = Guid.NewGuid();

        (await DeliverAsync(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()), id)).Should().Be(new InMemoryOrchestratorInbox.SavedDecision("accept", Why, true));

        Named("ORCHESTRATOR.DECISION.MADE").Should().ContainSingle().Which.Should().Contain($"\"decisionId\":\"{id:D}\"");
        _rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags + e.Metadata).Contains("7f3a"));
    }

    [Test]
    public async Task TwoRoundsOfOneDocument_EachKeepTheirOwnReason()
    {
        Start();
        var first = OrchestratorTestHarness.MakeRequest(roundsUsed: 0);
        var second = first with { RoundsUsed = 1 };
        Reply("""{"routing":"decide-self","decision":{"kind":"request-revision","notes":"add a test"},"reasoningSummary":"A test is missing."}""");
        Reply("""{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"The test is there now."}""");

        (await DeliverAsync(new AcceptanceRequested(first), IdOf(first)))!.Reasoning.Should().Be("A test is missing.");
        (await DeliverAsync(new AcceptanceRequested(second), IdOf(second)))!.Reasoning.Should().Be("The test is there now.");

        _rig.Inbox.Decided[IdOf(first)].Reasoning.Should().Be("A test is missing.");
        Named("ORCHESTRATOR.DECISION.MADE").Should().HaveCount(2).And.Contain(d => d.Contains(IdOf(first).ToString("D")))
            .And.Contain(d => d.Contains(IdOf(second).ToString("D")));
    }

    [Test]
    public async Task ARevision_SendsMaskedInstructions_AndNeverTheReason()
    {
        Start();
        var secret = "ghp_" + new string('a', 36);
        string? feedback = "unset";
        _rig.Elsa.Setup(e => e.ResumeDocumentDecisionForRoundAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>()))
            .ReturnsAsync((Guid session, string? _, string json, string? said, string? _, string? _, string channel, string? _, int _) =>
            {
                feedback = said;
                _rig.ResumeCalls.Add((session, json, channel));
                return new MergeApprovalResumeResult(true, false, "wf-1");
            });
        Reply($$$"""{"routing":"decide-self","decision":{"kind":"request-revision","notes":"Remove {{{secret}}} from the plan"},"reasoningSummary":"It has {{{secret}}} 7f3a."}""");

        var saved = await DeliverAsync(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()));

        feedback.Should().BeNull();
        _rig.ResumeCalls.Should().ContainSingle().Which.DecisionJson.Should().Contain("Remove ").And.Contain("from the plan")
            .And.NotContain(secret).And.NotContain("7f3a");
        saved!.Reasoning.Should().Contain("7f3a").And.NotContain(secret);
    }

    [Test]
    public async Task AnAnswerThatCameTooLate_SavesNoReason()
    {
        Start(gateNotFound: true);
        Reply(Accept);

        (await DeliverAsync(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()))).Should()
            .Be(new InMemoryOrchestratorInbox.SavedDecision("accept", null, false), "someone else decided it");
        Named("ORCHESTRATOR.DECISION.MADE").Should().BeEmpty();
    }

    [Test]
    public async Task AFailureRightAfterTheAnswerWasDelivered_KeepsTheReason_AndTheRetryDecidesNothing()
    {
        Start();
        var request = OrchestratorTestHarness.MakeRequest();
        Reply(Accept);
        await _rig.Instance.HandleAcceptanceRequestAsync(request, IdOf(request)); // It stops here, before the request is acknowledged.
        EngineTook(request, """{"kind":"accept"}""");

        (await DeliverAsync(new AcceptanceRequested(request), IdOf(request))).Should().Be(new InMemoryOrchestratorInbox.SavedDecision("accept", Why, true));

        _rig.Runner.CallCount.Should().Be(1, "the retry asks no model");
        _rig.ResumeCalls.Should().ContainSingle();
    }

    [Test]
    public async Task ARetryThatFindsAnotherAnswer_SavesNoReason()
    {
        Start(gateNotFound: true);
        var request = OrchestratorTestHarness.MakeRequest();
        await _rig.Inbox.SaveDecisionAsync(_rig.TenantId, IdOf(request), "reject", "It is wrong.");
        EngineTook(request, """{"kind":"request-revision","notes":"n"}""");
        Reply(Accept);

        (await DeliverAsync(new AcceptanceRequested(request), IdOf(request)))!.Should().Be(new InMemoryOrchestratorInbox.SavedDecision("accept", null, false));
    }

    [Test]
    public async Task ARetryWhoseGateHasTheSameAnswer_KeepsTheReason()
    {
        // The engine took the first attempt's answer, but its event arrived only while the retry was deciding.
        Start(gateNotFound: true);
        var request = OrchestratorTestHarness.MakeRequest();
        await _rig.Inbox.SaveDecisionAsync(_rig.TenantId, IdOf(request), "accept", Why);
        _rig.Runner.Enqueue(_ => { EngineTook(request, """{"kind":"accept"}"""); return new ScriptedTurnRunner.ScriptedTurn(Accept); });

        (await DeliverAsync(new AcceptanceRequested(request), IdOf(request)))!.Should().Be(new InMemoryOrchestratorInbox.SavedDecision("accept", Why, true));
        Named("ORCHESTRATOR.DECISION.MADE").Should().BeEmpty("it was made before");
    }

    [TestCase(Resolve, "resolved", "ESCALATION.RESOLVED")]
    [TestCase(Assign, "assign-to-role", "TASK.ASSIGNED.SUCCESS")]
    public async Task AnEscalation_SavesItsReason_AndARetryDoesNothingTwice(string reply, string kind, string applied)
    {
        Start();
        var id = Guid.NewGuid();
        Reply(reply);
        await _rig.Instance.HandleEscalationAsync(Escalation, id); // It stops here, before the request is acknowledged.
        Named(applied).Should().ContainSingle().Which.Should().Contain(id.ToString("D"));

        (await DeliverAsync(Escalation, id)).Should().Be(new InMemoryOrchestratorInbox.SavedDecision(kind, Why, true));

        _rig.Runner.CallCount.Should().Be(1);
        Named(applied).Should().ContainSingle("a retry assigns and resolves nothing again");
        _rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags).Contains("7f3a"));
    }

    [Test]
    public async Task AnAcceptanceGivenToPeople_IsNotAssignedAgainByARetry()
    {
        Start();
        var request = OrchestratorTestHarness.MakeRequest();
        Reply(Assign);
        await _rig.Instance.HandleAcceptanceRequestAsync(request, IdOf(request));

        (await DeliverAsync(new AcceptanceRequested(request), IdOf(request))).Should()
            .Be(new InMemoryOrchestratorInbox.SavedDecision("assign-to-role", Why, true));
        Named("TASK.ASSIGNED.SUCCESS").Should().ContainSingle().Which.Should().Contain(IdOf(request).ToString("D"));
    }

    [Test]
    public async Task AnEscalationClosedByAPersonFirst_SavesNoReason()
    {
        Start();
        _rig.EmittedEvents.Add(new DomainEvent { Type = "ESCALATION.RESOLVED", Tags = """{"escalationId":"esc-1"}""", Data = """{"disposition":"resolved"}""" });
        Reply(Resolve);

        (await DeliverAsync(Escalation)).Should().Be(new InMemoryOrchestratorInbox.SavedDecision("resolved", null, false));
        Named("ORCHESTRATOR.DECISION.MADE").Should().BeEmpty();
    }

    [TestCase("PROVIDER_KEY_REFUSED", "the AI provider did not accept its key (PROVIDER_KEY_REFUSED)")]
    [TestCase("quokka-code", "its turn failed")]
    public async Task AFailedTurn_SavesFixedWords_NotTheProvidersText(string code, string said)
    {
        Start();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("", Success: false, ErrorCode: code, ErrorMessage: "HTTP 500 quokka-body"));

        var saved = await DeliverAsync(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()));

        saved!.Kind.Should().Be("escalate");
        saved.Reasoning.Should().Contain(said).And.NotContain("quokka");
        _rig.ResumeCalls.Should().ContainSingle().Which.DecisionJson.Should().Contain("escalate").And.NotContain("quokka");
        _rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags).Contains("quokka"));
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
