using Microsoft.EntityFrameworkCore;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// EF-backed <see cref="IChannelOutboxRepository"/>. Strictly tenant-scoped: every
/// operation routes through <see cref="ITenantDbContextFactory"/> so the read/write
/// hits the per-tenant DB, and carries an explicit <c>TenantId</c> predicate
/// (defence-in-depth for the shared-DB phase; the per-tenant schema is the real
/// isolation plane). Mirrors <see cref="EmailOutboxRepository"/>.
/// </summary>
public class ChannelOutboxRepository(
    ITenantDbContextFactory tenantDbFactory,
    ControlPlaneDbContext cp) : IChannelOutboxRepository
{
    public async Task<ChannelOutboxMessage> EnqueueAsync(ChannelOutboxMessage msg, CancellationToken ct = default)
        => (await EnqueueOnceAsync(msg, ct).ConfigureAwait(false)).Row;

    /// <summary>
    /// Insert once, keyed on the message id (the table's primary key). A row already there is
    /// returned unchanged — whatever its status, so an acked request is never re-opened — and
    /// two racing inserts of the same id end with one row: the loser reads the winner's.
    /// </summary>
    public async Task<ChannelOutboxEnqueueResult> EnqueueOnceAsync(ChannelOutboxMessage msg, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(msg);
        if (msg.TenantId == Guid.Empty)
            throw new ArgumentException("ChannelOutboxRepository requires a non-empty TenantId.", nameof(msg));
        if (msg.Id == Guid.Empty)
            throw new ArgumentException("ChannelOutboxMessage.Id (the envelope message id) must be set by the caller.", nameof(msg));

        var now = DateTime.UtcNow;
        msg.Status = "pending";
        msg.Attempts = 0;
        msg.DeliveredAt = null;
        msg.AckedAt = null;
        if (msg.CreatedAt == default) msg.CreatedAt = now;

        await using var db = await tenantDbFactory.CreateAsync(msg.TenantId, ct);
        var existing = await db.ChannelOutbox.AsNoTracking()
            .FirstOrDefaultAsync(m => m.TenantId == msg.TenantId && m.Id == msg.Id, ct);
        if (existing is not null) return new ChannelOutboxEnqueueResult(existing, Created: false);

        db.ChannelOutbox.Add(msg);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            await using var reread = await tenantDbFactory.CreateAsync(msg.TenantId, ct);
            var winner = await reread.ChannelOutbox.AsNoTracking()
                .FirstAsync(m => m.TenantId == msg.TenantId && m.Id == msg.Id, ct);
            return new ChannelOutboxEnqueueResult(winner, Created: false);
        }
        return new ChannelOutboxEnqueueResult(msg, Created: true);
    }

    public async Task<List<ChannelOutboxMessage>> ListUnackedAsync(
        Guid tenantId, string audience, Guid? recipientUserId, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        return await db.ChannelOutbox
            .Where(m => m.TenantId == tenantId
                && m.Audience == audience
                && m.RecipientUserId == recipientUserId
                && m.Status != "acked")
            .OrderBy(m => m.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task MarkDeliveredAsync(Guid tenantId, Guid messageId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        var row = await db.ChannelOutbox
            .Where(m => m.Id == messageId && m.TenantId == tenantId)
            .FirstOrDefaultAsync(ct);
        if (row is null || row.Status == "acked") return;

        row.Status = "delivered";
        row.DeliveredAt = DateTime.UtcNow;
        row.Attempts += 1;
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> AckAsync(Guid tenantId, Guid messageId, Guid? recipientUserId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        var row = await db.ChannelOutbox
            .Where(m => m.Id == messageId
                && m.TenantId == tenantId
                && m.RecipientUserId == recipientUserId)
            .FirstOrDefaultAsync(ct);

        // Idempotent: missing row, wrong recipient, or an already-acked row → false.
        if (row is null || row.Status == "acked") return false;

        row.Status = "acked";
        row.AckedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc />
    public async Task AckDecidedAsync(
        Guid tenantId, Guid messageId, string decisionReference, string? reasoning, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        var row = await db.ChannelOutbox
            .Where(m => m.Id == messageId && m.TenantId == tenantId && m.RecipientUserId == null)
            .FirstOrDefaultAsync(ct);
        if (row is null) return;

        if (row.DecisionReasoning is null)
        {
            row.DecisionReference = decisionReference;
            row.DecisionReasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning;
        }
        if (row.Status != "acked")
        {
            row.Status = "acked";
            row.AckedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetDecisionReasonsAsync(
        Guid tenantId, IReadOnlyCollection<string> decisionReferences, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));
        if (decisionReferences.Count == 0) return new Dictionary<string, string>();

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        var rows = await db.ChannelOutbox.AsNoTracking()
            .Where(m => m.TenantId == tenantId
                && m.DecisionReasoning != null
                && m.DecisionReference != null && decisionReferences.Contains(m.DecisionReference))
            .OrderBy(m => m.Id)
            .Select(m => new { m.DecisionReference, m.DecisionReasoning })
            .ToListAsync(ct);

        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows) reasons[row.DecisionReference!] = row.DecisionReasoning!; // The newest one stays.
        return reasons;
    }

    public async Task<List<ChannelOutboxMessage>> ListStaleAsync(
        Guid tenantId, DateTime staleBefore, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));

        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct);
        return await db.ChannelOutbox
            .Where(m => m.TenantId == tenantId
                && m.Status != "acked"
                && (m.Status == "pending"
                    || (m.DeliveredAt != null && m.DeliveredAt < staleBefore)))
            .OrderBy(m => m.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> ListTenantsWithPendingAsync(CancellationToken ct = default)
    {
        // Snapshot the active tenant set up-front (cheap single SELECT bounded by
        // the tenants table), then keep the ones with at least one unacked row.
        // Mirrors EmailOutboxRepository.ClaimNextPendingFromAnyTenantAsync's fan-out.
        var activeTenantIds = await cp.Tenants
            .AsNoTracking()
            .Where(t => t.DeletedAt == null)
            .OrderBy(t => t.Id)
            .Select(t => t.Id)
            .ToListAsync(ct);

        var withPending = new List<Guid>();
        foreach (var tid in activeTenantIds)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                await using var db = await tenantDbFactory.CreateAsync(tid, ct);
                var any = await db.ChannelOutbox
                    .AnyAsync(m => m.TenantId == tid && m.Status != "acked", ct);
                if (any) withPending.Add(tid);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A tenant mid-deletion / transient connection failure must not
                // starve the rest of the drain pass; the next cycle retries.
                continue;
            }
        }

        return withPending;
    }
}
