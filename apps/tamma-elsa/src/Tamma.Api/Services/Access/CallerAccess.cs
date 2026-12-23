using System.Security.Claims;
using Tamma.Core;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Access;

/// <summary>
/// What the caller of this request may read, for every endpoint that shows events, runs or a repository
/// the request names. A member reads what <see cref="EventAccess"/> allows. Admins, owners and the engine's
/// service key read everything in the organization.
/// <para>Callers answer "may not read" exactly as they answer "does not exist". A check that cannot be made
/// throws <see cref="DocumentAccess.CheckFailedCode"/>; wrap the read in <see cref="DocumentAccess.AnswerAsync"/>.</para>
/// </summary>
public sealed class CallerAccess(EventAccess events, IRepoAccessEvaluator access, IEventRepository store, Func<ClaimsPrincipal?> caller)
{
    /// <summary>The most events one request looks through; the answer then has a cursor to go on from.</summary>
    internal const int MaxEvents = 5_000;

    /// <summary>The most rows (runs, alerts, authorizations) one request looks through.</summary>
    internal const int MaxRows = 1_000;

    private const int RowPageSize = 100;

    /// <summary>The person whose access limits the answer, or null when nothing does.</summary>
    public async Task<Guid?> LimitedToAsync(Guid tenantId, CancellationToken ct = default) =>
        DocumentAccess.Viewer(caller() ?? new ClaimsPrincipal()) is Guid person
        && !await events.CanReadUnnamedAsync(person, tenantId, ct).ConfigureAwait(false) ? person : null;

    public async Task<bool> CanReadRunAsync(Guid tenantId, string runId, CancellationToken ct = default) =>
        await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is not Guid person
        || await events.CanReadRunAsync(person, tenantId, RunId(runId), ct).ConfigureAwait(false);

    private static string RunId(string runId) => Guid.TryParse(runId, out var id) ? id.ToString() : runId;

    /// <summary>
    /// Whether the caller may read a repository the request names. A member needs it to be registered in the
    /// organization, so one they may not read and one that isn't there get the same answer.
    /// </summary>
    public async Task<bool> CanReadNamedRepositoryAsync(Guid tenantId, string? name, CancellationToken ct = default)
    {
        if (await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is not Guid person) return true;
        if (string.IsNullOrWhiteSpace(name)) return false;
        var scope = await DocumentAccess.CheckedAsync(() => access.GetReadScopeAsync(person, tenantId, ct)).ConfigureAwait(false);
        return scope is not null && scope.ReadableRepositories.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether the caller may read the repository a stored record names.</summary>
    public async Task<bool> CanReadStoredRepositoryAsync(Guid tenantId, string? name, CancellationToken ct = default) =>
        await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is not Guid person
        || RepositoryNames.Read(name) is { } repository && RepositoryNames.IsFullName(repository)
        && await DocumentAccess.CheckedAsync(() => access.GetEffectiveAccessLevelAsync(person, tenantId, null, repository, ct)).ConfigureAwait(false) is { Length: > 0 };

    /// <summary>The newest events the caller may read, or null when nothing limits them.</summary>
    public async Task<ReadableEvents?> EventsAsync(
        Guid tenantId, EventSearch search, long? cursor, int limit, CancellationToken ct = default) =>
        await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is Guid person
            ? await events.ReadableAsync(person, tenantId, search, cursor, limit, MaxEvents, ct).ConfigureAwait(false)
            : null;

    /// <summary>The same for one agent's trail.</summary>
    public async Task<ReadableEvents?> AgentTrailAsync(
        Guid tenantId, Guid agentId, string? typePrefix, DateTimeOffset? from, DateTimeOffset? to,
        string? role, string? provider, string? outcome, long? cursor, int limit, CancellationToken ct = default) =>
        await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is Guid person
            ? await events.ReadableAsync(person, tenantId, async (before, size) => (await store.QueryAgentTrailAsync(
                    tenantId, agentId, typePrefix, from, to, role, provider, outcome, before, size, ct: ct).ConfigureAwait(false)).Events,
                cursor, limit, MaxEvents, ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// The rows of the runs the caller may read, in the list's order, after skipping <paramref name="skip"/>
    /// of them, or null when nothing limits the caller. <paramref name="withoutRun"/> says whether a member
    /// sees a row that names no run. <c>Truncated</c> when it stopped looking before the list ended.
    /// </summary>
    public async Task<(IReadOnlyList<T> Rows, bool Truncated)?> KeepAsync<T>(
        Guid tenantId, Func<int, int, CancellationToken, Task<IReadOnlyList<T>>> page, Func<T, string?> runIdOf, bool withoutRun,
        int skip, int take, CancellationToken ct = default)
    {
        if (await LimitedToAsync(tenantId, ct).ConfigureAwait(false) is not Guid person) return null;
        var kept = new List<T>();
        for (var number = 1; number <= MaxRows / RowPageSize; number++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await page(number, RowPageSize, ct).ConfigureAwait(false);
            // One look-up for the runs of the whole page.
            var readable = await events.ReadableRunsAsync(
                person, tenantId, [.. rows.Select(runIdOf).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => RunId(id!))], ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                var runId = runIdOf(row);
                if (!(string.IsNullOrWhiteSpace(runId) ? withoutRun : readable.Contains(RunId(runId))) || skip-- > 0) continue;
                kept.Add(row);
                if (kept.Count == take) return (kept, false);
            }
            if (rows.Count < RowPageSize) return (kept, false);
        }
        return (kept, (await page(MaxRows + 1, 1, ct).ConfigureAwait(false)).Count > 0);
    }
}

/// <summary>The checks for endpoints that name one run or one repository, made before the endpoint runs.</summary>
public static class CallerAccessFilters
{
    /// <summary>Answers <paramref name="notFound"/> for a run the caller may not read. The run's id is in the route.</summary>
    public static RouteHandlerBuilder RequireRunRead(this RouteHandlerBuilder builder, string routeKey, Func<string, IResult> notFound) =>
        builder.RequireRead(new ReadCheck("run", routeKey), async (http, tenantId, access) =>
            http.Request.RouteValues[routeKey]?.ToString() is not { Length: > 0 } runId
            || await access.CanReadRunAsync(tenantId, runId, http.RequestAborted).ConfigureAwait(false)
                ? null : notFound(runId));

