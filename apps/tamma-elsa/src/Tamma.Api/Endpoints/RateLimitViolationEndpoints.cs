using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tamma.Api.Authorization;
using Tamma.Core.Audit;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Issue #439 — <c>GET /api/v1/orgs/{tenantId}/audit/rate-limit-violations</c>.
/// Counts <c>AUTH.APIKEY.RATE_LIMITED</c> platform events for one tenant in a
/// time window, grouped by API key. Tenant admin or higher only. Returns key
/// ids and short display prefixes, never key values.
/// </summary>
public static class RateLimitViolationEndpoints
{
    /// <summary>Default window when <c>from</c> is not given.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    /// <summary>Longest window a caller may ask for.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

    /// <summary>Most event rows read per request; past this the result is marked truncated.</summary>
    public const int MaxRows = 50_000;

    public sealed record KeyViolationCount(
        string ApiKeyId, string? ApiKeyPrefix, int Count, DateTime LastSeenAt);

    public sealed record RateLimitViolationsResponse(
        Guid TenantId,
        DateTime From,
        DateTime To,
        int Total,
        bool Truncated,
        IReadOnlyList<KeyViolationCount> Keys);

    public static async Task<IResult> GetTenantViolations(
        Guid tenantId,
        ControlPlaneDbContext db,
        HttpContext httpContext,
        TimeProvider time,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
    {
        var requesterRole = httpContext.Items[RequireTenantMembershipFilter.TenantRoleItemKey] as string;
        if (requesterRole is null)
            return Results.Json(new { error = "Not a member of this organization" }, statusCode: 403);
        if (!TenantRoleHierarchy.IsAtLeast(requesterRole, TenantRoleHierarchy.Admin))
            return Results.Json(new { error = "Requires admin role or higher" }, statusCode: 403);

        var toUtc = to.HasValue ? ToUtc(to.Value) : time.GetUtcNow().UtcDateTime;
        var fromUtc = from.HasValue ? ToUtc(from.Value) : toUtc - DefaultWindow;
        if (fromUtc >= toUtc)
            return Results.BadRequest(new { error = "from must be before to" });
        if (toUtc - fromUtc > MaxWindow)
            return Results.BadRequest(new { error = "window must be 31 days or less" });

        var rows = await db.PlatformEvents
            .AsNoTracking()
            .Where(e => e.Type == SensitiveActionCatalog.ApiKeyRateLimited
                        && e.TenantId == tenantId
                        && e.CreatedAt >= fromUtc
                        && e.CreatedAt < toUtc)
            .OrderByDescending(e => e.CreatedAt)
            .Take(MaxRows + 1)
            .Select(e => new { e.Tags, e.CreatedAt })
            .ToListAsync(ct);

        var truncated = rows.Count > MaxRows;
        if (truncated) rows.RemoveAt(rows.Count - 1);

        var keys = rows
            .Select(r =>
            {
                var (id, prefix) = ReadKey(r.Tags);
                return (Id: id, Prefix: prefix, r.CreatedAt);
            })
            .GroupBy(r => r.Id)
            .Select(g => new KeyViolationCount(
                g.Key,
                g.Select(r => r.Prefix).FirstOrDefault(p => p is not null),
                g.Count(),
                g.Max(r => r.CreatedAt)))
            .OrderByDescending(k => k.Count)
            .ThenBy(k => k.ApiKeyId, StringComparer.Ordinal)
            .ToList();

        return Results.Ok(new RateLimitViolationsResponse(
            tenantId, fromUtc, toUtc, rows.Count, truncated, keys));
    }

    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    private static (string Id, string? Prefix) ReadKey(string tagsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(tagsJson);
            var root = doc.RootElement;
            string? id = root.TryGetProperty("apiKeyId", out var i) && i.ValueKind == JsonValueKind.String
                ? i.GetString() : null;
            string? prefix = root.TryGetProperty("apiKeyPrefix", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : null;
            return (string.IsNullOrEmpty(id) ? "unknown" : id, prefix);
        }
        catch (JsonException)
        {
            return ("unknown", null);
        }
    }
}
