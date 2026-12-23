using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// Story 39-20 (AC2 / AC3 / D6) — control-plane persistence for the minimal
/// repository catalogue and direct/team access grants, plus the precomputed
/// scope and inverse-audience queries.
/// </summary>
public interface IRepoAccessRepository
{
    Task<RegisteredRepo> UpsertRepoAsync(
        Guid tenantId,
        string platformKind,
        string repoFullName,
        string? externalId = null,
        string visibility = "tenant",
        CancellationToken ct = default);

    Task<RegisteredRepo?> GetRepoByIdAsync(Guid tenantId, Guid repositoryId, CancellationToken ct = default);

    /// <summary>
    /// Every repository with this name, now or before a rename, compared without case. Usually one. A record
    /// that names two is only for the people who may read both.
    /// </summary>
    Task<IReadOnlyList<RegisteredRepo>> ListByNameAsync(Guid tenantId, string repoFullName, CancellationToken ct = default);

    /// <summary>
    /// Registers a repository connected through its platform, or brings its row up to date. The platform's
    /// id finds the row, so a rename or a transfer keeps its visibility and its grants; a row without an id
    /// is found by <paramref name="formerName"/> or the name. Never changes the visibility. A name the
    /// repository had before is taken only as <paramref name="source"/> allows. One organization's
    /// repositories are connected one at a time.
    /// </summary>
    Task<RepoConnection> ConnectRepoAsync(
        Guid tenantId, string platformKind, string externalId, string repoFullName, string? formerName = null,
        RepoNameSource source = RepoNameSource.Webhook, CancellationToken ct = default);

    Task<List<RegisteredRepo>> ListReposByTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<RegisteredRepo?> UpdateVisibilityAsync(Guid tenantId, Guid repositoryId, string visibility, CancellationToken ct = default);

    Task<RepoAccessGrant> UpsertGrantAsync(
        Guid repositoryId,
        Guid? userId,
        Guid? teamId,
        string accessLevel,
        Guid? createdBy,
        CancellationToken ct = default);

    Task<bool> RevokeGrantAsync(Guid repositoryId, Guid grantId, CancellationToken ct = default);
    Task<bool> RevokeGrantByGranteeAsync(Guid repositoryId, Guid? userId, Guid? teamId, CancellationToken ct = default);
    Task<List<RepoAccessGrant>> ListGrantsByRepoAsync(Guid repositoryId, CancellationToken ct = default);

    /// <summary>
    /// Single-query precompute for <c>UserRepoScopeCache</c> (D6): returns every
    /// non-deleted repo in <paramref name="tenantId"/> plus all direct AND
    /// team-transitive grant rows covering <paramref name="userId"/>.
    /// </summary>
    Task<UserRepoScopeSnapshotData> GetUserRepoScopeAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken ct = default);

    /// <summary>
    /// Inverse query for <c>EligibleAudienceAsync</c> (D6): returns every grant
    /// row (direct user or expanded via <c>team_members</c>) for
    /// <paramref name="repositoryId"/> in <paramref name="tenantId"/>.
    /// </summary>
    Task<IReadOnlyList<UserGrantEntry>> GetRepoAudienceAsync(
        Guid tenantId,
        Guid repositoryId,
        CancellationToken ct = default);
}

/// <summary>Where a repository's name comes from, which decides whether it can bring a former name back.</summary>
public enum RepoNameSource
{
    /// <summary>Any webhook. It may be old, late or repeated, so a former name is not taken.</summary>
    Webhook,

    /// <summary>GitHub's own event about a rename. A former name is taken when the event starts from the current one.</summary>
    Rename,

    /// <summary>An answer to a question asked now, or an admin's entry. Always the current name.</summary>
    Current,
}

/// <summary>What connecting a repository did: a new row, a new name for the row it had, or nothing.</summary>
/// <param name="NameIgnored">The name is one the repository had before, so it was not taken.</param>
/// <param name="Changed">Whether anything was saved.</param>
public sealed record RepoConnection(
    RegisteredRepo Repo, bool Added, string? RenamedFrom, bool NameIgnored = false, bool Changed = true);

/// <summary>Raw DB projection for one user's tenant repo scope.</summary>
public sealed record UserRepoScopeSnapshotData(
    IReadOnlyList<RegisteredRepo> TenantRepos,
    IReadOnlyList<RepoGrantEntry> UserGrants);

/// <summary>One effective grant entry (direct or via team) for a user on a repo.</summary>
public sealed record RepoGrantEntry(Guid RepositoryId, string AccessLevel);

/// <summary>One user grant entry (direct or via team) for a repo's audience.</summary>
public sealed record UserGrantEntry(Guid UserId, string AccessLevel);
