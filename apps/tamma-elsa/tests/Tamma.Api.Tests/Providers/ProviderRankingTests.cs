using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Tests.Providers;

[TestFixture]
public class ProviderRankingTests
{
    private static readonly Dictionary<string, CircuitBreakerState> AllHealthy = new();

    [TestCase("architect", "plan-implementation", ProviderFitTier.Frontier)]
    [TestCase("senior_developer", "code-review-security", ProviderFitTier.Frontier)]
    [TestCase("tester", "debug-rootcause", ProviderFitTier.Frontier)]
    [TestCase("tech_writer", "summarize-changes", ProviderFitTier.Fast)]
    [TestCase("product_owner", "triage-intake", ProviderFitTier.Fast)]
    [TestCase("developer", "implement-feature", ProviderFitTier.Balanced)]
    [TestCase("architect", "write-tests", ProviderFitTier.Frontier)]
    [TestCase("developer", "", ProviderFitTier.Balanced)]
    public void Required_tier_follows_the_action(string role, string action, ProviderFitTier expected)
        => ProviderRanking.RequiredTier(role, action).Should().Be(expected);

    [Test]
    public void A_hard_step_goes_to_the_cheapest_provider_that_can_do_it()
    {
        var ranked = ProviderRanking.Rank(["local", "anthropic", "openrouter", "openai"], ProviderFitTier.Frontier, AllHealthy);

        ranked.Select(r => r.Provider).Should().Equal("openai", "anthropic", "openrouter", "local-llm");
        ranked[0].Fits.Should().BeTrue();
        ranked[2].Fits.Should().BeFalse();
        ranked[2].Rationale.Should().StartWith("fallback: offers balanced, step needs frontier");
    }

    [Test]
    public void A_simple_step_goes_to_the_cheapest_provider()
    {
        var ranked = ProviderRanking.Rank(["anthropic", "openai", "local", "openrouter"], ProviderFitTier.Fast, AllHealthy);
        ranked.Select(r => r.Provider).Should().Equal("local-llm", "openrouter", "openai", "anthropic");
        ranked[0].Rationale.Should().Contain("fits fast").And.Contain("$0.00/1M");
    }

    [Test]
    public void Open_circuits_go_last_and_half_open_after_healthy()
    {
        var health = new Dictionary<string, CircuitBreakerState>
        {
            ["openai"] = CircuitBreakerState.Open,
            ["anthropic"] = CircuitBreakerState.HalfOpen,
        };
        var ranked = ProviderRanking.Rank(["openai", "anthropic", "openrouter"], ProviderFitTier.Frontier, health);

        ranked.Select(r => r.Provider).Should().Equal("openrouter", "anthropic", "openai");
        ranked[2].Health.Should().Be("circuit-open");
        ranked[2].Rationale.Should().EndWith("; circuit-open");
    }

    [Test]
    public void Unknown_providers_rank_after_priced_ones_and_duplicates_collapse()
    {
        var ranked = ProviderRanking.Rank(["acme-llm", "OpenRouter", "openrouter", " "], ProviderFitTier.Balanced, AllHealthy);
        ranked.Select(r => r.Provider).Should().Equal("openrouter", "acme-llm");
    }
}
