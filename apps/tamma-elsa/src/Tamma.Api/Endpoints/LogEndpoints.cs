using Tamma.Api.Services.LogSearch;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Issue #284 — the in-app log explorer (<c>LogsAccess</c>: <c>logs:access</c>, owner/admin).
/// <c>GET /api/v1/logs?q=&amp;level=Error,Warning&amp;from=&amp;to=&amp;source=&amp;correlationId=&amp;after=&amp;size=</c>
/// returns the caller's tenant's log lines, newest first, with secrets and personal data masked.
/// The tenant comes from the resolved request tenant only. <c>from</c>/<c>to</c> are ISO times
/// (a time without an offset is UTC) and default to the last 24 hours; the window is at most
/// 31 days; <c>size</c> is 1–200 (default 50); <c>after</c> is the previous page's
/// <c>nextAfter</c>. 503 when log search is off or unreachable.
/// </summary>
public static class LogEndpoints
{
    public const int MaxFilterLength = 200;

    public static async Task<IResult> Search(
        string? q, string? level, string? from, string? to, string? source, string? correlationId,
        string? after, int? size, ITenantContext tenant, ILogSearchService logs, TimeProvider clock, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        if (!logs.IsAvailable)
            return Results.Json(new { error = "log_search_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

        if (!TryTime(to, out var toAt) || !TryTime(from, out var fromAt))
            return Results.BadRequest(new { error = "invalid_time" });
        var end = toAt ?? clock.GetUtcNow();
        var start = fromAt ?? end.AddHours(-24);
        if (start > end) return Results.BadRequest(new { error = "from_after_to" });
        if (end - start > LogSearchService.MaxWindow)
            return Results.BadRequest(new { error = "window_too_large", maxDays = LogSearchService.MaxWindow.TotalDays });

        var n = size ?? 50;
        if (n is < 1 or > LogSearchService.MaxSize)
            return Results.BadRequest(new { error = "size_out_of_range", max = LogSearchService.MaxSize });
        if (q is { Length: > LogSearchService.MaxTextLength }
            || source is { Length: > MaxFilterLength } || correlationId is { Length: > MaxFilterLength })
            return Results.BadRequest(new { error = "filter_too_long", max = MaxFilterLength });

        LogCursor? cursor = null;
        if (!string.IsNullOrEmpty(after) && !LogCursor.TryParse(after, out cursor))
            return Results.BadRequest(new { error = "invalid_cursor" });

        var levels = new List<string>();
        foreach (var raw in (level ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var known = LogSearchService.KnownLevels.FirstOrDefault(l => string.Equals(l, raw, StringComparison.OrdinalIgnoreCase));
            if (known is null) return Results.BadRequest(new { error = "unknown_level", levels = LogSearchService.KnownLevels });
            if (!levels.Contains(known)) levels.Add(known);
        }

        var result = await logs.SearchAsync(tenantId,
            new LogSearchQuery(q, levels, start.UtcDateTime, end.UtcDateTime, source, correlationId, cursor, n), ct)
            .ConfigureAwait(false);
        return result is null
            ? Results.Json(new { error = "log_search_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(result);
    }

    /// <summary>ISO time; no offset means UTC. Blank is "not given".</summary>
    private static bool TryTime(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            || parsed.Year < 2000 || parsed.Year > 9000)
            return false;
        value = parsed;
        return true;
    }
}
