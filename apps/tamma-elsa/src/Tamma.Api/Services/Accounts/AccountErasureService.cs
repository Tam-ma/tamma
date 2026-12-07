using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.TenantStatus;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Accounts;

/// <summary>Outcome of <see cref="IAccountErasureService.EraseAsync"/>.</summary>
/// <param name="Erased">True when the account was erased.</param>
/// <param name="BlockingTenants">Organizations the user solely owns that still
/// have other members; ownership must move first. Empty when erased.</param>
/// <param name="TenantsQueuedForDeletion">Organizations the user was the only
/// member of; their full purge (DeleteTenantWorkflow) has been requested.</param>
public sealed record AccountErasureResult(
    bool Erased,
    IReadOnlyList<SoleOwnedTenant> BlockingTenants,
    IReadOnlyList<Guid> TenantsQueuedForDeletion);

/// <summary>
/// Erases a SaaS account (GDPR audit B3): the personal columns of the user
/// row are removed, not just soft-deleted.
/// </summary>
public interface IAccountErasureService
{
    Task<AccountErasureResult> EraseAsync(Guid userId, Guid actorUserId, string source, CancellationToken ct = default);
}

/// <summary>
/// <list type="number">
///   <item>Refuses (no change) when the user solely owns an organization that
///     still has other members.</item>
///   <item>Organizations where the user is the only member are flipped to
///     <c>deleting</c> and <c>TENANT.DELETE.REQUESTED</c> is emitted, so
///     <c>DeleteTenantWorkflow</c> purges them.</item>
///   <item>Ends every session and API key, removes memberships, team
///     memberships, password-reset tokens and pending invites to the address.</item>
///   <item>Replaces the email with <c>deleted-&lt;id&gt;@deleted.invalid</c> and
///     clears name, avatar, password hash, GitHub id and login, verification
///     token and settings; marks the row deleted and inactive.</item>
///   <item>Emits <c>USER.ERASED.SUCCESS</c> (ids only) to platform events.</item>
/// </list>
/// The user id stays, so events and audit rows that name it no longer lead
/// to a person.
/// </summary>
public sealed class AccountErasureService(
    ControlPlaneDbContext db,
    ITenantMembershipRepository memberships,
    IApiKeyRepository apiKeys,
    IRefreshTokenRepository refreshTokens,
    IPlatformEventPublisher publisher,
    ITenantStatusCache statusCache,
    ITenantConnectionResolver connectionResolver,
    ITenantStatusInvalidationBus invalidationBus,
    ITenantDbContextFactory tenantDbs,
    TimeProvider time,
    ILogger<AccountErasureService> logger) : IAccountErasureService
{
    public const string ErasedEmailDomain = "deleted.invalid";
    public const string RevokedReason = RefreshTokenRevokedReasons.LogoutAll;
    private const string Metadata = """{"workflowVersion":"1.0.0","eventSource":"system"}""";

    public static string ErasedEmail(Guid userId) => $"deleted-{userId:N}@{ErasedEmailDomain}";

    public async Task<AccountErasureResult> EraseAsync(
        Guid userId, Guid actorUserId, string source, CancellationToken ct = default)
    {
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new InvalidOperationException("User not found.");

        // Sole-owned organizations: delete the solo ones, refuse if any has other members.
        var soleOwned = await memberships.ListSoleOwnedTenantsAsync(userId);
        var blocking = new List<SoleOwnedTenant>();
        var solo = new List<Guid>();
        foreach (var t in soleOwned)
        {
            var others = await db.TenantMemberships
                .CountAsync(m => m.TenantId == t.TenantId && m.UserId != userId, ct);
            if (others > 0) blocking.Add(t); else solo.Add(t.TenantId);
        }
        if (blocking.Count > 0)
            return new AccountErasureResult(false, blocking, Array.Empty<Guid>());

        var now = time.GetUtcNow().UtcDateTime;
        var oldEmail = user.Email;

        foreach (var tenantId in solo)
            await RequestTenantDeletionAsync(tenantId, actorUserId, now, ct);

        // Organizations the user belonged to (read before memberships go).
        var memberOf = await db.TenantMemberships
            .Where(m => m.UserId == userId)
            .Select(m => m.TenantId)
            .ToListAsync(ct);

        await apiKeys.RevokeAllByOwnerAsync(userId.ToString());
        await refreshTokens.RevokeAllForUserAsync(userId, RevokedReason);
        await memberships.RemoveAllForUserAsync(userId);

        await db.PasswordResetTokens.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);
        await db.TeamMembers.Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);
        if (!string.IsNullOrEmpty(oldEmail))
        {
            var lower = oldEmail.ToLowerInvariant();
            await db.UserInvites.IgnoreQueryFilters()
                .Where(i => i.Email != null && i.Email.ToLower() == lower)
                .ExecuteDeleteAsync(ct);
        }

        user.Email = ErasedEmail(userId);
        user.DisplayName = null;
        user.AvatarUrl = null;
        user.PasswordHash = null;
        user.GitHubId = null;
        user.GitHubLogin = null;
        user.EmailVerified = false;
        user.EmailVerificationTokenHash = null;
        user.EmailVerificationExpiresAt = null;
        user.Settings = "{}";
        user.TenantId = null;
        user.IsActive = false;
        user.LastActiveAt = null;
        user.DeletedAt ??= now;
        user.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await ScrubPlatformEventsAsync(userId, ct);
        foreach (var tenantId in memberOf.Except(solo))
            await ScrubTenantEventsAsync(tenantId, userId, ct);

        await publisher.AppendAndPublishAsync(new PlatformEvent
        {
            Type = "USER.ERASED.SUCCESS",
            TenantId = null,
            UserId = userId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["userId"] = userId.ToString("D"),
                ["actorUserId"] = actorUserId.ToString("D"),
                ["source"] = source,
            }),
            Metadata = Metadata,
            Data = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["erasedAt"] = now,
                ["tenantsQueuedForDeletion"] = solo.Select(id => id.ToString("D")).ToList(),
            }),
            CreatedAt = now,
        }, CancellationToken.None);

        return new AccountErasureResult(true, Array.Empty<SoleOwnedTenant>(), solo);
    }

    /// <summary>Strips email/IP/user agent from the user's platform events.</summary>
    private async Task ScrubPlatformEventsAsync(Guid userId, CancellationToken ct)
    {
        var events = await db.PlatformEvents.Where(e => e.UserId == userId).ToListAsync(ct);
        foreach (var e in events)
        {
            if (EventPiiScrubber.Scrub(e.Tags) is { } t) e.Tags = t;
            if (EventPiiScrubber.Scrub(e.Data) is { } d) e.Data = d;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Strips email/IP/user agent from a tenant's events tagged with the
    /// user. A tenant store that can't be reached is logged and skipped;
    /// per-user encryption keys (crypto-shredding) cover what is left.
    /// </summary>
    private async Task ScrubTenantEventsAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        try
        {
            await using var tdb = await tenantDbs.CreateAsync(tenantId, ct);
            var id = userId.ToString("D");
            var byUser = $"{{\"userId\":\"{id}\"}}";
            var byActor = $"{{\"actorUserId\":\"{id}\"}}";
            var events = await tdb.DomainEvents
                .Where(e => EF.Functions.JsonContains(e.Tags, byUser) || EF.Functions.JsonContains(e.Tags, byActor))
                .ToListAsync(ct);
            foreach (var e in events)
            {
                if (EventPiiScrubber.Scrub(e.Tags) is { } t) e.Tags = t;
                if (EventPiiScrubber.Scrub(e.Data) is { } d) e.Data = d;
            }
            await tdb.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Account erasure: could not scrub events in tenant {TenantId}", tenantId);
        }
    }

    private async Task RequestTenantDeletionAsync(Guid tenantId, Guid actorUserId, DateTime now, CancellationToken ct)
    {
        var tenant = await db.Tenants.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant is null || tenant.DeletedAt is not null) return;
        var status = (string?)db.Entry(tenant).Property("Status").CurrentValue;
        if (string.Equals(status, "deleting", StringComparison.OrdinalIgnoreCase)) return;

        db.Entry(tenant).Property("Status").CurrentValue = "deleting";
        db.Entry(tenant).Property("DeleteRequestedAt").CurrentValue = (DateTime?)now;
        tenant.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        statusCache.Invalidate(tenantId);
        await connectionResolver.EvictAsync(tenantId, ct);
        await invalidationBus.PublishAsync(tenantId, ct);

        await publisher.AppendAndPublishAsync(new PlatformEvent
        {
            Type = "TENANT.DELETE.REQUESTED",
            TenantId = tenantId,
            UserId = actorUserId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["tenantId"] = tenantId.ToString("D"),
                ["userId"] = actorUserId.ToString("D"),
                ["source"] = "account-delete",
            }),
            Metadata = Metadata,
            Data = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["requestedAt"] = now,
                ["source"] = "account-delete",
            }),
            CreatedAt = now,
        }, CancellationToken.None);
    }
}
