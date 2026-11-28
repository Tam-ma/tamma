using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// Story 39-17 (AC6 / D8) — persistence seam for <c>orchestrator_agent_configs</c>.
/// Configuration belongs to the tenant. The user ID identifies the actor on writes.
/// </summary>
public interface IOrchestratorAgentConfigRepository
{
    Task<OrchestratorAgentConfigRow?> GetByTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<(OrchestratorAgentConfigRow Entity, bool WasCreated)> UpsertAsync(
        OrchestratorAgentConfigRow entity,
        Guid? actingUserId = null,
        Guid? dbTenantId = null,
        CancellationToken ct = default);
    Task<bool> DeleteByTenantAsync(Guid tenantId, CancellationToken ct = default);
}
