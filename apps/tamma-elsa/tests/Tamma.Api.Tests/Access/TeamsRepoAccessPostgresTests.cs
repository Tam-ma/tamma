using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Access;

/// <summary>
/// Story 39-20 (AC2 / AC7) — Docker Testcontainers PostgreSQL integration suite
/// proving:
/// <list type="number">
///   <item><b>Migration &amp; constraints (<c>AddTeamsAndRepoAccess</c>):</b>
///     CHECK constraints reject invalid access levels, visibilities, and team
///     roles; grantee XOR rejects both-set and neither-set; unique indexes
///     dedupe; GitHub repo grandfather backfill seeds <c>Visibility='tenant'</c>.</item>
///   <item><b>Two scoping models parity (AC7):</b>
///     SaaS (one tenant, two teams with disjoint restricted repos, one workflow
///     initiated by Team A member on Team B's repo) AND Single-user (sole owner,
///     zero teams, personal tenant) evaluated through the exact same
///     <see cref="TaskAudienceResolver"/> with zero mode branching.</item>
/// </list>
/// </summary>
[TestFixture]
[Category("Integration")]
public class TeamsRepoAccessPostgresTests
{
    private PostgreSqlContainer _postgres = null!;
    private DbContextOptions<ControlPlaneDbContext> _options = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:16-alpine")
            .WithDatabase("tamma_cp_access_test")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
        await _postgres.StartAsync();

        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(_postgres.GetConnectionString(), npgsql =>
                npgsql.MigrationsHistoryTable("__ControlPlaneMigrationsHistory"));
        ControlPlaneDbContext.ConfigureControlPlaneWarnings(builder);
        _options = builder.Options;

