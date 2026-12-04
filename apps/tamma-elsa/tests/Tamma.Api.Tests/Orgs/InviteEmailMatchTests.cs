using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Api.Dtos.Orgs;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Orgs;

/// <summary>
/// An invite can only be accepted by the account it was sent to: the caller's
/// email must be verified and, once normalised, equal the invite's. Anyone
/// else gets the same answer as for a token that does not exist. Runs on the
/// in-memory provider with real repositories, so it needs no shared host.
/// </summary>
[TestFixture]
public class InviteEmailMatchTests
{
    private const string GenericError = "Invalid or expired invite token";

    private ControlPlaneDbContext _db = null!;
    private InviteRepository _invites = null!;
    private TenantMembershipRepository _memberships = null!;
    private UserRepository _users = null!;
    private Mock<IEventRepository> _events = null!;
    private CapturingEmitter _emitter = null!;
    private Guid _tenantId;
    private Guid _inviterId;

    [SetUp]
    public void SetUp()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ControlPlaneDbContext(options);
        _invites = new InviteRepository(_db);
        _memberships = new TenantMembershipRepository(_db);
        _users = new UserRepository(_db);
        _events = new Mock<IEventRepository>();
        _emitter = new CapturingEmitter();
        _tenantId = Guid.NewGuid();
        _inviterId = Guid.NewGuid();
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public async Task TheInvitedAccount_Joins()
    {
        var user = await SeedUserAsync("alice@example.com");
        var (token, invite) = await SeedInviteAsync("alice@example.com", role: "admin");

        var (status, body) = await AcceptAsync(token, user.Id);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("role").GetString().Should().Be("admin");
        (await _memberships.GetRoleAsync(_tenantId, user.Id)).Should().Be("admin");
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().NotBeNull();

        var accepted = _emitter.Single(SensitiveActionCatalog.TenantInviteAccepted);
        accepted.Tags["outcome"].Should().Be("joined");
        accepted.Tags["userId"].Should().Be(user.Id.ToString("D"));
        accepted.Tags["inviteId"].Should().Be(invite.Id.ToString("D"));
        accepted.TenantId.Should().Be(_tenantId);
    }

    [Test]
    public async Task ADifferentSpellingOfTheSameAddress_StillMatches()
    {
        // Rows written before the shared normaliser may hold either spelling.
        var user = await SeedUserAsync("alice@example.com");
        var (token, invite) = await SeedInviteAsync("alice@example.com");
        await SetRawEmailsAsync(user.Id, " Alice@Example.COM ", invite.Id, "ALICE@example.com");

        var (status, _) = await AcceptAsync(token, user.Id);

        status.Should().Be(StatusCodes.Status200OK);
        (await _memberships.GetRoleAsync(_tenantId, user.Id)).Should().Be("member");
    }

