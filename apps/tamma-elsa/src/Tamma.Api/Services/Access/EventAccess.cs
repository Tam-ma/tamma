using System.Text.Json;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Access;

/// <summary>
/// Which stored events and workflow runs a person may read, for the Orchestrator's tools and its chats:
/// <list type="bullet">
///   <item>an event that belongs to one person (a chat turn, a tool call for them) is theirs alone;</item>
///   <item>one that names a repository is for the people who may read that repository;</item>
///   <item>one that names no repository is for the organization's admins and owners.</item>
/// </list>
/// A check that cannot be made throws <see cref="DocumentAccess.CheckFailedCode"/>.
/// </summary>
public sealed class EventAccess(IRepoAccessEvaluator access, IEventRepository events)
{
    private const int PageSize = 100;
    private const int MaxPages = 10;

    public static IReadOnlyList<string> RepositoriesOf(DomainEvent evt) =>
        RepositoriesOf(ChatHistoryProjection.ParseObject(evt.Tags), ChatHistoryProjection.ParseObject(evt.Data));

    /// <summary>Every repository the event names, by itself or in its issue id.</summary>
    public static IReadOnlyList<string> RepositoriesOf(Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data)
    {
        var names = new List<string?>();
        foreach (var map in new[] { tags, data })
        {
            foreach (var key in new[] { "repository", "repo", "repoKey", "repoFullName" })
                names.Add(ChatHistoryProjection.TryGetString(map, key)?.Trim());
            names.Add(RepositoryNames.InIssue(ChatHistoryProjection.TryGetString(map, "issueId")));
        }
        return names.Where(RepositoryNames.IsFullName).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Whether the person is an admin or owner: what names no repository is theirs to read.</summary>
    public Task<bool> CanReadUnnamedAsync(Guid viewer, Guid tenantId, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () => RepoAccessLevels.IsAtLeast(
            await access.GetEffectiveAccessLevelAsync(viewer, tenantId, null, null, ct).ConfigureAwait(false), RepoAccessLevels.Admin));

    public async Task<bool> CanReadAsync(Guid viewer, Guid tenantId, DomainEvent evt, CancellationToken ct)
    {
        var (tags, data) = (ChatHistoryProjection.ParseObject(evt.Tags), ChatHistoryProjection.ParseObject(evt.Data));
        if (OwnerOf(tags, data) is { } owner)
            return Guid.TryParse(owner, out var id) && id == viewer;
        return RepositoriesOf(tags, data) is { Count: > 0 } repositories
            ? await CanReadAllAsync(viewer, tenantId, repositories, ct).ConfigureAwait(false)
            : await CanReadUnnamedAsync(viewer, tenantId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The newest events the person may read, up to <paramref name="limit"/>. Pages past the ones they
    /// may not, so a page of those does not look like the end. <paramref name="page"/> reads the rows
    /// before a sequence number.
    /// </summary>
    public async Task<IReadOnlyList<DomainEvent>> NewestReadableAsync(
        Guid viewer, Guid tenantId, long? cursor, int limit, Func<long?, int, Task<IReadOnlyList<DomainEvent>>> page, CancellationToken ct)
    {
        var readable = new List<DomainEvent>();
        for (var i = 0; i < MaxPages; i++)
        {
            var rows = await page(cursor, PageSize).ConfigureAwait(false) ?? [];
            foreach (var row in rows)
            {
                if (!await CanReadAsync(viewer, tenantId, row, ct).ConfigureAwait(false)) continue;
                readable.Add(row);
                if (readable.Count == limit) return readable;
            }
            if (rows.Count < PageSize) break;
            cursor = rows[^1].SequenceNumber;
        }
        return readable;
    }

    /// <summary>
    /// Whether the person may read a workflow run. The engine's own read knows no organization or person,
    /// so the run must be one this organization's events name, in repositories the person may read. A run
    /// whose events name no repository is for the person who started it, and for admins and owners.
    /// </summary>
    public Task<bool> CanReadRunAsync(Guid viewer, Guid tenantId, string instanceId, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () =>
        {
            async Task<IReadOnlyList<DomainEvent>> Rows(string? type, string? correlationId) => (await events.QueryEventsAsync(
                tenantId, type, false, correlationId, null, null, null, null, 200, false).ConfigureAwait(false)).Events ?? [];

            // A start names the run in its own fields; its correlation id is the chat's.
            var starts = (await Rows(ChatEvents.WorkflowInitiated, null).ConfigureAwait(false))
                .Concat(await Rows(OrchestratorEvents.WorkflowDispatched, null).ConfigureAwait(false))
                .Where(e => Names(e, instanceId));
            var about = (await Rows(null, instanceId).ConfigureAwait(false)).Concat(starts).ToList();
            if (about.Count == 0) return false;

            var repositories = about.SelectMany(RepositoriesOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (repositories.Count > 0)
                return await CanReadAllAsync(viewer, tenantId, repositories, ct).ConfigureAwait(false);
            foreach (var evt in about)
                if (await CanReadAsync(viewer, tenantId, evt, ct).ConfigureAwait(false)) return true;
            return false;
        });

    private static bool Names(DomainEvent evt, string instanceId) =>
        ChatHistoryProjection.TryGetString(ChatHistoryProjection.ParseObject(evt.Data), "workflowInstanceId") == instanceId
        || ChatHistoryProjection.TryGetString(ChatHistoryProjection.ParseObject(evt.Tags), "workflowInstanceId") == instanceId;

    private static string? OwnerOf(Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data) =>
        ChatHistoryProjection.TryGetString(tags, "userId")
        ?? ChatHistoryProjection.TryGetString(tags, "actingUserId")
        ?? ChatHistoryProjection.TryGetString(data, "initiatedBy");

    private Task<bool> CanReadAllAsync(Guid viewer, Guid tenantId, IReadOnlyList<string> repositories, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () =>
        {
            foreach (var repository in repositories)
                if (string.IsNullOrEmpty(await access.GetEffectiveAccessLevelAsync(viewer, tenantId, null, repository, ct).ConfigureAwait(false)))
                    return false;
            return true;
        });
}
