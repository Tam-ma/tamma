using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.Secrets;
using Tamma.Api.Services.Secrets.Postgres;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Api.Auth;
using Microsoft.Extensions.Hosting;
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
        Assert.That(services.GetRequiredService<IHostEnvironment>().EnvironmentName, Is.EqualTo(environment));
        var db = services.GetRequiredService<ControlPlaneDbContext>();
        var expected = new Npgsql.NpgsqlConnectionStringBuilder(ApiTestFixture.Postgres.GetConnectionString());
        Assert.That(db.Database.GetDbConnection().Database, Is.EqualTo(expected.Database));

        using var ready = await client.GetAsync("/health/ready");
        Assert.That(ready.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var tenant = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await TenantTestSession.TokenAsync(factory.Services, tenant));
        using var verified = await client.GetAsync("/api/auth/role-check?service=admin");
        Assert.That(verified.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var user = new User { Id = Guid.NewGuid(), Role = "owner", Email = $"probe-{Guid.NewGuid():N}@example.test" };
        var rawKey = ApiKeyHasher.NewKey();
        var key = new ApiKey
        {
            Id = Guid.NewGuid(), Scope = "user", TenantId = tenant, OwnerId = user.Id.ToString(), Label = "startup probe",
            KeyPrefix = ApiKeyHasher.Prefix(rawKey), KeyHash = ApiKeyHasher.HashArgon2(rawKey)
        };
        db.Users.Add(user);
        db.TenantMemberships.Add(new TenantMembership { UserId = user.Id, TenantId = tenant, Role = "owner" });
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync();
        try
        {
            client.DefaultRequestHeaders.Authorization = new("ApiKey", rawKey);
            using var apiKeyProbe = await client.GetAsync("/api/auth/role-check?service=admin");
            Assert.That(apiKeyProbe.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            db.Remove(key);
            db.Remove(user);
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new("Bearer", "invalid-test-token");
        using var denied = await client.GetAsync("/api/auth/role-check?service=admin");
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
