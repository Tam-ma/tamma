using Microsoft.EntityFrameworkCore;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <inheritdoc />
public sealed class RepoAccessRepository(ControlPlaneDbContext db) : IRepoAccessRepository
{
    public async Task<RegisteredRepo> UpsertRepoAsync(
        Guid tenantId,
        string platformKind,
        string repoFullName,
        string? externalId = null,
        string visibility = "tenant",
        CancellationToken ct = default)
    {
        var normalizedPlatform = string.IsNullOrWhiteSpace(platformKind)
            ? "github"
            : platformKind.Trim().ToLowerInvariant();
        var trimmedName = repoFullName.Trim();

        if (!string.IsNullOrWhiteSpace(externalId))
            return (await ConnectAsync(
                tenantId, normalizedPlatform, externalId.Trim(), trimmedName, null, RepoNameSource.Current, visibility, ct).ConfigureAwait(false)).Repo;

        // The platforms compare repository names without case. A saved row that differs only in case is the
        // same repository; of two such rows the current one counts, and a restricted one before an open one.
        var lowered = trimmedName.ToLowerInvariant();
        var existing = await db.RegisteredRepos
            .Where(r => r.TenantId == tenantId
                        && r.PlatformKind == normalizedPlatform
                        && r.RepoFullName.ToLower() == lowered)
            .OrderBy(r => r.DeletedAt != null)
            .ThenByDescending(r => r.Visibility == "restricted")
            .FirstOrDefaultAsync(ct);

        var now = DateTime.UtcNow;
        if (existing is not null)
        {
            existing.DeletedAt = null;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var created = new RegisteredRepo
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            PlatformKind = normalizedPlatform,
            RepoFullName = trimmedName,
            Visibility = visibility,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.RegisteredRepos.Add(created);
        await db.SaveChangesAsync(ct);
        return created;
    }

    public Task<RegisteredRepo?> GetRepoByIdAsync(
        Guid tenantId,
        Guid repositoryId,
        CancellationToken ct = default)
        => db.RegisteredRepos
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.TenantId == tenantId && r.Id == repositoryId && r.DeletedAt == null,
                ct);

