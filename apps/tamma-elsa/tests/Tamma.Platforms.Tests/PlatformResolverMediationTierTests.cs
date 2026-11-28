using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Platforms.Tests;

[TestFixture]
public class PlatformResolverMediationTierTests
{
    private const string RowCredential = "ghs_row_token_1111";

    private sealed class StubDriverFactory(PlatformKind kind) : IGitPlatformDriverFactory
    {
        public PlatformKind Kind { get; } = kind;
        public List<(PlatformInstallation Installation, string Plaintext)> Calls { get; } = new();

        public Task<IGitPlatformDriver> CreateAsync(
            PlatformInstallation installation, string credentialPlaintext, CancellationToken ct = default)
        {
            Calls.Add((installation, credentialPlaintext));
            IGitPlatformDriver driver = new StubDriver(Kind);
            return Task.FromResult(driver);
        }
    }

    private sealed class StubDriver(PlatformKind kind) : IGitPlatformDriver
    {
        public PlatformKind Kind { get; } = kind;
        public IGitPlatformClient Client { get; } = new NullGitPlatformDriver().Client;
        public IGitPlatformActionsClient? Actions => null;
        public IReadOnlySet<PlatformCapability> Capabilities { get; } = new HashSet<PlatformCapability>();
    }

    private static (PlatformResolver Resolver,
        Mock<ITenantPlatformInstallationRepository> Repo,
        Mock<IPlatformCredentialReader> Credentials,
        StubDriverFactory Factory)
        Build(PlatformKind kind = PlatformKind.GitHub)
    {
        var repo = new Mock<ITenantPlatformInstallationRepository>(MockBehavior.Strict);
        var credentials = new Mock<IPlatformCredentialReader>(MockBehavior.Strict);
        var factory = new StubDriverFactory(kind);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IGitPlatformDriverFactory>(kind, factory);
        var provider = services.BuildServiceProvider();
        var resolver = new PlatformResolver(
            repo.Object, credentials.Object, provider,
            new PlatformDriverCache(new PlatformDriverCacheOptions { MaxEntries = 16 }),
            NullLogger<PlatformResolver>.Instance);
        return (resolver, repo, credentials, factory);
    }

    private static TenantPlatformInstallation Row(Guid tenantId, string kind = "github") => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = kind,
        BaseUrl = "https://platform.example", InstallationExternalId = "77",
        CredentialSecretScope = "tenant", CredentialSecretName = $"{kind}/install-77",
        Status = "connected", IsPrimary = true, MetadataJson = "{}",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    [Test]
    public async Task Tenant_with_persisted_installation_resolves_that_installation()
    {
        var tenant = Guid.NewGuid();
        var (resolver, repo, credentials, factory) = Build();
        var row = Row(tenant);
        repo.Setup(r => r.GetByTenantPrimaryAsync(tenant, It.IsAny<CancellationToken>())).ReturnsAsync(row);
        credentials.Setup(c => c.ReadActivePlaintextAsync(
            "tenant", tenant, "github/install-77", It.IsAny<CancellationToken>())).ReturnsAsync(RowCredential);

        var resolution = await resolver.ResolveForMediationAsync(tenant);

        resolution.Should().NotBeNull();
        resolution!.Source.Should().Be(MediationCredentialSource.TenantInstallation);
        resolution.Driver.Kind.Should().Be(PlatformKind.GitHub);
        factory.Calls.Should().ContainSingle().Which.Installation.Id.Should().Be(row.Id);
        factory.Calls[0].Plaintext.Should().Be(RowCredential);
    }

    [Test]
    public async Task Missing_installation_fails_closed_without_reading_a_legacy_credential()
    {
        var tenant = Guid.NewGuid();
        var (resolver, repo, credentials, factory) = Build();
        repo.Setup(r => r.GetByTenantPrimaryAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantPlatformInstallation?)null);

        var resolution = await resolver.ResolveForMediationAsync(tenant);

        resolution.Should().BeNull("a configured local PAT must never substitute for a tenant installation");
        factory.Calls.Should().BeEmpty();
        credentials.VerifyNoOtherCalls();
    }

    [TestCase(null)]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task Missing_verified_tenant_fails_closed(string? rawTenant)
    {
        var tenant = rawTenant is null ? (Guid?)null : Guid.Parse(rawTenant);
        var (resolver, repo, credentials, factory) = Build();

        (await resolver.ResolveForMediationAsync(tenant)).Should().BeNull();

        repo.VerifyNoOtherCalls();
        credentials.VerifyNoOtherCalls();
        factory.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task Installation_with_unreadable_credential_fails_closed_without_fallback()
    {
        var tenant = Guid.NewGuid();
        var (resolver, repo, credentials, factory) = Build();
        repo.Setup(r => r.GetByTenantPrimaryAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(tenant));
        credentials.Setup(c => c.ReadActivePlaintextAsync(
            "tenant", tenant, "github/install-77", It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);

        (await resolver.ResolveForMediationAsync(tenant)).Should().BeNull();

        factory.Calls.Should().BeEmpty();
        credentials.Verify(c => c.ReadActivePlaintextAsync(
            It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Non_github_primary_installation_resolves_its_own_kind()
    {
        var tenant = Guid.NewGuid();
        var (resolver, repo, credentials, _) = Build(PlatformKind.Gitea);
        repo.Setup(r => r.GetByTenantPrimaryAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row(tenant, "gitea"));
        credentials.Setup(c => c.ReadActivePlaintextAsync(
            "tenant", tenant, "gitea/install-77", It.IsAny<CancellationToken>())).ReturnsAsync(RowCredential);

        var resolution = await resolver.ResolveForMediationAsync(tenant);

        resolution!.Driver.Kind.Should().Be(PlatformKind.Gitea);
        resolution.Source.Should().Be(MediationCredentialSource.TenantInstallation);
    }
}
