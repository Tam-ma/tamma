using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Git;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Tests.Git;

[TestFixture]
public class GitTokenResolverTests
{
    private const string Repo = "acme/widgets";
    private const string ByokToken = "ghs-byok-SECRET-aaaa";
    private static readonly Guid Tenant = Guid.NewGuid();

    private Mock<ITenantPlatformInstallationRepository> _installations = null!;
    private Mock<IPlatformCredentialReader> _credentialReader = null!;

    [SetUp]
    public void SetUp()
    {
        _installations = new Mock<ITenantPlatformInstallationRepository>(MockBehavior.Strict);
        _credentialReader = new Mock<IPlatformCredentialReader>(MockBehavior.Strict);
    }

    private GitTokenResolver Build() => new(
        _installations.Object, _credentialReader.Object, NullLogger<GitTokenResolver>.Instance);

    private void ByokInstallation(string kind = "github")
        => _installations
            .Setup(r => r.GetByTenantPrimaryAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantPlatformInstallation
            {
                Id = Guid.NewGuid(), TenantId = Tenant, PlatformKind = kind,
                CredentialSecretScope = "tenant", CredentialSecretName = $"{kind}/installation",
            });

    [Test]
    public async Task Persisted_installation_with_bearer_credential_resolves_byok()
    {
        ByokInstallation();
        _credentialReader
            .Setup(c => c.ReadActivePlaintextAsync("tenant", Tenant, "github/installation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ByokToken);

        var result = await Build().ResolveAsync(Tenant, Repo);

        result.Should().NotBeNull();
        result!.Source.Should().Be(GitCredentialSources.Byok);
        result.Token.Should().Be(ByokToken);
    }

    [Test]
    public async Task Missing_installation_fails_closed()
    {
        _installations
            .Setup(r => r.GetByTenantPrimaryAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantPlatformInstallation?)null);

        var result = await Build().ResolveAsync(Tenant, Repo);

        result.Should().BeNull("a local PAT must never replace the tenant installation");
        _credentialReader.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Missing_tenant_fails_closed_without_a_repository_lookup()
    {
        var result = await Build().ResolveAsync(null, Repo);

        result.Should().BeNull();
        _installations.VerifyNoOtherCalls();
        _credentialReader.VerifyNoOtherCalls();
    }

    [TestCase("   ")]
    [TestCase("{\"kind\":\"app\",\"appId\":1}")]
    public async Task Missing_or_non_bearer_installation_secret_fails_closed(string secret)
    {
        ByokInstallation();
        _credentialReader
            .Setup(c => c.ReadActivePlaintextAsync("tenant", Tenant, "github/installation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(secret);

        var result = await Build().ResolveAsync(Tenant, Repo);

        result.Should().BeNull();
    }

    [Test]
    public async Task Non_github_installation_resolves_its_own_credential()
    {
        ByokInstallation("gitea");
        _credentialReader
            .Setup(c => c.ReadActivePlaintextAsync("tenant", Tenant, "gitea/installation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ByokToken);

        var result = await Build().ResolveAsync(Tenant, Repo);

        result!.Token.Should().Be(ByokToken);
        result.Source.Should().Be(GitCredentialSources.Byok);
    }
}
