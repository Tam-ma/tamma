using Tamma.Api.Services.LogSearch;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Issue #284 — the in-app log explorer (<c>SettingsView</c>).
/// <c>GET /api/v1/logs?q=&amp;level=Error,Warning&amp;from=&amp;to=&amp;source=&amp;correlationId=&amp;before=&amp;size=</c>
/// returns the caller's tenant's log lines, newest first, with secrets redacted. The tenant comes
/// from the resolved request tenant only. <c>from</c>/<c>to</c> default to the last 24 hours; the
/// window is at most 31 days; <c>size</c> is 1–200 (default 50). 503 when log search is off or
/// unreachable.
/// </summary>
public static class LogEndpoints
{
    public static async Task<IResult> Search(
        string? q, string? level, DateTime? from, DateTime? to, string? source, string? correlationId,
        long? before, int? size, ITenantContext tenant, ILogSearchService logs, TimeProvider clock, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        if (!logs.IsAvailable)
            return Results.Json(new { error = "log_search_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

        var now = clock.GetUtcNow().UtcDateTime;
        var end = (to?.ToUniversalTime()) ?? now;
        var start = (from?.ToUniversalTime()) ?? end.AddHours(-24);
        if (start > end) return Results.BadRequest(new { error = "from_after_to" });
        if (end - start > LogSearchService.MaxWindow)
            return Results.BadRequest(new { error = "window_too_large", maxDays = LogSearchService.MaxWindow.TotalDays });
        var n = size ?? 50;
        if (n is < 1 or > LogSearchService.MaxSize)
            return Results.BadRequest(new { error = "size_out_of_range", max = LogSearchService.MaxSize });
        if (q is { Length: > LogSearchService.MaxTextLength })
            return Results.BadRequest(new { error = "query_too_long", max = LogSearchService.MaxTextLength });

        var levels = new List<string>();
        foreach (var raw in (level ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var known = LogSearchService.KnownLevels.FirstOrDefault(l => string.Equals(l, raw, StringComparison.OrdinalIgnoreCase));
            if (known is null) return Results.BadRequest(new { error = "unknown_level", levels = LogSearchService.KnownLevels });
            levels.Add(known);
        }

        var result = await logs.SearchAsync(tenantId,
            new LogSearchQuery(q, levels, DateTime.SpecifyKind(start, DateTimeKind.Utc), DateTime.SpecifyKind(end, DateTimeKind.Utc),
                source, correlationId, before, n), ct).ConfigureAwait(false);
        return result is null
            ? Results.Json(new { error = "log_search_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(result);
    }
}
