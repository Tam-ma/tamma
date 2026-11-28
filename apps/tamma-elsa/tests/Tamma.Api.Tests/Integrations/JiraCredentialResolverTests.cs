using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.Integrations;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Tests.Integrations;

[TestFixture]
public class JiraCredentialResolverTests
{
    private const string FakeToken = "fake-jira-api-token-value";
    private const string BaseUrl = "https://jira.example.com";
    private const string Email = "bot@example.com";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private FakeCabinetReader _cabinet = null!;
    private ServiceProvider? _provider;

    [SetUp]
    public void SetUp() => _cabinet = new FakeCabinetReader();

    [TearDown]
    public void TearDown() => _provider?.Dispose();

    private JiraCredentialResolver Build(IConfiguration? config = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantProviderKeyReader>(_cabinet);
        services.AddSingleton(config ?? Empty());
        services.AddLogging();
        _provider = services.BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<JiraCredentialResolver>(_provider);
    }

    private static IConfiguration Empty() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

    private static IConfiguration JiraConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jira:BaseUrl"] = "https://sys.example.com",
            ["Jira:Email"] = "sys@example.com",
            ["Jira:ApiToken"] = "fake-system-jira-token",
        }).Build();

    private static string Bundle(string baseUrl = BaseUrl, string email = Email, string token = FakeToken) =>
        JiraCredentialCodec.Serialize(new JiraCredential(baseUrl, email, token));

    [Test]
    public async Task TenantBundlePresent_ResolvesTenantTier()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle());
        var sut = Build();

        var res = await sut.ResolveAsync(Tenant);

        res.Should().NotBeNull();
        res!.Source.Should().Be(IntegrationCredentialSource.Tenant);
        res.Credential.BaseUrl.Should().Be(BaseUrl);
        res.Credential.Email.Should().Be(Email);
        res.Credential.ApiToken.Should().Be(FakeToken);
    }

    [Test]
    public async Task LegacyConfig_CannotSupplyTenantCredential()
    {
        var sut = Build(JiraConfig());

        var res = await sut.ResolveAsync(Tenant);

        res.Should().BeNull("tenant Jira resolves only from the tenant cabinet");
        _cabinet.ReadCount.Should().Be(1);
    }

    [TestCase(null)]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task MissingTenant_FailsClosedWithoutCabinetRead(string? rawTenant)
    {
        Guid? tenantId = rawTenant is null ? null : Guid.Parse(rawTenant);
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle());
        var sut = Build(JiraConfig());

        var res = await sut.ResolveAsync(tenantId);

        res.Should().BeNull();
        _cabinet.ReadCount.Should().Be(0);
    }

    [Test]
    public async Task MalformedBundle_TreatedAsAbsent_FailsLoud()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, "{ not valid json ");
        var sut = Build();

        (await sut.ResolveAsync(Tenant)).Should().BeNull();
    }

    [Test]
    public async Task PartialBundle_TreatedAsAbsent_FailsLoud()
    {
        var partial = """{"baseUrl":"https://jira.example.com","email":"bot@example.com"}""";
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, partial);
        var sut = Build();

        (await sut.ResolveAsync(Tenant)).Should().BeNull();
    }

    [Test]
    public async Task ForeignTenantBundle_IsNeverResolved()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle());
        var sut = Build();

        var res = await sut.ResolveAsync(OtherTenant);

        res.Should().BeNull();
        _cabinet.ReadTenants.Should().ContainSingle().Which.Should().Be(OtherTenant);
    }

    [Test]
    public async Task CacheAndInvalidation_AreTenantIsolated()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle(token: "fake-a-old"));
        _cabinet.Set(OtherTenant, IntegrationCabinetNames.JiraConfig, Bundle(token: "fake-b"));
        var sut = Build();

        (await sut.ResolveAsync(Tenant))!.Credential.ApiToken.Should().Be("fake-a-old");
        (await sut.ResolveAsync(OtherTenant))!.Credential.ApiToken.Should().Be("fake-b");
        (await sut.ResolveAsync(Tenant))!.Credential.ApiToken.Should().Be("fake-a-old");
        _cabinet.ReadCount.Should().Be(2, "the second tenant A read was cached");

        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle(token: "fake-a-new"));
        sut.Invalidate(Tenant);

        (await sut.ResolveAsync(Tenant))!.Credential.ApiToken.Should().Be("fake-a-new");
        (await sut.ResolveAsync(OtherTenant))!.Credential.ApiToken.Should().Be("fake-b");
        _cabinet.ReadCount.Should().Be(3, "tenant B remained cached");
    }

    [Test]
    public async Task DeleteAndInvalidate_DoesNotServeTheDeletedBundle()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.JiraConfig, Bundle());
        var sut = Build();
        (await sut.ResolveAsync(Tenant)).Should().NotBeNull();

        _cabinet.Remove(Tenant, IntegrationCabinetNames.JiraConfig);
        sut.Invalidate(Tenant);

        (await sut.ResolveAsync(Tenant)).Should().BeNull();
    }

    private sealed class FakeCabinetReader : ITenantProviderKeyReader
    {
        private readonly Dictionary<(Guid, string), string> _rows = new();
        public int ReadCount { get; private set; }
        public List<Guid> ReadTenants { get; } = new();

        public void Set(Guid tenantId, string name, string plaintext) => _rows[(tenantId, name)] = plaintext;
        public void Remove(Guid tenantId, string name) => _rows.Remove((tenantId, name));

        public Task<TenantProviderKey?> TryReadAsync(
            Guid tenantId, string cabinetName, CancellationToken ct = default)
        {
            ReadCount++;
            ReadTenants.Add(tenantId);
            return Task.FromResult(_rows.TryGetValue((tenantId, cabinetName), out var v)
                ? new TenantProviderKey(v, 1)
                : null);
        }
    }
}
