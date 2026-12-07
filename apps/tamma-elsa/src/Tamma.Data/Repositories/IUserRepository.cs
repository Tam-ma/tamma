using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

public interface IUserRepository
{
    Task<User> CreateAsync(User user);

    /// <summary>
    /// Creates the user and its first platform event (built from the new user id) in one
    /// transaction, so the account never exists without that event (e.g. the Terms/Privacy
    /// acceptance record).
    /// </summary>
    Task<User> CreateAsync(User user, Func<Guid, PlatformEvent> firstEvent);
    Task<User?> GetByIdAsync(Guid id);
    Task<User?> GetByEmailAsync(string email);
    Task<User?> GetByGitHubIdAsync(long githubId);

    /// <summary>
    /// Lookup by the SHA-256 hash of an email-verification token. Returns
    /// only non-deleted users with an unexpired-looking token (the caller is
    /// expected to re-check expiry against the wall clock).
    /// </summary>
    Task<User?> GetByEmailVerificationTokenHashAsync(string tokenHash);

    Task<(List<User> Users, int Total)> ListAsync(int limit, int offset, string? role);

    /// <summary>
    /// Story 28-R2 / Finding C1 — total non-soft-deleted user count. Used by
    /// the registration / GitHub OAuth bootstrap to decide whether to promote
    /// the *first* user to <c>platform_admin</c> (every subsequent user
    /// defaults to <c>"user"</c>). Cheap aggregate query — never paginates.
    /// </summary>
    Task<int> CountAsync();

    Task<User> UpdateAsync(User user);
    Task SoftDeleteAsync(Guid id);
    Task UpdateActiveTenantAsync(Guid userId, Guid tenantId);

    /// <summary>
    /// Switches the user's active tenant to another tenant they are a member
    /// of, or leaves it unchanged if no alternative exists. Used by the
    /// post-remove-member / delete-tenant flows (findings 013, 021) where the
    /// TS code did <c>updateActiveTenant(userId, null)</c>; the C# port
    /// cannot null the column directly because the
    /// <c>prevent_tenant_id_change</c> trigger blocks non-NULL → NULL
    /// transitions. Returns the new active tenant id (or current if no swap
    /// was needed / possible).
    /// </summary>
    Task<Guid?> SwitchActiveTenantAwayFromAsync(Guid userId, Guid removedTenantId);

    /// <summary>
    /// Marks the user's email as verified and clears the verification-token
    /// fields. No-op when the user is already verified.
    /// </summary>
    Task SetEmailVerifiedAsync(Guid id);

    /// <summary>Updates the verification-token fields for a resend.</summary>
    /// <summary>
    /// Marks the email verified, in one save, if the row is still unverified,
    /// active, and holds <paramref name="tokenHash"/> unexpired. The password
    /// is kept only when <paramref name="keepPasswordHash"/> is non-null and
    /// equals the hash the row holds at save time; otherwise the password, the
    /// display name, every active refresh token and every pending
    /// password-reset token are discarded in that same save. The row is
    /// locked for the duration on Postgres. Returns <c>null</c> when nothing
    /// was changed.
    /// </summary>
    Task<EmailVerificationOutcome?> VerifyEmailAsync(Guid id, string tokenHash, string? keepPasswordHash);

    /// <summary>
    /// Sets a new password from a reset link, in one save: the reset token
    /// must still be unconsumed and unexpired and belong to the user; the user
    /// must be active, verified and not GitHub-only. Consumes every pending
    /// reset token for the user and revokes every active refresh token.
    /// Returns the number of sessions revoked, or <c>null</c> when refused.
    /// </summary>
    Task<int?> CompletePasswordResetAsync(Guid userId, Guid resetTokenId, string passwordHash);

    /// <summary>
    /// True when the account exists and is deactivated or soft-deleted. An id
    /// with no row at all is not refused here (there is no account to refuse).
    /// </summary>
    Task<bool> IsRefusedAsync(Guid id);

    Task UpdateVerificationTokenAsync(Guid id, string tokenHash, DateTime expiresAt);

    /// <summary>Stores a fresh argon2id password hash for the user.</summary>
    Task UpdatePasswordHashAsync(Guid id, string passwordHash);

    /// <summary>
    /// Updates the user's <c>auth_method</c>. Used by OAuth account-linking
    /// (<c>email</c> + <c>github</c> → <c>both</c>).
    /// </summary>
    Task UpdateAuthMethodAsync(Guid id, string authMethod);

    /// <summary>Sets the GitHub identity fields after OAuth account linking.</summary>
    Task SetGitHubIdAsync(Guid id, long githubId, string githubLogin);

    /// <summary>
    /// Hands an account whose email was never verified to the GitHub user
    /// who has just proven they own that email. In one save: clears the
    /// password and the pending verification token, marks the email
    /// verified, stores the GitHub identity, switches <c>auth_method</c> to
    /// <c>github</c>, resets the display name to the GitHub login, and
    /// revokes every active refresh token. Does nothing and returns
    /// <c>null</c> when the account, as the database holds it now, is
    /// missing, already verified, already linked to GitHub or deactivated.
    /// Returns the number of refresh tokens revoked otherwise.
    /// </summary>
    /// <para><paramref name="acceptance"/> (the new owner's Terms/Privacy acceptance) is saved in
    /// the same transaction as the reclaim.</para>
    Task<int?> ReclaimUnverifiedAccountForGitHubAsync(Guid id, long githubId, string githubLogin, PlatformEvent acceptance);

    /// <summary>Targeted update of the <c>last_active_at</c> timestamp.</summary>
    Task UpdateLastActiveAsync(Guid id);

    /// <summary>
    /// Returns the user's per-user provider settings JSON (defaults to
    /// <c>"{}"</c>). Stored on <c>users.settings JSONB</c> per Story 18-1
    /// (SaaS-mode equivalent of <c>~/.tamma/providers.json</c>).
    /// </summary>
    Task<string> GetUserSettingsAsync(Guid id);

    /// <summary>Persists the user's per-user provider settings JSON.</summary>
    Task UpdateUserSettingsAsync(Guid id, string settingsJson);

    /// <summary>
    /// Story 28-R2 / PF-S9 — atomically updates a user's
    /// <c>platform_role</c>. Used by the bootstrap-superadmin
    /// promotion path: the first user that wins the
    /// <see cref="IPlatformBootstrapRepository.TryClaimAsync"/> race
    /// is promoted from the default <c>"user"</c> to
    /// <c>"platform_admin"</c>. Subsequent registrations stay at
    /// <c>"user"</c>.
    /// </summary>
    Task SetPlatformRoleAsync(Guid id, string platformRole);
}

/// <summary>What <see cref="IUserRepository.VerifyEmailAsync"/> did.</summary>
public sealed record EmailVerificationOutcome(bool PasswordDiscarded, int RevokedSessions);
