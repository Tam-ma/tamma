using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Security;
using Tamma.Core.Providers;

namespace Tamma.Activities.Tests.Orchestrator;

/// <summary>
/// Port of tamma-desktop #540, the Orchestrator hold: an Orchestrator turn never runs on a weak
/// model nobody named, nor on one the conversation does not fit. The turn fails with the reason,
/// before any provider call, and a failed turn escalates to a person.
/// </summary>
[TestFixture]
public class OrchestratorModelHoldTests
{
    private Mock<ISaaSProviderGate> _gate = null!;
    private Mock<IInlineToolLoopRunner> _runner = null!;
    private Mock<IProviderSettingsStore> _settings = null!;
    private readonly Guid _tenant = Guid.NewGuid();

    [SetUp]
    public void SetUp()
    {
        // Strict: a refused turn calls neither the gate nor the provider.
        _gate = new Mock<ISaaSProviderGate>(MockBehavior.Strict);
        _runner = new Mock<IInlineToolLoopRunner>(MockBehavior.Strict);
        _settings = new Mock<IProviderSettingsStore>();
    }

    private ToolLoopTurnRunner Sut(bool withSettings = true) => new(
        _gate.Object, Mock.Of<IBudgetGuard>(), Mock.Of<IProviderCredentialResolver>(), _runner.Object,
        Mock.Of<IProviderPricingService>(), NullLogger<ToolLoopTurnRunner>.Instance,
        withSettings ? _settings.Object : null);

    private OrchestratorTurnRequest Request(string provider, string model, int promptChars = 100) => new(
        _tenant, null,
        new OrchestratorAgentConfig { Provider = provider, Model = model },
        new List<ConversationMessage> { new() { Role = "user", Content = new string('x', promptChars) } },
        Mock.Of<IToolExecutorRegistry>(), Array.Empty<ResolvedTool>(), "corr-1");

    [Test]
    public async Task A_weak_default_model_is_refused_before_any_provider_call()
    {
        _runner.Setup(r => r.GetDefaultModel("ollama", _tenant)).Returns("qwen2.5:7b");

        var result = await Sut().RunTurnAsync(Request("ollama", ""));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ModelStanding.WeakerModelOnly);
        result.ErrorMessage.Should().Contain("qwen2.5:7b");
        _gate.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_conversation_larger_than_the_models_window_is_refused()
    {
        _runner.Setup(r => r.GetDefaultModel("ollama", _tenant)).Returns("llama3.3:70b");

        var result = await Sut().RunTurnAsync(Request("ollama", "", promptChars: 40_000));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ModelStanding.ContextTooSmall);
        result.ErrorMessage.Should().Contain("8192");
        _gate.VerifyNoOtherCalls();
    }

    [Test]
    public void A_model_the_tenant_set_for_the_Orchestrator_is_never_refused()
    {
        Sut().Refuse(Request("ollama", "qwen2.5:7b", promptChars: 40_000), "ollama", "qwen2.5:7b")
            .Should().BeNull("the person's choice stands");
    }

    [Test]
    public void A_model_the_tenant_set_for_the_provider_is_never_refused()
    {
        _settings.Setup(s => s.TryGetModel("ollama", _tenant)).Returns("qwen2.5:7b");

        Sut().Refuse(Request("ollama", ""), "ollama", "qwen2.5:7b").Should().BeNull();
    }

    [Test]
    public void The_shipped_default_is_not_a_tenant_choice()
    {
        // The shipped default (a hosted model) is not weak; the rule applies to it like any other.
        var refused = Sut(withSettings: false).Refuse(
            Request("anthropic", OrchestratorAgentDefaults.DefaultModel, promptChars: 1_000_000),
            "anthropic", OrchestratorAgentDefaults.DefaultModel);

        refused!.ErrorCode.Should().Be(ModelStanding.ContextTooSmall);
    }

    [Test]
    public async Task A_failed_call_is_logged_as_a_code_and_a_status_only()
    {
        _gate.Setup(g => g.InspectAsync(It.IsAny<ProviderGateContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProviderGateDecision.Allow(null));
        var budget = Mock.Of<IBudgetGuard>(b => b.IsWithinBudgetAsync(It.IsAny<Guid?>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()) == Task.FromResult(true));
        var keys = new Mock<IProviderCredentialResolver>();
        keys.Setup(k => k.ResolveAsync(_tenant, "anthropic", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderCredential("k", default, null, null));
        _runner.Setup(r => r.RunConversationAsync("anthropic", It.IsAny<LlmProviderConfig>(), "claude-sonnet-4", It.IsAny<List<ConversationMessage>>(),
                It.IsAny<int>(), It.IsAny<double>(), It.IsAny<IReadOnlyList<ResolvedTool>?>(), It.IsAny<ToolLoopConfig>(),
                It.IsAny<IToolExecutorRegistry?>(), "corr-1", It.IsAny<Tamma.Api.Services.Agents.AgentTrailContext?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InlineToolLoopResult { Response = new NormalizedLlmResponse { Success = false, HttpStatusCode = 529, ErrorMessage = "MARKER-77" } });
        var log = new Mock<Microsoft.Extensions.Logging.ILogger<ToolLoopTurnRunner>>();

        var result = await new ToolLoopTurnRunner(_gate.Object, budget, keys.Object, _runner.Object, Mock.Of<IProviderPricingService>(), log.Object, _settings.Object)
            .RunTurnAsync(Request("anthropic", "claude-sonnet-4"));

        result.ErrorCode.Should().Be("PROVIDER_ERROR");
        var line = log.Invocations.Single(i => i.Method.Name == "Log").Arguments[2].ToString();
        line.Should().Contain("PROVIDER_ERROR").And.Contain("529").And.Contain("corr-1").And.NotContain("MARKER-77");
    }

    [Test]
    public void A_hosted_model_with_room_runs()
        => Sut().Refuse(Request("anthropic", ""), "anthropic", "claude-sonnet-4").Should().BeNull();
}