        await using var db = new ControlPlaneDbContext(_options);
        await db.Database.MigrateAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _postgres.DisposeAsync();
    }

    private ControlPlaneDbContext NewDb() => new(_options);

    [Test]
    public async Task Migration_enforces_checks_xor_uniques_and_backfills_github_repos_as_tenant_visible()
    {
        // 1. Seed a tenant, user, github_installation + github_installation_repo and re-run backfill SQL
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var installId = Guid.NewGuid();

        await using (var db = NewDb())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", Slug = $"acme-{tenantId:N}"[..24], Type = "org" });
            db.Users.Add(new User { Id = userId, GitHubId = Random.Shared.NextInt64(100_000, 999_999_999), DisplayName = $"u-{userId:N}"[..20], Email = $"{userId:N}@test.local", Role = "member" });
            db.GitHubInstallations.Add(new GitHubInstallation
            {
                Id = installId, InstallationId = Random.Shared.NextInt64(100_000, 999_999_999),
                AccountLogin = "acme", AccountType = "Organization", TenantId = tenantId,
            });
            db.GitHubInstallationRepos.Add(new GitHubInstallationRepo
            {
                Id = Guid.NewGuid(), InstallationEntityId = installId, RepoId = 777001,
                Owner = "acme", Name = "legacy-app", RepoFullName = "acme/legacy-app", IsActive = true,
            });
            await db.SaveChangesAsync();

            // Run the exact idempotent backfill SQL from AddTeamsAndRepoAccess.Up()
            await db.Database.ExecuteSqlRawAsync(@"
INSERT INTO repositories (""Id"", ""TenantId"", ""PlatformKind"", ""RepoFullName"", ""ExternalId"", ""Visibility"", ""CreatedAt"", ""UpdatedAt"")
SELECT gen_random_uuid(), i.""TenantId"", 'github', r.""RepoFullName"", r.""RepoId""::text, 'tenant', now(), now()
FROM github_installation_repos r
INNER JOIN github_installations i ON i.""Id"" = r.""InstallationEntityId""
WHERE i.""TenantId"" IS NOT NULL AND r.""IsActive"" = true
ON CONFLICT (""TenantId"", ""PlatformKind"", ""RepoFullName"") DO NOTHING;");
        }

        Guid repoId;
        await using (var db = NewDb())
        {
            var backfilled = await db.RegisteredRepos.SingleAsync(r => r.TenantId == tenantId && r.RepoFullName == "acme/legacy-app");
            backfilled.Visibility.Should().Be("tenant", "AC2 grandfather clause seeds existing repos as tenant-visible");
            backfilled.PlatformKind.Should().Be("github");
            backfilled.ExternalId.Should().Be("777001");
            repoId = backfilled.Id;
        }

        // 2. CHECK constraint rejects bad visibility
        await using (var db = NewDb())
        {
            db.RegisteredRepos.Add(new RegisteredRepo
            {
                Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = "github",
                RepoFullName = "acme/bad-vis", Visibility = "public",
            });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        // 3. CHECK constraint rejects bad access level
        await using (var db = NewDb())
        {
            db.RepoAccessGrants.Add(new RepoAccessGrant
            {
                Id = Guid.NewGuid(), RepositoryId = repoId, UserId = userId, AccessLevel = "root",
            });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        // 4. Grantee XOR CHECK rejects neither set AND both set
        await using (var db = NewDb())
        {
            db.RepoAccessGrants.Add(new RepoAccessGrant
            {
                Id = Guid.NewGuid(), RepositoryId = repoId, UserId = null, TeamId = null, AccessLevel = "read",
            });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        Guid teamId;
        await using (var db = NewDb())
        {
            var team = new Team { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Alpha", DefaultMemberRole = "member" };
            db.Teams.Add(team);
            await db.SaveChangesAsync();
            teamId = team.Id;
        }

        await using (var db = NewDb())
        {
            db.RepoAccessGrants.Add(new RepoAccessGrant
            {
                Id = Guid.NewGuid(), RepositoryId = repoId, UserId = userId, TeamId = teamId, AccessLevel = "read",
            });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        // 5. Unique NULLS NOT DISTINCT rejects duplicate user grant on same repo
        await using (var db = NewDb())
        {
            db.RepoAccessGrants.Add(new RepoAccessGrant
            {
                Id = Guid.NewGuid(), RepositoryId = repoId, UserId = userId, TeamId = null, AccessLevel = "read",
            });
            await db.SaveChangesAsync();
        }
        await using (var db = NewDb())
        {
            db.RepoAccessGrants.Add(new RepoAccessGrant
            {
                Id = Guid.NewGuid(), RepositoryId = repoId, UserId = userId, TeamId = null, AccessLevel = "admin",
            });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }
    }

    [Test]
    public async Task Repository_names_are_compared_without_case_and_the_restricted_row_decides()
    {
        var tenantId = Guid.NewGuid();
        var member = Guid.NewGuid();
        await using (var db = NewDb())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", Slug = $"acme-{tenantId:N}"[..24], Type = "org" });
            db.Users.Add(new User { Id = member, GitHubId = Random.Shared.NextInt64(100_000, 999_999_999), DisplayName = $"u-{member:N}"[..20], Email = $"{member:N}@test.local", Role = "member" });
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.NewGuid(), TenantId = tenantId, UserId = member, Role = "member" });
            db.RegisteredRepos.AddRange(
                new RegisteredRepo { Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = "github", RepoFullName = "acme/vault", Visibility = "tenant" },
                new RegisteredRepo { Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = "github", RepoFullName = "Acme/Vault", Visibility = "restricted" },
                new RegisteredRepo { Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = "github", RepoFullName = "Acme/Web", Visibility = "tenant" });
            await db.SaveChangesAsync();
        }

        await using var query = NewDb();
        var repos = new RepoAccessRepository(query);
        (await repos.ListByNameAsync(tenantId, "ACME/VAULT")).Should().HaveCount(2);
        (await repos.ListByNameAsync(tenantId, "acme/web")).Should().ContainSingle().Which.RepoFullName.Should().Be("Acme/Web");

        var resolver = new TaskAudienceResolver(repos, new TenantMembershipRepository(query), new UserRepoScopeCache(TimeProvider.System));
        foreach (var name in new[] { "acme/vault", "Acme/Vault", "ACME/VAULT" })
        {
            (await resolver.CanSeeAsync(member, new TaskRef(tenantId, null, name, null))).Should().BeFalse(name);
            (await resolver.CanSeeAsync(member, new TaskRef(tenantId, null, null, $"{name}#7"))).Should().BeFalse(name);
        }
        (await resolver.CanSeeAsync(member, new TaskRef(tenantId, null, "ACME/web", null))).Should().BeTrue();
    }

    private async Task<Guid> SeedTenantAsync(params RegisteredRepo[] repos)
    {
        var tenantId = Guid.NewGuid();
        await using var db = NewDb();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", Slug = $"acme-{tenantId:N}"[..24], Type = "org" });
        foreach (var repo in repos)
        {
            repo.Id = Guid.NewGuid();
            repo.TenantId = tenantId;
            repo.PlatformKind = "github";
            db.RegisteredRepos.Add(repo);
        }
        await db.SaveChangesAsync();
        return tenantId;
    }

    private async Task<RepoConnection> ConnectAsync(Guid tenantId, string id, string name, string? former = null)
    {
        await using var db = NewDb();
        return await new RepoAccessRepository(db).ConnectRepoAsync(tenantId, "github", id, name, former);
    }

    private async Task<List<RegisteredRepo>> ReposAsync(Guid tenantId)
    {
        await using var db = NewDb();
        return await db.RegisteredRepos.AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.RepoFullName).ToListAsync();
    }

    [Test]
    public async Task A_renamed_or_transferred_repository_keeps_its_row_and_its_restriction()
    {
        var vault = new RegisteredRepo { RepoFullName = "Acme/Vault", ExternalId = "901", Visibility = "restricted" };
        var tenantId = await SeedTenantAsync(vault);

        (await ConnectAsync(tenantId, "901", "acme/safe")).Should().Match<RepoConnection>(c => !c.Added && c.RenamedFrom == "Acme/Vault");
        (await ConnectAsync(tenantId, "901", "other/safe")).RenamedFrom.Should().Be("acme/safe");
        (await ConnectAsync(tenantId, "901", "other/safe")).RenamedFrom.Should().BeNull("nothing changed");

        var row = (await ReposAsync(tenantId)).Should().ContainSingle().Subject;
        row.Id.Should().Be(vault.Id);
        row.RepoFullName.Should().Be("other/safe");
        row.Visibility.Should().Be("restricted");
        row.OtherNames.Should().Equal("acme/vault", "acme/safe");
        await using var db = NewDb();
        (await new RepoAccessRepository(db).ListByNameAsync(tenantId, "ACME/vault")).Should().ContainSingle().Which.Id.Should().Be(vault.Id);
    }

    [Test]
    public async Task A_row_without_an_id_is_found_by_the_former_name_or_the_name()
    {
        var tenantId = await SeedTenantAsync(
            new RegisteredRepo { RepoFullName = "acme/old", Visibility = "restricted" },
            new RegisteredRepo { RepoFullName = "Acme/Same", Visibility = "restricted" });

        await ConnectAsync(tenantId, "911", "acme/new", "acme/old");
        await ConnectAsync(tenantId, "912", "acme/same");
        (await ConnectAsync(tenantId, "913", "acme/first")).Added.Should().BeTrue();

        (await ReposAsync(tenantId)).Select(r => (r.RepoFullName, r.ExternalId, r.Visibility)).Should().BeEquivalentTo(
            [("acme/new", "911", "restricted"), ("acme/same", "912", "restricted"), ("acme/first", "913", "tenant")]);
    }

    [Test]
    public async Task A_reused_name_belongs_to_the_new_repository_and_stays_restricted_for_the_old_one()
    {
        var vault = new RegisteredRepo { RepoFullName = "acme/vault", ExternalId = "921", Visibility = "restricted" };
        var tenantId = await SeedTenantAsync(vault);

        (await ConnectAsync(tenantId, "922", "acme/vault")).Added.Should().BeTrue();
        await using (var db = NewDb())
            (await new RepoAccessRepository(db).ListByNameAsync(tenantId, "acme/vault")).Should().HaveCount(2);

        // The rename of the first one arrives late.
        await ConnectAsync(tenantId, "921", "acme/safe", "acme/vault");
        var rows = await ReposAsync(tenantId);
        rows.Select(r => (r.RepoFullName, r.ExternalId, r.Visibility)).Should().BeEquivalentTo(
            [("acme/safe", "921", "restricted"), ("acme/vault", "922", "tenant")]);
        rows.Single(r => r.ExternalId == "921").OtherNames.Should().Equal("acme/vault");
    }

    [Test]
    public async Task Renames_at_the_same_time_keep_every_earlier_name()
    {
        for (var round = 0; round < 5; round++)
        {
            var tenantId = await SeedTenantAsync(new RegisteredRepo { RepoFullName = "acme/n0", ExternalId = "941", Visibility = "restricted" });
            var names = Enumerable.Range(1, 8).Select(n => $"acme/n{n}").ToList();

            await Task.WhenAll(names.Select(name => Task.Run(() => ConnectAsync(tenantId, "941", name))));

            var row = (await ReposAsync(tenantId)).Should().ContainSingle().Subject;
            row.OtherNames.Append(row.RepoFullName).Should().BeEquivalentTo(names.Append("acme/n0"));
        }
    }

    [Test]
    public async Task First_registrations_at_the_same_time_make_one_row()
    {
        for (var round = 0; round < 5; round++)
        {
            var tenantId = await SeedTenantAsync();
            await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() => ConnectAsync(tenantId, "951", $"acme/m{n}"))));
            (await ReposAsync(tenantId)).Should().ContainSingle().Which.ExternalId.Should().Be("951");
        }
    }

    [Test]
    public async Task Registering_by_hand_with_a_known_id_finds_the_same_row()
    {
        var tenantId = await SeedTenantAsync(new RegisteredRepo { RepoFullName = "acme/vault", ExternalId = "955", Visibility = "restricted" });
        await using var db = NewDb();

        await new RepoAccessRepository(db).UpsertRepoAsync(tenantId, "github", "acme/safe", "955", "tenant");

        var row = (await ReposAsync(tenantId)).Should().ContainSingle().Subject;
        (row.RepoFullName, row.Visibility).Should().Be(("acme/safe", "restricted"));
    }

    [Test]
    public async Task One_repository_id_has_one_row_in_an_organization()
    {
        var seed = () => SeedTenantAsync(
            new RegisteredRepo { RepoFullName = "acme/a", ExternalId = "961" }, new RegisteredRepo { RepoFullName = "acme/b", ExternalId = "961" });
        await seed.Should().ThrowAsync<DbUpdateException>();

        // Rows without an id are not affected, and neither is another organization.
        await SeedTenantAsync(new RegisteredRepo { RepoFullName = "acme/a" }, new RegisteredRepo { RepoFullName = "acme/b" }, new RegisteredRepo { RepoFullName = "acme/c", ExternalId = "962" });
        await SeedTenantAsync(new RegisteredRepo { RepoFullName = "acme/c", ExternalId = "962" });
    }

    /// <summary>Runs the migration on rows written before it, in a database of its own.</summary>
    [Test]
    public async Task The_migration_merges_duplicates_and_registers_what_is_connected()
    {
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseNpgsql(
            new Npgsql.NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "before_other_names" }.ConnectionString,
            npgsql => npgsql.MigrationsHistoryTable("__ControlPlaneMigrationsHistory"));
        ControlPlaneDbContext.ConfigureControlPlaneWarnings(builder);
        await using var db = new ControlPlaneDbContext(builder.Options);
        var migrator = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
            .GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db.Database);
        await migrator.MigrateAsync("AddKeptSystemPrompts");

        var tenantId = Guid.NewGuid();
        var people = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        // The tables are older than the model here, so each row names only the columns they had then.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO tenants ("Id", "Name", "Slug", "Type") VALUES ({tenantId}, 'Acme', {$"acme-{tenantId:N}"[..24]}, 'org')
            """);
        foreach (var person in people)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO users ("Id", "GitHubId", "DisplayName", "Email", "EmailVerified", "Role")
                VALUES ({person}, {Random.Shared.NextInt64(100_000, 999_999_999)}, {$"u-{person:N}"[..20]}, {$"{person:N}@test.local"}, false, 'member')
                """);
        var install = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO github_installations ("Id", "InstallationId", "AccountLogin", "AccountType", "AppId", "TenantId")
            VALUES ({install}, 970, 'acme', 'Organization', 0, {tenantId})
            """);
        foreach (var (id, name, active) in new[]
                 {
                     (971L, "missing", true), (972L, "by-name", true), (973L, "after", true), (974L, "inactive", false), (975L, "reused", true),
                 })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO github_installation_repos ("Id", "InstallationEntityId", "RepoId", "Owner", "Name", "RepoFullName", "IsActive")
                VALUES ({Guid.NewGuid()}, {install}, {id}, 'acme', {name}, {$"acme/{name}"}, {active})
                """);

        async Task<Guid> Repo(string name, string? externalId, string visibility)
        {
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO repositories ("Id", "TenantId", "PlatformKind", "RepoFullName", "ExternalId", "Visibility")
                VALUES ({id}, {tenantId}, 'github', {name}, {externalId}, {visibility})
                """);
            return id;
        }
        Task<int> Grant(Guid repo, Guid person, string level) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO repo_access_grants ("Id", "RepositoryId", "UserId", "AccessLevel") VALUES ({Guid.NewGuid()}, {repo}, {person}, {level})
            """);

        await Repo("Acme/By-Name", null, "restricted");
        await Repo("acme/before", "973", "restricted");
        await Repo("acme/reused", "976", "restricted");
        // The same repository twice: both restricted.
        var (one, two) = (await Repo("acme/one", "977", "restricted"), await Repo("acme/two", "977", "restricted"));
        await Grant(one, people[0], "contribute");
        await Grant(two, people[0], "read");
        await Grant(one, people[1], "read");
        await Grant(two, people[2], "read");
        // The same repository twice: one restricted.
        var (open, closed) = (await Repo("acme/open", "978", "tenant"), await Repo("acme/closed", "978", "restricted"));
        await Grant(open, people[0], "admin");
        await Grant(closed, people[1], "read");

        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();

        var rows = await db.RegisteredRepos.AsNoTracking().Include(r => r.Grants).Where(r => r.TenantId == tenantId).ToListAsync();
        RegisteredRepo Of(string id) => rows.Single(r => r.ExternalId == id);
        rows.Select(r => (r.ExternalId, r.Visibility)).Should().BeEquivalentTo(
        [
            ("971", "tenant"), ("972", "restricted"), ("973", "restricted"), ("975", "tenant"),
            ("976", "restricted"), ("977", "restricted"), ("978", "restricted"),
        ]);
        Of("971").RepoFullName.Should().Be("acme/missing");
        Of("972").RepoFullName.Should().BeEquivalentTo("acme/by-name");
        Of("973").RepoFullName.Should().Be("acme/after");
        Of("973").OtherNames.Should().Equal("acme/before");
        Of("975").RepoFullName.Should().Be("acme/reused");
        Of("976").OtherNames.Should().Equal("acme/reused");
        Of("977").OtherNames.Append(Of("977").RepoFullName).Should().BeEquivalentTo("acme/one", "acme/two");
        Of("977").Grants.Select(g => (g.UserId, g.AccessLevel)).Should().BeEquivalentTo([((Guid?)people[0], "read")]);
        Of("978").OtherNames.Append(Of("978").RepoFullName).Should().BeEquivalentTo("acme/open", "acme/closed");
        Of("978").Grants.Select(g => (g.UserId, g.AccessLevel)).Should().BeEquivalentTo([((Guid?)people[1], "read")]);
    }

    [Test]
    public async Task SaaS_two_teams_disjoint_restricted_repos_and_SingleUser_sole_owner_share_same_resolver()
    {
        // ── SaaS scenario: 1 tenant, 2 teams (A & B), disjoint restricted repos,
        //    shared workflow initiated by Team A member (alice) on Team B's repo.
        var saasTenant = Guid.NewGuid();
        var alice = Guid.NewGuid();    // Team A member + workflow initiator on repo B
        var bob = Guid.NewGuid();      // Team A member (NOT initiator, NO grant on repo B)
        var charlie = Guid.NewGuid();  // Team B member (team grant on repo B)
        var owner = Guid.NewGuid();    // Tenant owner (admin everywhere)

        // ── Single-user scenario: personal tenant, sole owner, zero teams, tenant-visible repo.
        var personalTenant = Guid.NewGuid();
        var soleOwner = Guid.NewGuid();

        Guid repoAId, repoBId, personalRepoId;

        await using (var db = NewDb())
        {
            db.Tenants.AddRange(
                new Tenant { Id = saasTenant, Name = "SaaS Org", Slug = $"saas-{saasTenant:N}"[..24], Type = "org" },
                new Tenant { Id = personalTenant, Name = "Personal", Slug = $"solo-{personalTenant:N}"[..24], Type = "personal" });

            foreach (var (uid, name) in new[]
            {
                (alice, "alice"), (bob, "bob"), (charlie, "charlie"), (owner, "owner"), (soleOwner, "solo"),
            })
            {
                db.Users.Add(new User
                {
                    Id = uid,
                    GitHubId = Random.Shared.NextInt64(100_000, 999_999_999),
                    DisplayName = $"{name}-{uid:N}"[..20],
                    Email = $"{name}-{uid:N}@test.local",
                    Role = "member",
                });
            }

            db.TenantMemberships.AddRange(
                new TenantMembership { Id = Guid.NewGuid(), TenantId = saasTenant, UserId = alice, Role = "member" },
                new TenantMembership { Id = Guid.NewGuid(), TenantId = saasTenant, UserId = bob, Role = "member" },
                new TenantMembership { Id = Guid.NewGuid(), TenantId = saasTenant, UserId = charlie, Role = "member" },
                new TenantMembership { Id = Guid.NewGuid(), TenantId = saasTenant, UserId = owner, Role = "owner" },
                new TenantMembership { Id = Guid.NewGuid(), TenantId = personalTenant, UserId = soleOwner, Role = "owner" });

            var teamA = new Team { Id = Guid.NewGuid(), TenantId = saasTenant, Name = "Team A" };
            var teamB = new Team { Id = Guid.NewGuid(), TenantId = saasTenant, Name = "Team B" };
            db.Teams.AddRange(teamA, teamB);

            db.TeamMembers.AddRange(
                new TeamMember { Id = Guid.NewGuid(), TeamId = teamA.Id, UserId = alice, Role = "maintainer" },
                new TeamMember { Id = Guid.NewGuid(), TeamId = teamA.Id, UserId = bob, Role = "member" },
                new TeamMember { Id = Guid.NewGuid(), TeamId = teamB.Id, UserId = charlie, Role = "member" });

            var repoA = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = saasTenant, PlatformKind = "github", RepoFullName = "saas/repo-a", Visibility = "restricted" };
            var repoB = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = saasTenant, PlatformKind = "github", RepoFullName = "saas/repo-b", Visibility = "restricted" };
            var personalRepo = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = personalTenant, PlatformKind = "github", RepoFullName = "solo/my-app", Visibility = "tenant" };
            db.RegisteredRepos.AddRange(repoA, repoB, personalRepo);

            db.RepoAccessGrants.AddRange(
                new RepoAccessGrant { Id = Guid.NewGuid(), RepositoryId = repoA.Id, TeamId = teamA.Id, AccessLevel = "contribute" },
                new RepoAccessGrant { Id = Guid.NewGuid(), RepositoryId = repoB.Id, TeamId = teamB.Id, AccessLevel = "contribute" });

            await db.SaveChangesAsync();
            repoAId = repoA.Id;
            repoBId = repoB.Id;
            personalRepoId = personalRepo.Id;
        }

        await using var queryDb = NewDb();
        var resolver = new TaskAudienceResolver(
            new RepoAccessRepository(queryDb),
            new TenantMembershipRepository(queryDb),
            new UserRepoScopeCache(TimeProvider.System));

        // ── Assert SaaS visibility & audience for Alice's task on Team B's restricted repo
        var taskOnRepoB = new TaskRef(saasTenant, InitiatorUserId: alice, RepoKey: "saas/repo-b", IssueId: "saas/repo-b#42", RepositoryId: repoBId);

        (await resolver.CanSeeAsync(alice, taskOnRepoB)).Should().BeTrue("initiator sees their workflow even on Team B's repo");
        (await resolver.CanSeeAsync(charlie, taskOnRepoB)).Should().BeTrue("Team B member sees repo B via team grant");
        (await resolver.CanSeeAsync(owner, taskOnRepoB)).Should().BeTrue("tenant owner sees all tenant repos");
        (await resolver.CanSeeAsync(bob, taskOnRepoB)).Should().BeFalse("Team A non-initiator sees nothing on Team B's restricted repo");
        (await resolver.CanSeeAsync(soleOwner, taskOnRepoB)).Should().BeFalse("foreign tenant user sees nothing");

        var audienceB = await resolver.EligibleAudienceAsync(taskOnRepoB, "member");
        audienceB.Select(m => m.UserId).Should().Equal(alice, owner, charlie);
        audienceB[0].Basis.Should().Be(TaskAudienceResolver.BasisInitiator);
        audienceB[1].Basis.Should().Be(TaskAudienceResolver.BasisRepoAccess);
        audienceB[2].Basis.Should().Be(TaskAudienceResolver.BasisRepoAccess);

        // ── Assert SaaS visibility on Repo A (Team A only + owner)
        var taskOnRepoA = new TaskRef(saasTenant, InitiatorUserId: null, RepoKey: "saas/repo-a", IssueId: "saas/repo-a#1", RepositoryId: repoAId);
        (await resolver.CanSeeAsync(alice, taskOnRepoA)).Should().BeTrue();
        (await resolver.CanSeeAsync(bob, taskOnRepoA)).Should().BeTrue();
        (await resolver.CanSeeAsync(charlie, taskOnRepoA)).Should().BeFalse();

        // ── Assert Single-user mode through the IDENTICAL resolver (zero teams, zero mode branch)
        var soloTask = new TaskRef(personalTenant, InitiatorUserId: null, RepoKey: "solo/my-app", IssueId: "solo/my-app#1", RepositoryId: personalRepoId);
        (await resolver.CanSeeAsync(soleOwner, soloTask)).Should().BeTrue();
        var soloAudience = await resolver.EligibleAudienceAsync(soloTask, "owner");
        soloAudience.Should().ContainSingle().Which.UserId.Should().Be(soleOwner);
    }
}
