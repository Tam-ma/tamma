using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Tests.Providers;

[TestFixture]
public class ProviderSelectionServiceTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private Mock<IProviderChainResolver> _chains = null!;
    private Mock<ICircuitBreakerService> _breaker = null!;
    private Mock<ITenantProviderAvailability> _availability = null!;
    private Mock<IAgentResolverService> _agents = null!;
    private Dictionary<string, CircuitBreakerState> _states = null!;

    [SetUp]
    public void SetUp()
    {
        _chains = new Mock<IProviderChainResolver>();
        _chains.Setup(c => c.ResolveAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChainResolveResult([], [], "EMPTY_PROVIDER_CHAIN", "none", null, true));
        _states = new(StringComparer.OrdinalIgnoreCase);
        _breaker = new Mock<ICircuitBreakerService>();
        _breaker.Setup(b => b.GetStateAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string p, Guid? _, CancellationToken _) => new CircuitBreakerStatus(
                p, _states.TryGetValue(p, out var s) ? s : CircuitBreakerState.Closed, 0, null, null, null, false));
        _availability = new Mock<ITenantProviderAvailability>();
        _availability.Setup(a => a.ListUsableAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(["z-ai", "openai", "anthropic"]);
        _agents = new Mock<IAgentResolverService>();
        Persona("anthropic", "platform-default");
    }

    private void Persona(string provider, string source)
        => _agents.Setup(a => a.ResolveForRoleAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedAgentConfig { Role = "developer", Handle = "tamma-developer", Provider = provider, Model = "m", Source = source });

    private ProviderSelectionService Sut(Dictionary<string, string?>? config = null)
        => new(_chains.Object, _breaker.Object, _availability.Object, _agents.Object,
            new ConfigurationBuilder().AddInMemoryCollection(config ?? new()).Build(),
            NullLogger<ProviderSelectionService>.Instance);

    [Test]
    public async Task A_tenant_chain_wins_in_its_own_order()
    {
        _chains.Setup(c => c.ResolveAsync(Tenant, "developer", "implement-feature", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChainResolveResult(
                [new ChainEntry(new ProviderHandle("anthropic", "claude-x", 0), ChainReason.Healthy)],
                [new ChainEntry(new ProviderHandle("openai", null, 1), ChainReason.CircuitOpen, Healthy: false, CircuitOpen: true)],
                null, null, "anthropic", false));

        var s = await Sut().SelectAsync(Tenant, "developer", "implement-feature");

        s.Source.Should().Be(ProviderSelectionSource.TenantChain);
        s.Providers.Should().Equal("anthropic", "openai");
        s.Entries[0].Model.Should().Be("claude-x");
        s.Entries[1].Health.Should().Be("circuit-open");
    }

    [Test]
    public async Task Without_a_tenant_choice_candidates_are_ranked_by_fit_and_cost()
    {
        var s = await Sut().SelectAsync(Tenant, "tech_writer", "summarize-changes");

        s.Source.Should().Be(ProviderSelectionSource.Ranked);
        s.RequiredTier.Should().Be("fast");
        // Only the tenant's usable providers; the platform defaults are not mixed in.
        s.Providers.Should().Equal("z-ai", "openai", "anthropic");
    }

    [Test]
    public async Task Aliases_resolve_to_catalog_keys_and_are_priced()
    {
        _availability.Setup(a => a.ListUsableAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(["openai", "zai", "local"]);

        var s = await Sut().SelectAsync(Tenant, "tech_writer", "summarize-changes");

        s.Providers.Should().Equal("local-llm", "z-ai", "openai");
    }

    [Test]
    public async Task Platform_defaults_only_when_nothing_else_is_known()
    {
        _availability.Setup(a => a.ListUsableAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await Sut().SelectAsync(Tenant, "developer", "implement-feature")).Providers
            .Should().BeEquivalentTo(ProviderSelectionService.PlatformDefaults);
        (await Sut(new() { ["Llm:DefaultProviderChain:0"] = "scripted" }).SelectAsync(Tenant, "developer", "plan-implementation"))
            .Providers.Should().Equal("scripted");
    }

    [Test]
    public async Task A_legacy_role_alias_reads_the_canonical_roles_chain()
    {
        await Sut().SelectAsync(Tenant, "Implementer", "implement-feature");

        _chains.Verify(c => c.ResolveAsync(Tenant, "developer", "implement-feature", It.IsAny<CancellationToken>()));
    }

    [Test]
    public async Task A_tripped_bare_provider_breaker_moves_a_model_pinned_chain_entry_last()
    {
        _chains.Setup(c => c.ResolveAsync(Tenant, "developer", "implement-feature", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChainResolveResult(
                [new ChainEntry(new ProviderHandle("anthropic", "claude-x", 0), ChainReason.Healthy),
                 new ChainEntry(new ProviderHandle("openai", "gpt-x", 1), ChainReason.Healthy)],
                [], null, null, "anthropic", false));
        _states["anthropic"] = CircuitBreakerState.Open;

        var s = await Sut().SelectAsync(Tenant, "developer", "implement-feature");

        s.Providers.Should().Equal("openai", "anthropic");
        s.Entries[1].Health.Should().Be("circuit-open");
    }

    [Test]
    public async Task A_legacy_tenant_override_source_is_not_a_persona()
    {
        Persona("claude-code", "tenant-override");

        var s = await Sut().SelectAsync(Tenant, "developer", "implement-feature");

        s.Source.Should().Be(ProviderSelectionSource.Ranked);
        s.Providers.Should().NotContain("claude-code");
    }

    [Test]
    public async Task The_tenants_agent_provider_goes_first()
    {
        Persona("anthropic", "tenant-public");

        var s = await Sut(new() { ["Llm:DefaultProviderChain:0"] = "google" })
            .SelectAsync(Tenant, "developer", "implement-feature");

        s.Source.Should().Be(ProviderSelectionSource.TenantPersona);
        s.Providers[0].Should().Be("anthropic");
        s.Providers.Should().Contain("google").And.OnlyHaveUniqueItems();
    }

    [Test]
    public async Task The_tenants_agent_provider_never_goes_first_with_an_open_circuit()
    {
        Persona("anthropic", "tenant-private");
        _states["anthropic"] = CircuitBreakerState.Open;

        var s = await Sut().SelectAsync(Tenant, "developer", "implement-feature");

        s.Providers[^1].Should().Be("anthropic");
    }

    [Test]
    public async Task An_unknown_role_still_gets_a_ranked_chain()
    {
        _agents.Setup(a => a.ResolveForRoleAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("unknown role"));

        var s = await Sut().SelectAsync(Tenant, "nobody", "");

        s.Action.Should().Be("default");
        s.Providers.Should().NotBeEmpty();
    }
}

[TestFixture]
public class ProviderChainEndpointTests
{
    [Test]
    public async Task No_tenant_is_a_400_without_selecting()
    {
        var selection = new Mock<IProviderSelectionService>(MockBehavior.Strict);
        var result = await Tamma.Api.Endpoints.EngineEndpoints.ProviderChain(
            "developer", "implement-feature", new Tamma.Api.Tests.Documents.DocumentTestData.FakeTenantContext(null),
            selection.Object, CancellationToken.None);

        (result as Microsoft.AspNetCore.Http.IStatusCodeHttpResult)!.StatusCode.Should().Be(400);
    }

    [Test]
    public async Task Returns_the_selection_for_the_tenant()
    {
        var tenant = Guid.NewGuid();
        var selection = new Mock<IProviderSelectionService>();
        selection.Setup(s => s.SelectAsync(tenant, "developer", "implement-feature", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderSelection("developer", "implement-feature", "ranked", "balanced", ["openai"], []));

        var result = await Tamma.Api.Endpoints.EngineEndpoints.ProviderChain(
            "developer", "implement-feature", new Tamma.Api.Tests.Documents.DocumentTestData.FakeTenantContext(tenant),
            selection.Object, CancellationToken.None);

        (result as Microsoft.AspNetCore.Http.IStatusCodeHttpResult)!.StatusCode.Should().Be(200);
    }
}
