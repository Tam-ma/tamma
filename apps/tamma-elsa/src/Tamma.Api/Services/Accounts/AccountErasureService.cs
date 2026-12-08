using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tamma.Api.Auth;
using Tamma.Api.Services.TenantStatus;
using Tamma.Data;
using Tamma.Data.Crypto;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Accounts;

/// <summary>Outcome of <see cref="IAccountErasureService.EraseAsync"/>.</summary>
/// <param name="Erased">True when the account was erased.</param>
/// <param name="BlockingTenants">Organizations the user solely owns that still
/// have other members; ownership must move first. Empty when erased.</param>
/// <param name="TenantsQueuedForDeletion">Organizations the user was the only
/// member of that this call queued for the full purge (DeleteTenantWorkflow).</param>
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
///   <item>Refuses platform admins, and refuses (no change) when the user
///     solely owns an organization that still has other members.</item>
///   <item>In one control-plane transaction (user row locked): organizations
///     where the user is the only member go to <c>deleting</c> (their pending
///     invites dropped); sessions and API keys end; memberships, team
///     memberships, repo grants, reset tokens, invites to the address and
///     queued/sent emails to the user are removed; orgs the user owned on
///     paper get another owner; the user row's email becomes
///     <c>deleted-&lt;id&gt;@deleted.invalid</c> and name, avatar, password
///     hash, GitHub id/login, verification token and settings are cleared.</item>
///   <item>The sign-in gate is told at once, so the caller's token stops
///     working now, not when its cache expires.</item>
///   <item>Email/IP/user agent/GitHub id are stripped from the user's platform
///     events (including failed sign-ins recorded without a user id) and from
///     the events of the orgs they belonged to (including invites to them).</item>
///   <item>Only then: <c>TENANT.DELETE.REQUESTED</c> per queued org and
///     <c>USER.ERASED.SUCCESS</c> (ids only).</item>
/// </list>
/// The user id stays, so events and audit rows that name it no longer lead
/// to a person. <c>audit_records</c> are append-only; per-user encryption
/// keys cover them.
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
    IAccountStatusGate statusGate,
    TimeProvider time,
    ILogger<AccountErasureService> logger,
    Tamma.Data.Crypto.IDataKeyRing? keys = null) : IAccountErasureService
{
    public const string ErasedEmailDomain = "deleted.invalid";
    public const string RevokedReason = RefreshTokenRevokedReasons.LogoutAll;

    /// <summary>Tenant events read per page while scrubbing an erased user's details.</summary>
    public const int ScrubPageSize = 500;
    private const string Metadata = """{"workflowVersion":"1.0.0","eventSource":"system"}""";

    public static string ErasedEmail(Guid userId) => $"deleted-{userId:N}@{ErasedEmailDomain}";

    public async Task<AccountErasureResult> EraseAsync(
        Guid userId, Guid actorUserId, string source, CancellationToken ct = default)
    {
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new InvalidOperationException("User not found.");
        if (string.Equals(user.PlatformRole, "platform_admin", StringComparison.Ordinal))
            throw new InvalidOperationException("Platform admins cannot be erased; demote first.");

        var now = time.GetUtcNow().UtcDateTime;
        var oldEmail = user.Email;
        var oldLogin = user.GitHubLogin;
        List<Guid> queued;
        List<Guid> memberOf;

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Serialize concurrent erasures of the same account.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM users WHERE \"Id\" = {userId} FOR UPDATE", ct);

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
            {
                await tx.RollbackAsync(ct);
                return new AccountErasureResult(false, blocking, Array.Empty<Guid>());
            }

            queued = new List<Guid>();
            foreach (var tenantId in solo)
                if (await MarkTenantDeletingAsync(tenantId, now, ct)) queued.Add(tenantId);

            // Organizations the user belonged to (read before memberships go).
            memberOf = await db.TenantMemberships
                .Where(m => m.UserId == userId)
                .Select(m => m.TenantId)
                .ToListAsync(ct);

            // Orgs that still name the user as owner get another owner.
            var owned = await db.Tenants.IgnoreQueryFilters()
                .Where(t => t.OwnerId == userId && !solo.Contains(t.Id))
                .ToListAsync(ct);
            foreach (var t in owned)
            {
                t.OwnerId = await db.TenantMemberships
                    .Where(m => m.TenantId == t.Id && m.UserId != userId && m.Role == "owner")
                    .Select(m => (Guid?)m.UserId)
                    .FirstOrDefaultAsync(ct);
                t.UpdatedAt = now;
            }

            await apiKeys.RevokeAllByOwnerAsync(userId.ToString());
            await refreshTokens.RevokeAllForUserAsync(userId, RevokedReason);
            await memberships.RemoveAllForUserAsync(userId);

            await db.PasswordResetTokens.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);
            await db.TeamMembers.Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);
            await db.RepoAccessGrants.Where(g => g.UserId == userId).ExecuteDeleteAsync(ct);
            var lower = oldEmail.ToLowerInvariant();
            await db.UserInvites.IgnoreQueryFilters()
                .Where(i => i.Email != null && i.Email.ToLower() == lower)
                .ExecuteDeleteAsync(ct);
            await db.PlatformEmailOutbox
                .Where(m => m.UserId == userId || m.ToAddress.ToLower() == lower)
                .ExecuteDeleteAsync(ct);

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
            await tx.CommitAsync(ct);
        }

        // The caller's token stops working now.
        statusGate.MarkRefused(userId);

        // Crypto-shredding: destroy the user's data key, so their sealed audit fields
        // (email, IP, user agent) are unreadable everywhere, backups included.
        if (keys is not null)
            await keys.DestroyAsync(Tamma.Data.Crypto.DataKeyScope.User(userId), ct);

        await ScrubPlatformEventsAsync(userId, oldEmail, oldLogin, ct);
        foreach (var tenantId in memberOf.Except(queued))
            await ScrubTenantAsync(tenantId, userId, oldEmail, ct);

        foreach (var tenantId in queued)
            await AnnounceTenantDeletionAsync(tenantId, actorUserId, now);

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
                ["tenantsQueuedForDeletion"] = queued.Select(id => id.ToString("D")).ToList(),
            }),
            CreatedAt = now,
        }, CancellationToken.None);

        return new AccountErasureResult(true, Array.Empty<SoleOwnedTenant>(), queued);
    }

    /// <summary>
    /// Strips personal fields from the user's platform events, and from
    /// events recorded without a user id that name the address or GitHub
    /// login (failed sign-ins).
    /// </summary>
    private async Task ScrubPlatformEventsAsync(Guid userId, string oldEmail, string? oldLogin, CancellationToken ct)
    {
        var byEmail = JsonSerializer.Serialize(new Dictionary<string, string> { ["actorEmail"] = oldEmail });
        var byLogin = oldLogin is null ? null : JsonSerializer.Serialize(new Dictionary<string, string> { ["githubLogin"] = oldLogin });
        var events = await db.PlatformEvents
            .Where(e => e.UserId == userId
                || (e.UserId == null && (EF.Functions.JsonContains(e.Tags, byEmail)
                    || (byLogin != null && EF.Functions.JsonContains(e.Tags, byLogin)))))
            .ToListAsync(ct);
        foreach (var e in events)
        {
            if (EventPiiScrubber.Scrub(e.Tags) is { } t) e.Tags = t;
            if (EventPiiScrubber.Scrub(e.Data) is { } d) e.Data = d;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// In one organization the user belonged to: strips personal fields from
    /// events tagged with the user and from invite events naming the address,
    /// and removes emails queued or sent to them. A tenant store that can't be
    /// reached is logged and skipped; per-user encryption keys cover the rest.
    /// </summary>
    private async Task ScrubTenantAsync(Guid tenantId, Guid userId, string oldEmail, CancellationToken ct)
    {
        try
        {
            await using var tdb = await tenantDbs.CreateAsync(tenantId, ct);
            var id = userId.ToString("D");
            // The address as it appears inside JSON (e.g. a '+' or quote escaped).
            var escapedEmail = JsonSerializer.Serialize(oldEmail)[1..^1];
            // Data is encrypted per tenant (crypto-shredding), so events that name the user
            // only in Data are found by paging through the tenant's events and matching the
            // decrypted text.
            long after = 0;
            while (true)
            {
                var page = await tdb.DomainEvents
                    .Where(e => e.SequenceNumber > after)
                    .OrderBy(e => e.SequenceNumber)
                    .Take(ScrubPageSize)
                    .ToListAsync(ct);
                if (page.Count == 0) break;
                foreach (var e in page)
                {
                    var named = e.Tags.Contains(id, StringComparison.OrdinalIgnoreCase)
                        || e.Data.Contains(oldEmail, StringComparison.OrdinalIgnoreCase)
                        || e.Data.Contains(escapedEmail, StringComparison.OrdinalIgnoreCase);
                    if (!named) continue;
                    if (EventPiiScrubber.Scrub(e.Tags) is { } t) e.Tags = t;
                    if (EventPiiScrubber.Scrub(e.Data) is { } d) e.Data = d;
                }
                await tdb.SaveChangesAsync(ct);
                tdb.ChangeTracker.Clear();
                after = page[^1].SequenceNumber;
                if (page.Count < ScrubPageSize) break;
            }

            var lower = oldEmail.ToLowerInvariant();
            await tdb.EmailOutbox
                .Where(m => m.UserId == userId || m.ToAddress.ToLower() == lower)
                .ExecuteDeleteAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Account erasure: could not scrub tenant {TenantId}", tenantId);
        }
    }

    /// <summary>Flips a solo org to <c>deleting</c> inside the erasure transaction. False if already deleting/deleted.</summary>
    private async Task<bool> MarkTenantDeletingAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        var tenant = await db.Tenants.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant is null || tenant.DeletedAt is not null) return false;
        var status = (string?)db.Entry(tenant).Property("Status").CurrentValue;
        if (string.Equals(status, "deleting", StringComparison.OrdinalIgnoreCase)) return false;

        db.Entry(tenant).Property("Status").CurrentValue = "deleting";
        db.Entry(tenant).Property("DeleteRequestedAt").CurrentValue = (DateTime?)now;
        tenant.UpdatedAt = now;
        await db.UserInvites.IgnoreQueryFilters().Where(i => i.TenantId == tenantId).ExecuteDeleteAsync(ct);
        return true;
    }

    /// <summary>After commit: drop cached status and emit the event the delete trigger reads.</summary>
    private async Task AnnounceTenantDeletionAsync(Guid tenantId, Guid actorUserId, DateTime now)
    {
        statusCache.Invalidate(tenantId);
        await connectionResolver.EvictAsync(tenantId);
        await invalidationBus.PublishAsync(tenantId);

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
