using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.Security;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Secrets;
using Tamma.Api.Services.Secrets.Query;

namespace Tamma.Api.Tests.Providers;

/// <summary>
/// Which providers a tenant can call (port of Desktop #503): its own key, or the platform's key
/// where the tenant may use it, and never a disabled or unknown provider.
/// </summary>
[TestFixture]
public class TenantProviderAvailabilityTests
{
    private static readonly Guid Tenant = Guid.Parse("2e6f0c4b-8a1d-4b7e-93c5-6d2a0f1e8b74");
    private static readonly Guid OtherTenant = Guid.Parse("9b3c5d7e-1f2a-4c6b-8d0e-3a5f7b9c1d2e");

    [Test]
    public async Task AProvider_IsUsable_WithTheTenantsOwnKey_OrThePlatformsKeyWhereAllowed()
    {
        var secrets = new Mock<ISecretQueryService>();
        secrets.Setup(s => s.ListAsync(SecretScope.Tenant, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Byok("openai"), Tenant), Meta("github/token", Tenant) });
        secrets.Setup(s => s.ListAsync(SecretScope.Platform, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Platform("anthropic"), null), Meta(ProviderCabinetNames.Platform("gemini"), null) });
        var fallback = new Mock<IPlatformFallbackPolicy>();
        fallback.Setup(f => f.IsPlatformFallbackAllowed(Tenant, "anthropic")).Returns(true);
        fallback.Setup(f => f.IsPlatformFallbackAllowed(Tenant, "gemini")).Returns(false);
        var settings = new Mock<IProviderSettingsStore>();
        settings.Setup(s => s.IsEnabled(It.IsAny<string>())).Returns(true);

        var usable = await new TenantProviderAvailability(secrets.Object, fallback.Object, settings.Object, new ProviderAllowlist())
            .ListUsableAsync(Tenant);

        usable.Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task ADisabledProvider_IsNotUsable_EvenWithAKey()
    {
        var secrets = new Mock<ISecretQueryService>();
        secrets.Setup(s => s.ListAsync(SecretScope.Tenant, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Byok("openai"), Tenant) });
        secrets.Setup(s => s.ListAsync(SecretScope.Platform, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SecretMetadata>());
        var settings = new Mock<IProviderSettingsStore>();
        settings.Setup(s => s.IsEnabled("openai")).Returns(false);

        var usable = await new TenantProviderAvailability(secrets.Object, Mock.Of<IPlatformFallbackPolicy>(), settings.Object, new ProviderAllowlist())
            .ListUsableAsync(Tenant);

        usable.Should().BeEmpty();
    }

    [Test]
    public async Task AKeyWithNoActiveVersion_IsNotUsable()
    {
        var secrets = new Mock<ISecretQueryService>();
        secrets.Setup(s => s.ListAsync(SecretScope.Tenant, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Byok("openai"), Tenant, activeVersion: 0) });
        secrets.Setup(s => s.ListAsync(SecretScope.Platform, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Platform("anthropic"), null, activeVersion: 0) });
        var fallback = new Mock<IPlatformFallbackPolicy>();
        fallback.Setup(f => f.IsPlatformFallbackAllowed(Tenant, It.IsAny<string>())).Returns(true);
        var settings = new Mock<IProviderSettingsStore>();
        settings.Setup(s => s.IsEnabled(It.IsAny<string>())).Returns(true);

        var usable = await new TenantProviderAvailability(secrets.Object, fallback.Object, settings.Object, new ProviderAllowlist())
            .ListUsableAsync(Tenant);

        usable.Should().BeEmpty("the resolver treats a key with no active version as no key");
    }

    [Test]
    public async Task TheEndpoint_AnswersAnEmptyList_WithoutATenant_AndTheTenantsListWithOne()
    {
        var availability = new Mock<ITenantProviderAvailability>();
        availability.Setup(a => a.ListUsableAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { "openai" });

        var none = await Tamma.Api.Endpoints.EngineEndpoints.UsableProviders(Context(null), availability.Object, CancellationToken.None);
        var some = await Tamma.Api.Endpoints.EngineEndpoints.UsableProviders(Context(Tenant), availability.Object, CancellationToken.None);

        Body(none).Should().Be("{\"providers\":[]}");
        Body(some).Should().Be("{\"providers\":[\"openai\"]}");
        availability.Verify(a => a.ListUsableAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Tamma.Data.ITenantContext Context(Guid? tenantId)
    {
        var tc = new Mock<Tamma.Data.ITenantContext>();
        tc.SetupGet(t => t.TenantId).Returns(tenantId);
        return tc.Object;
    }

    private static string Body(Microsoft.AspNetCore.Http.IResult result)
        => System.Text.Json.JsonSerializer.Serialize(((Microsoft.AspNetCore.Http.IValueHttpResult)result).Value);

    [Test]
    public async Task AnotherTenantsKey_IsNeverCounted()
    {
        var secrets = new Mock<ISecretQueryService>();
        secrets.Setup(s => s.ListAsync(SecretScope.Tenant, OtherTenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Meta(ProviderCabinetNames.Byok("openai"), OtherTenant) });
        secrets.Setup(s => s.ListAsync(SecretScope.Tenant, Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SecretMetadata>());
        secrets.Setup(s => s.ListAsync(SecretScope.Platform, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SecretMetadata>());
        var settings = new Mock<IProviderSettingsStore>();
        settings.Setup(s => s.IsEnabled(It.IsAny<string>())).Returns(true);

        var availability = new TenantProviderAvailability(secrets.Object, Mock.Of<IPlatformFallbackPolicy>(), settings.Object, new ProviderAllowlist());

        (await availability.ListUsableAsync(Tenant)).Should().BeEmpty();
        (await availability.ListUsableAsync(Guid.Empty)).Should().BeEmpty();
    }

    private static SecretMetadata Meta(string name, Guid? tenantId, int activeVersion = 1) =>
        new(Guid.NewGuid(), name, tenantId is null ? SecretScope.Platform : SecretScope.Tenant, tenantId, SecretPurpose.ApiKey,
            Array.Empty<ConsumerRef>(), Guid.Empty, RotationSchedule.None,
            LastRotatedAt: null, NextRotationDueAt: null,
            ActiveVersionNumber: activeVersion, CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);
}
