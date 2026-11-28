using System.Net;
using System.Net.Http.Json;
using Tamma.Data.Abstractions;
using Tamma.Api.Services.Secrets.Reveal;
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
    [Test]
    public async Task Tenant_routes_reject_another_organizations_scope()
    {
        using var factory = new SaasTestFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        await using var cabinet = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<SecretsDbContext>>()
            .CreateDbContextAsync();
        await cabinet.Database.MigrateAsync();
        await using var reveal = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<SecretRevealDbContext>>()
            .CreateDbContextAsync();
        await reveal.Database.MigrateAsync();
        var tenants = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var tokens = new List<string>();
        foreach (var tenant in tenants)
            tokens.Add(await TenantTestSession.TokenAsync(factory.Services, tenant));

        // Seed distinguishable data so a lost tenant predicate cannot pass on empty results.
        const string marker = "cutover-fixture";
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens[0]);
        using var project = await client.PostAsJsonAsync("/api/projects", new { key = "CUT", name = marker });
        project.EnsureSuccessStatusCode();
        using var setting = await client.PutAsJsonAsync("/api/conventions/developer/implement-feature",
            new { body = marker, enabled = true });
        setting.EnsureSuccessStatusCode();
        using var credential = await client.PostAsJsonAsync("/api/v1/agents/providers/openai/credential",
            new { apiKey = Guid.NewGuid().ToString("N") });
        credential.EnsureSuccessStatusCode();
        await using var tenantDb = await scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>()
            .CreateAsync(tenants[0]);
        tenantDb.AuditRecords.Add(new AuditRecord
        {
            Id = Guid.NewGuid(), TenantId = tenants[0], ActionCode = "SECRET.REVEAL", Category = "secret",
            Severity = "info", OccurredAt = DateTime.UtcNow.AddYears(-1), SourceEventId = Guid.NewGuid(),
            SourceSequenceNumber = 1, TargetId = marker, PayloadJson = """{"mode":"single-user"}"""
        });
        await tenantDb.SaveChangesAsync();

        for (var i = 0; i < tenants.Length; i++)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", tokens[i]);
            foreach (var route in new[] { "/api/conventions/", "/api/v1/agents/providers",
                         "/api/projects", "/api/v1/billing/usage", $"/api/v1/orgs/{tenants[i]}/audit" })
            {
                using var own = await client.GetAsync(route);
                Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK), route);

                if (route != "/api/v1/billing/usage")
                {
                    var body = await own.Content.ReadAsStringAsync();
                    var expected = route == "/api/v1/agents/providers" ? "openai" : marker;
                    Assert.That(body.Contains(expected, StringComparison.Ordinal), Is.EqualTo(i == 0), route);
                }
                using var request = new HttpRequestMessage(HttpMethod.Get, route);
                request.Headers.Add("X-Tenant-Id", tenants[1 - i].ToString());
                using var denied = await client.SendAsync(request);
                Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), route);
            }
        }
    }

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
