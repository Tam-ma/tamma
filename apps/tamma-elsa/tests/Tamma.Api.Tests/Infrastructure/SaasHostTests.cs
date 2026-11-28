using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.Secrets;
using Tamma.Api.Services.Secrets.Postgres;
using Tamma.Data;
using Microsoft.EntityFrameworkCore;

namespace Tamma.Api.Tests.Infrastructure;

[TestFixture]
public class SaasHostTests
{
    [TestCase("Development")]
    [TestCase("Production")]
    public async Task Host_uses_explicit_control_plane_persistent_secrets_and_verified_tokens(string environment)
    {
        using var root = new SaasTestFactory(authenticatedClient: true);
        using var factory = root.WithWebHostBuilder(builder => builder.UseEnvironment(environment)
            .UseSetting("Tamma:Mode", "saas"));
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        Assert.That(services.GetRequiredService<ISecretStoreBackend>(), Is.TypeOf<PostgresSecretStoreBackend>());
        var db = services.GetRequiredService<ControlPlaneDbContext>();
        var expected = new Npgsql.NpgsqlConnectionStringBuilder(ApiTestFixture.Postgres.GetConnectionString());
        Assert.That(db.Database.GetDbConnection().Database, Is.EqualTo(expected.Database));

        using var ready = await client.GetAsync("/health/ready");
        Assert.That(ready.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var verified = await client.GetAsync("/api/auth/role-check?service=admin");
        Assert.That(verified.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        client.DefaultRequestHeaders.Authorization = new("Bearer", "invalid-test-token");
        using var denied = await client.GetAsync("/api/auth/role-check?service=admin");
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
