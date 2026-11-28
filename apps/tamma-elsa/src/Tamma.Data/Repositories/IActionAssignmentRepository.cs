using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// Tenant action assignments and platform ceilings used by the evaluator.
/// The snapshot excludes historic user-owned rows.
///
/// <para>Reads/writes go through the CONTROL-PLANE context directly
/// (<c>IDbContextFactory&lt;ControlPlaneDbContext&gt;</c> — the
/// <c>EfProviderSettingsRepository</c> seam, singleton-safe) — never
/// <c>ITenantDbContextFactory</c>, never <c>IgnoreQueryFilters</c>, never
/// <c>ApplyTenantFilter</c>: those are the tenant-residency idiom, and this
/// table is CP-resident in both modes (see
/// <see cref="Entities.ActionAssignment"/>).</para>
/// </summary>
public interface IActionAssignmentRepository
{
    /// <summary>Load active tenant assignments and platform ceilings for the snapshot.</summary>
    Task<IReadOnlyList<ActionAssignment>> LoadAllAsync(CancellationToken ct = default);

    /// <summary>The PLATFORM ceiling rows only (both principal keys null).</summary>
    Task<IReadOnlyList<ActionAssignment>> ListPlatformAsync(CancellationToken ct = default);

    /// <summary>
    /// Load assignments for a tenant. The user key must be null.
    /// </summary>
    Task<IReadOnlyList<ActionAssignment>> ListForPrincipalAsync(
        Guid? tenantId, Guid? userId, CancellationToken ct = default);

    /// <summary>
    /// Upsert one row, keyed by <c>(tenantId, userId, targetKind, targetKey)</c>
    /// — both principal ids null addresses the PLATFORM ceiling row. Null
    /// policy parameters leave the stored column unchanged on update and NULL
    /// on insert (per-field independence, AC2). Returns the persisted row and
    /// whether it was created.
    /// </summary>
    Task<(ActionAssignment Entity, bool WasCreated)> UpsertAsync(
        Guid? tenantId,
        Guid? userId,
        string targetKind,
        string targetKey,
        int? minAutonomy,
        bool? enforce,
        bool? enabled,
        string[]? allowedRoles,
        string? note,
        Guid? actingUserId,
        CancellationToken ct = default);

    /// <summary>Delete one row → resolution falls back to the next tier.
    /// Returns false when no row existed.</summary>
    Task<bool> DeleteAsync(
        Guid? tenantId, Guid? userId, string targetKind, string targetKey,
        CancellationToken ct = default);

    /// <summary>Delete every row for one principal (the policy reset).
    /// Rejects the both-null platform principal — a platform reset must be an
    /// explicit per-row act. Returns the number of rows removed.</summary>
    Task<int> DeleteAllForPrincipalAsync(
        Guid? tenantId, Guid? userId, CancellationToken ct = default);
}
