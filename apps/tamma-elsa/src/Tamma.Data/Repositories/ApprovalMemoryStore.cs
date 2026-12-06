using Microsoft.EntityFrameworkCore;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>A newly remembered answer and the active one it replaced, if any.</summary>
public sealed record RememberedAnswer(ApprovalMemoryEntry Entry, Guid? ReplacedEntryId);

/// <summary>
/// Remembered answers to tool approvals (port of tamma-desktop #581), scoped to the same
/// governance principal as the authorization ledger. Rows are never deleted.
/// </summary>
public interface IApprovalMemoryStore
{
    /// <summary>Record the shape of the first ask on an open authorization; later asks keep it.</summary>
    Task SetShapeIfUnsetAsync(Guid authorizationId, string shapeKey, string shapeDisplay, CancellationToken ct = default);

    /// <summary>The active answer for this shape, or null.</summary>
    Task<ApprovalMemoryEntry?> RecallAsync(Guid? tenantId, Guid? userId, string shapeKey, CancellationToken ct = default);

    /// <summary>
    /// Remember a person's answer to an authorization of this principal, under the shape the
    /// authorization recorded. Replaces the active answer for the same shape (the old row is
    /// kept, marked <c>replaced</c>). Returns null when the authorization has no shape (it can
    /// never be remembered) or is not this principal's.
    /// </summary>
    Task<RememberedAnswer?> RememberAsync(
        Guid? tenantId, Guid? userId, Guid authorizationId, bool allow, Guid decidedByUserId,
        CancellationToken ct = default);

    /// <summary>The principal's active answers, newest first.</summary>
    Task<IReadOnlyList<ApprovalMemoryEntry>> ListAsync(Guid? tenantId, Guid? userId, CancellationToken ct = default);

    /// <summary>Stop an active answer from answering. Null when it is not this principal's or not active.</summary>
    Task<ApprovalMemoryEntry?> RemoveAsync(
        Guid? tenantId, Guid? userId, Guid entryId, Guid removedByUserId, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class EfApprovalMemoryStore : IApprovalMemoryStore
{
    private readonly IDbContextFactory<ControlPlaneDbContext> _factory;

    public EfApprovalMemoryStore(IDbContextFactory<ControlPlaneDbContext> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    public async Task SetShapeIfUnsetAsync(Guid authorizationId, string shapeKey, string shapeDisplay, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.ActionAuthorizations
            .Where(a => a.Id == authorizationId && a.ShapeKey == null && a.State == "pending")
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.ShapeKey, shapeKey)
                .SetProperty(a => a.ShapeDisplay, shapeDisplay), ct)
            .ConfigureAwait(false);
    }

    public async Task<ApprovalMemoryEntry?> RecallAsync(Guid? tenantId, Guid? userId, string shapeKey, CancellationToken ct = default)
    {
        if (IsPlatform(tenantId, userId) || string.IsNullOrEmpty(shapeKey)) return null;
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.ApprovalMemory.AsNoTracking()
            .FirstOrDefaultAsync(e => e.TenantId == tenantId && e.UserId == userId
                && e.ShapeKey == shapeKey && e.RemovedAtUtc == null, ct)
            .ConfigureAwait(false);
    }

    public async Task<RememberedAnswer?> RememberAsync(
        Guid? tenantId, Guid? userId, Guid authorizationId, bool allow, Guid decidedByUserId,
        CancellationToken ct = default)
    {
        if (IsPlatform(tenantId, userId)) return null;
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.ActionAuthorizations.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == authorizationId && a.TenantId == tenantId && a.UserId == userId, ct)
            .ConfigureAwait(false);
        // An empty shape is the marker for "the first ask could not be remembered".
        if (string.IsNullOrEmpty(row?.ShapeKey) || string.IsNullOrEmpty(row.ShapeDisplay)) return null;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var replacedId = await db.ApprovalMemory.AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.UserId == userId
                && e.ShapeKey == row.ShapeKey && e.RemovedAtUtc == null)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        await db.ApprovalMemory
            .Where(e => e.TenantId == tenantId && e.UserId == userId
                && e.ShapeKey == row.ShapeKey && e.RemovedAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.RemovedAtUtc, now)
                .SetProperty(e => e.RemovedBy, "replaced"), ct)
            .ConfigureAwait(false);
        var entry = new ApprovalMemoryEntry
        {
            TenantId = tenantId,
            UserId = userId,
            ShapeKey = row.ShapeKey,
            ShapeDisplay = row.ShapeDisplay,
            ActionKey = row.TargetKey,
            Decision = allow ? "allow" : "refuse",
            DecidedByUserId = decidedByUserId,
            FromAuthorizationId = row.Id,
            CreatedAtUtc = now,
        };
        db.ApprovalMemory.Add(entry);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new RememberedAnswer(entry, replacedId);
    }

    /// <summary>The platform principal (no tenant, no user) never remembers or recalls: a
    /// run that lost its tenant must not share one pool of answers with every other.</summary>
    private static bool IsPlatform(Guid? tenantId, Guid? userId) => tenantId is null && userId is null;

    public async Task<IReadOnlyList<ApprovalMemoryEntry>> ListAsync(Guid? tenantId, Guid? userId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.ApprovalMemory.AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.UserId == userId && e.RemovedAtUtc == null)
            .OrderByDescending(e => e.CreatedAtUtc)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<ApprovalMemoryEntry?> RemoveAsync(
        Guid? tenantId, Guid? userId, Guid entryId, Guid removedByUserId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var changed = await db.ApprovalMemory
            .Where(e => e.Id == entryId && e.TenantId == tenantId && e.UserId == userId && e.RemovedAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.RemovedAtUtc, now)
                .SetProperty(e => e.RemovedBy, "person")
                .SetProperty(e => e.RemovedByUserId, removedByUserId), ct)
            .ConfigureAwait(false);
        if (changed == 0) return null;
        return await db.ApprovalMemory.AsNoTracking().FirstAsync(e => e.Id == entryId, ct).ConfigureAwait(false);
    }
}