    public async Task<IReadOnlyList<RegisteredRepo>> ListByNameAsync(
        Guid tenantId,
        string repoFullName,
        CancellationToken ct = default)
    {
        var lowered = repoFullName.Trim().ToLowerInvariant();
        return await db.RegisteredRepos
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.DeletedAt == null
                        && (r.RepoFullName.ToLower() == lowered || r.OtherNames.Contains(lowered)))
            .ToListAsync(ct);
    }

    public Task<RepoConnection> ConnectRepoAsync(
        Guid tenantId, string platformKind, string externalId, string repoFullName, string? formerName = null,
        RepoNameSource source = RepoNameSource.Webhook, CancellationToken ct = default) =>
        ConnectAsync(tenantId, platformKind, externalId, repoFullName, formerName, source, "tenant", ct);

    private async Task<RepoConnection> ConnectAsync(
        Guid tenantId, string platformKind, string externalId, string repoFullName, string? formerName,
        RepoNameSource source, string visibility, CancellationToken ct)
    {
        var platform = platformKind.Trim().ToLowerInvariant();
        var name = repoFullName.Trim();
        var lowered = name.ToLowerInvariant();
        var former = formerName?.Trim().ToLowerInvariant() is { Length: > 0 } f && f != lowered ? f : null;

        // Most webhooks bring nothing new, and then nothing is locked.
        if (await db.RegisteredRepos.AsNoTracking()
                .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.PlatformKind == platform && r.ExternalId == externalId, ct)
                .ConfigureAwait(false) is { DeletedAt: null } known)
        {
            if (IsFormerName(known)) return new RepoConnection(known, false, null, NameIgnored: true, Changed: false);
            if (known.RepoFullName == name && (former is null || known.OtherNames.Contains(former)))
                return new RepoConnection(known, false, null, Changed: false);
        }

        try
        {
            return await InTurnAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // An admin registered the same name meanwhile. Its row is there now.
            return await InTurnAsync().ConfigureAwait(false);
        }

        async Task<RepoConnection> InTurnAsync()
        {
            if (!db.Database.IsNpgsql()) return await ConnectOnceAsync().ConfigureAwait(false);
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", [$"repositories:{tenantId:N}"], ct).ConfigureAwait(false);
                var connection = await ConnectOnceAsync().ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return connection;
            }).ConfigureAwait(false);
        }

        // Rows read earlier in this request may be out of date, and a row that could not be saved must not
        // be saved with something else later.
        void Forget()
        {
            foreach (var entry in db.ChangeTracker.Entries<RegisteredRepo>().ToList()) entry.State = EntityState.Detached;
        }

        bool IsFormerName(RegisteredRepo r) =>
            source != RepoNameSource.Current && !Named(r, lowered) && r.OtherNames.Contains(lowered)
            && !(source == RepoNameSource.Rename && Named(r, former));

        async Task<RepoConnection> ConnectOnceAsync()
        {
            Forget();
            try
            {
                var rows = await db.RegisteredRepos
                    .Where(r => r.TenantId == tenantId && r.PlatformKind == platform
                                && (r.ExternalId == externalId || r.RepoFullName.ToLower() == lowered || r.RepoFullName.ToLower() == former))
                    .OrderBy(r => r.DeletedAt != null)
                    .ThenByDescending(r => r.Visibility == "restricted")
                    .ToListAsync(ct).ConfigureAwait(false);

                var row = rows.FirstOrDefault(r => r.ExternalId == externalId)
                    ?? rows.FirstOrDefault(r => string.IsNullOrEmpty(r.ExternalId) && Named(r, former))
                    ?? rows.FirstOrDefault(r => string.IsNullOrEmpty(r.ExternalId) && Named(r, lowered));
                if (row is { DeletedAt: null } && row.ExternalId == externalId && IsFormerName(row))
                    return new RepoConnection(row, false, null, NameIgnored: true, Changed: false);
                var now = DateTime.UtcNow;

                // Another row still has the name: a repository that was renamed or deleted without our hearing
                // of it. It keeps the name among its other names, so what was saved under it stays as restricted.
                foreach (var other in rows.Where(r => r != row && Named(r, lowered)))
                {
                    other.OtherNames = With(other.OtherNames, lowered);
                    other.RepoFullName = $"{other.RepoFullName[..Math.Min(other.RepoFullName.Length, 222)]}~{other.Id:N}";
                    other.UpdatedAt = now;
                }

                string? renamedFrom = null;
                var added = row is null;
                if (row is null)
                {
                    row = new RegisteredRepo
                    {
                        Id = Guid.NewGuid(), TenantId = tenantId, PlatformKind = platform, RepoFullName = name,
                        ExternalId = externalId, Visibility = visibility, CreatedAt = now, UpdatedAt = now,
                    };
                    db.RegisteredRepos.Add(row);
                }
                else
                {
                    if (!Named(row, lowered))
                    {
                        renamedFrom = row.RepoFullName;
                        // A name set aside above was never the repository's own.
                        if (!renamedFrom.EndsWith($"~{row.Id:N}", StringComparison.Ordinal))
                            row.OtherNames = With(row.OtherNames, renamedFrom);
                        row.OtherNames = row.OtherNames.Where(n => n != lowered).ToArray();
                    }
                    if (row.RepoFullName != name || row.ExternalId != externalId || row.DeletedAt is not null) row.UpdatedAt = now;
                    row.RepoFullName = name;
                    row.ExternalId = externalId;
                    row.DeletedAt = null;
                }
                if (former is not null) row.OtherNames = With(row.OtherNames, former);
                var changed = db.ChangeTracker.Entries<RegisteredRepo>().Any(e => e.State != EntityState.Unchanged);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new RepoConnection(row, added, renamedFrom, Changed: changed);
            }
            finally
            {
                Forget();
            }
        }

        static bool Named(RegisteredRepo r, string? n) => n is not null && string.Equals(r.RepoFullName, n, StringComparison.OrdinalIgnoreCase);

        static string[] With(string[] names, string other) =>
            names.Contains(other.ToLowerInvariant()) ? names : [.. names, other.ToLowerInvariant()];
    }

    public Task<List<RegisteredRepo>> ListReposByTenantAsync(
        Guid tenantId,
        CancellationToken ct = default)
        => db.RegisteredRepos
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.DeletedAt == null)
            .OrderBy(r => r.RepoFullName)
            .ToListAsync(ct);

    public async Task<RegisteredRepo?> UpdateVisibilityAsync(
        Guid tenantId,
        Guid repositoryId,
        string visibility,
        CancellationToken ct = default)
    {
        var existing = await db.RegisteredRepos.FirstOrDefaultAsync(
            r => r.TenantId == tenantId && r.Id == repositoryId && r.DeletedAt == null,
            ct);
        if (existing is null) return null;

        existing.Visibility = visibility;
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<RepoAccessGrant> UpsertGrantAsync(
        Guid repositoryId,
        Guid? userId,
        Guid? teamId,
        string accessLevel,
        Guid? createdBy,
        CancellationToken ct = default)
    {
        var existing = await db.RepoAccessGrants.FirstOrDefaultAsync(
            g => g.RepositoryId == repositoryId && g.UserId == userId && g.TeamId == teamId,
            ct);

        var now = DateTime.UtcNow;
        if (existing is not null)
        {
            existing.AccessLevel = accessLevel;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var grant = new RepoAccessGrant
        {
            Id = Guid.NewGuid(),
            RepositoryId = repositoryId,
            UserId = userId,
            TeamId = teamId,
            AccessLevel = accessLevel,
            CreatedBy = createdBy,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.RepoAccessGrants.Add(grant);
        await db.SaveChangesAsync(ct);
        return grant;
    }

    public async Task<bool> RevokeGrantAsync(
        Guid repositoryId,
        Guid grantId,
        CancellationToken ct = default)
    {
        var existing = await db.RepoAccessGrants.FirstOrDefaultAsync(
            g => g.RepositoryId == repositoryId && g.Id == grantId,
            ct);
        if (existing is null) return false;

        db.RepoAccessGrants.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RevokeGrantByGranteeAsync(
        Guid repositoryId,
        Guid? userId,
        Guid? teamId,
        CancellationToken ct = default)
    {
        var existing = await db.RepoAccessGrants.FirstOrDefaultAsync(
            g => g.RepositoryId == repositoryId && g.UserId == userId && g.TeamId == teamId,
            ct);
        if (existing is null) return false;

        db.RepoAccessGrants.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public Task<List<RepoAccessGrant>> ListGrantsByRepoAsync(
        Guid repositoryId,
        CancellationToken ct = default)
        => db.RepoAccessGrants
            .AsNoTracking()
            .Where(g => g.RepositoryId == repositoryId)
            .OrderBy(g => g.CreatedAt)
            .ToListAsync(ct);

    public async Task<UserRepoScopeSnapshotData> GetUserRepoScopeAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken ct = default)
    {
        var repos = await db.RegisteredRepos
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.DeletedAt == null)
            .ToListAsync(ct);

        // Single union query: direct user grants + team-transitive grants via team_members.
        var directGrants = db.RepoAccessGrants
            .AsNoTracking()
            .Where(g => g.UserId == userId
                        && g.Repository.TenantId == tenantId
                        && g.Repository.DeletedAt == null)
            .Select(g => new { g.RepositoryId, g.AccessLevel });

        var teamGrants =
            from g in db.RepoAccessGrants.AsNoTracking()
            join m in db.TeamMembers.AsNoTracking() on g.TeamId equals m.TeamId
            where m.UserId == userId
                  && g.Repository.TenantId == tenantId
                  && g.Repository.DeletedAt == null
            select new { g.RepositoryId, g.AccessLevel };

        var rawGrants = await directGrants.Concat(teamGrants).ToListAsync(ct);
        var grants = rawGrants.Select(x => new RepoGrantEntry(x.RepositoryId, x.AccessLevel)).ToList();

        return new UserRepoScopeSnapshotData(repos, grants);
    }

    public async Task<IReadOnlyList<UserGrantEntry>> GetRepoAudienceAsync(
        Guid tenantId,
        Guid repositoryId,
        CancellationToken ct = default)
    {
        var direct = db.RepoAccessGrants
            .AsNoTracking()
            .Where(g => g.RepositoryId == repositoryId
                        && g.UserId != null
                        && g.Repository.TenantId == tenantId
                        && g.Repository.DeletedAt == null)
            .Select(g => new { UserId = g.UserId!.Value, g.AccessLevel });

        var viaTeam =
            from g in db.RepoAccessGrants.AsNoTracking()
            join m in db.TeamMembers.AsNoTracking() on g.TeamId equals m.TeamId
            where g.RepositoryId == repositoryId
                  && g.Repository.TenantId == tenantId
                  && g.Repository.DeletedAt == null
            select new { m.UserId, g.AccessLevel };

        var raw = await direct.Concat(viaTeam).ToListAsync(ct);
        return raw.Select(x => new UserGrantEntry(x.UserId, x.AccessLevel)).ToList();
    }
}
