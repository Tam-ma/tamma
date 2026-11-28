using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tamma.Api.Auth;
using Tamma.Api.Services.Secrets.Postgres;
using Tamma.Api.Services.Secrets.Reveal;
using Tamma.Api.Services.Secrets;
using Tamma.Core.Documents.Policy;
using Tamma.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Tamma.Data;
using Testcontainers.PostgreSql;

namespace Tamma.Platforms.IntegrationTests.Fixtures;

/// <summary>
/// Epic 31 P5 M3 — the compose-style acceptance vehicle for the Gitea
/// end-to-end suite. One logical deployment with ZERO GitHub
/// configuration:
///
/// <list type="bullet">
///   <item><b>Gitea 1.21</b> (container, via <see cref="GiteaContainerFixture"/> —
///   admin/PAT/repo seeding reused) with <c>host.docker.internal</c>
///   mapped to the docker host gateway so its outbound WEBHOOKS can
///   reach the host-run API.</item>
///   <item><b>Postgres 17</b> ×2 (containers) — the control-plane store
///   and the tenant/app store, exactly the two connection strings the
///   production API wants.</item>
///   <item><b>Tamma.Api</b> — the REAL production binary launched as a
///   HOST process (<c>dotnet Tamma.Api.dll</c>) with SaaS startup configuration:
///   a Gitea installation connected through the onboarding API, <c>Tamma:PublicBaseUrl</c> pointing back through the
///   container gateway, a tenant-bound engine API key, and every
///   <c>GitHub__*</c> variable scrubbed from the child environment.
///   The app self-migrates at startup (its wipe-and-recreate default),
///   registers the Gitea webhook during tenant onboarding, and
///   serves the governed mediation planes the engine's activities call.</item>
/// </list>
///
/// <para><b>Why host processes, not app containers.</b> The engine and
/// API are plain dotnet processes; putting them in containers would add
/// an in-test image build (multi-GB SDK layers) for zero fidelity gain —
/// the network-real legs this vehicle must prove are Api→Gitea (driver
/// HTTP) and Gitea→Api (webhook delivery through the container gateway),
/// and both are exercised exactly as deployed.</para>
///
/// <para><b>Repo-grant seeding.</b> The git-mediation cross-tenant guard
/// requires a repo-grant row (the <c>github_installations</c>/<c>*_repos</c>
/// registry — HONEST NOTE: the table is GitHub-named but its guard role
/// is platform-agnostic; the Gitea fixture seeds it the
/// same way today). The fixture seeds the grant for the fixture repo
/// through the real EF model after the API has migrated.</para>
/// </summary>
public sealed class GiteaFullStackFixture(int autonomyLevel = 100) : IAsyncDisposable
{
    public GiteaContainerFixture Gitea { get; } = new();

    public PostgreSqlContainer ControlPlaneDb { get; private set; } = null!;
    public PostgreSqlContainer AppDb { get; private set; } = null!;

    private Process? _api;
    private StreamWriter? _log;
    private string _apiLogPath = string.Empty;

    /// <summary>Host-side base URL of the running Tamma.Api.</summary>
    public string ApiBaseUrl { get; private set; } = string.Empty;

    /// <summary>The callback URL Gitea's webhooks deliver to (container →
    /// host gateway → the API process).</summary>
    public string PublicBaseUrl { get; private set; } = string.Empty;

    public string OwnerToken { get; private set; } = string.Empty;
    private readonly string _jwtSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string EngineApiKey { get; } = ApiKeyHasher.NewKey();
    public Guid TenantId { get; } = Guid.NewGuid();
    private readonly byte[] _tenantKek = RandomNumberGenerator.GetBytes(32);

