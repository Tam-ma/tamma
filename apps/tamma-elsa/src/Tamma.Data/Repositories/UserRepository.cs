using Microsoft.EntityFrameworkCore;
using Tamma.Core.Identity;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

public class UserRepository(ControlPlaneDbContext db) : IUserRepository
{
    public async Task<User> CreateAsync(User user)
    {
        // Stored form is always trimmed + lowercase, whatever the caller passed.
        user.Email = EmailNormalizer.Normalize(user.Email);
        user.CreatedAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<User> CreateAsync(User user, Func<Guid, PlatformEvent> firstEvent)
    {
        user.Email = EmailNormalizer.Normalize(user.Email);
        user.CreatedAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        if (user.Id == Guid.Empty) user.Id = Guid.NewGuid();
        db.Users.Add(user);
        db.PlatformEvents.Add(firstEvent(user.Id));
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<User?> GetByIdAsync(Guid id)
        => await db.Users.FirstOrDefaultAsync(u => u.Id == id);

    public async Task<User?> GetByEmailAsync(string email)
    {
        // Lookups use the same normal form as CreateAsync, so a padded or
        // mixed-case spelling finds the same row.
        var normalized = EmailNormalizer.Normalize(email);
        if (normalized.Length == 0) return null;
        return await db.Users.FirstOrDefaultAsync(u => u.Email == normalized);
    }

    public async Task<User?> GetByGitHubIdAsync(long githubId)
        => await db.Users.FirstOrDefaultAsync(u => u.GitHubId == githubId);

    public async Task<User?> GetByEmailVerificationTokenHashAsync(string tokenHash)
        => await db.Users.FirstOrDefaultAsync(u =>
            u.EmailVerificationTokenHash == tokenHash && u.DeletedAt == null);

    public async Task<(List<User> Users, int Total)> ListAsync(int limit, int offset, string? role)
    {
        var query = db.Users.AsQueryable();
        if (!string.IsNullOrEmpty(role))
            query = query.Where(u => u.Role == role);
        var total = await query.CountAsync();
        var users = await query.OrderByDescending(u => u.CreatedAt).Skip(offset).Take(limit).ToListAsync();
        return (users, total);
    }

    /// <inheritdoc />
    public Task<int> CountAsync()
        // The default soft-delete query filter on User excludes DeletedAt
        // rows; CountAsync over the filtered set is what we want.
        => db.Users.CountAsync();

    public async Task<User> UpdateAsync(User user)
    {
        user.Email = EmailNormalizer.Normalize(user.Email);
        user.UpdatedAt = DateTime.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task SoftDeleteAsync(Guid id)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is not null)
        {
            user.DeletedAt = DateTime.UtcNow;
            user.IsActive = false;
            await db.SaveChangesAsync();
        }
    }

    public async Task UpdateActiveTenantAsync(Guid userId, Guid tenantId)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is not null)
        {
            user.TenantId = tenantId;
            user.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
    }

    public async Task<Guid?> SwitchActiveTenantAwayFromAsync(Guid userId, Guid removedTenantId)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return null;
        if (user.TenantId != removedTenantId) return user.TenantId;

        // Find any remaining membership (excluding the removed tenant).
        var alt = await db.TenantMemberships
            .Where(m => m.UserId == userId && m.TenantId != removedTenantId)
            .OrderByDescending(m => m.JoinedAt)
            .Select(m => (Guid?)m.TenantId)
            .FirstOrDefaultAsync();

        if (alt is null)
        {
            // No alternative — cannot null because of prevent_tenant_id_change
            // trigger (NULL → uuid only). Preserve the existing reference.
            return user.TenantId;
        }

