using Microsoft.EntityFrameworkCore;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// Story 39-17 (AC6 / D8) — tenant-resident repository for
/// <c>orchestrator_agent_configs</c>. Routes every query through
/// <see cref="ITenantDbContextFactory"/> using the tenant bound by middleware or the agent registry.
/// </summary>
public sealed class OrchestratorAgentConfigRepository(
    ITenantDbContextFactory tenantDbFactory,
    ITenantContext tenantContext) : IOrchestratorAgentConfigRepository
{
    public async Task<OrchestratorAgentConfigRow?> GetByTenantAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));
        var tid = tenantContext.RequireMatchingTenant(tenantId);
        await using var db = await tenantDbFactory.CreateAsync(tid, ct);
        return await db.OrchestratorAgentConfigs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.UserId == default(Guid?), ct);
    }

    public async Task<(OrchestratorAgentConfigRow Entity, bool WasCreated)> UpsertAsync(
        OrchestratorAgentConfigRow entity,
        Guid? actingUserId = null,
        Guid? dbTenantId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.UserId.HasValue)
            throw new ArgumentException("The configuration owner must be a tenant.", nameof(entity));
        var tid = tenantContext.RequireMatchingTenant(entity.TenantId);
        if (dbTenantId.HasValue && dbTenantId != tid)
            throw new InvalidOperationException("The database tenant must match the configuration owner.");
        await using var db = await tenantDbFactory.CreateAsync(tid, ct);

        var existing = await db.OrchestratorAgentConfigs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                r => r.UserId == entity.UserId && r.TenantId == entity.TenantId,
                ct);

        var now = DateTime.UtcNow;
        if (existing is not null)
        {
            existing.ConfigJson = entity.ConfigJson;
            existing.Version += 1;
            existing.UpdatedBy = actingUserId;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return (existing, false);
        }

        if (entity.Id == Guid.Empty)
            entity.Id = Guid.NewGuid();
        entity.Version = 1;
        entity.CreatedBy = actingUserId;
        entity.UpdatedBy = actingUserId;
        entity.CreatedAt = now;
        entity.UpdatedAt = now;
        db.OrchestratorAgentConfigs.Add(entity);
        await db.SaveChangesAsync(ct);
        return (entity, true);
    }

    public async Task<bool> DeleteByTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));
        var tid = tenantContext.RequireMatchingTenant(tenantId);
        await using var db = await tenantDbFactory.CreateAsync(tid, ct);
        var row = await db.OrchestratorAgentConfigs.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.UserId == default(Guid?), ct);
        if (row is null) return false;
        db.OrchestratorAgentConfigs.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
