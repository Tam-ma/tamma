using System.Security.Claims;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>GET /api/actions/unread-shell?days=7</c>: the shell commands Tamma could not read in the
/// caller's tenant (port of Desktop's <c>unread-shell.py</c>, #584). Names only: the records hold
/// no command text. It reads the window's most recent <see cref="MaxEvents"/> runner messages
/// (the window is applied in the query); <c>truncated</c> says when the window held more.
/// A shape holds program names, so a member's list is built from the events they may read only, and
/// <c>truncated</c> says their search (<see cref="CallerAccess.MaxEvents"/>) stopped before the window ended.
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
        CallerAccess access,
        TimeProvider? time = null,
        CancellationToken ct = default)
    {
        var window = days ?? DefaultDays;
        if (window is < 1 or > MaxDays)
            return Results.BadRequest(new { code = "UNREAD_SHELL.BAD_DAYS", error = $"days must be 1 to {MaxDays}." });
        var gp = await principals.ResolveAsync(caller, ct).ConfigureAwait(false);
        if (gp.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.BadRequest(new { code = "UNREAD_SHELL.NO_TENANT", error = "The list is per tenant, and this caller has none." });

        var since = (time ?? TimeProvider.System).GetUtcNow().AddDays(-window);
        return await DocumentAccess.AnswerAsync(async () =>
        {
            List<DomainEvent> inWindow;
            bool truncated;
            var search = new EventSearch(RunnerChannelEventTypes.MessageReceived, From: since);
            if (await access.EventsAsync(tenantId, search, null, int.MaxValue, ct).ConfigureAwait(false) is { } readable)
            {
                inWindow = readable.Rows.ToList();
                truncated = readable.NextCursor is not null;
            }
            else
            {
                // One past the cap tells a full window from one that held more.
                var (rows, _) = await events.QueryEventsAsync(
                    tenantId, RunnerChannelEventTypes.MessageReceived, typeIsPrefix: false, correlationId: null, actor: null,
                    from: since, to: null, cursor: null, limit: MaxEvents + 1).ConfigureAwait(false);
                truncated = rows.Count > MaxEvents;
                inWindow = rows.Where(e => e.TenantId == tenantId).Take(MaxEvents).ToList();
            }
            var report = UnreadShellReport.Build(inWindow);
            return Results.Ok(new
            {
                since = since.UtcDateTime,
                days = window,
                shellDecisions = report.ShellDecisions,
                watched = report.Watched,
                shapes = report.Shapes.Select(s => new { action = s.Action, shape = s.Shape, count = s.Count, lastSeenUtc = s.LastSeenUtc }),
                scanned = inWindow.Count,
                truncated,
            });
        });
    }
}