        user.TenantId = alt.Value;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return alt.Value;
    }

    public async Task SetEmailVerifiedAsync(Guid id)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.EmailVerified = true;
        user.EmailVerificationTokenHash = null;
        user.EmailVerificationExpiresAt = null;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private bool IsNpgsql =>
        string.Equals(db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal);

    /// <summary>
    /// On Postgres, opens a transaction (unless the caller already has one) so
    /// the row locks taken below are held until the save commits. The
    /// in-memory provider has neither; unit tests never race one context.
    /// </summary>
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginLockingTransactionAsync()
        => IsNpgsql && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync()
            : null;

    private async Task LockUserRowAsync(Guid id)
    {
        if (!IsNpgsql) return;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM users WHERE "Id" = {id} FOR UPDATE""");
    }

    public async Task<EmailVerificationOutcome?> VerifyEmailAsync(
        Guid id, string tokenHash, string? keepPasswordHash)
    {
        // Lock the row first: a second verification, a deactivation or a
        // GitHub hand-over running at the same moment waits for this save,
        // then sees its result.
        await using var tx = await BeginLockingTransactionAsync();
        await LockUserRowAsync(id);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return null;

        // Decide on what the database holds now, not on the caller's copy.
        await db.Entry(user).ReloadAsync();
        if (db.Entry(user).State == EntityState.Detached) return null;
        if (user.EmailVerified || !user.IsActive || user.DeletedAt is not null) return null;
        if (!string.Equals(user.EmailVerificationTokenHash, tokenHash, StringComparison.Ordinal)) return null;
        if (user.EmailVerificationExpiresAt is null || user.EmailVerificationExpiresAt < DateTime.UtcNow) return null;

        var now = DateTime.UtcNow;
        user.EmailVerified = true;
        user.EmailVerificationTokenHash = null;
        user.EmailVerificationExpiresAt = null;
        user.UpdatedAt = now;

        // Keep the password only if it is still the one the caller's check
        // was made against.
        var keepPassword = keepPasswordHash is not null
            && string.Equals(user.PasswordHash, keepPasswordHash, StringComparison.Ordinal);

        if (keepPassword || user.PasswordHash is null)
        {
            await db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
            return new EmailVerificationOutcome(PasswordDiscarded: false, RevokedSessions: 0);
        }

        // The verifier has not shown that they set this password, so nothing
        // chosen at registration survives: password, display name, sessions
        // and pending reset links all go in the same save as the flag.
        user.PasswordHash = null;
        user.DisplayName = null;

        var tokens = await db.RefreshTokens
            .Where(t => t.UserId == id && t.RevokedAt == null)
            .ToListAsync();
        foreach (var token in tokens)
        {
            token.RevokedAt = now;
            token.RevokedReason = RefreshTokenRevokedReasons.PasswordReset;
        }

        var resets = await db.PasswordResetTokens
            .Where(t => t.UserId == id && t.ConsumedAt == null)
            .ToListAsync();
        foreach (var reset in resets) reset.ConsumedAt = now;

        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        return new EmailVerificationOutcome(PasswordDiscarded: true, RevokedSessions: tokens.Count);
    }

    public async Task<int?> CompletePasswordResetAsync(Guid userId, Guid resetTokenId, string passwordHash)
    {
        // Lock the account and the link so two uses of one link, or a
        // deactivation at the same moment, cannot both go through.
        await using var tx = await BeginLockingTransactionAsync();
        await LockUserRowAsync(userId);
        if (IsNpgsql)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM password_reset_tokens WHERE "Id" = {resetTokenId} FOR UPDATE""");
        }

        var reset = await db.PasswordResetTokens.FirstOrDefaultAsync(t => t.Id == resetTokenId);
        if (reset is null) return null;
        await db.Entry(reset).ReloadAsync();
        if (db.Entry(reset).State == EntityState.Detached) return null;

        var now = DateTime.UtcNow;
        if (reset.UserId != userId || reset.ConsumedAt is not null || reset.ExpiresAt < now) return null;

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return null;
        await db.Entry(user).ReloadAsync();
        if (db.Entry(user).State == EntityState.Detached) return null;
        if (!user.IsActive || user.DeletedAt is not null || !user.EmailVerified || user.AuthMethod == "github")
            return null;

        user.PasswordHash = passwordHash;
        user.UpdatedAt = now;

        // Every outstanding reset link dies with this one, and so does every session.
        var resets = await db.PasswordResetTokens
            .Where(t => t.UserId == userId && t.ConsumedAt == null)
            .ToListAsync();
        foreach (var pending in resets) pending.ConsumedAt = now;

        var tokens = await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ToListAsync();
        foreach (var token in tokens)
        {
            token.RevokedAt = now;
            token.RevokedReason = RefreshTokenRevokedReasons.PasswordReset;
        }

        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        return tokens.Count;
    }

    public async Task<bool> IsRefusedAsync(Guid id)
    {
        // Soft-deleted rows are hidden by the query filter; look past it so a
        // deleted account reads as refused rather than as unknown.
        var row = await db.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => u.Id == id)
            .Select(u => new { u.IsActive, u.DeletedAt })
            .FirstOrDefaultAsync();
        return row is not null && (!row.IsActive || row.DeletedAt is not null);
    }

    public async Task UpdateVerificationTokenAsync(Guid id, string tokenHash, DateTime expiresAt)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.EmailVerificationTokenHash = tokenHash;
        user.EmailVerificationExpiresAt = expiresAt;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task UpdatePasswordHashAsync(Guid id, string passwordHash)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.PasswordHash = passwordHash;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task UpdateAuthMethodAsync(Guid id, string authMethod)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.AuthMethod = authMethod;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task SetGitHubIdAsync(Guid id, long githubId, string githubLogin)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.GitHubId = githubId;
        user.GitHubLogin = githubLogin;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task<int?> ReclaimUnverifiedAccountForGitHubAsync(Guid id, long githubId, string githubLogin, PlatformEvent acceptance)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return null;

        // The caller usually loaded this row earlier in the same request, so
        // the tracked copy may be stale. Decide on what the database holds now.
        await db.Entry(user).ReloadAsync();
        if (db.Entry(user).State == EntityState.Detached) return null;
        if (user.EmailVerified || user.GitHubId is not null || !user.IsActive || user.DeletedAt is not null)
            return null;

        var now = DateTime.UtcNow;
        user.PasswordHash = null;
        user.EmailVerified = true;
        user.EmailVerificationTokenHash = null;
        user.EmailVerificationExpiresAt = null;
        user.AuthMethod = "github";
        user.GitHubId = githubId;
        user.GitHubLogin = githubLogin;
        user.DisplayName = githubLogin;
        user.UpdatedAt = now;

        var tokens = await db.RefreshTokens
            .Where(t => t.UserId == id && t.RevokedAt == null)
            .ToListAsync();
        foreach (var token in tokens)
        {
            token.RevokedAt = now;
            // Closed CHECK list — the password credential is being discarded,
            // which is what this reason already means.
            token.RevokedReason = RefreshTokenRevokedReasons.PasswordReset;
        }

        var resets = await db.PasswordResetTokens
            .Where(t => t.UserId == id && t.ConsumedAt == null)
            .ToListAsync();
        foreach (var reset in resets) reset.ConsumedAt = now;

        db.PlatformEvents.Add(acceptance);
        await db.SaveChangesAsync();
        return tokens.Count;
    }

    public async Task UpdateLastActiveAsync(Guid id)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.LastActiveAt = DateTime.UtcNow;
        // Intentionally do NOT bump UpdatedAt — last-active is a soft signal.
        await db.SaveChangesAsync();
    }

    public async Task<string> GetUserSettingsAsync(Guid id)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        return user?.Settings ?? "{}";
    }

    public async Task UpdateUserSettingsAsync(Guid id, string settingsJson)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.Settings = settingsJson;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task SetPlatformRoleAsync(Guid id, string platformRole)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return;
        user.PlatformRole = platformRole;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }
}