    /// <summary>Answers 404 for a repository the caller may not read. Without a name the endpoint answers itself.</summary>
    public static RouteHandlerBuilder RequireRepositoryRead(this RouteHandlerBuilder builder, string queryKey) =>
        builder.RequireRepositoryRead(new ReadCheck("repository", queryKey), http => http.Request.Query[queryKey]);

    /// <summary>The same for a repository in the route, as <c>{owner}/{repo}</c>.</summary>
    public static RouteHandlerBuilder RequireRouteRepositoryRead(this RouteHandlerBuilder builder) =>
        builder.RequireRepositoryRead(new ReadCheck("repository", "owner/repo"),
            http => $"{http.Request.RouteValues["owner"]}/{http.Request.RouteValues["repo"]}");

    private static RouteHandlerBuilder RequireRepositoryRead(this RouteHandlerBuilder builder, ReadCheck check, Func<HttpContext, string?> name) =>
        builder.RequireRead(check, async (http, tenantId, access) =>
            name(http) is not { } repository || string.IsNullOrWhiteSpace(repository)
            || await access.CanReadNamedRepositoryAsync(tenantId, repository, http.RequestAborted).ConfigureAwait(false)
                ? null : Results.NotFound(new { error = "repository_not_found" }));

    private static RouteHandlerBuilder RequireRead(
        this RouteHandlerBuilder builder, ReadCheck check, Func<HttpContext, Guid, CallerAccess, Task<IResult?>> refuse) =>
        builder.WithMetadata(check).AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var tenantId = http.RequestServices.GetRequiredService<ITenantContext>().TenantId ?? Guid.Empty;
            IResult? refused;
            try
            {
                refused = await refuse(http, tenantId, http.RequestServices.GetRequiredService<CallerAccess>()).ConfigureAwait(false);
            }
            catch (TammaError error) when (DocumentAccess.CheckFailed(error) is { } failed)
            {
                refused = failed;
            }
            return refused ?? await next(context).ConfigureAwait(false);
        });
}

/// <summary>On an endpoint whose filter checks the run or repository the request names.</summary>
public sealed record ReadCheck(string What, string Key);
