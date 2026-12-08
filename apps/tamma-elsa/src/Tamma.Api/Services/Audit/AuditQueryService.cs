using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tamma.Api.Dtos.Audit;
using Tamma.Api.Services.PromptStore;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Audit;

/// <summary>
/// Story 37-3 — the audit query orchestrator. Parses are already done by
/// <see cref="AuditQueryFilter"/>; this service builds the EF query (structured
/// filters AND-combined, parameterized <c>ILIKE</c> search, keyset seek on the
/// TOTAL order <c>(source_sequence_number, id)</c>), projects
/// <see cref="AuditRecordResponse"/>,
/// computes a capped-estimate <c>total</c>, and appends the best-effort
/// <c>AUDIT.QUERIED</c> meta-audit event (AC10).
///
/// <para><b>Scope routing mirrors the Story 37-1 projector:</b> SaaS
/// tenant-scoped rows live in the tenant's own schema (reached via
/// <see cref="ITenantDbContextFactory"/>, filtered by <c>tenant_id</c>);
/// single-user rows + platform rows live in the control plane (single-user keyed
/// by <c>user_id</c>, platform keyed by both-null). Physical placement is the
/// first isolation wall; the explicit predicate is the second.</para>
/// </summary>
public sealed class AuditQueryService(
    ITenantDbContextFactory tenantDbFactory,
    ControlPlaneDbContext controlPlane,
    IEventRepository events,
    IPlatformEventRepository platformEvents,
    ITenantContext tenantContext,
    TimeProvider timeProvider,
    ILogger<AuditQueryService> logger,
    Tamma.Data.Crypto.IDataKeyRing? keys = null)
    : IAuditQueryService
{
    private const string TenantScope = "tenant";
    private const string PlatformScope = "platform";

    public async Task<AuditQueryResponse> QueryTenantAsync(
        Guid tenantId, Guid? callerUserId, AuditQueryFilter filter, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        AuditQueryResponse response;
        // Pin the ambient tenant context so any tenant-context-aware seam
        // engages, then read the tenant's OWN schema. The explicit
        // WHERE tenant_id == tid is the second wall behind the per-tenant
        // physical connection.
        tenantContext.SetTenantId(tenantId);
        await using var db = await tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        response = await RunAsync(db, filter, r => r.TenantId == tenantId, ct).ConfigureAwait(false);

        logger.LogInformation(
            "Audit query served: scope={Scope} tenantId={TenantId} actorUserId={ActorUserId} "
                + "filterKeys={FilterKeys} resultCount={ResultCount} total={Total} "
                + "mode={Mode} durationMs={DurationMs}",
            TenantScope, tenantId, callerUserId, filter.AppliedFilterKeys(),
            response.Records.Count, response.Total, "SaaS", sw.ElapsedMilliseconds);

        await EmitMetaAuditAsync(TenantScope, tenantId, callerUserId, filter, response.Records.Count, ct)
            .ConfigureAwait(false);
        return response;
    }

    public async Task<AuditQueryResponse> QueryPlatformAsync(
        Guid? callerUserId, AuditQueryFilter filter, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // Platform-scope rows have no tenant owner. In single-user mode the sole
        // user is the operator and their rows are also tenant_id-null, so the
        // predicate is identical: read the CP rows with no tenant.
        var response = await RunAsync(
            controlPlane, filter, r => r.TenantId == null, ct).ConfigureAwait(false);

        logger.LogInformation(
            "Audit query served: scope={Scope} tenantId={TenantId} actorUserId={ActorUserId} "
                + "filterKeys={FilterKeys} resultCount={ResultCount} total={Total} "
                + "mode={Mode} durationMs={DurationMs}",
            PlatformScope, (Guid?)null, callerUserId, filter.AppliedFilterKeys(),
            response.Records.Count, response.Total, "SaaS", sw.ElapsedMilliseconds);

        await EmitMetaAuditAsync(PlatformScope, null, callerUserId, filter, response.Records.Count, ct)
            .ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// The load-bearing query: scope predicate + structured filters + search +
    /// keyset seek, projected + paged, with a capped-estimate total.
    /// </summary>
    private async Task<AuditQueryResponse> RunAsync(
        DbContext db,
        AuditQueryFilter f,
        System.Linq.Expressions.Expression<Func<AuditRecord, bool>> scope,
        CancellationToken ct)
    {
        // Search roots the query in a parameterized ILIKE over the text columns
        // AND the payload (jsonb cast to text). Parameterization makes an
        // injection-shaped q a literal (inert). No search ⇒ the plain DbSet.
        var filtered = SearchRoot(db, f)
            .Where(scope);
        filtered = ApplyStructuredFilters(filtered, f);

        // Capped exact count — bounds the cost so paging is never gated on a full
        // COUNT(*) over millions of rows (AC9). Take(cap) then Count → the planner
        // stops at the cap.
        var total = await filtered.Take(AuditQueryResponse.CountCap).CountAsync(ct).ConfigureAwait(false);
        var totalIsCapped = total >= AuditQueryResponse.CountCap;

        // Keyset seek (AC5), most-recent first, over a TOTAL order. The order key
        // is COMPOUND — (source_sequence_number, id) — because
        // source_sequence_number is NOT unique in the CP audit_records table (it
        // is fed by two independent identity sequences — domain_events AND
        // platform_events — whose values collide; the table is unique only on
        // source_event_id). Seeking on the sequence alone would silently drop the
        // OTHER row sharing a boundary sequence — a compliance completeness bug.
        // The row id (globally-unique PK Guid) is the deterministic tiebreak.
        //
        // The seek uses a Postgres ROW-VALUE comparison
        // `(source_sequence_number, id) < (cursor.seq, cursor.id)`
        // (EF.Functions.LessThan over ValueTuples — Npgsql translates this to a
        // native `(a, b) < (c, d)`), which is exactly "strictly before the cursor
        // in (seq DESC, id DESC) order" and uses the uuid column's native ordering
        // for the id leg — consistent with the ORDER BY below.
        var pageQuery = filtered;
        if (f.Cursor is { } cursor)
        {
            pageQuery = pageQuery.Where(r => EF.Functions.LessThan(
                ValueTuple.Create(r.SourceSequenceNumber, r.Id),
                ValueTuple.Create(cursor.Seq, cursor.Id)));
        }

        var page = await pageQuery
            .OrderByDescending(r => r.SourceSequenceNumber)
            .ThenByDescending(r => r.Id)
            .Take(f.Limit + 1) // +1 sentinel to compute nextCursor without a second query
            .Select(r => new AuditRecordResponse(
                r.Id,
                r.Category,
                r.ActionCode,
                r.ActorUserId,
                r.ActorEmailSnapshot,
                r.TargetType,
                r.TargetId,
                r.Severity,
                r.Outcome,
                r.IpAddress,
                r.OccurredAt,
                r.PayloadJson,
                r.SourceSequenceNumber))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = page.Count > f.Limit;
        var rows = hasMore ? page.Take(f.Limit).ToList() : page;
        if (keys is not null)
        {
            // Crypto-shredding: open sealed personal fields and payloads (erased ones read empty).
            for (var i = 0; i < rows.Count; i++)
            {
                var open = await Tamma.Data.Crypto.AuditRecordSealer.UnsealAsync(
                    rows[i].ActorLabel, rows[i].IpAddress, null, rows[i].Payload, keys, ct).ConfigureAwait(false);
                rows[i] = rows[i] with { ActorLabel = open.ActorEmail, IpAddress = open.IpAddress, Payload = open.PayloadJson };
            }
        }
        var nextCursor = hasMore
            ? AuditQueryFilter.EncodeCursor(rows[^1].SourceSequenceNumber, rows[^1].Id)
            : null;

        return new AuditQueryResponse(rows, nextCursor, total, totalIsCapped);
    }

    /// <summary>
    /// When <c>q</c> is present, root the query in a parameterized <c>ILIKE</c>
    /// over the searchable text columns + the payload (jsonb <c>::text</c> cast).
    /// Mirrors <c>EventRepository</c>'s raw-SQL jsonb search pattern. The
    /// interpolated <c>{term}</c> is a parameter — an injection-shaped term is a
    /// literal (inert). Unqualified <c>audit_records</c> resolves to the tenant
    /// schema via the per-tenant connection's search_path (or public on the CP).
    /// </summary>
    private static IQueryable<AuditRecord> SearchRoot(DbContext db, AuditQueryFilter f)
    {
        var set = db.Set<AuditRecord>();
        if (string.IsNullOrWhiteSpace(f.Search))
        {
            return set.AsNoTracking();
        }

        var term = "%" + EscapeLike(f.Search) + "%";
        return set.FromSqlInterpolated($@"
                SELECT * FROM audit_records
                WHERE ""ActorEmailSnapshot"" ILIKE {term}
                   OR ""TargetId"" ILIKE {term}
                   OR ""ActionCode"" ILIKE {term}
                   OR ""TargetType"" ILIKE {term}
                   OR ""PayloadJson""::text ILIKE {term}")
            .AsNoTracking();
    }

    private static IQueryable<AuditRecord> ApplyStructuredFilters(
        IQueryable<AuditRecord> q, AuditQueryFilter f)
    {
        if (f.Category is not null) q = q.Where(r => r.Category == f.Category);
        if (f.Action is not null) q = q.Where(r => r.ActionCode == f.Action);
        if (f.ActorUserId is not null) q = q.Where(r => r.ActorUserId == f.ActorUserId);
        if (f.TargetType is not null) q = q.Where(r => r.TargetType == f.TargetType);
        if (f.TargetId is not null) q = q.Where(r => r.TargetId == f.TargetId);
        if (f.Severity is not null) q = q.Where(r => r.Severity == f.Severity);
        if (f.Outcome is not null) q = q.Where(r => r.Outcome == f.Outcome);
        if (f.IpAddress is not null) q = q.Where(r => r.IpAddress == f.IpAddress);
        if (f.From is not null) q = q.Where(r => r.OccurredAt >= f.From);
        if (f.To is not null) q = q.Where(r => r.OccurredAt < f.To);
        return q;
    }

    /// <summary>Escape LIKE/ILIKE wildcards so a wildcard-shaped term can't widen
    /// the match. Postgres' default escape char is backslash.</summary>
    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>
    /// AC10 — append the <c>AUDIT.QUERIED</c> meta-audit event best-effort. A
    /// tenant read (SaaS) routes to the tenant store; a single-user or platform
    /// read routes to the control plane. A failure here is logged WARN and NEVER
    /// fails the user's read (the data is already materialized).
    /// </summary>
    private async Task EmitMetaAuditAsync(
        string scope, Guid? tenantId, Guid? actorUserId,
        AuditQueryFilter filter, int resultCount, CancellationToken ct)
    {
        try
        {
            var tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["tenantId"] = tenantId?.ToString(),
                ["actorUserId"] = actorUserId?.ToString(),
                ["scope"] = scope,
                ["mode"] = "saas",
            });
            var data = JsonSerializer.Serialize(new
            {
                filters = filter.ToAuditableShape(),
                resultCount,
            });
            var metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            });
            var now = timeProvider.GetUtcNow().UtcDateTime;

            if (scope == TenantScope && tenantId is Guid tid)
            {
                await events.AppendAsync(new DomainEvent
                {
                    Id = Guid.NewGuid(),
                    Type = AuditQueryEventTypes.Queried,
                    TenantId = tid,
                    Tags = tags,
                    Data = data,
                    Metadata = metadata,
                    CreatedAt = now,
                }).ConfigureAwait(false);
            }
            else
            {
                // single-user tenant reads + all platform reads live in the CP
                // platform stream (tenant_id null).
                await platformEvents.AppendAsync(new PlatformEvent
                {
                    Id = Guid.NewGuid(),
                    Type = AuditQueryEventTypes.Queried,
                    TenantId = null,
                    Tags = tags,
                    Data = data,
                    Metadata = metadata,
                    CreatedAt = now,
                }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "AUDIT.QUERIED meta-audit append failed (best-effort; the audit read "
                    + "was still served): scope={Scope} tenantId={TenantId}",
                scope, tenantId);
        }
    }
}
