using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Core.Actions;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// The runner agent's tool approvals over the channel: the tenant's dial answers by rule, above
/// the dial a grant for the run or a remembered answer answers, and otherwise the call is
/// refused and one pending ask goes to a person. Anything that fails refuses (fail closed).
/// </summary>
[TestFixture]
public class RunnerToolApprovalTests
{
    private static readonly Guid Tenant = RunnerChannelSessionTests.Tenant;
    private static readonly RunnerChannelSession Session = new(Tenant, "sess-1", "acme/app", 42, DateTime.UtcNow.AddHours(1));
    private static readonly ActionKey Shell = new(ActionNamespace.Tool, ToolAction.ShellExecute.ToWire());

    private FakeGate _gate = null!;
    private FakeTenant _tenant = null!;
    private Mock<IActionAuthorizationLedger> _ledger = null!;
    private Mock<IApprovalMemoryStore> _memory = null!;
    private RunnerChannelSessionTests.RecordedEvents _recorded = null!;
    private List<DomainEvent> _gateEvents = null!;
    private RunnerToolApprovalHandler _handler = null!;

    [SetUp]
    public void SetUp()
    {
        _gate = new FakeGate();
        _tenant = new FakeTenant();
        _ledger = new Mock<IActionAuthorizationLedger>();
        _memory = new Mock<IApprovalMemoryStore>();
        _gateEvents = new List<DomainEvent>();
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent e) => { lock (_gateEvents) _gateEvents.Add(e); return e; });
        var services = new ServiceCollection()
            .AddScoped<ITenantContext>(_ => _tenant)
            .AddScoped<IToolLoopAutonomyGate>(_ => _gate)
            .AddScoped<IGovernancePrincipalResolver>(sp => new GovernancePrincipalResolver(sp.GetRequiredService<ITenantContext>()))
            .AddScoped(sp => new ToolLoopAuthorizationBroker(_ledger.Object, sp.GetRequiredService<IGovernancePrincipalResolver>(), null, _memory.Object))
            .AddScoped(_ => new ActionGateEventsService(events.Object))
            .BuildServiceProvider();
        _handler = new RunnerToolApprovalHandler(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunnerToolApprovalHandler>.Instance);
    }

    private static RunnerMessage Ask(string tool = "Bash", string command = "npm test", string id = "m1")
        => new(id, RunnerToolApprovalHandler.MessageType, null, new JsonObject
        {
            ["tool"] = tool,
            ["input"] = new JsonObject { ["command"] = command, ["note"] = "token=sk-secret" },
            ["turn"] = 3,
        });

    private async Task<(JsonObject Data, string Record)> DecideAsync(RunnerMessage? ask = null)
    {
        var handled = await _handler.HandleAsync(Session, ask ?? Ask(), CancellationToken.None);
        handled.Reply.Type.Should().Be("decision");
        handled.Reply.ReplyTo.Should().Be((ask ?? Ask()).Id);
        return (handled.Reply.Data, System.Text.Json.JsonSerializer.Serialize(handled.Record));
    }

    [Test]
    public async Task AtOrBelowTheDial_TheRuleAllowsAtOnce_ForTheSessionsTenant()
    {
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed, Shell, 10, 70, "automated");

        var (data, record) = await DecideAsync();

        data["decision"]!.GetValue<string>().Should().Be("allow");
        data["decidedBy"]!.GetValue<string>().Should().Be("rules");
        _tenant.TenantId.Should().Be(Tenant, "the decision reads the tenant's own policy");
        _gate.Seen.Should().Equal(("Bash", "{\"command\":\"npm test\",\"note\":\"token=sk-secret\"}"));
        record.Should().Contain("\"decidedBy\":\"rules\"").And.Contain("decisionMs").And.NotContain("sk-secret", "the input is never recorded");
        _ledger.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AboveTheDial_AGrantForThisRun_Allows()
    {
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, Shell, 90, 70, AutonomyGateEvaluator.ReasonBelowMinAutonomy);
        var grant = new ActionAuthorization { Id = Guid.NewGuid(), TenantId = Tenant };
        _ledger.Setup(l => l.TryConsumeAsync(Tenant, null, "sess-1", Shell.ToWire(), It.IsAny<CancellationToken>())).ReturnsAsync(grant);

        var (data, _) = await DecideAsync();

        data["decision"]!.GetValue<string>().Should().Be("allow");
        data["decidedBy"]!.GetValue<string>().Should().Be("grant");
        data["authorizationId"]!.GetValue<Guid>().Should().Be(grant.Id);
        _gateEvents.Should().Contain(e => e.Type.Contains("AUTHORIZED"));
    }

    [TestCase("allow", "allow")]
    [TestCase("deny", "deny")]
    public async Task AboveTheDial_ARememberedAnswer_Answers(string remembered, string expected)
    {
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, Shell, 90, 70, AutonomyGateEvaluator.ReasonBelowMinAutonomy);
        _memory.Setup(m => m.RecallAsync(Tenant, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApprovalMemoryEntry { Id = Guid.NewGuid(), TenantId = Tenant, ShapeKey = "k", ShapeDisplay = "npm test", Decision = remembered });

        var (data, _) = await DecideAsync();

        data["decision"]!.GetValue<string>().Should().Be(expected);
        data["decidedBy"]!.GetValue<string>().Should().Be("memory");
    }

    [Test]
    public async Task AboveTheDial_WithNoAnswer_IsRefused_AndOneAskGoesToAPersonForTheRun()
    {
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, Shell, 90, 70, AutonomyGateEvaluator.ReasonBelowMinAutonomy);
        var pending = new ActionAuthorization { Id = Guid.NewGuid(), TenantId = Tenant };
        _ledger.Setup(l => l.RequestAsync(Tenant, null, "sess-1", It.IsAny<string>(), Shell.ToWire(), It.IsAny<string?>(),
                It.IsAny<int?>(), It.IsAny<TimeSpan?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pending);

        var (first, _) = await DecideAsync(Ask(id: "m1"));
        var (second, _) = await DecideAsync(Ask(id: "m2"));

        foreach (var data in new[] { first, second })
        {
            data["decision"]!.GetValue<string>().Should().Be("deny");
            data["decidedBy"]!.GetValue<string>().Should().Be("asked");
            data["authorizationId"]!.GetValue<Guid>().Should().Be(pending.Id);
            data["reason"]!.GetValue<string>().Should().Contain("A person has been asked");
        }
        _gateEvents.Count(e => e.Type.Contains("APPROVAL") && e.Type.Contains("REQUESTED")).Should().Be(1, "one ask per run, however many calls join it");
    }

    [Test]
    public async Task AnUnknownTool_IsRefused_WithoutLookingForAGrant()
    {
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, null, null, 70, CatalogDefaultToolLoopAutonomyGate.ReasonUnknownTool);

        var (data, _) = await DecideAsync(Ask(tool: "Teleport"));

        data["decision"]!.GetValue<string>().Should().Be("deny");
        data["reason"]!.GetValue<string>().Should().Contain("not a known tool");
        _ledger.Verify(l => l.TryConsumeAsync(It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task AFailure_Refuses_AndIsNotKept()
    {
        _gate.Throw = true;

        var (data, record) = await DecideAsync();

        data["decision"]!.GetValue<string>().Should().Be("deny");
        data["decidedBy"]!.GetValue<string>().Should().Be("failed");
        record.Should().Contain("\"decision\":\"deny\"");
        (await _handler.HandleAsync(Session, Ask(), CancellationToken.None)).Failed
            .Should().BeTrue("a resend of the ask is decided again, not answered from the failure");

        _gate.Throw = false;
        _gate.Next = new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed, Shell, 10, 70, "automated");
        (await _handler.HandleAsync(Session, Ask(), CancellationToken.None)).Failed.Should().BeFalse();
    }

    [Test]
    public async Task AnAskWithNoTool_IsABadRequest()
    {
        var handled = await _handler.HandleAsync(Session, new RunnerMessage("m1", RunnerToolApprovalHandler.MessageType, null, new JsonObject()), CancellationToken.None);
        handled.Reply.Type.Should().Be("error");
        handled.Reply.Data["code"]!.GetValue<string>().Should().Be("bad_request");
    }

    private sealed class FakeGate : IToolLoopAutonomyGate
    {
        public ToolLoopGateDecision? Next { get; set; }
        public bool Throw { get; set; }
        public List<(string, string?)> Seen { get; } = new();

        public ToolLoopGateDecision Evaluate(string toolName, string? argumentsJson)
        {
            if (Throw) throw new InvalidOperationException("policy read failed");
            Seen.Add((toolName, argumentsJson));
            return Next!;
        }
    }

    private sealed class FakeTenant : ITenantContext
    {
        public Guid? TenantId { get; private set; }
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }
}
