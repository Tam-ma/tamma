using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// Pins what <see cref="UserRepository.ReclaimUnverifiedAccountForGitHubAsync"/>
/// discards when a never-verified email/password account is handed to the
/// GitHub user who proved they own the email.
/// </summary>
[TestFixture]
public class UserRepositoryReclaimTests
{
    private DbContextOptions<ControlPlaneDbContext> _options = null!;
    private ControlPlaneDbContext _db = null!;
    private UserRepository _repo = null!;

    [SetUp]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ControlPlaneDbContext(_options);
        _repo = new UserRepository(_db);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public async Task Reclaim_DropsPasswordTokensAndSessions_AndStoresGitHubIdentity()
    {
        var user = await SeedUserAsync(emailVerified: false);
        var other = await SeedUserAsync(emailVerified: true, email: "bob@example.com");
        _db.RefreshTokens.AddRange(
            new RefreshToken { UserId = user.Id, TokenHash = "a", ExpiresAt = DateTime.UtcNow.AddDays(1) },
            new RefreshToken { UserId = user.Id, TokenHash = "b", ExpiresAt = DateTime.UtcNow.AddDays(1) },
            new RefreshToken { UserId = other.Id, TokenHash = "c", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        _db.PasswordResetTokens.Add(
            new PasswordResetToken { UserId = user.Id, TokenHash = "r", ExpiresAt = DateTime.UtcNow.AddHours(1) });
        await _db.SaveChangesAsync();

        var revoked = await _repo.ReclaimUnverifiedAccountForGitHubAsync(user.Id, 4242, "alice", Acceptance(user.Id));

        revoked.Should().Be(2);
        _db.ChangeTracker.Clear();
        var after = await _db.Users.SingleAsync(u => u.Id == user.Id);
        after.PasswordHash.Should().BeNull();
        after.EmailVerified.Should().BeTrue();
        after.EmailVerificationTokenHash.Should().BeNull();
        after.EmailVerificationExpiresAt.Should().BeNull();
        after.AuthMethod.Should().Be("github");
        after.GitHubId.Should().Be(4242);
        after.GitHubLogin.Should().Be("alice");
        after.DisplayName.Should().Be("alice", "the display name was chosen by whoever registered");

        (await _db.RefreshTokens.Where(t => t.UserId == user.Id).ToListAsync())
            .Should().OnlyContain(t => t.RevokedAt != null
                && t.RevokedReason == RefreshTokenRevokedReasons.PasswordReset);
        (await _db.RefreshTokens.SingleAsync(t => t.UserId == other.Id)).RevokedAt.Should().BeNull();
        (await _db.PasswordResetTokens.SingleAsync(t => t.UserId == user.Id)).ConsumedAt.Should().NotBeNull();
        (await _db.PlatformEvents.SingleAsync()).Should().Match<PlatformEvent>(e =>
            e.UserId == user.Id && e.Type == Tamma.Api.Services.Legal.LegalAcceptance.EventType,
            "the new owner's acceptance is saved with the reclaim");
    }

    [Test]
    public async Task Reclaim_LeavesAVerifiedAccountAlone()
    {
        var user = await SeedUserAsync(emailVerified: true);

        var revoked = await _repo.ReclaimUnverifiedAccountForGitHubAsync(user.Id, 4242, "alice", Acceptance(user.Id));

        revoked.Should().BeNull();
        _db.ChangeTracker.Clear();
        var after = await _db.Users.SingleAsync(u => u.Id == user.Id);
        after.PasswordHash.Should().Be("registrants-hash");
        after.GitHubId.Should().BeNull();
        after.AuthMethod.Should().Be("email");
        (await _db.PlatformEvents.AnyAsync()).Should().BeFalse("nothing was reclaimed, so nothing was accepted");
    }

    /// <summary>
    /// The caller loaded the row earlier on the same context; another request
    /// verified it since. The decision must use what the database holds now.
    /// </summary>
    [Test]
    public async Task Reclaim_UsesCurrentDatabaseState_NotTheTrackedCopy()
    {
        var user = await SeedUserAsync(emailVerified: false);
        var tracked = await _repo.GetByEmailAsync(user.Email);
        tracked!.EmailVerified.Should().BeFalse();

        await using (var other = new ControlPlaneDbContext(_options))
        {
            await new UserRepository(other).SetEmailVerifiedAsync(user.Id);
        }

        var revoked = await _repo.ReclaimUnverifiedAccountForGitHubAsync(user.Id, 4242, "alice", Acceptance(user.Id));

        revoked.Should().BeNull();
        await using var check = new ControlPlaneDbContext(_options);
        var after = await check.Users.SingleAsync(u => u.Id == user.Id);
        after.PasswordHash.Should().Be("registrants-hash");
        after.GitHubId.Should().BeNull();
    }

    private static PlatformEvent Acceptance(Guid userId) => Tamma.Api.Services.Legal.LegalAcceptance.BuildEvent(
        userId, Tamma.Api.Services.Legal.LegalAcceptance.MethodGitHub,
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), DateTime.UtcNow);

    private async Task<User> SeedUserAsync(bool emailVerified, string email = "alice@example.com")
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = "registrants-hash",
            DisplayName = "chosen by registrant",
            AuthMethod = "email",
            EmailVerified = emailVerified,
            EmailVerificationTokenHash = emailVerified ? null : "pending",
            EmailVerificationExpiresAt = emailVerified ? null : DateTime.UtcNow.AddHours(24),
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }
}
