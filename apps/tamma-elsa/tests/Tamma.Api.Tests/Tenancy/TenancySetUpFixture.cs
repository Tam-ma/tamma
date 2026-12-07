using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Npgsql;
using Respawn;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Tenancy;

/// <summary>
/// Namespace-scoped fixture that boots a dedicated Postgres container for
/// dual-connection-string tenancy integration tests. Matches the
/// pattern used by <c>DiagnosticsSetUpFixture</c> so the tenant-isolation
/// suite stays hermetic from the shared <see cref="ApiTestFixture"/>.
/// </summary>
/// <remarks>
/// <para>
/// This fixture sets up:
/// </para>
/// <list type="bullet">
///   <item><description>Admin connection (<c>ConnectionStrings:TammaDb</c>)
///     running as the superuser <c>tamma</c> — used for migrations and
///     cross-tenant admin paths.</description></item>
///   <item><description>App connection (<c>ConnectionStrings:TammaAppDb</c>)
///     running as <c>tamma_app</c> — the least-privilege runtime role
///     created by the baseline migration. The password is forced to a
///     known value (<c>app_test_pw</c>) after migrations land so the
///     connection actually works.</description></item>
/// </list>
/// <para>
/// Tests reset the schema between cases via <see cref="ResetDatabaseAsync"/>
/// (Respawner) so one tenant's seeded rows don't leak into another test.
/// </para>
/// </remarks>
[SetUpFixture]
public class TenancySetUpFixture
{
    public const string AppRolePassword = "app_test_pw";

    public static PostgreSqlContainer Postgres { get; private set; } = null!;
    public static WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public static string AdminConnectionString { get; private set; } = null!;
    public static string AppConnectionString { get; private set; } = null!;

    private static Respawner _respawner = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        Postgres = new PostgreSqlBuilder()
            .WithImage("postgres:17-alpine")
            .WithDatabase("tamma_test")
            .WithUsername("tamma")
            .WithPassword("tamma")
            .Build();

        await Postgres.StartAsync();
        await WaitUntilReadyAsync(Postgres.GetConnectionString());

        AdminConnectionString = Postgres.GetConnectionString();

        // Rewrite the admin connection string to derive the app connection
        // string against the same database but as the tamma_app role. The
        // baseline migration creates the role with a placeholder password;
        // we re-ALTER it after migrations land.
        var adminBuilder = new NpgsqlConnectionStringBuilder(AdminConnectionString);
        var appBuilder = new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Username = "tamma_app",
            Password = AppRolePassword,
        };
        AppConnectionString = appBuilder.ToString();

        // NOTE: we intentionally do NOT touch ConnectionStrings__DefaultConnection
        // here — that env var drives the shared ApiTestFixture's WebApplication
        // factory, and clobbering it causes sibling test fixtures (Orgs, Auth,
        // Diagnostics) to fail-authenticate against OUR container when test
        // runners dispatch both suites in the same process. The Tenancy fixture
        // builds its own factory, which reads the dedicated TammaDb / TammaAppDb
        // connection strings via Program.cs's Phase-3 lookup chain.
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__TammaDb", AdminConnectionString);
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__TammaAppDb", AppConnectionString);
        Environment.SetEnvironmentVariable("OpenSearch__Enabled", "false");
        Environment.SetEnvironmentVariable("Jwt__Secret", null);

        // No extension bootstrap needed: both migration baselines apply on
        // bare Postgres (gen_random_uuid() is a pg_catalog builtin since PG13).

        Factory = new SaasTestFactory(authenticatedClient: true, controlPlane: Postgres.GetConnectionString())
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Development");
                b.DisableAlertHostedServices();
            });

        // Materialise the factory + run migrations via Program.cs.
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.MigrateAsync();
        }

        // After the baseline migration installed the tamma_app role with
        // 'changeme', reset the password so the app connection string can
        // actually bind. Also ensure the role is granted the necessary
        // privileges on any tables that existed before the baseline ran
        // (the ALTER DEFAULT PRIVILEGES in the migration only applies to
        // tables created AFTER the statement runs).
        await using (var admin = new NpgsqlConnection(AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = $@"
                ALTER ROLE tamma_app WITH PASSWORD '{AppRolePassword}';
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO tamma_app;
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO tamma_app;
            ";
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var conn = new NpgsqlConnection(AdminConnectionString))
        {
            await conn.OpenAsync();
            _respawner = await Respawner.CreateAsync(conn, new RespawnerOptions
            {
                DbAdapter = DbAdapter.Postgres,
                TablesToIgnore = new[]
            {
                new Respawn.Graph.Table("__ControlPlaneMigrationsHistory"),
                new Respawn.Graph.Table("__SecretStoreMigrationsHistory"),
                new Respawn.Graph.Table("__SecretRevealMigrationsHistory"),
            },
                SchemasToInclude = new[] { "public" }
            });
        }
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        Factory?.Dispose();
        if (Postgres is not null)
            await Postgres.DisposeAsync();

        // Restore Phase-3 env vars to the parent ApiTestFixture's container
        // so sibling fixtures that build their factories after us don't pick
        // up appsettings.json's stale localhost default (empty password →
        // 28P01 auth failure). ApiTestFixture.Postgres lives for the entire
        // assembly, so its connection string is the safe fallback.
        if (ApiTestFixture.Postgres is not null)
        {
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__TammaDb", ApiTestFixture.Postgres.GetConnectionString());
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__TammaAppDb", "");
        }
        else
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__TammaDb", null);
            Environment.SetEnvironmentVariable("ConnectionStrings__TammaAppDb", null);
        }
    }

    public static async Task ResetDatabaseAsync()
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await _respawner.ResetAsync(conn);
    }

    private static async Task WaitUntilReadyAsync(string connectionString)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1";
                await cmd.ExecuteScalarAsync();
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(500);
            }
        }
        throw new InvalidOperationException(
            $"Postgres did not become ready within 30s. Last error: {last?.Message}", last);
    }
}