    [Test]
    public async Task AnotherAccount_IsRefused_AndNothingChanges()
    {
        var other = await SeedUserAsync("mallory@example.com");
        var (token, invite) = await SeedInviteAsync("alice@example.com", role: "admin");

        var (status, body) = await AcceptAsync(token, other.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        (await _memberships.GetRoleAsync(_tenantId, other.Id)).Should().BeNull();
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().BeNull("the invite stays usable by its real recipient");
        (await _users.GetByIdAsync(other.Id))!.TenantId.Should().BeNull();
        _events.Verify(e => e.AppendAsync(It.IsAny<DomainEvent>()), Times.Never);

        var refused = _emitter.Single(SensitiveActionCatalog.TenantInviteAcceptRefused);
        refused.Tags["reason"].Should().Be("email_mismatch");
        refused.Tags["userId"].Should().Be(other.Id.ToString("D"));
        refused.Tags["inviteId"].Should().Be(invite.Id.ToString("D"));
        refused.TenantId.Should().Be(_tenantId);
        _emitter.Actions.Should().NotContain(a => a.Type == SensitiveActionCatalog.TenantInviteAccepted);
    }

    [Test]
    public async Task AnUnverifiedAccountWithTheInvitedAddress_IsRefused()
    {
        // Anyone can register an address they do not own; until it is
        // verified the account proves nothing about who reads that inbox.
        var squatter = await SeedUserAsync("alice@example.com", verified: false);
        var (token, invite) = await SeedInviteAsync("alice@example.com");

        var (status, body) = await AcceptAsync(token, squatter.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        (await _memberships.GetRoleAsync(_tenantId, squatter.Id)).Should().BeNull();
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().BeNull();
        _emitter.Single(SensitiveActionCatalog.TenantInviteAcceptRefused)
            .Tags["reason"].Should().Be("email_unverified");
    }

    [Test]
    public async Task ADeactivatedOrDeletedAccount_IsRefused_EvenWithTheInvitedAddress()
    {
        // The access-token check may still remember the account as allowed.
        var deactivated = await SeedUserAsync("alice@example.com");
        (await _db.Users.FirstAsync(u => u.Id == deactivated.Id)).IsActive = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var deleted = await SeedUserAsync("bob@example.com");
        await _users.SoftDeleteAsync(deleted.Id);
        _db.ChangeTracker.Clear();
        var (aliceToken, aliceInvite) = await SeedInviteAsync("alice@example.com");
        var (bobToken, _) = await SeedInviteAsync("bob@example.com");

        var forDeactivated = await AcceptRawAsync(aliceToken, deactivated.Id);
        var forDeleted = await AcceptRawAsync(bobToken, deleted.Id);
        var unknown = await AcceptRawAsync("no-such-token", deactivated.Id);

        forDeactivated.Should().Be(unknown);
        forDeleted.Should().Be(unknown);
        (await _memberships.GetRoleAsync(_tenantId, deactivated.Id)).Should().BeNull();
        (await _memberships.GetRoleAsync(_tenantId, deleted.Id)).Should().BeNull();
        (await ReloadAsync(aliceInvite.Id)).AcceptedAt.Should().BeNull();
        _emitter.Actions.Select(a => a.Tags["reason"])
            .Should().Equal("account_deactivated", "account_not_found", "unknown_token");
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("not-an-address")]
    public async Task AnInviteWithAnUnusableAddress_IsRefused(string stored)
    {
        var user = await SeedUserAsync("alice@example.com");
        var (token, invite) = await SeedInviteAsync("alice@example.com");
        await SetRawEmailsAsync(user.Id, stored, invite.Id, stored);

        var (status, body) = await AcceptAsync(token, user.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        (await _memberships.GetRoleAsync(_tenantId, user.Id)).Should().BeNull();
    }

    [Test]
    public async Task AnInviteWithNoAddress_IsRefusedForEveryone()
    {
        var user = await SeedUserAsync("alice@example.com");
        var (token, invite) = await SeedInviteAsync(null);

        var (status, body) = await AcceptAsync(token, user.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        (await _memberships.GetRoleAsync(_tenantId, user.Id)).Should().BeNull();
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().BeNull();
        _emitter.Single(SensitiveActionCatalog.TenantInviteAcceptRefused)
            .Tags["reason"].Should().Be("invite_without_email");
    }

    [Test]
    public async Task ACallerWithNoAccountRow_IsRefused()
    {
        var (token, _) = await SeedInviteAsync("alice@example.com");

        var (status, body) = await AcceptAsync(token, Guid.NewGuid());

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        _emitter.Single(SensitiveActionCatalog.TenantInviteAcceptRefused)
            .Tags["reason"].Should().Be("account_not_found");
    }

    [Test]
    public async Task AnotherAccount_GetsTheSameAnswer_WhateverStateTheInviteIsIn()
    {
        var other = await SeedUserAsync("mallory@example.com");
        var (pending, _) = await SeedInviteAsync("alice@example.com");
        var (expired, _) = await SeedInviteAsync("bob@example.com", expiresAt: DateTime.UtcNow.AddHours(-1));
        var (used, _) = await SeedInviteAsync("carol@example.com", acceptedAt: DateTime.UtcNow.AddHours(-1));

        var unknown = await AcceptRawAsync("no-such-token", other.Id);
        var blank = await AcceptRawAsync("  ", other.Id);

        foreach (var token in new[] { pending, expired, used })
        {
            var answer = await AcceptRawAsync(token, other.Id);
            answer.Should().Be(unknown, "the answer must not say whether the invite exists or what state it is in");
        }
        blank.Should().Be(unknown);
        unknown.Status.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task AnExistingMemberCannotUseSomeoneElsesInvite()
    {
        // The already-a-member shortcut used to answer 200 and burn the invite.
        var member = await SeedUserAsync("member@example.com");
        await _memberships.AddAsync(_tenantId, member.Id, "member");
        var (token, invite) = await SeedInviteAsync("alice@example.com", role: "admin");

        var (status, body) = await AcceptAsync(token, member.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("error").GetString().Should().Be(GenericError);
        (await _memberships.GetRoleAsync(_tenantId, member.Id)).Should().Be("member");
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().BeNull();
    }

    [Test]
    public async Task TheInvitedAccount_AlreadyAMember_IsToldSo()
    {
        var member = await SeedUserAsync("alice@example.com");
        await _memberships.AddAsync(_tenantId, member.Id, "member");
        var (token, invite) = await SeedInviteAsync("alice@example.com", role: "admin");

        var (status, body) = await AcceptAsync(token, member.Id);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("role").GetString().Should().Be("member", "an existing role is not changed by an invite");
        (await ReloadAsync(invite.Id)).AcceptedAt.Should().NotBeNull();
        _emitter.Single(SensitiveActionCatalog.TenantInviteAccepted)
            .Tags["outcome"].Should().Be("already_member");
    }

    [Test]
    public async Task TheInvitedAccount_IsToldWhenTheInviteIsExpiredOrUsed()
    {
        var user = await SeedUserAsync("alice@example.com");
        var (expired, _) = await SeedInviteAsync("alice@example.com", expiresAt: DateTime.UtcNow.AddHours(-1));
        var (used, _) = await SeedInviteAsync("alice@example.com", acceptedAt: DateTime.UtcNow.AddHours(-1));

        var (expiredStatus, expiredBody) = await AcceptAsync(expired, user.Id);
        var (usedStatus, usedBody) = await AcceptAsync(used, user.Id);

        expiredStatus.Should().Be(StatusCodes.Status400BadRequest);
        expiredBody.GetProperty("error").GetString().Should().Be("Invite has expired");
        usedStatus.Should().Be(StatusCodes.Status400BadRequest);
        usedBody.GetProperty("error").GetString().Should().Be("Invite has already been accepted");
        (await _memberships.GetRoleAsync(_tenantId, user.Id)).Should().BeNull();
        _emitter.Actions.Where(a => a.Type == SensitiveActionCatalog.TenantInviteAcceptRefused)
            .Select(a => a.Tags["reason"]).Should().Equal("expired", "already_accepted");
    }

    [Test]
    public async Task AnUnknownToken_IsRefused_WithAnEvent()
    {
        var user = await SeedUserAsync("alice@example.com");

        var (status, _) = await AcceptAsync("no-such-token", user.Id);

        status.Should().Be(StatusCodes.Status400BadRequest);
        var refused = _emitter.Single(SensitiveActionCatalog.TenantInviteAcceptRefused);
        refused.Tags["reason"].Should().Be("unknown_token");
        refused.Tags.Should().NotContainKey("inviteId");
        refused.TenantId.Should().BeNull();
    }

    [Test]
    public async Task AnAnonymousCaller_Gets401()
    {
        var (token, _) = await SeedInviteAsync("alice@example.com");

        var ctx = NewContext();
        var result = await OrgEndpoints.AcceptInvite(
            new AcceptInviteRequest(token), _invites, _memberships, _users, _events.Object, _emitter,
            new ClaimsPrincipal(new ClaimsIdentity()));
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Test]
    public async Task EventsCarryIdsAndOutcomesOnly()
    {
        var alice = await SeedUserAsync("alice@example.com");
        var mallory = await SeedUserAsync("mallory@example.com");
        var (token, invite) = await SeedInviteAsync("alice@example.com");

        await AcceptAsync(token, mallory.Id);
        await AcceptAsync("no-such-token", mallory.Id);
        await AcceptAsync(token, alice.Id);

        var dump = JsonSerializer.Serialize(_emitter.Actions);
        foreach (var secret in new[]
                 {
                     token, invite.InviteTokenHash, "no-such-token",
                     "alice@example.com", "mallory@example.com", "@example.com",
                 })
        {
            dump.Should().NotContain(secret, "audit events carry ids and outcomes only");
        }
        _emitter.Actions.Should().HaveCount(3);
    }

    [Test]
    public void BothEventsAreCatalogued()
    {
        SensitiveActionCatalog.ByCode.Should().ContainKey(SensitiveActionCatalog.TenantInviteAccepted);
        SensitiveActionCatalog.ByCode.Should().ContainKey(SensitiveActionCatalog.TenantInviteAcceptRefused);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<User> SeedUserAsync(string email, bool verified = true)
    {
        var user = await _users.CreateAsync(new User
        {
            Email = email,
            DisplayName = "Test",
            EmailVerified = verified,
        });
        _db.ChangeTracker.Clear();
        return user;
    }

    private async Task<(string Token, UserInvite Invite)> SeedInviteAsync(
        string? email, string role = "member", DateTime? expiresAt = null, DateTime? acceptedAt = null)
    {
        var token = "tok-" + Guid.NewGuid().ToString("N");
        var invite = await _invites.CreateAsync(new UserInvite
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Email = email,
            Role = role,
            InviteTokenHash = HashToken(token),
            InvitedBy = _inviterId,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddHours(72),
            AcceptedAt = acceptedAt,
        });
        _db.ChangeTracker.Clear();
        return (token, invite);
    }

    private async Task SetRawEmailsAsync(Guid userId, string userEmail, Guid inviteId, string inviteEmail)
    {
        (await _db.Users.FirstAsync(u => u.Id == userId)).Email = userEmail;
        (await _db.UserInvites.FirstAsync(i => i.Id == inviteId)).Email = inviteEmail;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<UserInvite> ReloadAsync(Guid inviteId)
    {
        _db.ChangeTracker.Clear();
        return await _db.UserInvites.AsNoTracking().FirstAsync(i => i.Id == inviteId);
    }

    private async Task<(int Status, JsonElement Body)> AcceptAsync(string token, Guid userId)
    {
        var (status, body) = await AcceptRawAsync(token, userId);
        return (status, JsonDocument.Parse(body).RootElement);
    }

    private async Task<(int Status, string Body)> AcceptRawAsync(string token, Guid userId)
    {
        var ctx = NewContext();
        var result = await OrgEndpoints.AcceptInvite(
            new AcceptInviteRequest(token), _invites, _memberships, _users, _events.Object, _emitter,
            PrincipalFor(userId));
        await result.ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    private static DefaultHttpContext NewContext() => new()
    {
        RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        Response = { Body = new MemoryStream() },
    };

    private static ClaimsPrincipal PrincipalFor(Guid userId) => new(new ClaimsIdentity(
        new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            // The token's own email claim is never what gets compared.
            new Claim(ClaimTypes.Email, "alice@example.com"),
        }, "Test"));

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private sealed class CapturingEmitter : ISensitiveActionEmitter
    {
        public List<SensitiveAction> Actions { get; } = new();

        public Task EmitAsync(SensitiveAction action, CancellationToken ct = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public SensitiveAction Single(string type) =>
            Actions.Should().ContainSingle(a => a.Type == type).Subject;
    }
}
