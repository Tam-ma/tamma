using System.Text.Json;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Access;

/// <summary>
/// Story 39-20 (AC2 / D6 / D8 / D11) — CRUD service for tenant repository
/// catalogue visibility and repo access grants. Emits best-effort <c>REPO.*</c>
/// DCB events and invalidates <see cref="IUserRepoScopeCache"/> on every write.
/// </summary>
public sealed class RepoAccessService(
    IRepoAccessRepository repos,
    IUserRepoScopeCache scopeCache,
    IEventRepository events,
    ILogger<RepoAccessService> logger)
{
    public Task<List<RegisteredRepo>> ListReposAsync(Guid tenantId, CancellationToken ct = default)
        => repos.ListReposByTenantAsync(tenantId, ct);

    public Task<RegisteredRepo?> GetRepoAsync(Guid tenantId, Guid repoId, CancellationToken ct = default)
        => repos.GetRepoByIdAsync(tenantId, repoId, ct);

    public Task<List<RepoAccessGrant>> ListGrantsAsync(Guid repoId, CancellationToken ct = default)
        => repos.ListGrantsByRepoAsync(repoId, ct);

    public async Task<RegisteredRepo> RegisterRepoAsync(
        Guid tenantId,
        string platformKind,
        string repoFullName,
        string? externalId,
        string visibility,
        Guid actorUserId,
        CancellationToken ct = default)
    {
        var saved = await repos.UpsertRepoAsync(tenantId, platformKind, repoFullName, externalId, visibility, ct);
        scopeCache.InvalidateTenant(tenantId);
        await EmitBestEffortAsync(AccessEvents.RepoRegistered, tenantId, actorUserId, new Dictionary<string, object?>
        {
            ["repositoryId"] = saved.Id.ToString(),
            ["platformKind"] = saved.PlatformKind,
            ["repoFullName"] = saved.RepoFullName,
            ["visibility"] = saved.Visibility,
        });
        return saved;
    }

    /// <summary>
    /// Registers the repositories a tenant connected through its platform and follows their renames
    /// (<see cref="IRepoAccessRepository.ConnectRepoAsync"/>). Nobody is asked, so the events name no person.
    /// One that fails does not stop the others: the next webhook about it registers it.
    /// </summary>
    /// <returns>The platform ids of the repositories whose given name was not taken.</returns>
    public async Task<IReadOnlySet<string>> ConnectReposAsync(
        Guid tenantId, string platformKind, IEnumerable<ConnectedRepo> connected, CancellationToken ct = default)
    {
        var notTaken = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;
        try
        {
            foreach (var repo in connected)
            {
                RepoConnection connection;
                try
                {
                    connection = await repos.ConnectRepoAsync(
                        tenantId, platformKind, repo.ExternalId, repo.FullName, repo.FormerName, repo.Source, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Could not register repository {ExternalId} of tenant {TenantId}; the next webhook about it tries again",
                        LogSanitizer.Clean(repo.ExternalId), tenantId);
                    notTaken.Add(repo.ExternalId);
                    changed = true; // It may have been saved before the failure.
                    await EmitBestEffortAsync(AccessEvents.RepoRegistrationFailed, tenantId, null, new Dictionary<string, object?>
                    {
                        ["platformKind"] = platformKind,
                        ["externalId"] = repo.ExternalId,
                        ["repoFullName"] = repo.FullName,
                        ["cause"] = ex.GetType().Name,
                    });
                    continue;
                }

                changed |= connection.Changed;
                if (connection.NameIgnored) notTaken.Add(repo.ExternalId);
                if (!connection.Added && connection.RenamedFrom is null) continue;
                await EmitBestEffortAsync(connection.Added ? AccessEvents.RepoRegistered : AccessEvents.RepoRenamed, tenantId, null, new Dictionary<string, object?>
                {
                    ["repositoryId"] = connection.Repo.Id.ToString(),
                    ["platformKind"] = connection.Repo.PlatformKind,
                    ["repoFullName"] = connection.Repo.RepoFullName,
                    ["formerName"] = connection.RenamedFrom,
                    ["visibility"] = connection.Repo.Visibility,
                });
            }
        }
        finally
        {
            if (changed) scopeCache.InvalidateTenant(tenantId);
        }
        return notTaken;
    }

    public async Task<RegisteredRepo?> UpdateVisibilityAsync(
        Guid tenantId,
        Guid repoId,
        string visibility,
        Guid actorUserId,
        CancellationToken ct = default)
    {
        var updated = await repos.UpdateVisibilityAsync(tenantId, repoId, visibility, ct);
        if (updated is null) return null;

        scopeCache.InvalidateTenant(tenantId);
        await EmitBestEffortAsync(AccessEvents.RepoVisibilityChanged, tenantId, actorUserId, new Dictionary<string, object?>
        {
            ["repositoryId"] = updated.Id.ToString(),
            ["repoFullName"] = updated.RepoFullName,
            ["visibility"] = updated.Visibility,
        });
        return updated;
    }

    public async Task<RepoAccessGrant> UpsertGrantAsync(
        Guid tenantId,
        Guid repoId,
        Guid? userId,
        Guid? teamId,
        string accessLevel,
        Guid actorUserId,
        CancellationToken ct = default)
    {
        var grant = await repos.UpsertGrantAsync(repoId, userId, teamId, accessLevel, actorUserId, ct);
        scopeCache.InvalidateTenant(tenantId);
        await EmitBestEffortAsync(AccessEvents.RepoGrantUpserted, tenantId, actorUserId, new Dictionary<string, object?>
        {
            ["grantId"] = grant.Id.ToString(),
            ["repositoryId"] = repoId.ToString(),
            ["granteeUserId"] = userId?.ToString(),
            ["granteeTeamId"] = teamId?.ToString(),
            ["accessLevel"] = grant.AccessLevel,
        });
        return grant;
    }

    public async Task<bool> RevokeGrantAsync(
        Guid tenantId,
        Guid repoId,
        Guid grantId,
        Guid actorUserId,
        CancellationToken ct = default)
    {
        var removed = await repos.RevokeGrantAsync(repoId, grantId, ct);
        if (!removed) return false;

        scopeCache.InvalidateTenant(tenantId);
        await EmitBestEffortAsync(AccessEvents.RepoGrantRevoked, tenantId, actorUserId, new Dictionary<string, object?>
        {
            ["grantId"] = grantId.ToString(),
            ["repositoryId"] = repoId.ToString(),
        });
        return true;
    }

    public async Task<bool> RevokeGrantByGranteeAsync(
        Guid tenantId,
        Guid repoId,
        Guid? userId,
        Guid? teamId,
        Guid actorUserId,
        CancellationToken ct = default)
    {
        var removed = await repos.RevokeGrantByGranteeAsync(repoId, userId, teamId, ct);
        if (!removed) return false;

        scopeCache.InvalidateTenant(tenantId);
        await EmitBestEffortAsync(AccessEvents.RepoGrantRevoked, tenantId, actorUserId, new Dictionary<string, object?>
        {
            ["repositoryId"] = repoId.ToString(),
            ["granteeUserId"] = userId?.ToString(),
            ["granteeTeamId"] = teamId?.ToString(),
        });
        return true;
    }

    private async Task EmitBestEffortAsync(
        string eventType,
        Guid tenantId,
        Guid? actorUserId,
        Dictionary<string, object?> data)
    {
        try
        {
            await events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = eventType,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(actorUserId is Guid actor
                    ? new Dictionary<string, object?> { ["tenantId"] = tenantId.ToString(), ["userId"] = actor.ToString() }
                    : new Dictionary<string, object?> { ["tenantId"] = tenantId.ToString() }),
                Metadata = """{"source":"RepoAccessService"}""",
                Data = JsonSerializer.Serialize(data),
                CreatedAt = DateTime.UtcNow,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Best-effort emit of {EventType} failed", eventType);
        }
    }
}

/// <summary>A repository as its platform names it. <paramref name="FormerName"/>: the name it had when we last heard of it.</summary>
public sealed record ConnectedRepo(
    string ExternalId, string FullName, string? FormerName = null, RepoNameSource Source = RepoNameSource.Webhook);
