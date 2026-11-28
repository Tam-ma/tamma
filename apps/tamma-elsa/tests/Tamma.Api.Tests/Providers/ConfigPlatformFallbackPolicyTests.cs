using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Tests.Providers;

/// <summary>
/// Story 32-3 Phase 1 (AC6.1) — the platform-fallback gating matrix.
/// </summary>
[TestFixture]
public class ConfigPlatformFallbackPolicyTests
{
    private static IConfiguration Config(params (string Key, string Value)[] kv) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(kv.ToDictionary(p => p.Key, p => (string?)p.Value))
            .Build();

    private static ConfigPlatformFallbackPolicy Policy(params (string, string)[] kv) =>
        new(Config(kv));

    private static readonly Guid Tenant = Guid.NewGuid();

    [Test]
    public void Saas_AllowedByDefault()
    {
        Policy()
            .IsPlatformFallbackAllowed(Tenant, "anthropic")
            .Should().BeTrue();
    }

    [Test]
    public void Saas_DisabledGlobally_Denied()
    {
        Policy(("Providers:PlatformFallbackDisabled", "true"))
            .IsPlatformFallbackAllowed(Tenant, "anthropic")
            .Should().BeFalse();
    }

    [Test]
    public void Saas_DisabledPerProvider_DeniesOnlyThatProvider()
    {
        var policy = Policy(
            ("Providers:anthropic:PlatformFallbackDisabled", "true"));

        policy.IsPlatformFallbackAllowed(Tenant, "anthropic").Should().BeFalse();
        policy.IsPlatformFallbackAllowed(Tenant, "openai").Should().BeTrue();
    }

}
