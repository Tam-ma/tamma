using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Authorization;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Accounts;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Accounts;

/// <summary>
/// GDPR audit B3/B4 — account erasure removes personal data (not just a
/// soft-delete) and the account/organization exports return the data.
/// </summary>
[TestFixture]
public class AccountErasureAndExportTests
{
    private IServiceScope _scope = null!;
#pragma warning disable NUnit1032 // disposed with _scope
    private ControlPlaneDbContext _db = null!;
#pragma warning restore NUnit1032
    private IUserRepository _users = null!;
    private ITenantRepository _tenants = null!;
    private ITenantMembershipRepository _members = null!;

    [SetUp]
    public async Task Setup()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _scope = ApiTestFixture.Factory.Services.CreateScope();
        _db = _scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        _users = _scope.ServiceProvider.GetRequiredService<IUserRepository>();
        _tenants = _scope.ServiceProvider.GetRequiredService<ITenantRepository>();
        _members = _scope.ServiceProvider.GetRequiredService<ITenantMembershipRepository>();
    }

    [TearDown]
    public void TearDown() => _scope?.Dispose();

    private IAccountErasureService Erasure => _scope.ServiceProvider.GetRequiredService<IAccountErasureService>();
    private IAccountExportService Export => _scope.ServiceProvider.GetRequiredService<IAccountExportService>();

    private async Task<User> NewUser(string email, string role = "user") => await _users.CreateAsync(new User
    {
        Email = email,
        DisplayName = "Some Person",
        AvatarUrl = "https://avatars.example/p.png",
        PasswordHash = "hash",
        GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
        GitHubLogin = "someperson",
        EmailVerificationTokenHash = "vhash",
        Settings = """{"theme":"dark"}""",
        PlatformRole = role,
    });

    private async Task<Tenant> NewTenant(Guid ownerId) => await _tenants.CreateAsync(new Tenant
    {
        Name = "Org",
        Slug = $"o-{Guid.NewGuid():N}"[..12],
        Type = "org",
        OwnerId = ownerId,
    });

    [Test]
    public async Task Erase_RemovesPersonalData_EndsAccess_AndScrubsEvents()
    {
        var user = await NewUser("erase-me@example.com");
        var other = await NewUser("owner@example.com");
        var tenant = await NewTenant(other.Id);
        await _members.AddAsync(tenant.Id, other.Id, "owner");
        await _members.AddAsync(tenant.Id, user.Id, "member");
        await _scope.ServiceProvider.GetRequiredService<IRefreshTokenRepository>()
            .CreateAsync(user.Id, "rt-hash", DateTime.UtcNow.AddDays(1));
        _db.ApiKeys.Add(new ApiKey
        {
            Scope = "user", OwnerId = user.Id.ToString(), KeyHash = "kh", KeyPrefix = "tm_x", Label = "k",
        });
        _db.UserInvites.Add(new UserInvite
        {
            TenantId = tenant.Id, Email = "Erase-Me@example.com", InviteTokenHash = "ih",
            InvitedBy = other.Id, ExpiresAt = DateTime.UtcNow.AddDays(1),
        });
        _db.PlatformEvents.Add(new PlatformEvent
        {
            Type = "USER.LOGIN.SUCCESS",
            UserId = user.Id,
            Tags = $$"""{"userId":"{{user.Id}}","actorEmail":"erase-me@example.com","actorIp":"203.0.113.9"}""",
            Data = """{"userAgent":"Mozilla","nested":{"email":"erase-me@example.com"},"ok":true}""",
        });
        await _db.SaveChangesAsync();

        var result = await Erasure.EraseAsync(user.Id, user.Id, "test");

        result.Erased.Should().BeTrue();
        _db.ChangeTracker.Clear();
        var row = await _db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id);
        row.Email.Should().Be(AccountErasureService.ErasedEmail(user.Id));
        row.DisplayName.Should().BeNull();
        row.AvatarUrl.Should().BeNull();
        row.PasswordHash.Should().BeNull();
        row.GitHubId.Should().BeNull();
        row.GitHubLogin.Should().BeNull();
        row.EmailVerificationTokenHash.Should().BeNull();
        row.Settings.Should().Be("{}");
        row.IsActive.Should().BeFalse();
        row.DeletedAt.Should().NotBeNull();

        (await _members.GetRoleAsync(tenant.Id, user.Id)).Should().BeNull();
        (await _db.RefreshTokens.Where(t => t.UserId == user.Id).AllAsync(t => t.RevokedAt != null)).Should().BeTrue();
        (await _db.ApiKeys.Where(k => k.OwnerId == user.Id.ToString()).AllAsync(k => k.RevokedAt != null)).Should().BeTrue();
        (await _db.UserInvites.IgnoreQueryFilters().AnyAsync(i => i.TenantId == tenant.Id)).Should().BeFalse();

        var events = await _db.PlatformEvents.Where(e => e.UserId == user.Id).ToListAsync();
        events.Should().Contain(e => e.Type == "USER.ERASED.SUCCESS");
        foreach (var e in events)
        {
            (e.Tags + e.Data).Should().NotContain("erase-me@example.com")
                .And.NotContain("203.0.113.9").And.NotContain("Mozilla");
        }
        var login = events.Single(e => e.Type == "USER.LOGIN.SUCCESS");
        JsonNode.Parse(login.Tags)!["userId"]!.GetValue<string>().Should().Be(user.Id.ToString());
        JsonNode.Parse(login.Data)!["ok"]!.GetValue<bool>().Should().BeTrue();

        // The address can sign up again.
        (await _users.GetByEmailAsync("erase-me@example.com")).Should().BeNull();
    }

    [Test]
    public async Task Erase_IsRefused_WhenSoleOwnerOfOrgWithOtherMembers()
    {
        var user = await NewUser("owner-solo@example.com");
        var member = await NewUser("member@example.com");
        var tenant = await NewTenant(user.Id);
        await _members.AddAsync(tenant.Id, user.Id, "owner");
        await _members.AddAsync(tenant.Id, member.Id, "member");

        var result = await Erasure.EraseAsync(user.Id, user.Id, "test");

        result.Erased.Should().BeFalse();
        result.BlockingTenants.Select(t => t.TenantId).Should().Equal(tenant.Id);
        _db.ChangeTracker.Clear();
        var row = await _db.Users.SingleAsync(u => u.Id == user.Id);
        row.Email.Should().Be("owner-solo@example.com");
        row.DeletedAt.Should().BeNull();
    }

    [Test]
    public async Task Erase_RequestsPurge_OfOrgsWhereUserIsTheOnlyMember()
    {
        var user = await NewUser("alone@example.com");
        var tenant = await NewTenant(user.Id);
        await _members.AddAsync(tenant.Id, user.Id, "owner");

        var result = await Erasure.EraseAsync(user.Id, user.Id, "test");

        result.Erased.Should().BeTrue();
        result.TenantsQueuedForDeletion.Should().Equal(tenant.Id);
        _db.ChangeTracker.Clear();
        var state = await _db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant.Id)
            .Select(t => new
            {
                Status = EF.Property<string?>(t, "Status"),
                Requested = EF.Property<DateTime?>(t, "DeleteRequestedAt"),
            })
            .SingleAsync();
        state.Status.Should().Be("deleting");
        state.Requested.Should().NotBeNull();
        (await _db.PlatformEvents.AnyAsync(e => e.Type == "TENANT.DELETE.REQUESTED" && e.TenantId == tenant.Id))
            .Should().BeTrue();
    }

    [Test]
    public async Task DeleteMe_RequiresEmailConfirmation()
    {
        var user = await NewUser("confirm@example.com");
        var result = await AccountEndpoints.DeleteMe(
            new DeleteAccountRequest("wrong@example.com"), PrincipalFor(user.Id), new DefaultHttpContext(), _users, Erasure);
        (await Status(result)).Should().Be(StatusCodes.Status400BadRequest);
        (await _users.GetByIdAsync(user.Id))!.DeletedAt.Should().BeNull();
    }

    [Test]
    public async Task DeleteMe_RefusesPlatformAdmins()
    {
        var user = await NewUser("ops@example.com", "platform_admin");
        var result = await AccountEndpoints.DeleteMe(
            new DeleteAccountRequest("ops@example.com"), PrincipalFor(user.Id), new DefaultHttpContext(), _users, Erasure);
        (await Status(result)).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task DeleteMe_ErasesTheCaller()
    {
        var user = await NewUser("bye@example.com");
        var result = await AccountEndpoints.DeleteMe(
            new DeleteAccountRequest(" BYE@example.com "), PrincipalFor(user.Id), new DefaultHttpContext(), _users, Erasure);
        (await Status(result)).Should().Be(StatusCodes.Status200OK);
        _db.ChangeTracker.Clear();
        (await _db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id)).Email
            .Should().Be(AccountErasureService.ErasedEmail(user.Id));
    }

    [Test]
    public async Task ExportMe_ReturnsAccountData_WithoutSecrets()
    {
        var user = await NewUser("export@example.com");
        var tenant = await NewTenant(user.Id);
        await _members.AddAsync(tenant.Id, user.Id, "owner");
        _db.PlatformEvents.Add(new PlatformEvent { Type = "USER.LOGIN.SUCCESS", UserId = user.Id });
        await _db.SaveChangesAsync();

        var (status, body) = await Run(await AccountEndpoints.ExportMe(PrincipalFor(user.Id), new DefaultHttpContext(), Export));

        status.Should().Be(StatusCodes.Status200OK);
        var doc = JsonNode.Parse(body)!;
        doc["kind"]!.GetValue<string>().Should().Be("tamma.account-export");
        doc["user"]!["email"]!.GetValue<string>().Should().Be("export@example.com");
        doc["user"]!["gitHubLogin"]!.GetValue<string>().Should().Be("someperson");
        doc["organizations"]!.AsArray().Should().ContainSingle();
        doc["platformEvents"]!.AsArray().Should().Contain(e => e!["type"]!.GetValue<string>() == "USER.LOGIN.SUCCESS");
        body.Should().NotContain("passwordHash").And.NotContain("\"hash\"").And.NotContain("vhash");
    }

    [Test]
    public async Task ExportOrg_IsAdminOnly_AndListsMembers()
    {
        var owner = await NewUser("org-owner@example.com");
        var tenant = await NewTenant(owner.Id);
        await _members.AddAsync(tenant.Id, owner.Id, "owner");

        var memberCtx = new DefaultHttpContext();
        memberCtx.Items[RequireTenantMembershipFilter.TenantRoleItemKey] = "member";
        (await Status(await AccountEndpoints.ExportOrg(tenant.Id, memberCtx, Export)))
            .Should().Be(StatusCodes.Status403Forbidden);

        var ownerCtx = new DefaultHttpContext();
        ownerCtx.Items[RequireTenantMembershipFilter.TenantRoleItemKey] = "owner";
        var (status, body) = await Run(await AccountEndpoints.ExportOrg(tenant.Id, ownerCtx, Export));
        status.Should().Be(StatusCodes.Status200OK);
        var doc = JsonNode.Parse(body)!;
        doc["organization"]!["id"]!.GetValue<Guid>().Should().Be(tenant.Id);
        doc["members"]!.AsArray().Select(m => m!["email"]!.GetValue<string>()).Should().Equal("org-owner@example.com");
    }

    [Test]
    public async Task Erase_ScrubsTenantEventsAndOutbox_AndFailedSignIns()
    {
        var user = await NewUser("member+x@example.com");
        var owner = await NewUser("owner-x@example.com");
        var tenant = await NewTenant(owner.Id);
        await ApiTestFixture.ProvisionTenantAsync(tenant.Id);
        await _members.AddAsync(tenant.Id, owner.Id, "owner");
        await _members.AddAsync(tenant.Id, user.Id, "member");

        var tenantDbs = _scope.ServiceProvider.GetRequiredService<Tamma.Data.Abstractions.ITenantDbContextFactory>();
        await using (var tdb = await tenantDbs.CreateAsync(tenant.Id))
        {
            tdb.DomainEvents.AddRange(
                new DomainEvent
                {
                    Type = "ISSUE.COMMENTED.SUCCESS", TenantId = tenant.Id,
                    Tags = $$"""{"userId":"{{user.Id}}","actorEmail":"member+x@example.com"}""",
                    Data = """{"ip":"198.51.100.7","issue":42}""",
                },
                new DomainEvent
                {
                    Type = "TENANT.MEMBER_INVITED.SUCCESS", TenantId = tenant.Id,
                    Tags = $$"""{"userId":"{{owner.Id}}"}""",
                    Data = """{"email":"member+x@example.com","role":"member"}""",
                },
                new DomainEvent
                {
                    // The same address as System.Text.Json writes it ('+' escaped).
                    Type = "TENANT.MEMBER_INVITED.SUCCESS", TenantId = tenant.Id,
                    Tags = $$"""{"userId":"{{owner.Id}}"}""",
                    Data = """{"invitedEmail":"member\u002Bx@example.com","role":"member"}""",
                });
            tdb.EmailOutbox.Add(new EmailOutboxMessage
            {
                TenantId = tenant.Id, UserId = user.Id, Template = "welcome", ToAddress = "member+x@example.com",
                Subject = "Hi", HtmlBody = "<p>Hi</p>", TextBody = "Hi", FromAddress = "noreply@tamma.dev",
            });
            await tdb.SaveChangesAsync();
        }
        _db.PlatformEvents.Add(new PlatformEvent
        {
            Type = "AUTH.LOGIN.FAILURE", UserId = null,
            Tags = """{"actorEmail":"member+x@example.com","ip":"198.51.100.7"}""",
        });
        await _db.SaveChangesAsync();

        (await Erasure.EraseAsync(user.Id, user.Id, "test")).Erased.Should().BeTrue();

        await using (var tdb = await tenantDbs.CreateAsync(tenant.Id))
        {
            var texts = (await tdb.DomainEvents.ToListAsync()).Select(e => e.Tags + e.Data).ToList();
            texts.Should().HaveCount(3);
            texts.Should().NotContain(t => t.Contains("member+x@example.com") || t.Contains("member\\u002Bx") || t.Contains("198.51.100.7"));
            texts.Should().Contain(t => t.Contains("\"issue\": 42") || t.Contains("\"issue\":42"));
            (await tdb.EmailOutbox.AnyAsync()).Should().BeFalse();
        }
        _db.ChangeTracker.Clear();
        var failure = await _db.PlatformEvents.SingleAsync(e => e.Type == "AUTH.LOGIN.FAILURE");
        failure.Tags.Should().NotContain("member+x@example.com").And.NotContain("198.51.100.7");
    }

    [Test]
    public async Task Erase_EndsTheSessionAtOnce()
    {
        var user = await NewUser("gate@example.com");
        var gate = _scope.ServiceProvider.GetRequiredService<Tamma.Api.Auth.IAccountStatusGate>();
        // Prime the gate's 30s "allowed" cache, as a request would.
        (await gate.CheckAsync(user.Id)).Refused.Should().BeFalse();

        await Erasure.EraseAsync(user.Id, user.Id, "test");

        (await gate.CheckAsync(user.Id)).Refused.Should().BeTrue();
    }

    [Test]
    public async Task ExportMe_IncludesTenantRows_AndHidesOtherPeoplesDetails()
    {
        var user = await NewUser("subject@example.com");
        var tenant = await NewTenant(user.Id);
        await ApiTestFixture.ProvisionTenantAsync(tenant.Id);
        await _members.AddAsync(tenant.Id, user.Id, "owner");
        var tenantDbs = _scope.ServiceProvider.GetRequiredService<Tamma.Data.Abstractions.ITenantDbContextFactory>();
        await using (var tdb = await tenantDbs.CreateAsync(tenant.Id))
        {
            tdb.DomainEvents.Add(new DomainEvent
            {
                Type = "ISSUE.CREATED.SUCCESS", TenantId = tenant.Id, Tags = $$"""{"userId":"{{user.Id}}"}""",
            });
            await tdb.SaveChangesAsync();
        }
        _db.Users.Single(u => u.Id == user.Id).Settings = """{"theme":"dark","anthropicApiKey":"sk-not-real"}""";
        await _db.SaveChangesAsync();

        var doc = (await Export.ExportUserAsync(user.Id))!;

        var org = doc["organizations"]!.AsArray().Single()!;
        org["unavailable"].Should().BeNull();
        org["events"]!.AsArray().Should().ContainSingle();
        doc["user"]!["settings"]!["theme"]!.GetValue<string>().Should().Be("dark");
        doc.ToJsonString().Should().NotContain("sk-not-real");
    }

    [Test]
    public void Scrubber_RemovesPersonalKeysAtAnyDepth_AndLeavesIds()
    {
        var scrubbed = Tamma.Data.Crypto.EventPiiScrubber.Scrub("""{"userId":"u1","list":[{"email":"a@b.c"}],"ip":"1.2.3.4"}""");
        var node = JsonNode.Parse(scrubbed!)!;
        node["userId"]!.GetValue<string>().Should().Be("u1");
        node["ip"].Should().BeNull();
        node["list"]![0]!.AsObject().Should().BeEmpty();
        Tamma.Data.Crypto.EventPiiScrubber.Scrub("""{"userId":"u1"}""").Should().BeNull("nothing to change");
    }

    private static ClaimsPrincipal PrincipalFor(Guid userId) => new(new ClaimsIdentity(new[]
    {
        new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
    }, authenticationType: "Test"));

    private static async Task<int> Status(IResult result) => (await Run(result)).Status;

    private static async Task<(int Status, string Body)> Run(IResult result)
    {
        var ctx = new DefaultHttpContext { RequestServices = ApiTestFixture.Factory.Services };
        var stream = new MemoryStream();
        ctx.Response.Body = stream;
        await result.ExecuteAsync(ctx);
        return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }
}
