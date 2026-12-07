using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Data;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// Port of Tamma Desktop #595: an agent's tool calls are decided under the dial the tenant set,
/// not a fixed one. The runner agent's <c>Bash</c> call is <c>tool:shell_execute</c>, level 80.
/// With the tenant's dial at 85 it runs by rule and never asks; at 75 it goes to a person.
/// Before the fix every ask was decided at the shipped 70, so the dial-85 call asked.
/// </summary>
[TestFixture]
public class RunnerToolApprovalDialTests
{
    private static readonly Guid Tenant = RunnerChannelSessionTests.Tenant;
    private static readonly RunnerChannelSession Session = new(Tenant, "sess-1", "acme/app", 42, DateTime.UtcNow.AddHours(1));

    private static RunnerToolApprovalHandler Handler(FakeRules rules)
    {
        var services = new ServiceCollection()
            .AddScoped<ITenantContext, FakeTenant>()
            .AddScoped<IAcceptanceRulesResolver>(_ => rules)
            .AddScoped<IToolLoopDialSource, TenantToolLoopDialSource>()
            .AddScoped<IToolLoopAutonomyGate>(_ => new CatalogDefaultToolLoopAutonomyGate())
            .AddLogging()
            .BuildServiceProvider();
        return new RunnerToolApprovalHandler(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunnerToolApprovalHandler>.Instance);
    }

    private static async Task<JsonObject> AskAsync(RunnerToolApprovalHandler handler)
    {
        var handled = await handler.HandleAsync(Session, new RunnerMessage("m1", RunnerToolApprovalHandler.MessageType, null, new JsonObject
        {
            ["tool"] = "Bash",
            ["input"] = new JsonObject { ["command"] = "npm test" },
        }), CancellationToken.None);
        return handled.Reply.Data;
    }

    [Test]
    public async Task AShellCall_UnderTheTenantsDial_RunsByRule_AndNeverAsks()
    {
        var rules = new FakeRules { Dial = 85 };

        var data = await AskAsync(Handler(rules));

        data["decision"]!.GetValue<string>().Should().Be("allow", "shell_execute is level 80 and the tenant's dial is 85");
        data["decidedBy"]!.GetValue<string>().Should().Be("rules");
        rules.ReadFor.Should().Equal(Tenant);
    }

    [Test]
    public async Task AShellCall_AboveTheTenantsDial_IsNotAllowedByRule()
    {
        var data = await AskAsync(Handler(new FakeRules { Dial = 75 }));

        data["decision"]!.GetValue<string>().Should().Be("deny");
        data["decidedBy"]!.GetValue<string>().Should().NotBe("rules");
    }

    [Test]
    public async Task WhenTheDialCannotBeRead_TheAskFailsClosed_AndIsDecidedAgainOnResend()
    {
        var handler = Handler(new FakeRules { Throw = true });

        var handled = await handler.HandleAsync(Session, new RunnerMessage("m1", RunnerToolApprovalHandler.MessageType, null, new JsonObject
        {
            ["tool"] = "Read",
            ["input"] = new JsonObject { ["file_path"] = "README.md" },
        }), CancellationToken.None);

        handled.Reply.Data["decision"]!.GetValue<string>().Should().Be("deny", "a read under an unknown dial is not allowed on a guess");
        handled.Reply.Data["decidedBy"]!.GetValue<string>().Should().Be("failed");
        handled.Failed.Should().BeTrue();
    }

    [TestCase("AskUserQuestion")]
    [TestCase("askuserquestion")]
    public async Task TheAgentsQuestion_IsNeverAToolApproval_EvenAtTheTopDial(string tool)
    {
        // The question goes to the person as agent.question; as a tool approval an
        // allow would let the agent answer itself, so it is refused at any dial.
        var handled = await Handler(new FakeRules { Dial = 100 }).HandleAsync(Session, new RunnerMessage("m1", RunnerToolApprovalHandler.MessageType, null, new JsonObject
        {
            ["tool"] = tool,
            ["input"] = new JsonObject(),
        }), CancellationToken.None);

        handled.Reply.Data["decision"]!.GetValue<string>().Should().Be("deny");
        handled.Reply.Data["decidedBy"]!.GetValue<string>().Should().Be("refused");
    }

    internal sealed class FakeRules : IAcceptanceRulesResolver
    {
        public int Dial { get; init; } = AcceptanceDefaults.DefaultAutonomyLevel;
        public bool Throw { get; init; }
        public List<Guid> ReadFor { get; } = new();

        public Task<ResolvedAcceptanceRules> ResolveBaseForTenantAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (Throw) throw new InvalidOperationException("rules read failed");
            ReadFor.Add(tenantId);
            return Task.FromResult(new ResolvedAcceptanceRules(
                AcceptanceDefaults.Rules with { AutonomyLevel = Dial }, AcceptanceRulesSource.PrincipalDefault, 1, "base", DateTimeOffset.UtcNow));
        }

        public Task<ResolvedAcceptanceRules> ResolveAsync(Guid? userId, DocumentTypeKey documentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedAcceptanceRules> ResolveForTenantAsync(Guid tenantId, DocumentTypeKey documentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedAcceptanceRules> ResolveBaseAsync(Guid? userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeTenant : ITenantContext
    {
        public Guid? TenantId { get; private set; }
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }
}
