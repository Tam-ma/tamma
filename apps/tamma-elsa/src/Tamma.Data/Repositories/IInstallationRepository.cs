using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

public interface IInstallationRepository
{
    /// <summary>
    /// Saves what GitHub says about an installation. A missing organization or installer keeps the stored one,
    /// and an existing row keeps its suspension: that has its own webhooks (<see cref="SetSuspendedAsync"/>).
    /// </summary>
    Task<GitHubInstallation> UpsertAsync(GitHubInstallation installation);
    Task<GitHubInstallation?> GetByInstallationIdAsync(long installationId);

    /// <summary>
    /// Lookup by the <c>github_installations.Id</c> (C# entity primary key),
    /// not the GitHub-issued <c>InstallationId</c>. Callers that only have
    /// the entity-id (e.g. from <c>api_keys.OwnerId</c>) use this overload.
    /// </summary>
    Task<GitHubInstallation?> GetByEntityIdAsync(Guid entityId);
    Task<List<GitHubInstallation>> ListAsync();
    Task<List<GitHubInstallation>> ListActiveAsync();
    Task DeleteAsync(long installationId);
    Task SetReposAsync(Guid installationEntityId, List<GitHubInstallationRepo> repos);
    Task<List<GitHubInstallationRepo>> ListReposAsync(Guid installationEntityId);
    Task SuspendAsync(long installationId);
    Task UnsuspendAsync(long installationId);

    // ── Router-service additions ────────────────────────────────────────────
    /// <summary>GitHub's id of the person who installed it, read fresh; null until the signed webhook has told us.</summary>
    Task<long?> GetInstalledByAsync(long installationId, CancellationToken ct = default);

    /// <summary>Marks an install link as used. False when it was used before.</summary>
    Task<bool> UseInstallStateAsync(string nonce, DateTime expiresAt);

    /// <summary>Create a new installation row. Throws on conflicting InstallationId.</summary>
    Task<GitHubInstallation> CreateAsync(GitHubInstallation install);

    /// <summary>Soft-delete: mark SuspendedAt so the row stays around for audit.</summary>
    Task SoftDeleteAsync(long installationId);

    /// <summary>Flip SuspendedAt on/off based on the <paramref name="suspended"/> flag.</summary>
    Task SetSuspendedAsync(long installationId, bool suspended);

    /// <summary>Insert (or reactivate) a repo row for the given installation entity.</summary>
    Task AddRepoAsync(Guid installationEntityId, long repoId, string repoFullName);

    /// <summary>A repository's new name. Does nothing when the installation does not have it, and never activates it.</summary>
    Task RenameRepoAsync(Guid installationEntityId, long repoId, string repoFullName);

    /// <summary>Soft-delete a repo row by flipping IsActive=false.</summary>
    Task RemoveRepoAsync(Guid installationEntityId, long repoId);

    /// <summary>
    /// Reverse-lookup: given a repo's <c>owner/name</c> full name, find the
    /// installation that grants access to it. Used by the engine callback
    /// service (audit engine findings 005-011) to map incoming
    /// <c>?repo=owner/name</c> query params back to an installation id so it
    /// can mint an access token. Returns null when no active repo row
    /// matches; the caller treats that as 503 <c>github_client_not_configured</c>.
    /// </summary>
    Task<GitHubInstallation?> GetByRepoFullNameAsync(string repoFullName);

    /// <summary>
    /// Story 18-4: list every installation linked to the given tenant
    /// (read-only). Returns rows with their <c>Repos</c> collection so the
    /// onboarding wizard can show the connected GitHub orgs + their repo
    /// counts in a single round trip. Suspended rows are included so the UI
    /// can render a banner asking the user to re-enable the install on GitHub.
    /// </summary>
    Task<List<GitHubInstallation>> ListByTenantAsync(Guid tenantId);

    /// <summary>
    /// Story 18-4 AC5: replace an installation's settings jsonb. Returns false when no
    /// installation has that id.
    /// </summary>
    Task<bool> SetSettingsAsync(long installationId, string settingsJson);
}
