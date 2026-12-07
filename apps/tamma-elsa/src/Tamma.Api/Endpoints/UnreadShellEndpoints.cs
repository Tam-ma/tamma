using System.Security.Claims;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>GET /api/actions/unread-shell?days=7</c>: the shell commands Tamma could not read in the
/// caller's tenant (port of Desktop's <c>unread-shell.py</c>, #584). Names only: the records hold
/// no command text. It reads the most recent <see cref="MaxEvents"/> runner messages of the
/// window; <c>truncated</c> says when the window held more.
/// </summary>
public static class UnreadShellEndpoints
{
    public const int DefaultDays = 7;
    public const int MaxDays = 30;
    public const int MaxEvents = 10_000;

    public static async Task<IResult> List(
        int? days,
        IGovernancePrincipalResolver principals,
        IEventRepository events,
        ClaimsPrincipal caller,
        TimeProvider? time = null,
        CancellationToken ct = default)
    {
        var window = days ?? DefaultDays;
        if (window is < 1 or > MaxDays)
            return Results.BadRequest(new { code = "UNREAD_SHELL.BAD_DAYS", error = $"days must be 1 to {MaxDays}." });
        var gp = await principals.ResolveAsync(caller, ct).ConfigureAwait(false);
        if (gp.TenantId is not Guid tenantId)
            return Results.BadRequest(new { code = "UNREAD_SHELL.NO_TENANT", error = "The list is per tenant, and this caller has none." });

        var since = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddDays(-window);
        var recent = await events.QueryAsync(tenantId, RunnerChannelEventTypes.MessageReceived, null, MaxEvents).ConfigureAwait(false);
        var inWindow = recent.Where(e => e.TenantId == tenantId && e.CreatedAt >= since).ToList();
        var report = UnreadShellReport.Build(inWindow);
        return Results.Ok(new
        {
            since,
            days = window,
            shellDecisions = report.ShellDecisions,
            watched = report.Watched,
            shapes = report.Shapes.Select(s => new { action = s.Action, shape = s.Shape, count = s.Count, lastSeenUtc = s.LastSeenUtc }),
            scanned = inWindow.Count,
            truncated = recent.Count >= MaxEvents && inWindow.Count == recent.Count,
        });
    }
}
