using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tamma.Api.Tests.PromptStore.Published;

namespace Tamma.Api.Tests;

internal sealed class SaasTestFactory(bool authenticatedClient = false, string? controlPlane = null) : WebApplicationFactory<Program>
{
    private readonly string _jwtSecret = Environment.GetEnvironmentVariable("Jwt__Secret")
        ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        if (!authenticatedClient) return;

        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Jwt:Secret"] = _jwtSecret }).Build();
        var user = new Tamma.Data.Entities.User
        {
            Id = Guid.NewGuid(), Email = "operator@example.test", PlatformRole = "platform_admin"
        };
        var token = new Tamma.Api.Auth.JwtService(config).GenerateAccessToken(user, null, "owner");
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // DeferredHostBuilder passes host configuration to the minimal API before
        // Program runs. Each fixture explicitly binds its own Postgres container.
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = controlPlane ?? ApiTestFixture.Postgres.GetConnectionString(),
            ["Jwt:Secret"] = _jwtSecret,
            ["Cranl:EncryptionKey"] = Environment.GetEnvironmentVariable("Cranl__EncryptionKey") ?? TestEncryptionKey,
            ["TAMMA_SECRET_STORE_KEK_PRIMARY"] = "1:" + CabinetKey,
            ["Tamma:EngineApiKey"] = EngineKey
        }));
        // Test hosts have no prompt store; they start with a made-up set in use.
        builder.ConfigureServices(services => services.AddSingleton(_ => MadeUpPrompts.State()));
        return base.CreateHost(builder);
    }

    internal static readonly string TestEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    internal static readonly string EngineKey = "tamma_sk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static readonly string CabinetKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}
