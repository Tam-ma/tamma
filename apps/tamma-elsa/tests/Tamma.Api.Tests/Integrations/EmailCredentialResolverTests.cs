using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.Integrations;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Tests.Integrations;

[TestFixture]
public class EmailCredentialResolverTests
{
    private const string FakeResendKey = "fake-resend-key-value";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private FakeCabinetReader _cabinet = null!;
    private ServiceProvider? _provider;

    [SetUp]
    public void SetUp() => _cabinet = new FakeCabinetReader();

    [TearDown]
    public void TearDown() => _provider?.Dispose();

    private EmailCredentialResolver Build(IConfiguration? config = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantProviderKeyReader>(_cabinet);
        services.AddSingleton(config ?? Empty());
        services.AddLogging();
        _provider = services.BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<EmailCredentialResolver>(_provider);
    }

    private static IConfiguration Empty() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

    private static IConfiguration ResendConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Email:Provider"] = "resend",
            ["Email:From"] = "noreply@sys.example.com",
            ["Email:Resend:ApiKey"] = "fake-system-resend-key",
        }).Build();

    private static string Bundle(string from, string? key = FakeResendKey) =>
        EmailCredentialCodec.Serialize(new EmailCredential(
            EmailCredential.TransportResend, from, ResendApiKey: key));

    [Test]
    public async Task ResendBundlePresent_ResolvesTenantTier()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("team@tenant.example.com"));
        var sut = Build();

        var res = await sut.ResolveAsync(Tenant);

        res.Should().NotBeNull();
        res!.Source.Should().Be(IntegrationCredentialSource.Tenant);
        res.Credential.Transport.Should().Be(EmailCredential.TransportResend);
        res.Credential.From.Should().Be("team@tenant.example.com");
        res.Credential.ResendApiKey.Should().Be(FakeResendKey);
    }

    [Test]
    public async Task LegacyConfig_CannotSupplyTenantCredential()
    {
        var sut = Build(ResendConfig());

        var res = await sut.ResolveAsync(Tenant);

        res.Should().BeNull("tenant email resolves only from the tenant cabinet");
        _cabinet.ReadCount.Should().Be(1);
    }

    [TestCase(null)]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task MissingTenant_FailsClosedWithoutCabinetRead(string? rawTenant)
    {
        Guid? tenantId = rawTenant is null ? null : Guid.Parse(rawTenant);
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("team@tenant.example.com"));
        var sut = Build(ResendConfig());

        var res = await sut.ResolveAsync(tenantId);

        res.Should().BeNull();
        _cabinet.ReadCount.Should().Be(0);
    }

    [Test]
    public async Task IncompleteBundle_ResendWithoutKey_TreatedAsAbsent()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig,
            Bundle("team@tenant.example.com", key: null));
        var sut = Build();

        (await sut.ResolveAsync(Tenant)).Should().BeNull();
    }

    [Test]
    public async Task ForeignTenantBundle_IsNeverResolved()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("team@tenant.example.com"));
        var sut = Build();

        var res = await sut.ResolveAsync(OtherTenant);

        res.Should().BeNull();
        _cabinet.ReadTenants.Should().ContainSingle().Which.Should().Be(OtherTenant);
    }

    [Test]
    public async Task CacheAndInvalidation_AreTenantIsolated()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("a-old@tenant.example.com"));
        _cabinet.Set(OtherTenant, IntegrationCabinetNames.EmailConfig, Bundle("b@tenant.example.com"));
        var sut = Build();

        (await sut.ResolveAsync(Tenant))!.Credential.From.Should().Be("a-old@tenant.example.com");
        (await sut.ResolveAsync(OtherTenant))!.Credential.From.Should().Be("b@tenant.example.com");
        (await sut.ResolveAsync(Tenant))!.Credential.From.Should().Be("a-old@tenant.example.com");
        _cabinet.ReadCount.Should().Be(2, "the second tenant A read was cached");

        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("a-new@tenant.example.com"));
        sut.Invalidate(Tenant);

        (await sut.ResolveAsync(Tenant))!.Credential.From.Should().Be("a-new@tenant.example.com");
        (await sut.ResolveAsync(OtherTenant))!.Credential.From.Should().Be("b@tenant.example.com");
        _cabinet.ReadCount.Should().Be(3, "tenant B remained cached");
    }

    [Test]
    public async Task DeleteAndInvalidate_DoesNotServeTheDeletedBundle()
    {
        _cabinet.Set(Tenant, IntegrationCabinetNames.EmailConfig, Bundle("team@tenant.example.com"));
        var sut = Build();
        (await sut.ResolveAsync(Tenant)).Should().NotBeNull();

        _cabinet.Remove(Tenant, IntegrationCabinetNames.EmailConfig);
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
