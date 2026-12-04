using Microsoft.EntityFrameworkCore;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

public class UserRepository(ControlPlaneDbContext db) : IUserRepository
{
    public async Task<User> CreateAsync(User user)
    {
        user.CreatedAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<User?> GetByIdAsync(Guid id)
        => await db.Users.FirstOrDefaultAsync(u => u.Id == id);

    public async Task<User?> GetByEmailAsync(string email)
        => await db.Users.FirstOrDefaultAsync(u => u.Email == email);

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

    public async Task<int?> ReclaimUnverifiedAccountForGitHubAsync(Guid id, long githubId, string githubLogin)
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
