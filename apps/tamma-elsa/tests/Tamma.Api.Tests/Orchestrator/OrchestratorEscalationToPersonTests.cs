using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Tasks;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>What the Orchestrator cannot decide reaches a person, with the server's own assignment service and audience rules.</summary>
[TestFixture]
public class OrchestratorEscalationToPersonTests
{
    private readonly Guid _owner = Guid.NewGuid();
    private OrchestratorTestHarness.Rig _rig = null!;

    [SetUp]
    public void SetUp()
    {
        _rig = new OrchestratorTestHarness.Rig();
        UsePeople((_owner, "owner"), (Guid.NewGuid(), "member"));
    }

    private void UsePeople(params (Guid Id, string Role)[] people)
    {
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListAllByTenantAsync(_rig.TenantId))
            .ReturnsAsync([.. people.Select(p => new TenantMembership { TenantId = _rig.TenantId, UserId = p.Id, Role = p.Role })]);
        var server = new TaskAssignmentService(
            new TaskAudienceResolver(
                Mock.Of<IRepoAccessRepository>(r => r.ListByNameAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())
                    == Task.FromResult<IReadOnlyList<RegisteredRepo>>(new List<RegisteredRepo>())),
                members.Object, Mock.Of<IUserRepoScopeCache>()), _rig.Events.Object);
        _rig.TaskAssignment.Setup(t => t.AssignAsync(It.IsAny<Guid>(), It.IsAny<TaskRef>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid tenant, TaskRef task, string role, string basis, string? context, CancellationToken ct) =>
                server.AssignAsync(tenant, task, role, basis, context, ct));
    }

    private static EscalationRaised Escalation() => new("esc-1", "escalated", "[]", "org/repo#42", "findings@v2");

    private void Reply(string text) => _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(text));

    [Test]
    public async Task AMalformedReply_EndsAsAnAssignmentTheServerAccepts_AndBothItemsAreAcknowledged()
    {
        using var stop = new CancellationTokenSource();
        var loop = _rig.Instance.RunAsync(stop.Token);

        Reply("I accept.");
        await Deliver(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()));
        _rig.ResumeCalls.Should().ContainSingle().Which.DecisionJson.Should().Contain("escalate");

        // The engine answers that decision with an escalation.
        Reply("Not JSON either.");
        await Deliver(Escalation());
        await stop.CancelAsync();
        try { await loop; } catch (OperationCanceledException) { }

        _rig.Runner.CallCount.Should().Be(2);
        var assigned = _rig.EmittedEvents.Should().ContainSingle(e => e.Type == TaskEvents.Assigned).Subject;
        assigned.Data.Should().Contain("\"roleWire\":\"admin\"").And.Contain(_owner.ToString());
    }

    private async Task Deliver(ChannelMessage message)
    {
        await _rig.Inbox.EnqueueAsync(new(Guid.NewGuid(), _rig.TenantId, message, DateTimeOffset.UtcNow));
        for (var i = 0; i < 100 && _rig.Inbox.PendingCount(_rig.TenantId) > 0; i++) await Task.Delay(20);
        _rig.Inbox.PendingCount(_rig.TenantId).Should().Be(0);
    }

    [TestCase("""{"routing":"assign-to-role","roleWire":"tech_lead","basis":"repo-access","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"assign-to-role","basis":"repo-access","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"disposition","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"disposition","disposition":"done","reasoningSummary":"x"}""")]
    public async Task AnEscalationReplyThatNamesNothingTheServerKnows_GoesToTheAdmins(string reply)
    {
        Reply(reply);

        var result = await _rig.Instance.HandleEscalationAsync(Escalation());

        result.Routing.Should().Be("assign-to-role");
        result.AssignedRole.Should().Be("admin");
        _rig.EmittedEvents.Should().ContainSingle(e => e.Type == TaskEvents.Assigned);
        _rig.EmittedEvents.Should().NotContain(e => e.Type == "ESCALATION.RESOLVED");
        _rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Which.Data.Should().Contain("refusedReply");
    }

    [Test]
    public async Task ADispositionFromAFailedTurn_ClosesNothing_AndGoesToTheAdmins()
    {
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            """{"routing":"disposition","disposition":"resolved","reasoningSummary":"MARKER-91c2"}""",
            Success: false, ErrorCode: "PROVIDER_KEY_REFUSED", ErrorMessage: "MARKER-91c2"));

        var result = await _rig.Instance.HandleEscalationAsync(Escalation());

        result.Routing.Should().Be("assign-to-role");
        result.AssignedRole.Should().Be("admin");
        _rig.EmittedEvents.Should().NotContain(e => e.Type == "ESCALATION.RESOLVED");
        var decision = _rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Subject;
        decision.Data.Should().Contain("\"reason\":\"turn-failed\"").And.NotContain("MARKER-91c2");
    }

    [Test]
    public async Task ARoleTheModelMayChoose_IsKept()
    {
        Reply("""{"routing":"assign-to-role","roleWire":"member","basis":"repo-access","reasoningSummary":"x"}""");

        (await _rig.Instance.HandleEscalationAsync(Escalation())).AssignedRole.Should().Be("member");
    }

    [Test]
    public async Task AnEscalationNobodyCanTake_IsNotHandled()
    {
        UsePeople((Guid.NewGuid(), "member"));
        Reply("not JSON");

        await FluentActions.Awaiting(() => _rig.Instance.HandleEscalationAsync(Escalation())).Should().ThrowAsync<TammaError>();

        _rig.EmittedEvents.Should().NotContain(e => e.Type == OrchestratorEvents.DecisionMade);
    }

    [TestCase(DocumentTypeKey.ThreatModel)]
    [TestCase(DocumentTypeKey.Design)]
    public async Task ADocumentOnlyAPersonMayAccept_GetsAPerson(DocumentTypeKey type)
    {
        var request = OrchestratorTestHarness.MakeRequest(docType: type, autonomyLevel: 10);
        request = request with { Rules = Tamma.Core.Documents.Policy.AcceptanceFloors.ApplyShippedAcceptorFloor(request.Rules, type, 10) };

        var result = await _rig.Instance.HandleAcceptanceRequestAsync(request);

        result.AssignedRole.Should().Be("admin");
        result.Decision.Should().BeNull();
        _rig.EmittedEvents.Should().ContainSingle(e => e.Type == TaskEvents.Assigned);
    }
}