    public HttpClient CreateEngineClient()
    {
        var client = new HttpClient { BaseAddress = new Uri(ApiBaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Authorization = new("ApiKey", EngineApiKey);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", TenantId.ToString());
        return client;
    }

    public bool IsReady { get; private set; }
    public string NotReadyReason { get; private set; } = "StartAsync has not run";

    /// <summary>The GitHub-shaped env keys scrubbed from the API child
    /// process — asserted by the zero-GitHub-configuration test.</summary>
    public IReadOnlyList<string> ScrubbedGitHubEnvKeys => _scrubbedGitHubKeys;
    private readonly List<string> _scrubbedGitHubKeys = new();

    /// <summary>
    /// Engine-driven E2E (2026-08-13) — extra environment applied to the API
    /// child process AFTER the built-ins (so an entry here can also override).
    /// The engine fixture points the API's Elsa client at its launched engine.
    /// Populate BEFORE <see cref="StartAsync"/>.
    /// </summary>
    public IDictionary<string, string> ExtraApiEnvironment { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public async Task StartAsync(CancellationToken ct = default)
    {
        try
        {
            // ── 1. containers (parallel) ──────────────────────────────
            ControlPlaneDb = new PostgreSqlBuilder()
                .WithImage("postgres:17-alpine")
                .WithDatabase("tamma_e2e_cp").WithUsername("tamma").WithPassword("tamma")
                .Build();
            AppDb = new PostgreSqlBuilder()
                .WithImage("postgres:17-alpine")
                .WithDatabase("tamma_e2e_app").WithUsername("tamma").WithPassword("tamma")
                .Build();

            await Task.WhenAll(
                ControlPlaneDb.StartAsync(ct),
                AppDb.StartAsync(ct),
                Gitea.StartAsync(ct)).ConfigureAwait(false);

            // ── 1b. tenant-schema migrations on the app DB ────────────
            // 2026-08-13 (engine-driven E2E): the API's SYSTEM STORE
            // (SystemStoreDbContextFactory — conventions, document instances,
            // domain events, …) rides ConnectionStrings:TammaAppDb, but NOTHING
            // in API startup migrates the Tenant schema onto it — deployment
            // does that once, operator-side (AdminTenantMigrationEndpoints /
            // `dotnet ef database update`). Without this, ConventionStoreSeeder
            // fails at boot ("relation \"conventions\" does not exist") and
            // every /api/conventions/resolve 500s. The fixture plays the
            // operator: apply the Tenant migrations before the API boots so
            // its seeders find the tables.
            {
                var tenantOptions = new DbContextOptionsBuilder<TenantDbContext>()
                    .UseNpgsql(AppDb.GetConnectionString(), npgsql =>
                        npgsql.MigrationsHistoryTable("__TenantMigrationsHistory"))
                    .Options;
                await using var tenantDb = new TenantDbContext(tenantOptions);
                await tenantDb.Database.MigrateAsync(ct).ConfigureAwait(false);
            }

            // ── 2. launch the real Tamma.Api as a host process ────────
            var apiDll = LocateApiDll();
            var port = FreeTcpPort();
            ApiBaseUrl = $"http://localhost:{port}";
            PublicBaseUrl = $"http://host.docker.internal:{port}";
            _apiLogPath = Path.Combine(Path.GetTempPath(), $"tamma-e2e-api-{port}.log");

            var psi = new ProcessStartInfo("dotnet", $"\"{apiDll}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(apiDll)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };

            // Zero GitHub configuration — scrub anything GitHub-shaped the
            // parent environment might carry, and record what was scrubbed.
            foreach (var key in psi.Environment.Keys
                         .Where(k => k.StartsWith("GITHUB", StringComparison.OrdinalIgnoreCase)
                                     || k.StartsWith("GitHub__", StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                _scrubbedGitHubKeys.Add(key);
                psi.Environment.Remove(key);
            }

            psi.Environment["TAMMA_PRESERVE_DB"] = "1";
            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            // 0.0.0.0 so the container-gateway leg (webhooks) can connect.
            psi.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{port}";
            psi.Environment["ConnectionStrings__DefaultConnection"] = ControlPlaneDb.GetConnectionString();
            psi.Environment["ConnectionStrings__TammaDb"] = ControlPlaneDb.GetConnectionString();
            psi.Environment["ConnectionStrings__TammaAppDb"] = AppDb.GetConnectionString();
            psi.Environment["OpenSearch__Enabled"] = "false";
            psi.Environment["TenantConnectionPool__MaxEntries"] = "8";
            psi.Environment["ConnectionStrings__ControlPlane"] = ControlPlaneDb.GetConnectionString();
            psi.Environment["Jwt__Secret"] = _jwtSecret;
            psi.Environment["Cranl__EncryptionKey"] = Convert.ToBase64String(_tenantKek);
            psi.Environment["TAMMA_SECRET_STORE_KEK_PRIMARY"] = "1:" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

            psi.Environment["Tamma__PublicBaseUrl"] = PublicBaseUrl;

            // Engine-driven E2E (2026-08-13) — caller-supplied extras, applied
            // LAST so they may extend or override the built-ins above.
            foreach (var (key, value) in ExtraApiEnvironment)
            {
                psi.Environment[key] = value;
            }

            _api = FixtureHost.Start(psi, _log = new StreamWriter(_apiLogPath) { AutoFlush = true });

            // Startup = self-migration (wipe + recreate) + seeds + Kestrel.
            await WaitForApiHealthyAsync(TimeSpan.FromMinutes(4), ct).ConfigureAwait(false);

            // ── 3. seed the repo-grant row the mediation guard requires ──
            await SeedRepoGrantAsync(ct).ConfigureAwait(false);

            IsReady = true;
            NotReadyReason = string.Empty;
        }
        catch (Exception ex)
        {
            NotReadyReason = $"{ex.GetType().Name}: {ex.Message}";
            IsReady = false;
        }
    }

    /// <summary>A ControlPlaneDbContext over the CP container — for seed +
    /// DCB-event / webhook-delivery assertions through the real EF model.</summary>
    public ControlPlaneDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(ControlPlaneDb.GetConnectionString())
            .Options;
        return new ControlPlaneDbContext(options);
    }

    public TenantDbContext CreateTenantDbContext()
        => new(new DbContextOptionsBuilder<TenantDbContext>().UseNpgsql(AppDb.GetConnectionString()).Options, TenantId);

    public string ApiLogTail(int maxChars = 4000)
    {
        try
        {
            if (!File.Exists(_apiLogPath)) return "(no api log)";
            var text = File.ReadAllText(_apiLogPath);
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
        catch (Exception ex)
        {
            return $"(api log unreadable: {ex.Message})";
        }
    }

    public async Task RestoreFixtureDatabasesAsync()
    {
        // Both callers are stopped. The two isolated containers retain their original
        // databases under a checkpoint name until fixture teardown.
        _api!.Kill(entireProcessTree: true);
        await _api.WaitForExitAsync();
        await Task.WhenAll(RestoreAsync(ControlPlaneDb, "tamma_e2e_cp"), RestoreAsync(AppDb, "tamma_e2e_app"));
        var info = _api.StartInfo;
        _api.Dispose();
        _api = FixtureHost.Start(info, _log!);
        await WaitForApiHealthyAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
    }

    private static async Task RestoreAsync(PostgreSqlContainer container, string database)
    {
        async Task Run(params string[] args)
        {
            var result = await container.ExecAsync(args);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Fixture database restore failed at {args[0]}: {result.Stderr}");
        }

        await Run("pg_dump", "-U", "tamma", "-Fc", "-f", "/tmp/checkpoint.dump", database);
        await Run("createdb", "-U", "tamma", database + "_restored");
        await Run("pg_restore", "-U", "tamma", "--exit-on-error", "-d", database + "_restored", "/tmp/checkpoint.dump");
        // Preserve connection-string and encrypted route identity when switching copies.
        await Run("psql", "-U", "tamma", "-d", "postgres", "-v", "ON_ERROR_STOP=1",
            "-c", $"ALTER DATABASE {database} WITH ALLOW_CONNECTIONS false",
            "-c", $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname='{database}'",
            "-c", $"ALTER DATABASE {database} RENAME TO {database}_checkpoint",
            "-c", $"ALTER DATABASE {database}_restored RENAME TO {database}");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_api is { HasExited: false })
            {
                _api.Kill(entireProcessTree: true);
                _api.WaitForExit(10_000);
            }
            _api?.Dispose();
            _log?.Dispose();
        }
        catch { /* best effort */ }

        await Gitea.DisposeAsync().ConfigureAwait(false);
        if (ControlPlaneDb is not null) await ControlPlaneDb.DisposeAsync().ConfigureAwait(false);
        if (AppDb is not null) await AppDb.DisposeAsync().ConfigureAwait(false);
    }

    // ── internals ─────────────────────────────────────────────────────

    private async Task WaitForApiHealthyAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_api is { HasExited: true })
            {
                throw new InvalidOperationException(
                    $"Tamma.Api exited during startup (code {_api.ExitCode}). Log tail:\n{ApiLogTail()}");
            }
            try
            {
                using var resp = await http.GetAsync($"{ApiBaseUrl}/health", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return;
                last = new Exception($"/health answered HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                last = ex;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Tamma.Api did not become healthy within {timeout.TotalSeconds}s. Log tail:\n{ApiLogTail()}",
            last);
    }

    private async Task SeedRepoGrantAsync(CancellationToken ct)
    {
        await using var db = CreateDbContext();
        // The cabinet and reveal-token store have independent migration histories.
        await using var cabinet = new SecretsDbContext(new DbContextOptionsBuilder<SecretsDbContext>()
            .UseNpgsql(ControlPlaneDb.GetConnectionString(), pg => pg.MigrationsHistoryTable("__SecretStoreMigrationsHistory")).Options);
        await cabinet.Database.MigrateAsync(ct);
        await using var reveal = new SecretRevealDbContext(new DbContextOptionsBuilder<SecretRevealDbContext>()
            .UseNpgsql(ControlPlaneDb.GetConnectionString(), pg => pg.MigrationsHistoryTable("__SecretRevealMigrationsHistory")).Options);
        await reveal.Database.MigrateAsync(ct);
        var now = DateTime.UtcNow;
        var tenant = db.Tenants.Add(new Tenant
        {
            Id = TenantId, Name = "Gitea fixture", Slug = "gitea-fixture", CreatedAt = now, UpdatedAt = now
        });
        tenant.Property("Status").CurrentValue = "active";
        tenant.Property("EncryptedConnectionString").CurrentValue =
            AesGcmConnectionStringDecryptor.EncryptWithKey(AppDb.GetConnectionString(), _tenantKek);
        tenant.Property("KekVersion").CurrentValue = (short)1;
        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid(), TenantId = TenantId, Scope = "service", OwnerId = "engine", Label = "fixture-engine",
            KeyPrefix = ApiKeyHasher.Prefix(EngineApiKey),
            KeyHash = ApiKeyHasher.HashArgon2(EngineApiKey),
            CreatedAt = DateTime.UtcNow
        });
        var owner = new User { Id = Guid.NewGuid(), Email = "owner@e2e.local" };
        db.Users.Add(owner);
        db.TenantMemberships.Add(new TenantMembership { UserId = owner.Id, TenantId = TenantId, Role = "owner" });
        var installationId = Guid.NewGuid();
        db.GitHubInstallations.Add(new Tamma.Data.Entities.GitHubInstallation
        {
            Id = installationId,
            InstallationId = 0,          // no GitHub App — grant-registry row only
            AccountLogin = Gitea.OwnerLogin,
            AccountType = "User",
            AppId = 0,
            Permissions = "{}",
            TenantId = TenantId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        db.GitHubInstallationRepos.Add(new Tamma.Data.Entities.GitHubInstallationRepo
        {
            Id = Guid.NewGuid(),
            InstallationEntityId = installationId,
            RepoId = 1,
            Owner = Gitea.OwnerLogin,
            Name = Gitea.RepoName,
            RepoFullName = $"{Gitea.OwnerLogin}/{Gitea.RepoName}",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Jwt:Secret"] = _jwtSecret }).Build();
        using var client = new HttpClient { BaseAddress = new Uri(ApiBaseUrl) };
        OwnerToken = new JwtService(config).GenerateAccessToken(owner, TenantId, "owner");
        client.DefaultRequestHeaders.Authorization = new("Bearer", OwnerToken);
        using var install = await client.PostAsJsonAsync("/api/onboarding/install", new
        {
            kind = "gitea", baseUrl = Gitea.BaseUrl, credentialPlaintext = Gitea.BotToken,
            externalId = "1" // The first repository on this fresh Gitea instance.
        }, ct);
        install.EnsureSuccessStatusCode();

        await using var appDb = CreateTenantDbContext();
        appDb.AcceptanceRulesOverrides.Add(new AcceptanceRulesOverride
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CreatedAt = now, UpdatedAt = now,
            RulesJson = AcceptanceRulesJson.Serialize(AcceptanceDefaults.Rules with { AutonomyLevel = autonomyLevel })
        });
        await appDb.SaveChangesAsync(ct);
    }

    private static int FreeTcpPort()
    {
        var listener = TcpListener.Create(0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Locate the built Tamma.Api.dll next to this repo checkout —
    /// same configuration as the test build first, then the other one. The
    /// CI job builds the solution before running this suite.</summary>
    private static string LocateApiDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
        {
            dir = dir.Parent;
        }
        if (dir is null)
        {
            throw new InvalidOperationException(
                "could not locate Tamma.sln above the test bin directory");
        }

        var configs = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}")
            ? new[] { "Release", "Debug" }
            : new[] { "Debug", "Release" };
        foreach (var config in configs)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "Tamma.Api", "bin", config, "net8.0", "Tamma.Api.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException(
            $"Tamma.Api.dll not found under {dir.FullName}/src/Tamma.Api/bin — build the solution first "
            + "(the E2E vehicle runs the real API binary)");
    }
}
